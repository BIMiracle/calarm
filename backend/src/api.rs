use std::{convert::Infallible,time::Duration};
use axum::{Json,extract::{State,Path,Query},http::{HeaderMap,StatusCode},response::{Sse,sse::{Event,KeepAlive}}};
use chrono::{Datelike,NaiveDate};
use serde::{Deserialize,Serialize};
use serde_json::{Value,json};
use sqlx::Row;
use utoipa::{ToSchema,OpenApi};
use crate::{AppState,ApiError,ApiDoc,auth::Auth,db,model::{self,Reminder,Device,Delivery,hash,now},scheduler};

#[utoipa::path(get,path="/health",responses((status=200,description="Process and database are ready")))]
pub async fn health(State(state):State<AppState>)->Result<Json<Value>,ApiError> {
    let _:i64=sqlx::query_scalar("SELECT 1").fetch_one(&state.pool).await?;
    Ok(Json(json!({"status":"ok","version":env!("CARGO_PKG_VERSION"),"build":option_env!("CALARM_BUILD_ID").unwrap_or("development"),"serverTime":now()})))
}
pub async fn openapi()->Json<utoipa::openapi::OpenApi> {Json(ApiDoc::openapi())}
async fn device_list(state:&AppState,user:&str)->Result<Vec<Device>,ApiError> {
    Ok(sqlx::query("SELECT id,name,last_seen,revoked_at FROM devices WHERE user_id=? ORDER BY name,id").bind(user).fetch_all(&state.pool).await?.into_iter()
        .map(|r|Device{id:r.get("id"),name:r.get("name"),last_seen:r.get("last_seen"),revoked_at:r.get("revoked_at")}).collect())
}
#[utoipa::path(get,path="/v1/devices",security(("bearerAuth"=[])),responses((status=200,body=[Device]),(status=401)))]
pub async fn devices(State(state):State<AppState>,auth:Auth)->Result<Json<Vec<Device>>,ApiError> {Ok(Json(device_list(&state,&auth.user).await?))}
#[derive(Serialize,Deserialize,ToSchema)]
#[serde(rename_all="camelCase",deny_unknown_fields)]
pub struct DeviceUpdate {#[serde(default)]pub name:Option<String>,#[serde(default)]pub revoked:bool}
#[utoipa::path(patch,path="/v1/devices/{id}",params(("id"=String,Path)),request_body=DeviceUpdate,security(("bearerAuth"=[])),responses((status=200,body=Device),(status=404)))]
pub async fn device_update(State(state):State<AppState>,auth:Auth,Path(id):Path<String>,headers:HeaderMap,Json(change):Json<DeviceUpdate>)->Result<Json<Value>,ApiError> {
    if change.name.as_ref().is_some_and(|n|n.trim().is_empty() || n.chars().count()>80) {return Err(ApiError::bad("设备名称无效"))}
    let key=mutation_key(&headers)?;let rh=hash(&format!("device|{id}|{}",serde_json::to_string(&change)?));
    let mut tx=state.pool.begin().await?;
    if let Some(v)=db::cached_mutation(&mut tx,&auth.user,&key,&rh).await? {return Ok(Json(v))}
    let r=sqlx::query("SELECT name,last_seen,revoked_at FROM devices WHERE id=? AND user_id=?").bind(&id).bind(&auth.user).fetch_optional(&mut *tx).await?.ok_or_else(ApiError::not_found)?;
    let d=Device{id:id.clone(),name:change.name.unwrap_or_else(||r.get("name")),last_seen:r.get("last_seen"),revoked_at:if change.revoked {Some(now())} else {r.get("revoked_at")}};
    sqlx::query("UPDATE devices SET name=?,revoked_at=? WHERE id=? AND user_id=?").bind(&d.name).bind(d.revoked_at).bind(&id).bind(&auth.user).execute(&mut *tx).await?;
    if d.revoked_at.is_some() {
        sqlx::query("DELETE FROM sessions WHERE device_id=?").bind(&id).execute(&mut *tx).await?;
        sqlx::query("UPDATE deliveries SET state='cancelled' WHERE device_id=? AND state='pending'").bind(&id).execute(&mut *tx).await?;
    }
    let value=serde_json::to_value(d)?;db::change(&mut tx,&auth.user,"device",&id,&value).await?;db::save_mutation(&mut tx,&auth.user,&key,&rh,&value).await?;tx.commit().await?;
    state.notify(&auth.user,None,"sync");Ok(Json(value))
}

#[derive(Deserialize)] pub struct CalendarQuery {pub from:NaiveDate,pub to:NaiveDate}
#[derive(Serialize,Deserialize,ToSchema)]
#[serde(rename_all="camelCase")]
pub struct CalendarResponse {pub days:Vec<model::CalendarDay>,pub server_time:i64,pub warning:Option<String>}
#[derive(Serialize,Deserialize,ToSchema)]
#[serde(rename_all="camelCase")]
pub struct HolidayResponse {pub known:bool,pub year:i32,pub days:Vec<model::HolidayDay>,pub source:Option<String>,pub updated_at:Option<i64>,pub version:Option<String>,pub warning:Option<String>}
#[derive(Serialize,Deserialize,ToSchema)]
#[serde(rename_all="camelCase")]
pub struct SyncChange {pub cursor:i64,pub entity_type:String,pub entity_id:String,pub payload:Value}
#[derive(Serialize,Deserialize,ToSchema)]
#[serde(rename_all="camelCase")]
pub struct HolidayVersion {pub year:i32,pub version:String,pub updated_at:i64,pub source:String}
#[derive(Serialize,Deserialize,ToSchema)]
#[serde(rename_all="camelCase")]
pub struct SyncResponse {pub cursor:i64,pub has_more:bool,pub changes:Vec<SyncChange>,pub devices:Vec<Device>,pub deliveries:Vec<Delivery>,pub holiday_versions:Vec<HolidayVersion>,pub server_time:i64}
#[utoipa::path(get,path="/v1/calendar",params(("from"=NaiveDate,Query),("to"=NaiveDate,Query)),responses((status=200,body=CalendarResponse),(status=400)))]
pub async fn calendar(State(state):State<AppState>,Query(q):Query<CalendarQuery>)->Result<Json<Value>,ApiError> {
    let days=(q.to-q.from).num_days()+1;
    if !(1..=370).contains(&days) || q.from.year()<1901 || q.to.year()>2100 {return Err(ApiError::bad("一次可查询 1901–2100 年内最多 370 天"))}
    let result:Vec<_>=model::date_range(q.from,days).map(|d|state.calendar.day(d)).collect();
    let s=state.clone();tokio::spawn(async move {
        let mut changed=false;
        for year in q.from.year()..=q.to.year()+1 {if let Ok(c)=s.calendar.refresh_year(year).await {changed|=c;}}
        let mut month=q.from.with_day(1).unwrap();
        while month<=q.to {
            if let Ok(c)=s.calendar.refresh_month(month).await {changed|=c;}
            month=if month.month()==12 {NaiveDate::from_ymd_opt(month.year()+1,1,1).unwrap()} else {month.with_month(month.month()+1).unwrap()};
        }
        if changed {if let Err(e)=scheduler::invalidate_for_calendar(&s).await {tracing::error!(error=%e,"reschedule failed");}s.notify("*",None,"calendar");}
    });
    Ok(Json(json!({"days":result,"serverTime":now(),"warning":if result.iter().any(|d|!d.data_known) {Some("部分日期调休数据未知，暂按普通周末判断")} else {None}})))
}
#[utoipa::path(get,path="/v1/holidays/{year}",params(("year"=i32,Path)),responses((status=200,body=HolidayResponse),(status=400)))]
pub async fn holidays(State(state):State<AppState>,Path(year):Path<i32>)->Result<Json<Value>,ApiError> {
    if !(1901..=2101).contains(&year) {return Err(ApiError::bad("年份无效"))}
    if matches!(state.calendar.refresh_year(year).await,Ok(true)) {
        scheduler::invalidate_for_calendar(&state).await?;
        state.notify("*",None,"calendar");
    }
    Ok(Json(if let Some(y)=state.calendar.year(year) {json!({"known":true,"year":y.year,"source":y.source,"updatedAt":y.updated_at,"version":y.version,"days":y.days})} else {json!({"known":false,"year":year,"days":[],"warning":"调休数据未知"})}))
}

#[utoipa::path(get,path="/v1/reminders",security(("bearerAuth"=[])),responses((status=200,body=[Reminder])))]
pub async fn reminders(State(state):State<AppState>,auth:Auth)->Result<Json<Vec<Reminder>>,ApiError> {Ok(Json(db::reminders(&state.pool,Some(&auth.user)).await?.into_iter().filter(|r|r.deleted_at.is_none()).collect()))}
fn mutation_key(headers:&HeaderMap)->Result<String,ApiError> {
    let key=headers.get("idempotency-key").and_then(|h|h.to_str().ok()).ok_or_else(||ApiError::bad("缺少 Idempotency-Key"))?;
    uuid::Uuid::parse_str(key).map_err(|_|ApiError::bad("Idempotency-Key 必须为 UUID"))?;Ok(key.into())
}
fn expected_version(headers:&HeaderMap)->Result<i64,ApiError> {
    headers.get("if-match").and_then(|h|h.to_str().ok()).and_then(|s|s.trim_matches('"').parse::<i64>().ok()).filter(|n|*n>=1).ok_or_else(||ApiError::bad("If-Match 必须为当前版本号"))
}
async fn save(state:&AppState,auth:&Auth,headers:&HeaderMap,mut reminder:Reminder,expected:i64)->Result<Value,ApiError> {
    reminder.validate().map_err(ApiError::bad)?;
    if reminder.deleted_at.is_some() {return Err(ApiError::bad("请使用删除接口"))}
    let key=mutation_key(headers)?;let rh=hash(&format!("save|{expected}|{}",serde_json::to_string(&reminder)?));
    let mut tx=state.pool.begin().await?;
    if let Some(value)=db::cached_mutation(&mut tx,&auth.user,&key,&rh).await? {return Ok(value)}
    let old=sqlx::query("SELECT user_id,version,payload,deleted_at FROM reminders WHERE id=?").bind(&reminder.id).fetch_optional(&mut *tx).await?;
    match old {
        Some(r)=>{
            if r.get::<&str,_>("user_id")!=auth.user {return Err(ApiError::not_found())}
            if expected!=r.get::<i64,_>("version") || r.get::<Option<i64>,_>("deleted_at").is_some() {return Err(ApiError::conflict(serde_json::from_str(r.get("payload"))?))}
        },
        None=>if expected!=0 {return Err(ApiError::not_found())},
    }
    for target in reminder.routing.targets() {
        let valid:bool=sqlx::query_scalar("SELECT EXISTS(SELECT 1 FROM devices WHERE id=? AND user_id=? AND revoked_at IS NULL)").bind(target).bind(&auth.user).fetch_one(&mut *tx).await?;
        if !valid {return Err(ApiError::bad("目标设备不存在或已撤销，请重新选择"))}
    }
    reminder.title=reminder.title.trim().into();reminder.version=expected+1;reminder.excluded_dates.sort();reminder.excluded_dates.dedup();
    let payload=serde_json::to_value(&reminder)?;
    sqlx::query("INSERT INTO reminders(id,user_id,payload,version) VALUES(?,?,?,?) ON CONFLICT(id) DO UPDATE SET payload=excluded.payload,version=excluded.version")
        .bind(&reminder.id).bind(&auth.user).bind(payload.to_string()).bind(reminder.version).execute(&mut *tx).await?;
    db::cancel_reminder(&mut tx,&reminder.id).await?;
    db::change(&mut tx,&auth.user,"reminder",&reminder.id,&payload).await?;db::save_mutation(&mut tx,&auth.user,&key,&rh,&payload).await?;tx.commit().await?;
    scheduler::reconcile(state,now()).await?;state.notify(&auth.user,None,"sync");Ok(payload)
}
#[utoipa::path(post,path="/v1/reminders",request_body=Reminder,security(("bearerAuth"=[])),responses((status=201,body=Reminder),(status=409)))]
pub async fn create_reminder(State(state):State<AppState>,auth:Auth,headers:HeaderMap,Json(reminder):Json<Reminder>)->Result<(StatusCode,Json<Value>),ApiError> {
    Ok((StatusCode::CREATED,Json(save(&state,&auth,&headers,reminder,0).await?)))
}
#[utoipa::path(put,path="/v1/reminders/{id}",params(("id"=String,Path)),request_body=Reminder,security(("bearerAuth"=[])),responses((status=200,body=Reminder),(status=409)))]
pub async fn update_reminder(State(state):State<AppState>,auth:Auth,Path(id):Path<String>,headers:HeaderMap,Json(reminder):Json<Reminder>)->Result<Json<Value>,ApiError> {
    if id!=reminder.id {return Err(ApiError::bad("提醒 ID 不一致"))}
    Ok(Json(save(&state,&auth,&headers,reminder,expected_version(&headers)?).await?))
}
async fn remove(state:&AppState,auth:&Auth,headers:&HeaderMap,id:&str,date:Option<NaiveDate>)->Result<Value,ApiError> {
    let version=expected_version(headers)?;let key=mutation_key(headers)?;let rh=hash(&format!("remove|{id}|{date:?}|{version}"));
    let mut tx=state.pool.begin().await?;
    if let Some(v)=db::cached_mutation(&mut tx,&auth.user,&key,&rh).await? {return Ok(v)}
    let row=sqlx::query("SELECT payload,version FROM reminders WHERE id=? AND user_id=?").bind(id).bind(&auth.user).fetch_optional(&mut *tx).await?.ok_or_else(ApiError::not_found)?;
    let mut reminder:Reminder=serde_json::from_str(row.get("payload"))?;
    if row.get::<i64,_>("version")!=version || reminder.deleted_at.is_some() {return Err(ApiError::conflict(serde_json::to_value(reminder)?))}
    if let Some(date)=date {if !reminder.excluded_dates.contains(&date) {reminder.excluded_dates.push(date);}} else {reminder.deleted_at=Some(now())}
    reminder.version=version+1;let result=serde_json::to_value(&reminder)?;
    sqlx::query("UPDATE reminders SET payload=?,version=?,deleted_at=? WHERE id=? AND user_id=?").bind(result.to_string()).bind(reminder.version).bind(reminder.deleted_at).bind(id).bind(&auth.user).execute(&mut *tx).await?;
    db::cancel_reminder(&mut tx,id).await?;db::change(&mut tx,&auth.user,"reminder",id,&result).await?;db::save_mutation(&mut tx,&auth.user,&key,&rh,&result).await?;tx.commit().await?;
    scheduler::reconcile(state,now()).await?;state.notify(&auth.user,None,"sync");Ok(result)
}
#[utoipa::path(delete,path="/v1/reminders/{id}",params(("id"=String,Path)),security(("bearerAuth"=[])),responses((status=200,body=Reminder),(status=409)))]
pub async fn delete_reminder(State(state):State<AppState>,auth:Auth,Path(id):Path<String>,headers:HeaderMap)->Result<Json<Value>,ApiError> {Ok(Json(remove(&state,&auth,&headers,&id,None).await?))}
#[utoipa::path(delete,path="/v1/reminders/{id}/occurrences/{date}",params(("id"=String,Path),("date"=NaiveDate,Path)),security(("bearerAuth"=[])),responses((status=200,body=Reminder),(status=409)))]
pub async fn exclude_occurrence(State(state):State<AppState>,auth:Auth,Path((id,date)):Path<(String,NaiveDate)>,headers:HeaderMap)->Result<Json<Value>,ApiError> {Ok(Json(remove(&state,&auth,&headers,&id,Some(date)).await?))}

#[derive(Deserialize)] pub struct SyncQuery {#[serde(default)]pub cursor:i64}
#[utoipa::path(get,path="/v1/sync",params(("cursor"=Option<i64>,Query)),security(("bearerAuth"=[])),responses((status=200,body=SyncResponse,description="Incremental changes, devices, active deliveries, holiday versions and server time")))]
pub async fn sync(State(state):State<AppState>,auth:Auth,Query(q):Query<SyncQuery>)->Result<Json<Value>,ApiError> {
    if q.cursor<0 {return Err(ApiError::bad("游标无效"))}
    sqlx::query("UPDATE devices SET last_seen=? WHERE id=?").bind(now()).bind(&auth.device).execute(&state.pool).await?;
    let rows=sqlx::query("SELECT cursor,entity_type,entity_id,payload FROM changes WHERE user_id=? AND cursor>? ORDER BY cursor LIMIT 500").bind(&auth.user).bind(q.cursor).fetch_all(&state.pool).await?;
    let cursor=rows.last().map(|r|r.get::<i64,_>("cursor")).unwrap_or(q.cursor);
    let changes:Vec<Value>=rows.iter().map(|r|Ok(json!({"cursor":r.get::<i64,_>("cursor"),"entityType":r.get::<&str,_>("entity_type"),"entityId":r.get::<&str,_>("entity_id"),"payload":serde_json::from_str::<Value>(r.get("payload"))?}))).collect::<Result<_,serde_json::Error>>()?;
    let deliveries:Vec<Delivery>=sqlx::query("SELECT d.id,d.occurrence_id,o.reminder_id,o.title,d.due_at,d.expires_at,d.sequence,d.kind FROM deliveries d JOIN occurrences o ON o.id=d.occurrence_id WHERE d.user_id=? AND d.device_id=? AND d.state='pending' AND d.expires_at>? ORDER BY d.due_at LIMIT 4000")
        .bind(&auth.user).bind(&auth.device).bind(now()).fetch_all(&state.pool).await?.into_iter().map(|r|Delivery{id:r.get("id"),occurrence_id:r.get("occurrence_id"),reminder_id:r.get("reminder_id"),title:r.get("title"),due_at:r.get("due_at"),expires_at:r.get("expires_at"),sequence:r.get("sequence"),kind:r.get("kind")}).collect();
    let versions:Vec<Value>=sqlx::query("SELECT year,payload FROM holiday_snapshots").fetch_all(&state.pool).await?.iter().filter_map(|r|serde_json::from_str::<model::HolidayYear>(r.get("payload")).ok()).map(|h|json!({"year":h.year,"version":h.version,"updatedAt":h.updated_at,"source":h.source})).collect();
    Ok(Json(json!({"cursor":cursor,"hasMore":rows.len()==500,"changes":changes,"devices":device_list(&state,&auth.user).await?,"deliveries":deliveries,"holidayVersions":versions,"serverTime":now()})))
}
#[utoipa::path(get,path="/v1/events",security(("bearerAuth"=[])),responses((status=200,description="Authenticated SSE invalidation stream; GET /v1/sync on reconnect or lag")))]
pub async fn events(State(state):State<AppState>,auth:Auth)->Sse<impl futures_util::Stream<Item=Result<Event,Infallible>>> {
    let mut rx=state.events.subscribe();
    let stream=async_stream::stream! {
        yield Ok(Event::default().event("sync").data("{}"));
        let mut heartbeat=tokio::time::interval(Duration::from_secs(15));
        loop {
            tokio::select! {
                msg=rx.recv()=>match msg {
                    Ok(e) if (e.user==auth.user || e.user=="*") && e.device.as_ref().is_none_or(|d|*d==auth.device)=>yield Ok(Event::default().event(e.kind).data("{}")),
                    Err(tokio::sync::broadcast::error::RecvError::Lagged(_))=>yield Ok(Event::default().event("sync").data("{}")),
                    Err(tokio::sync::broadcast::error::RecvError::Closed)=>break,
                    _=>{},
                },
                _=heartbeat.tick()=>{
                    let active=sqlx::query_scalar::<_,bool>("SELECT EXISTS(SELECT 1 FROM sessions s JOIN devices d ON d.id=s.device_id WHERE s.access_hash=? AND s.expires_at>? AND d.revoked_at IS NULL)").bind(&auth.access_hash).bind(now()).fetch_one(&state.pool).await.unwrap_or(false);
                    if !active {break}
                    yield Ok(Event::default().event("ping").data("{}"));
                }
            }
        }
    };
    Sse::new(stream).keep_alive(KeepAlive::new().interval(Duration::from_secs(10)).text("keep-alive"))
}
#[derive(Serialize,Deserialize,ToSchema)]
#[serde(rename_all="camelCase",deny_unknown_fields)]
pub struct Action {pub id:String,pub delivery_id:String,pub kind:String,#[serde(default)]pub snooze_minutes:Option<i64>,#[serde(default)]pub acted_at:Option<i64>}
#[utoipa::path(post,path="/v1/occurrences/{id}/actions",params(("id"=String,Path)),request_body=Action,security(("bearerAuth"=[])),responses((status=200),(status=404)))]
pub async fn action(State(state):State<AppState>,auth:Auth,Path(id):Path<String>,Json(action):Json<Action>)->Result<Json<Value>,ApiError> {Ok(Json(scheduler::handle_action(&state,&auth,&id,&action).await?))}

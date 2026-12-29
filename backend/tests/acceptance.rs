use axum::{body::{Body,to_bytes},http::{Request,StatusCode}};
use calarm_server::{AppState,api::Action,auth::Auth,db,model::*,scheduler};
use chrono::{Timelike,Duration,Utc};
use serde_json::{Value,json};
use sqlx::Row;
use tower::ServiceExt;

async fn setup()->(tempfile::TempDir,AppState) {
    let dir=tempfile::tempdir().unwrap();let pool=db::open(&dir.path().join("test.sqlite3")).await.unwrap();
    let state=AppState::new(pool).await.unwrap();(dir,state)
}
async fn identity(s:&AppState,name:&str)->(String,String,String) {
    let u=uuid::Uuid::new_v4().to_string();let d=uuid::Uuid::new_v4().to_string();let token=db::token();
    sqlx::query("INSERT INTO users(id,username,password_hash,created_at) VALUES(?,?,?,?)").bind(&u).bind(name).bind("test-only-not-a-login-password").bind(now()).execute(&s.pool).await.unwrap();
    sqlx::query("INSERT INTO devices(id,user_id,name,last_seen) VALUES(?,?,?,?)").bind(&d).bind(&u).bind("test-device").bind(now()).execute(&s.pool).await.unwrap();
    sqlx::query("INSERT INTO sessions(access_hash,refresh_hash,user_id,device_id,expires_at,refresh_expires_at) VALUES(?,?,?,?,?,?)").bind(hash(&token)).bind(hash(&db::token())).bind(&u).bind(&d).bind(now()+3600).bind(now()+86400).execute(&s.pool).await.unwrap();
    (u,d,token)
}
async fn extra_device(s:&AppState,user:&str)->String {
    let d=uuid::Uuid::new_v4().to_string();sqlx::query("INSERT INTO devices(id,user_id,name,last_seen) VALUES(?,?,?,?)").bind(&d).bind(user).bind("backup").bind(now()).execute(&s.pool).await.unwrap();d
}
fn reminder(device:&str)->Reminder {
    let fixture:Value=serde_json::from_str(include_str!("../../contracts/recurrence-fixtures.json")).unwrap();
    let mut r:Reminder=serde_json::from_value(fixture["base"].clone()).unwrap();
    let at=(Utc::now()+Duration::minutes(2)).with_timezone(&chrono_tz::Asia::Shanghai);
    r.id=uuid::Uuid::new_v4().to_string();r.start_date=at.date_naive();r.time=format!("{:02}:{:02}",at.hour(),at.minute());r.frequency=Frequency::Once;r.routing.device_ids=vec![device.into()];r.version=0;r
}
async fn request(s:&AppState,method:&str,path:&str,token:&str,key:Option<&str>,version:Option<i64>,body:Value)->(StatusCode,Value) {
    let mut b=Request::builder().method(method).uri(path).header("content-type","application/json");
    if !token.is_empty() {b=b.header("authorization",format!("Bearer {token}"));}
    if let Some(k)=key {b=b.header("idempotency-key",k)} if let Some(v)=version {b=b.header("if-match",v.to_string())}
    let response=calarm_server::router(s.clone()).oneshot(b.body(Body::from(body.to_string())).unwrap()).await.unwrap();
    let status=response.status();let bytes=to_bytes(response.into_body(),2*1024*1024).await.unwrap();let json=serde_json::from_slice(&bytes).unwrap_or_else(|_|json!({"text":String::from_utf8_lossy(&bytes)}));(status,json)
}
#[test] fn shared_recurrence_and_dst_contract() {
    let f:Value=serde_json::from_str(include_str!("../../contracts/recurrence-fixtures.json")).unwrap();
    for c in f["cases"].as_array().unwrap() {
        let mut v=f["base"].clone();for (k,x) in c["patch"].as_object().unwrap() {v[k]=x.clone()}
        let r:Reminder=serde_json::from_value(v).unwrap();r.validate().unwrap();
        for d in c["dates"].as_array().unwrap() {assert_eq!(r.matches(d["date"].as_str().unwrap().parse().unwrap(),d["rest"].as_bool().unwrap()),d["expected"].as_bool().unwrap(),"{} {}",c["name"],d["date"]);}
    }
    for d in f["dst"].as_array().unwrap() {
        let mut v=f["base"].clone();v["time"]=d["time"].clone();v["timezone"]=d["timezone"].clone();let r:Reminder=serde_json::from_value(v).unwrap();
        let expected=d["utc"].as_str().map(|t|chrono::DateTime::parse_from_rfc3339(t).unwrap().timestamp());
        assert_eq!(r.due_at(d["date"].as_str().unwrap().parse().unwrap()),expected);
    }
}
#[tokio::test] async fn yearly_delivery_uses_the_original_date_and_elapsed_years() {
    let (_dir,s)=setup().await;
    let (_,device,token)=identity(&s,"yearly").await;
    let mut r=reminder(&device);
    r.start_date="2020-06-07".parse().unwrap();
    r.frequency=Frequency::Yearly;
    r.time="08:00".into();
    r.title="相识纪念日".into();
    assert_eq!(r.occurrence_title(r.start_date),r.title);
    let (status,saved)=request(&s,"POST","/v1/reminders",&token,Some(&uuid::Uuid::new_v4().to_string()),None,json!(r)).await;
    assert_eq!(status,201);
    assert_eq!(saved["frequency"],"yearly");
    assert_eq!(saved["startDate"],"2020-06-07");
    let date="2030-06-07".parse().unwrap();
    let due=r.due_at(date).unwrap();
    for _ in 0..2 {scheduler::reconcile(&s,due-86400).await.unwrap();}
    let deliveries:Vec<(String,i64)>=sqlx::query_as("SELECT o.title,d.due_at FROM occurrences o JOIN deliveries d ON o.id=d.occurrence_id WHERE o.reminder_id=? AND o.local_date=?")
        .bind(&r.id).bind(date.to_string()).fetch_all(&s.pool).await.unwrap();
    assert_eq!(deliveries,vec![("相识纪念日 · 10 周年".into(),due)]);
    r.title="体检".into();
    assert_eq!(r.occurrence_title(date),r.title);
}
#[tokio::test] async fn revisions_idempotency_isolation_and_tombstones() {
    let (_dir,s)=setup().await;let (_,a,ta)=identity(&s,"alice").await;let (_,_,tb)=identity(&s,"bob").await;
    let mut r=reminder(&a);let key=uuid::Uuid::new_v4().to_string();
    let (status,one)=request(&s,"POST","/v1/reminders",&ta,Some(&key),None,json!(r)).await;assert_eq!(status,201);assert_eq!(one["version"],1);
    assert_eq!(request(&s,"POST","/v1/reminders",&ta,Some(&key),None,json!(r)).await.1,one);
    let endpoint=format!("/v1/reminders/{}",r.id);r.title="new title".into();r.version=1;
    assert_eq!(request(&s,"PUT",&endpoint,&tb,Some(&uuid::Uuid::new_v4().to_string()),Some(1),json!(r)).await.0,404);
    assert_eq!(request(&s,"PUT",&endpoint,&ta,Some(&uuid::Uuid::new_v4().to_string()),Some(1),json!(r)).await.1["version"],2);
    let stale=request(&s,"PUT",&endpoint,&ta,Some(&uuid::Uuid::new_v4().to_string()),Some(1),json!(r)).await;assert_eq!(stale.0,409);assert_eq!(stale.1["details"]["version"],2);
    let deleted=request(&s,"DELETE",&endpoint,&ta,Some(&uuid::Uuid::new_v4().to_string()),Some(2),Value::Null).await;assert_eq!(deleted.0,200);assert!(!deleted.1["deletedAt"].is_null());
    assert_eq!(request(&s,"PUT",&endpoint,&ta,Some(&uuid::Uuid::new_v4().to_string()),Some(3),json!(r)).await.0,409);
    let changes=request(&s,"GET","/v1/sync?cursor=0",&ta,None,None,Value::Null).await.1;
    assert_eq!(changes["changes"].as_array().unwrap().len(),3);
    assert_eq!(request(&s,"GET","/v1/sync?cursor=0",&tb,None,None,Value::Null).await.1["changes"].as_array().unwrap().len(),0);
}
async fn seed_rule(s:&AppState,user:&str,r:&mut Reminder) {
    r.version=1;sqlx::query("INSERT INTO reminders(id,user_id,payload,version) VALUES(?,?,?,1)").bind(&r.id).bind(user).bind(serde_json::to_string(r).unwrap()).execute(&s.pool).await.unwrap();
}
#[tokio::test] async fn durable_fallback_fanout_ack_and_snooze_owner() {
    let (dir,s)=setup().await;let (user,primary,_)=identity(&s,"owner").await;let b1=extra_device(&s,&user).await;let b2=extra_device(&s,&user).await;
    let mut r=reminder(&primary);r.routing.mode=RouteMode::Primary;r.routing.primary_device_id=Some(primary.clone());r.routing.backup_device_ids=vec![b1.clone(),b2.clone()];r.routing.device_ids.clear();seed_rule(&s,&user,&mut r).await;
    let due=r.due_at(r.start_date).unwrap();scheduler::reconcile(&s,due-1).await.unwrap();scheduler::tick(&s,due+59).await.unwrap();
    assert_eq!(sqlx::query_scalar::<_,i64>("SELECT COUNT(*) FROM deliveries").fetch_one(&s.pool).await.unwrap(),1);
    // Reopen the file-backed database to prove deadlines do not live in timers.
    s.pool.close().await;drop(s);let s=AppState::new(db::open(&dir.path().join("test.sqlite3")).await.unwrap()).await.unwrap();
    scheduler::tick(&s,due+60).await.unwrap();scheduler::tick(&s,due+61).await.unwrap();
    assert_eq!(sqlx::query_scalar::<_,i64>("SELECT COUNT(*) FROM deliveries").fetch_one(&s.pool).await.unwrap(),3);
    let occ=r.occurrence_id(r.start_date);let auth=Auth{user:user.clone(),device:b1.clone(),access_hash:String::new()};
    let action=Action{id:uuid::Uuid::new_v4().to_string(),delivery_id:delivery_id(&occ,&b1,0),kind:"snooze".into(),snooze_minutes:Some(10),acted_at:None};
    scheduler::handle_action(&s,&auth,&occ,&action).await.unwrap();scheduler::handle_action(&s,&auth,&occ,&action).await.unwrap();
    let pending=sqlx::query("SELECT device_id,kind FROM deliveries WHERE state='pending'").fetch_all(&s.pool).await.unwrap();assert_eq!(pending.len(),1);assert_eq!(pending[0].get::<&str,_>("device_id"),b1);assert_eq!(pending[0].get::<&str,_>("kind"),"snooze");
    scheduler::tick(&s,due+70).await.unwrap();assert_eq!(sqlx::query_scalar::<_,i64>("SELECT COUNT(*) FROM deliveries").fetch_one(&s.pool).await.unwrap(),4);
}
#[tokio::test] async fn primary_response_prevents_fallback_and_independent_devices_stay_independent() {
    let (_dir,s)=setup().await;let (user,p,_)=identity(&s,"owner").await;let b=extra_device(&s,&user).await;
    for mode in [RouteMode::Primary,RouteMode::Devices] {
        let mut r=reminder(&p);r.routing.mode=mode.clone();r.routing.primary_device_id=Some(p.clone());r.routing.backup_device_ids=vec![b.clone()];r.routing.device_ids=vec![p.clone(),b.clone()];seed_rule(&s,&user,&mut r).await;
        let due=r.due_at(r.start_date).unwrap();scheduler::reconcile(&s,due-1).await.unwrap();let occ=r.occurrence_id(r.start_date);
        scheduler::handle_action(&s,&Auth{user:user.clone(),device:p.clone(),access_hash:String::new()},&occ,&Action{id:uuid::Uuid::new_v4().to_string(),delivery_id:delivery_id(&occ,&p,0),kind:"close".into(),snooze_minutes:None,acted_at:None}).await.unwrap();
        scheduler::tick(&s,due+61).await.unwrap();
        let count:i64=sqlx::query_scalar("SELECT COUNT(*) FROM deliveries WHERE occurrence_id=? AND device_id=? AND state='pending'").bind(&occ).bind(&b).fetch_one(&s.pool).await.unwrap();assert_eq!(count,if mode==RouteMode::Primary {0} else {1});
    }
}
#[tokio::test] async fn calendar_fallback_and_persisted_makeup_days() {
    let (dir,s)=setup().await;
    let raw=br#"{"year":2026,"days":[{"date":"2026-10-01","name":"off","isOffDay":true},{"date":"2026-10-10","name":"work","isOffDay":false}]}"#;
    let y=calarm_server::calendar::parse_holiday(raw,2026).unwrap();
    sqlx::query("INSERT INTO holiday_snapshots(year,payload,updated_at) VALUES(2026,?,?)").bind(serde_json::to_string(&y).unwrap()).bind(now()).execute(&s.pool).await.unwrap();
    s.pool.close().await;drop(s);let s=AppState::new(db::open(&dir.path().join("test.sqlite3")).await.unwrap()).await.unwrap();
    assert!(!s.calendar.day("2026-10-10".parse().unwrap()).is_rest_day);assert!(s.calendar.day("2026-10-01".parse().unwrap()).is_rest_day);
    let fixture:Value=serde_json::from_str(include_str!("../../contracts/recurrence-fixtures.json")).unwrap();
    for c in fixture["calendar"].as_array().unwrap() {let day=s.calendar.day(c["date"].as_str().unwrap().parse().unwrap());assert_eq!(day.lunar_label,c["lunar"]);assert_eq!(day.solar_term,c["term"]);}
    assert!(!s.calendar.day("2027-10-10".parse().unwrap()).data_known);
}
#[tokio::test] async fn register_rotate_and_revoke_session() {
    let (_dir,s)=setup().await;let invite=db::invite(&s.pool,"test",false).await.unwrap();let device=uuid::Uuid::new_v4().to_string();
    let mut credentials=json!({"username":"new-user","password":"test123","deviceId":device,"deviceName":"Test PC","invite":invite});
    let (status,error)=request(&s,"POST","/v1/auth/register","",None,None,credentials.clone()).await;assert_eq!(status,400);assert_eq!(error["message"],"密码应为 8–128 个字符");
    credentials["password"]=json!("test1234");
    let (status,session)=request(&s,"POST","/v1/auth/register","",None,None,credentials.clone()).await;assert_eq!(status,201);
    let old=session["accessToken"].as_str().unwrap();
    let (status,new)=request(&s,"POST","/v1/auth/refresh","",None,None,json!({"refreshToken":session["refreshToken"]})).await;assert_eq!(status,200);
    assert_eq!(request(&s,"GET","/v1/devices",old,None,None,Value::Null).await.0,401);
    let token=new["accessToken"].as_str().unwrap();
    assert_eq!(request(&s,"PATCH",&format!("/v1/devices/{device}"),token,Some(&uuid::Uuid::new_v4().to_string()),None,json!({"revoked":true})).await.0,200);
    assert_eq!(request(&s,"GET","/v1/devices",token,None,None,Value::Null).await.0,401);
    credentials["invite"]=Value::Null;
    assert_eq!(request(&s,"POST","/v1/auth/login","",None,None,credentials).await.0,200);
}
#[test] fn openapi_describes_the_actual_response_envelopes() {
    use utoipa::OpenApi;
    let doc=serde_json::to_value(calarm_server::ApiDoc::openapi()).unwrap();
    for (path,name) in [("/v1/calendar","CalendarResponse"),("/v1/holidays/{year}","HolidayResponse"),("/v1/sync","SyncResponse")] {
        assert_eq!(doc["paths"][path]["get"]["responses"]["200"]["content"]["application/json"]["schema"]["$ref"],format!("#/components/schemas/{name}"));
    }
    assert!(doc["components"]["schemas"]["Action"]["properties"].get("actedAt").is_some());
    for path in ["/v1/calendar","/v1/holidays/{year}"] {
        assert!(doc["paths"][path]["get"]["security"].as_array().is_none_or(Vec::is_empty));
    }
    assert_eq!(doc["paths"]["/v1/reminders"]["get"]["security"][0]["bearerAuth"],json!([]));
}

#[tokio::test] async fn public_calendar_is_available_without_exposing_private_user_data() {
    let (_dir,s)=setup().await;
    let raw=br#"{"year":2026,"days":[{"date":"2026-10-01","name":"off","isOffDay":true},{"date":"2026-10-10","name":"work","isOffDay":false}]}"#;
    let y=calarm_server::calendar::parse_holiday(raw,2026).unwrap();
    sqlx::query("INSERT INTO holiday_snapshots(year,payload,updated_at) VALUES(2026,?,?)")
        .bind(serde_json::to_string(&y).unwrap()).bind(now()).execute(&s.pool).await.unwrap();
    let s=AppState::new(s.pool.clone()).await.unwrap();
    let (status,holidays)=request(&s,"GET","/v1/holidays/2026","",None,None,Value::Null).await;
    assert_eq!(status,200);assert_eq!(holidays["known"],true);assert_eq!(holidays["days"].as_array().unwrap().len(),2);
    let (status,calendar)=request(&s,"GET","/v1/calendar?from=2026-10-01&to=2026-10-10","",None,None,Value::Null).await;
    assert_eq!(status,200);assert!(calendar["warning"].is_null());
    let days=calendar["days"].as_array().unwrap();
    assert_eq!(days[0]["dayKind"],"holiday");assert_eq!(days[0]["isRestDay"],true);
    assert_eq!(days[9]["dayKind"],"workday");assert_eq!(days[9]["isRestDay"],false);
    assert!(days.iter().all(|d|d["dataKnown"]==true));
    for path in ["/v1/reminders","/v1/devices","/v1/sync","/v1/events"] {
        assert_eq!(request(&s,"GET",path,"",None,None,Value::Null).await.0,401,"{path} must stay private");
    }
    assert_eq!(request(&s,"GET","/v1/holidays/0","",None,None,Value::Null).await.0,400);
    assert_eq!(request(&s,"GET","/v1/calendar?from=2026-01-01&to=2027-12-31","",None,None,Value::Null).await.0,400);
}

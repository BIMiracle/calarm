use std::collections::HashSet;
use chrono::{DateTime,Duration,Utc};
use serde_json::{Value,json};
use sqlx::{Row,Sqlite,Transaction};
use crate::{ApiError,AppState,auth::Auth,db,model::{self,Reminder,RouteMode,Routing,delivery_id,now,hash}};

async fn delivery(tx:&mut Transaction<'_,Sqlite>,occ:&str,user:&str,device:&str,due:i64,seq:i64,kind:&str)->anyhow::Result<()> {
    sqlx::query("INSERT INTO deliveries(id,occurrence_id,user_id,device_id,due_at,expires_at,sequence,state,kind) VALUES(?,?,?,?,?,?,?,'pending',?) ON CONFLICT(id) DO UPDATE SET due_at=excluded.due_at,expires_at=excluded.expires_at,state='pending',kind=excluded.kind WHERE deliveries.state='cancelled'")
        .bind(delivery_id(occ,device,seq)).bind(occ).bind(user).bind(device).bind(due).bind(due+300).bind(seq).bind(kind).execute(&mut **tx).await?;
    Ok(())
}
pub async fn reconcile(state:&AppState,at:i64)->anyhow::Result<()> {
    let ids:Vec<String>=sqlx::query_scalar("SELECT id FROM reminders WHERE deleted_at IS NULL").fetch_all(&state.pool).await?;
    for id in ids {
        let mut tx=state.pool.begin().await?;
        // Reload inside the serialized transaction so an older planner cannot
        // resurrect an occurrence cancelled by a newer reminder revision.
        let Some(row)=sqlx::query("SELECT user_id,payload FROM reminders WHERE id=? AND deleted_at IS NULL").bind(&id).fetch_optional(&mut *tx).await? else {continue};
        let user:String=row.get("user_id");let reminder:Reminder=serde_json::from_str(row.get("payload"))?;
        let devices:HashSet<String>=sqlx::query_scalar("SELECT id FROM devices WHERE user_id=? AND revoked_at IS NULL").bind(&user).fetch_all(&mut *tx).await?.into_iter().collect();
        let timezone=reminder.timezone.parse::<chrono_tz::Tz>()?;
        let today=DateTime::<Utc>::from_timestamp(at,0).ok_or_else(||anyhow::anyhow!("invalid_clock"))?.with_timezone(&timezone).date_naive();
        for date in model::date_range(today,31) {
            let (rest,_,_,_,_)=state.calendar.classify(date);
            if !reminder.matches(date,rest) {continue}
            let Some(due)=reminder.due_at(date) else {continue}; if due+300<at {continue}
            let occ=reminder.occurrence_id(date);
            let old:Option<String>=sqlx::query_scalar("SELECT state FROM occurrences WHERE id=?").bind(&occ).fetch_optional(&mut *tx).await?;
            if old.as_ref().is_some_and(|s|s!="cancelled") {continue}
            let mode=if reminder.routing.mode==RouteMode::Primary {"primary"} else {"devices"};
            sqlx::query("INSERT INTO occurrences(id,user_id,reminder_id,rule_version,local_date,due_at,deadline,mode,state,title,routing) VALUES(?,?,?,?,?,?,?,?,'waiting',?,?) ON CONFLICT(id) DO UPDATE SET rule_version=excluded.rule_version,deadline=excluded.deadline,mode=excluded.mode,state='waiting',title=excluded.title,routing=excluded.routing WHERE occurrences.state='cancelled'")
                .bind(&occ).bind(&user).bind(&reminder.id).bind(reminder.version).bind(date.to_string()).bind(due).bind(due+reminder.routing.ack_timeout_seconds).bind(mode).bind(reminder.occurrence_title(date)).bind(serde_json::to_string(&reminder.routing)?).execute(&mut *tx).await?;
            for device in reminder.routing.initial().iter().filter(|d|devices.contains(*d)) {delivery(&mut tx,&occ,&user,device,due,0,"initial").await?;}
        }
        tx.commit().await?;
    } Ok(())
}
pub async fn tick(state:&AppState,at:i64)->anyhow::Result<()> {
    let mut tx=state.pool.begin().await?;
    sqlx::query("UPDATE deliveries SET state='expired' WHERE state='pending' AND expires_at<=?").bind(at).execute(&mut *tx).await?;
    let rows=sqlx::query("SELECT id,user_id,deadline,routing FROM occurrences WHERE mode='primary' AND state='waiting' AND deadline<=?").bind(at).fetch_all(&mut *tx).await?;
    let mut changed=HashSet::new();
    for r in rows {
        let occ:&str=r.get("id");let user:&str=r.get("user_id");let deadline:i64=r.get("deadline");
        if deadline+300<at {
            sqlx::query("UPDATE occurrences SET state='missed' WHERE id=?").bind(occ).execute(&mut *tx).await?;continue
        }
        let routing:Routing=serde_json::from_str(r.get("routing"))?;
        for device in &routing.backup_device_ids {
            let active:bool=sqlx::query_scalar("SELECT EXISTS(SELECT 1 FROM devices WHERE id=? AND user_id=? AND revoked_at IS NULL)").bind(device).bind(user).fetch_one(&mut *tx).await?;
            if active {delivery(&mut tx,occ,user,device,deadline,0,"fallback").await?;}
        }
        sqlx::query("UPDATE occurrences SET state='escalated' WHERE id=? AND state='waiting'").bind(occ).execute(&mut *tx).await?;
        changed.insert(user.to_string());
    }
    tx.commit().await?;
    for user in changed {state.notify(&user,None,"alarm");} Ok(())
}
pub async fn handle_action(state:&AppState,auth:&Auth,occ:&str,action:&crate::api::Action)->Result<Value,ApiError> {
    uuid::Uuid::parse_str(&action.id).map_err(|_|ApiError::bad("操作 ID 无效"))?;
    if !matches!(action.kind.as_str(),"close"|"snooze") || action.snooze_minutes.is_some_and(|m|!(1..=1440).contains(&m)) {return Err(ApiError::bad("无效的提醒操作"))}
    let request_hash=hash(&format!("action|{occ}|{}",serde_json::to_string(action)?));
    let mut tx=state.pool.begin().await?;
    if let Some(v)=db::cached_mutation(&mut tx,&auth.user,&action.id,&request_hash).await? {return Ok(v)}
    let row=sqlx::query("SELECT d.state,d.sequence,d.due_at,o.mode FROM deliveries d JOIN occurrences o ON o.id=d.occurrence_id WHERE d.id=? AND d.occurrence_id=? AND d.user_id=? AND d.device_id=?")
        .bind(&action.delivery_id).bind(occ).bind(&auth.user).bind(&auth.device).fetch_optional(&mut *tx).await?.ok_or_else(ApiError::not_found)?;
    let status:&str=row.get("state");
    if !matches!(status,"pending"|"expired") {
        let result=json!({"handled":true,"alreadyHandled":true});db::save_mutation(&mut tx,&auth.user,&action.id,&request_hash,&result).await?;tx.commit().await?;return Ok(result)
    }
    if row.get::<i64,_>("due_at")>now()+300 {return Err(ApiError::bad("提醒尚未到期"))}
    let acted_at=action.acted_at.unwrap_or_else(now);
    if acted_at>now()+300 || acted_at<row.get::<i64,_>("due_at")-300 {return Err(ApiError::bad("操作时间无效，请检查电脑时钟"))}
    sqlx::query("UPDATE deliveries SET state='handled' WHERE id=?").bind(&action.delivery_id).execute(&mut *tx).await?;
    if row.get::<&str,_>("mode")=="primary" {
        sqlx::query("UPDATE occurrences SET state='handled' WHERE id=?").bind(occ).execute(&mut *tx).await?;
        sqlx::query("UPDATE deliveries SET state='cancelled' WHERE occurrence_id=? AND state='pending'").bind(occ).execute(&mut *tx).await?;
    }
    if action.kind=="snooze" {
        let due=acted_at+action.snooze_minutes.unwrap_or(10)*60;
        if due+300>now() {delivery(&mut tx,occ,&auth.user,&auth.device,due,row.get::<i64,_>("sequence")+1,"snooze").await?;}
    }
    let result=json!({"handled":true,"alreadyHandled":false});
    db::save_mutation(&mut tx,&auth.user,&action.id,&request_hash,&result).await?;tx.commit().await?;
    state.notify(&auth.user,None,"sync");Ok(result)
}

pub async fn background(state:AppState) {
    let mut seconds=tokio::time::interval(std::time::Duration::from_secs(1));
    let mut next_refresh=0; let mut next_plan=0;
    loop {
        seconds.tick().await;let t=now();
        if t>=next_refresh {
            next_refresh=t+1800;
            let s=state.clone();tokio::spawn(async move {
                use chrono::Datelike;
                let today=Utc::now().with_timezone(&chrono_tz::Asia::Shanghai).date_naive();let mut changed=false;
                for year in (today.year()-1)..=(today.year()+1) {match s.calendar.refresh_year(year).await {Ok(c)=>changed|=c,Err(e)=>tracing::warn!(error=%e,"calendar year refresh failed")}}
                for date in [today-Duration::days(31),today,today+Duration::days(31)] {match s.calendar.refresh_month(date).await {Ok(c)=>changed|=c,Err(e)=>tracing::warn!(error=%e,"calendar display refresh failed")}}
                if changed {
                    if let Err(e)=invalidate_for_calendar(&s).await {tracing::error!(error=%e,"calendar reschedule failed");}
                    s.notify("*",None,"calendar");
                }
            });
        }
        if t>=next_plan {next_plan=t+3600;if let Err(e)=reconcile(&state,t).await {tracing::error!(error=%e,"planning failed");}}
        if let Err(e)=tick(&state,t).await {tracing::error!(error=%e,"scheduler tick failed");}
    }
}
pub async fn invalidate_for_calendar(state:&AppState)->anyhow::Result<()> {
    let mut tx=state.pool.begin().await?;
    // Never re-arm a handled reminder, and never change a reminder already
    // ringing. Only future schedules need the revised holiday classification.
    sqlx::query("UPDATE deliveries SET state='cancelled' WHERE state='pending' AND due_at>? AND occurrence_id IN (SELECT id FROM occurrences WHERE state='waiting' AND due_at>?)")
        .bind(now()).bind(now()).execute(&mut *tx).await?;
    sqlx::query("UPDATE occurrences SET state='cancelled' WHERE state='waiting' AND due_at>?").bind(now()).execute(&mut *tx).await?;
    tx.commit().await?;reconcile(state,now()).await
}

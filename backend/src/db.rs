use std::{path::Path, time::Duration};
use sqlx::{Row, Sqlite, SqlitePool, Transaction, sqlite::{SqliteConnectOptions, SqliteJournalMode, SqlitePoolOptions, SqliteSynchronous}};
use crate::model::{Reminder, hash, now};

pub async fn open(path:&Path)->anyhow::Result<SqlitePool> {
    if let Some(parent)=path.parent() {tokio::fs::create_dir_all(parent).await?;}
    let opts=SqliteConnectOptions::new().filename(path).create_if_missing(true)
        .journal_mode(SqliteJournalMode::Wal).synchronous(SqliteSynchronous::Full)
        .foreign_keys(true).busy_timeout(Duration::from_secs(5));
    // Short transactions and a single connection serialize mutations and the
    // acknowledgement/deadline race without SQLite deferred-write upgrades.
    let pool=SqlitePoolOptions::new().max_connections(1).connect_with(opts).await?;
    sqlx::migrate!("./migrations").run(&pool).await?;
    Ok(pool)
}
pub fn token()->String {use rand::RngCore; let mut bytes=[0u8;32]; rand::rngs::OsRng.fill_bytes(&mut bytes); hex::encode(bytes)}
pub async fn invite(pool:&SqlitePool,label:&str,admin:bool)->anyhow::Result<String> {
    let raw=token();
    sqlx::query("INSERT INTO invites(hash,label,is_admin,expires_at) VALUES(?,?,?,?)")
        .bind(hash(&raw)).bind(label).bind(admin).bind(now()+86400).execute(pool).await?;
    Ok(raw)
}
pub async fn reminders(pool:&SqlitePool,user:Option<&str>)->anyhow::Result<Vec<Reminder>> {
    let rows=if let Some(u)=user {sqlx::query("SELECT payload FROM reminders WHERE user_id=? ORDER BY id").bind(u).fetch_all(pool).await?}
        else {sqlx::query("SELECT payload FROM reminders WHERE deleted_at IS NULL").fetch_all(pool).await?};
    rows.iter().map(|r|Ok(serde_json::from_str(r.get::<&str,_>("payload"))?)).collect()
}
pub async fn change(tx:&mut Transaction<'_,Sqlite>,user:&str,kind:&str,id:&str,payload:&serde_json::Value)->anyhow::Result<()> {
    sqlx::query("INSERT INTO changes(user_id,entity_type,entity_id,payload,created_at) VALUES(?,?,?,?,?)")
        .bind(user).bind(kind).bind(id).bind(payload.to_string()).bind(now()).execute(&mut **tx).await?; Ok(())
}
pub async fn cached_mutation(tx:&mut Transaction<'_,Sqlite>,user:&str,id:&str,request_hash:&str)->anyhow::Result<Option<serde_json::Value>> {
    let row=sqlx::query("SELECT request_hash,response FROM mutations WHERE user_id=? AND id=?").bind(user).bind(id).fetch_optional(&mut **tx).await?;
    if let Some(r)=row {
        anyhow::ensure!(r.get::<&str,_>("request_hash")==request_hash,"idempotency_key_reused");
        return Ok(Some(serde_json::from_str(r.get("response"))?));
    } Ok(None)
}
pub async fn save_mutation(tx:&mut Transaction<'_,Sqlite>,user:&str,id:&str,request_hash:&str,response:&serde_json::Value)->anyhow::Result<()> {
    sqlx::query("INSERT INTO mutations(user_id,id,request_hash,response,created_at) VALUES(?,?,?,?,?)")
        .bind(user).bind(id).bind(request_hash).bind(response.to_string()).bind(now()).execute(&mut **tx).await?; Ok(())
}
pub async fn cancel_reminder(tx:&mut Transaction<'_,Sqlite>,id:&str)->anyhow::Result<()> {
    sqlx::query("UPDATE occurrences SET state='cancelled' WHERE reminder_id=? AND state IN ('waiting','escalated')").bind(id).execute(&mut **tx).await?;
    sqlx::query("UPDATE deliveries SET state='cancelled' WHERE occurrence_id IN (SELECT id FROM occurrences WHERE reminder_id=?) AND state='pending'").bind(id).execute(&mut **tx).await?;
    Ok(())
}

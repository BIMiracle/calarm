use axum::{extract::{FromRequestParts,State},http::request::Parts,Json};
use argon2::{Argon2,PasswordHasher,PasswordVerifier,password_hash::{SaltString,PasswordHash,rand_core::OsRng}};
use serde::{Deserialize,Serialize};
use sqlx::{Row,Sqlite,Transaction};
use utoipa::ToSchema;
use crate::{ApiError,AppState,db,model::{Device,hash,now}};

#[derive(Clone)] pub struct Auth {pub user:String,pub device:String,pub access_hash:String}
impl FromRequestParts<AppState> for Auth {
    type Rejection=ApiError;
    async fn from_request_parts(parts:&mut Parts,state:&AppState)->Result<Self,Self::Rejection> {
        let raw=parts.headers.get("authorization").and_then(|h|h.to_str().ok()).and_then(|h|h.strip_prefix("Bearer ")).filter(|s|s.len()==64).ok_or_else(ApiError::unauthorized)?;
        let access_hash=hash(raw);
        let r=sqlx::query("SELECT s.user_id,s.device_id FROM sessions s JOIN devices d ON d.id=s.device_id WHERE s.access_hash=? AND s.expires_at>? AND d.revoked_at IS NULL")
            .bind(&access_hash).bind(now()).fetch_optional(&state.pool).await?.ok_or_else(ApiError::unauthorized)?;
        Ok(Self{user:r.get("user_id"),device:r.get("device_id"),access_hash})
    }
}
#[derive(Deserialize,ToSchema)]
#[serde(rename_all="camelCase",deny_unknown_fields)]
pub struct Credentials {pub username:String,pub password:String,pub device_id:String,pub device_name:String,#[serde(default)]pub invite:Option<String>}
#[derive(Serialize,Deserialize,ToSchema)]
#[serde(rename_all="camelCase")]
pub struct Session {pub access_token:String,pub refresh_token:String,pub expires_at:i64,pub user_id:String,pub username:String,pub device_id:String}
#[derive(Deserialize,ToSchema)]
#[serde(rename_all="camelCase",deny_unknown_fields)] pub struct RefreshRequest {pub refresh_token:String}

fn validate(c:&Credentials)->Result<String,ApiError> {
    let name=c.username.trim().to_lowercase();
    if !(3..=64).contains(&name.chars().count()) || name.chars().any(|c|c.is_control() || c.is_whitespace()) {return Err(ApiError::bad("账号应为 3–64 个字符，不能包含空格"))}
    if !(8..=128).contains(&c.password.chars().count()) {return Err(ApiError::bad("密码应为 8–128 个字符"))}
    uuid::Uuid::parse_str(&c.device_id).map_err(|_|ApiError::bad("设备 ID 无效"))?;
    if c.device_name.trim().is_empty() || c.device_name.chars().count()>80 {return Err(ApiError::bad("设备名称应为 1–80 个字符"))}
    Ok(name)
}
async fn throttle(state:&AppState,name:&str)->Result<(),ApiError> {
    let mut limits=state.auth_rate.lock().await; let t=now();
    limits.retain(|_,(start,_)|t-*start<120);
    if limits.len()>4096 {return Err(ApiError{status:axum::http::StatusCode::TOO_MANY_REQUESTS,code:"rate_limited",message:"请稍后再试".into(),details:None})}
    let entry=limits.entry(name.into()).or_insert((t,0));
    if t-entry.0>=60 {*entry=(t,0)} entry.1+=1;
    if entry.1>12 {return Err(ApiError{status:axum::http::StatusCode::TOO_MANY_REQUESTS,code:"rate_limited",message:"尝试过于频繁，请稍后再试".into(),details:None})}
    let global=limits.entry("__global_auth_limit__".into()).or_insert((t,0));
    if t-global.0>=60 {*global=(t,0)}global.1+=1;
    if global.1>60 {return Err(ApiError{status:axum::http::StatusCode::TOO_MANY_REQUESTS,code:"rate_limited",message:"请稍后再试".into(),details:None})} Ok(())
}
async fn attach_device(tx:&mut Transaction<'_,Sqlite>,user:&str,c:&Credentials)->Result<(),ApiError> {
    let owner:Option<String>=sqlx::query_scalar("SELECT user_id FROM devices WHERE id=?").bind(&c.device_id).fetch_optional(&mut **tx).await?;
    if owner.as_ref().is_some_and(|o|o!=user) {return Err(ApiError::bad("设备标识已属于其他账号，请重置本机设备标识"))}
    sqlx::query("DELETE FROM sessions WHERE device_id=?").bind(&c.device_id).execute(&mut **tx).await?;
    sqlx::query("INSERT INTO devices(id,user_id,name,last_seen) VALUES(?,?,?,?) ON CONFLICT(id) DO UPDATE SET name=excluded.name,last_seen=excluded.last_seen,revoked_at=NULL")
        .bind(&c.device_id).bind(user).bind(c.device_name.trim()).bind(now()).execute(&mut **tx).await?;
    let device=Device{id:c.device_id.clone(),name:c.device_name.trim().into(),last_seen:now(),revoked_at:None};
    db::change(tx,user,"device",&device.id,&serde_json::to_value(device.clone())?).await?; Ok(())
}
async fn session(tx:&mut Transaction<'_,Sqlite>,user:&str,name:&str,device:&str)->Result<Session,ApiError> {
    let access_token=db::token();let refresh_token=db::token();let expires_at=now()+1800;
    sqlx::query("INSERT INTO sessions(access_hash,refresh_hash,user_id,device_id,expires_at,refresh_expires_at) VALUES(?,?,?,?,?,?)")
        .bind(hash(&access_token)).bind(hash(&refresh_token)).bind(user).bind(device).bind(expires_at).bind(now()+30*86400).execute(&mut **tx).await?;
    Ok(Session{access_token,refresh_token,expires_at,user_id:user.into(),username:name.into(),device_id:device.into()})
}
#[utoipa::path(post,path="/v1/auth/register",request_body=Credentials,responses((status=201,body=Session),(status=400),(status=409)))]
pub async fn register(State(state):State<AppState>,Json(c):Json<Credentials>)->Result<(axum::http::StatusCode,Json<Session>),ApiError> {
    let name=validate(&c)?;throttle(&state,&name).await?;
    let invitation=c.invite.as_ref().filter(|s|s.len()==64).ok_or_else(||ApiError::bad("请输入有效的邀请码"))?;
    let valid:bool=sqlx::query_scalar("SELECT EXISTS(SELECT 1 FROM invites WHERE hash=? AND used_at IS NULL AND expires_at>?)").bind(hash(invitation)).bind(now()).fetch_one(&state.pool).await?;
    if !valid {return Err(ApiError::bad("邀请码无效、已使用或已过期"))}
    let password=c.password.clone();
    let password_hash=tokio::task::spawn_blocking(move||Argon2::default().hash_password(password.as_bytes(),&SaltString::generate(&mut OsRng)).map(|p|p.to_string()).map_err(|e|anyhow::anyhow!(e.to_string()))).await.map_err(|e|anyhow::anyhow!(e))??;
    let mut tx=state.pool.begin().await?;
    let admin:Option<i64>=sqlx::query_scalar("SELECT is_admin FROM invites WHERE hash=? AND used_at IS NULL AND expires_at>?").bind(hash(invitation)).bind(now()).fetch_optional(&mut *tx).await?;
    let admin=admin.ok_or_else(||ApiError::bad("邀请码无效、已使用或已过期"))?;
    let exists:bool=sqlx::query_scalar("SELECT EXISTS(SELECT 1 FROM users WHERE username=?)").bind(&name).fetch_one(&mut *tx).await?;
    if exists {return Err(ApiError::bad("账号已存在，请登录"))}
    let user=uuid::Uuid::new_v4().to_string();
    sqlx::query("INSERT INTO users(id,username,password_hash,is_admin,created_at) VALUES(?,?,?,?,?)").bind(&user).bind(&name).bind(password_hash).bind(admin).bind(now()).execute(&mut *tx).await?;
    sqlx::query("UPDATE invites SET used_at=? WHERE hash=?").bind(now()).bind(hash(invitation)).execute(&mut *tx).await?;
    attach_device(&mut tx,&user,&c).await?;let result=session(&mut tx,&user,&name,&c.device_id).await?;tx.commit().await?;
    state.notify(&user,None,"sync");Ok((axum::http::StatusCode::CREATED,Json(result)))
}
#[utoipa::path(post,path="/v1/auth/login",request_body=Credentials,responses((status=200,body=Session),(status=401),(status=429)))]
pub async fn login(State(state):State<AppState>,Json(c):Json<Credentials>)->Result<Json<Session>,ApiError> {
    let name=validate(&c)?;throttle(&state,&name).await?;
    let row=sqlx::query("SELECT id,password_hash FROM users WHERE username=?").bind(&name).fetch_optional(&state.pool).await?;
    let (user,password_hash)=if let Some(r)=row {(r.get::<String,_>("id"),r.get::<String,_>("password_hash"))} else {return Err(ApiError::unauthorized())};
    let password=c.password.clone();
    let valid=tokio::task::spawn_blocking(move||PasswordHash::new(&password_hash).is_ok_and(|h|Argon2::default().verify_password(password.as_bytes(),&h).is_ok())).await.map_err(|e|anyhow::anyhow!(e))?;
    if !valid {return Err(ApiError::unauthorized())}
    let mut tx=state.pool.begin().await?;attach_device(&mut tx,&user,&c).await?;
    let result=session(&mut tx,&user,&name,&c.device_id).await?;tx.commit().await?;state.notify(&user,None,"sync");Ok(Json(result))
}
#[utoipa::path(post,path="/v1/auth/refresh",request_body=RefreshRequest,responses((status=200,body=Session),(status=401)))]
pub async fn refresh(State(state):State<AppState>,Json(c):Json<RefreshRequest>)->Result<Json<Session>,ApiError> {
    if c.refresh_token.len()!=64 {return Err(ApiError::unauthorized())}
    let mut tx=state.pool.begin().await?;
    let row=sqlx::query("SELECT s.access_hash,s.user_id,s.device_id,u.username FROM sessions s JOIN users u ON u.id=s.user_id JOIN devices d ON d.id=s.device_id WHERE s.refresh_hash=? AND s.refresh_expires_at>? AND d.revoked_at IS NULL")
        .bind(hash(&c.refresh_token)).bind(now()).fetch_optional(&mut *tx).await?.ok_or_else(ApiError::unauthorized)?;
    sqlx::query("DELETE FROM sessions WHERE access_hash=?").bind(row.get::<&str,_>("access_hash")).execute(&mut *tx).await?;
    let result=session(&mut tx,row.get("user_id"),row.get("username"),row.get("device_id")).await?;tx.commit().await?;Ok(Json(result))
}

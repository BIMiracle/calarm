pub mod api;
pub mod auth;
pub mod calendar;
pub mod db;
pub mod model;
pub mod scheduler;

use std::{collections::HashMap,sync::Arc};
use axum::{Json,Router,http::StatusCode,response::{IntoResponse,Response},routing::{get,post,put,delete,patch}};
use serde_json::{Value,json};
use sqlx::SqlitePool;
use tokio::sync::{Mutex,broadcast};
use utoipa::OpenApi;

#[derive(Clone)]
pub struct AppState {
    pub pool:SqlitePool, pub calendar:calendar::Calendar,
    pub events:broadcast::Sender<ServerEvent>,
    pub auth_rate:Arc<Mutex<HashMap<String,(i64,u32)>>>,
}
#[derive(Clone)]
pub struct ServerEvent {pub user:String,pub device:Option<String>,pub kind:String}
impl AppState {
    pub async fn new(pool:SqlitePool)->anyhow::Result<Self> {
        let calendar=calendar::Calendar::new(pool.clone()).await?;
        let (events,_)=broadcast::channel(256);
        Ok(Self{pool,calendar,events,auth_rate:Default::default()})
    }
    pub fn notify(&self,user:&str,device:Option<&str>,kind:&str) {
        let _=self.events.send(ServerEvent{user:user.into(),device:device.map(String::from),kind:kind.into()});
    }
}

#[derive(Debug)]
pub struct ApiError {pub status:StatusCode,pub code:&'static str,pub message:String,pub details:Option<Value>}
impl ApiError {
    pub fn bad(message:impl Into<String>)->Self {Self{status:StatusCode::BAD_REQUEST,code:"invalid_request",message:message.into(),details:None}}
    pub fn unauthorized()->Self {Self{status:StatusCode::UNAUTHORIZED,code:"unauthorized",message:"请重新登录或检查账号信息".into(),details:None}}
    pub fn not_found()->Self {Self{status:StatusCode::NOT_FOUND,code:"not_found",message:"记录不存在".into(),details:None}}
    pub fn conflict(current:Value)->Self {Self{status:StatusCode::CONFLICT,code:"version_conflict",message:"记录已在其他设备更改，请选择保留哪一份".into(),details:Some(current)}}
}
impl IntoResponse for ApiError {
    fn into_response(self)->Response {(self.status,Json(json!({"code":self.code,"message":self.message,"details":self.details}))).into_response()}
}
impl From<anyhow::Error> for ApiError {fn from(e:anyhow::Error)->Self {
    if e.to_string()=="idempotency_key_reused" {return Self::bad("操作标识已用于另一项请求")}
    tracing::error!(error=%e,"request failed"); Self{status:StatusCode::INTERNAL_SERVER_ERROR,code:"internal_error",message:"服务器暂时无法完成此操作".into(),details:None}
}}
impl From<sqlx::Error> for ApiError {fn from(e:sqlx::Error)->Self {anyhow::Error::from(e).into()}}
impl From<serde_json::Error> for ApiError {fn from(e:serde_json::Error)->Self {anyhow::Error::from(e).into()}}

pub fn router(state:AppState)->Router {
    Router::new().route("/health",get(api::health)).route("/v1/openapi.json",get(api::openapi))
        .route("/v1/auth/register",post(auth::register)).route("/v1/auth/login",post(auth::login)).route("/v1/auth/refresh",post(auth::refresh))
        .route("/v1/devices",get(api::devices)).route("/v1/devices/{id}",patch(api::device_update))
        .route("/v1/calendar",get(api::calendar)).route("/v1/holidays/{year}",get(api::holidays))
        .route("/v1/reminders",get(api::reminders).post(api::create_reminder))
        .route("/v1/reminders/{id}",put(api::update_reminder).delete(api::delete_reminder))
        .route("/v1/reminders/{id}/occurrences/{date}",delete(api::exclude_occurrence))
        .route("/v1/sync",get(api::sync)).route("/v1/events",get(api::events))
        .route("/v1/occurrences/{id}/actions",post(api::action))
        .layer(axum::extract::DefaultBodyLimit::max(256*1024))
        .layer(tower_http::trace::TraceLayer::new_for_http())
        .with_state(state)
}

#[derive(OpenApi)]
#[openapi(
    info(title="Calarm API",version="0.1.0",license(name="MITNC-1.0"),description="Personal calendars, offline synchronization and durable device escalation. Calendar and holiday GET endpoints are public read-only data; reminders, devices, sync, events and alarm actions require authentication. All timestamps are Unix seconds; local dates are ISO 8601. Reminder and device mutations require an Idempotency-Key UUID; reminder updates and deletions require If-Match with the current entity version. Alarm actions carry their idempotency UUID in the body; authentication does not require one."),
    paths(api::health,auth::register,auth::login,auth::refresh,api::devices,api::device_update,api::calendar,api::holidays,api::reminders,api::create_reminder,api::update_reminder,api::delete_reminder,api::exclude_occurrence,api::sync,api::events,api::action),
    components(schemas(model::Reminder,model::Routing,model::Frequency,model::SkipMode,model::RouteMode,model::CalendarDay,model::HolidayYear,model::HolidayDay,model::Device,model::Delivery,auth::Credentials,auth::Session,auth::RefreshRequest,api::DeviceUpdate,api::Action,api::CalendarResponse,api::HolidayResponse,api::SyncResponse,api::SyncChange,api::HolidayVersion)),
    modifiers(&Security)
)]
pub struct ApiDoc;
struct Security;
impl utoipa::Modify for Security {
    fn modify(&self,doc:&mut utoipa::openapi::OpenApi) {
        use utoipa::openapi::security::{SecurityScheme,HttpBuilder,HttpAuthScheme};
        if let Some(c)=doc.components.as_mut() {c.add_security_scheme("bearerAuth",SecurityScheme::Http(HttpBuilder::new().scheme(HttpAuthScheme::Bearer).build()));}
        doc.servers=Some(vec![utoipa::openapi::Server::new("/calarm-api")]);
    }
}

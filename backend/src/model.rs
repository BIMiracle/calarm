use chrono::{Datelike, Duration, LocalResult, NaiveDate, NaiveTime, TimeZone, Utc};
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use utoipa::ToSchema;

#[derive(Debug, Clone, Serialize, Deserialize, ToSchema, PartialEq, Eq)]
#[serde(rename_all="camelCase")]
pub enum Frequency { Once, Daily, Weekly, Monthly, Yearly }
#[derive(Debug, Clone, Serialize, Deserialize, ToSchema, PartialEq, Eq)]
#[serde(rename_all="camelCase")]
pub enum SkipMode { None, RestDays, WorkDays }
#[derive(Debug, Clone, Serialize, Deserialize, ToSchema, PartialEq, Eq)]
#[serde(rename_all="camelCase")]
pub enum RouteMode { Devices, Primary }
#[derive(Debug, Clone, Serialize, Deserialize, ToSchema)]
#[serde(rename_all="camelCase", deny_unknown_fields)]
pub struct Routing {
    pub mode: RouteMode,
    #[serde(default)] pub device_ids: Vec<String>,
    #[serde(default)] pub primary_device_id: Option<String>,
    #[serde(default)] pub backup_device_ids: Vec<String>,
    #[serde(default="default_timeout")] pub ack_timeout_seconds: i64,
}
fn default_timeout()->i64 {60}
#[derive(Debug, Clone, Serialize, Deserialize, ToSchema)]
#[serde(rename_all="camelCase", deny_unknown_fields)]
pub struct Reminder {
    pub id: String, pub title: String, pub start_date: NaiveDate, pub time: String,
    pub timezone: String, pub frequency: Frequency,
    #[serde(default)] pub weekdays: Vec<u32>,
    #[serde(default)] pub month_day: Option<u32>,
    #[serde(default)] pub end_date: Option<NaiveDate>,
    pub skip_mode: SkipMode, pub routing: Routing,
    #[serde(default)] pub excluded_dates: Vec<NaiveDate>,
    #[serde(default)] pub version: i64,
    #[serde(default)] pub deleted_at: Option<i64>,
}
impl Reminder {
    pub fn validate(&self)->Result<(),String> {
        uuid::Uuid::parse_str(&self.id).map_err(|_|"提醒 ID 必须为 UUID")?;
        if self.title.trim().is_empty() || self.title.chars().count()>120 {return Err("标题应为 1–120 个字符".into())}
        if !(1901..=2100).contains(&self.start_date.year()) {return Err("日期应在 1901–2100 年之间".into())}
        if self.time.len()!=5 || NaiveTime::parse_from_str(&self.time,"%H:%M").is_err() {return Err("时间格式应为 HH:mm".into())}
        self.timezone.parse::<chrono_tz::Tz>().map_err(|_|"无效的 IANA 时区")?;
        if self.end_date.is_some_and(|d|d<self.start_date || d.year()>2100) {return Err("结束日期无效".into())}
        if self.frequency==Frequency::Weekly && (self.weekdays.is_empty() || self.weekdays.iter().any(|d|!(1..=7).contains(d))) {return Err("请选择星期一至星期日".into())}
        if self.frequency==Frequency::Monthly && !self.month_day.is_some_and(|d|(1..=31).contains(&d)) {return Err("请选择每月的日期".into())}
        if self.excluded_dates.len()>10000 || self.weekdays.len()>7 {return Err("规则过长".into())}
        if !(10..=86400).contains(&self.routing.ack_timeout_seconds) {return Err("响应时限应为 10–86400 秒".into())}
        if self.routing.mode==RouteMode::Primary && self.routing.primary_device_id.is_none() {return Err("请选择主设备".into())}
        let targets=self.routing.targets();
        if targets.is_empty() || targets.len()>32 {return Err("请选择 1–32 台设备".into())}
        if targets.iter().any(|id|uuid::Uuid::parse_str(id).is_err()) {return Err("设备 ID 无效".into())}
        let unique:std::collections::HashSet<_>=targets.iter().collect();
        if unique.len()!=targets.len() {return Err("主设备与备用设备不能重复".into())}
        Ok(())
    }
    pub fn matches(&self,date:NaiveDate,is_rest:bool)->bool {
        if self.deleted_at.is_some() || date<self.start_date || self.end_date.is_some_and(|d|date>d) || self.excluded_dates.contains(&date) {return false}
        if (self.skip_mode==SkipMode::RestDays && is_rest) || (self.skip_mode==SkipMode::WorkDays && !is_rest) {return false}
        match self.frequency {
            Frequency::Once=>date==self.start_date, Frequency::Daily=>true,
            Frequency::Weekly=>self.weekdays.contains(&date.weekday().number_from_monday()),
            Frequency::Monthly=>self.month_day==Some(date.day()),
            Frequency::Yearly=>date.month()==self.start_date.month() && date.day()==self.start_date.day(),
        }
    }
    pub fn occurrence_title(&self,date:NaiveDate)->String {
        let years=date.year()-self.start_date.year();
        if self.frequency==Frequency::Yearly && years>0 && self.title.ends_with("纪念日") {
            format!("{} · {years} 周年",self.title)
        } else {self.title.clone()}
    }
    pub fn due_at(&self,date:NaiveDate)->Option<i64> {
        let tz=self.timezone.parse::<chrono_tz::Tz>().ok()?;
        let dt=date.and_time(NaiveTime::parse_from_str(&self.time,"%H:%M").ok()?);
        match tz.from_local_datetime(&dt) {
            LocalResult::Single(t)=>Some(t.timestamp()),
            LocalResult::Ambiguous(a,b)=>Some(a.min(b).timestamp()),
            LocalResult::None=>None,
        }
    }
    pub fn occurrence_id(&self,date:NaiveDate)->String { short_hash(&format!("{}|{}|{}|{}",self.id,date,self.time,self.timezone)) }
}
impl Routing {
    pub fn targets(&self)->Vec<String> {
        match self.mode {
            RouteMode::Devices=>self.device_ids.clone(),
            RouteMode::Primary=>self.primary_device_id.iter().cloned().chain(self.backup_device_ids.iter().cloned()).collect(),
        }
    }
    pub fn initial(&self)->Vec<String> {if self.mode==RouteMode::Devices {self.device_ids.clone()} else {self.primary_device_id.iter().cloned().collect()}}
}
pub fn hash(s:&str)->String {hex::encode(Sha256::digest(s.as_bytes()))}
pub fn short_hash(s:&str)->String {hash(s)[..32].to_owned()}
pub fn delivery_id(occ:&str,device:&str,seq:i64)->String {short_hash(&format!("{occ}|{device}|{seq}"))}
pub fn now()->i64 {Utc::now().timestamp()}
pub fn date_range(start:NaiveDate,days:i64)->impl Iterator<Item=NaiveDate> {(0..days).map(move|n|start+Duration::days(n))}

#[derive(Debug,Clone,Serialize,Deserialize,ToSchema)]
#[serde(rename_all="camelCase")]
pub struct Device {pub id:String,pub name:String,pub last_seen:i64,pub revoked_at:Option<i64>}
#[derive(Debug,Clone,Serialize,Deserialize,ToSchema)]
#[serde(rename_all="camelCase")]
pub struct Delivery {pub id:String,pub occurrence_id:String,pub reminder_id:String,pub title:String,pub due_at:i64,pub expires_at:i64,pub sequence:i64,pub kind:String}
#[derive(Debug,Clone,Serialize,Deserialize,ToSchema)]
#[serde(rename_all="camelCase")]
pub struct CalendarDay {pub date:NaiveDate,pub lunar_label:String,pub festival:String,pub solar_term:String,pub is_rest_day:bool,pub day_kind:String,pub holiday_name:String,pub data_known:bool,pub source:String}
#[derive(Debug,Clone,Serialize,Deserialize,ToSchema)]
#[serde(rename_all="camelCase")]
pub struct HolidayDay {pub date:NaiveDate,pub name:String,pub is_off_day:bool}
#[derive(Debug,Clone,Serialize,Deserialize,ToSchema)]
#[serde(rename_all="camelCase")]
pub struct HolidayYear {pub year:i32,pub source:String,pub updated_at:i64,pub version:String,pub days:Vec<HolidayDay>}

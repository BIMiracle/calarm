use std::{collections::{BTreeMap,HashMap,HashSet},sync::{Arc,RwLock},time::Duration};
use chrono::{Datelike,NaiveDate};
use futures_util::StreamExt;
use serde::{Deserialize,Serialize};
use serde_json::Value;
use sqlx::{Row,SqlitePool};
use tokio::sync::Mutex;
use crate::model::{CalendarDay,HolidayDay,HolidayYear,hash,now};

#[derive(Clone)]
pub struct Calendar {
    pool:SqlitePool, http:reqwest::Client,
    years:Arc<RwLock<BTreeMap<i32,HolidayYear>>>,
    display:Arc<RwLock<HashMap<String,Decorations>>>,
    attempts:Arc<Mutex<HashMap<String,i64>>>,
}
#[derive(Clone,Default,Serialize,Deserialize)]
struct Decorations {lunar:String,festival:String,term:String}

impl Calendar {
    pub async fn new(pool:SqlitePool)->anyhow::Result<Self> {
        let mut years=BTreeMap::new(); let mut display=HashMap::new();
        for r in sqlx::query("SELECT payload FROM holiday_snapshots").fetch_all(&pool).await? {
            if let Ok(y)=serde_json::from_str::<HolidayYear>(r.get("payload")) {years.insert(y.year,y);}
        }
        for r in sqlx::query("SELECT payload FROM calendar_months").fetch_all(&pool).await? {
            if let Ok(d)=serde_json::from_str::<HashMap<String,Decorations>>(r.get("payload")) {display.extend(d);}
        }
        Ok(Self{pool,http:reqwest::Client::builder().timeout(Duration::from_secs(10)).user_agent("Calarm/0.1 (+personal calendar)").build()?,years:Arc::new(RwLock::new(years)),display:Arc::new(RwLock::new(display)),attempts:Arc::new(Mutex::new(HashMap::new()))})
    }
    pub fn year(&self,year:i32)->Option<HolidayYear> {self.years.read().unwrap().get(&year).cloned()}
    pub fn classify(&self,date:NaiveDate)->(bool,bool,String,String,String) {
        let years=self.years.read().unwrap();
        let known=years.contains_key(&date.year());
        for year in [date.year()+1,date.year()] {
            if let Some(y)=years.get(&year) {
                if let Some(d)=y.days.iter().find(|d|d.date==date) {
                    return (d.is_off_day,true,if d.is_off_day {"holiday"} else {"workday"}.into(),d.name.clone(),y.source.clone());
                }
            }
        }
        let rest=date.weekday().number_from_monday()>=6;
        (rest,known,if rest {"weekend"} else {"weekday"}.into(),String::new(),years.get(&date.year()).map(|y|y.source.clone()).unwrap_or_else(||"weekend-fallback".into()))
    }
    pub fn day(&self,date:NaiveDate)->CalendarDay {
        use lunar_rust::{solar::{self,SolarRefHelper},lunar::LunarRefHelper};
        let solar=solar::from_ymd(date.year() as i64,date.month() as i64,date.day() as i64);
        let lunar=solar.get_lunar();
        let mut festivals=lunar.get_festivals(); festivals.extend(solar.get_festivals());
        let default=Decorations{lunar:lunar.get_day_in_chinese(),festival:festivals.first().cloned().unwrap_or_default(),term:lunar.get_jie_qi()};
        let d=self.display.read().unwrap().get(&date.to_string()).cloned().unwrap_or(default);
        let (is_rest_day,data_known,day_kind,holiday_name,source)=self.classify(date);
        CalendarDay{date,lunar_label:d.lunar,festival:d.festival,solar_term:d.term,is_rest_day,day_kind,holiday_name,data_known,source}
    }
    async fn begin_refresh(&self,key:String)->bool {
        let mut attempts=self.attempts.lock().await;
        if attempts.get(&key).is_some_and(|last|now()-last<1800) {return false}
        attempts.insert(key,now()); true
    }
    async fn bytes(&self,url:&str)->anyhow::Result<Vec<u8>> {
        let r=self.http.get(url).send().await?.error_for_status()?;
        anyhow::ensure!(r.content_length().unwrap_or(0)<=2*1024*1024,"response_too_large");
        let mut data=Vec::new();let mut stream=r.bytes_stream();
        while let Some(b)=stream.next().await {data.extend_from_slice(&b?);anyhow::ensure!(data.len()<=2*1024*1024,"response_too_large");}
        Ok(data)
    }
    pub async fn refresh_year(&self,year:i32)->anyhow::Result<bool> {
        anyhow::ensure!((1901..=2101).contains(&year),"invalid_year");
        if self.year(year).is_some_and(|y|now()-y.updated_at<86400) || !self.begin_refresh(format!("year:{year}")).await {return Ok(false)}
        let urls=[format!("https://timor.tech/api/holiday/year/{year}/"),format!("https://raw.githubusercontent.com/NateScarlet/holiday-cn/master/{year}.json"),format!("https://cdn.jsdelivr.net/gh/NateScarlet/holiday-cn@master/{year}.json"),format!("https://cdn.jsdelivr.net/npm/chinese-days/dist/years/{year}.json"),format!("https://unpkg.com/chinese-days/dist/years/{year}.json")];
        for url in urls {
            let Ok(raw)=self.bytes(&url).await else {continue};
            let Ok(mut y)=parse_holiday(&raw,year) else {continue};
            y.source=url; y.updated_at=now();
            let changed=self.year(year).is_none_or(|old|old.version!=y.version);
            sqlx::query("INSERT INTO holiday_snapshots(year,payload,updated_at) VALUES(?,?,?) ON CONFLICT(year) DO UPDATE SET payload=excluded.payload,updated_at=excluded.updated_at")
                .bind(year).bind(serde_json::to_string(&y)?).bind(y.updated_at).execute(&self.pool).await?;
            self.years.write().unwrap().insert(year,y); return Ok(changed)
        }
        tracing::warn!(year,"holiday refresh failed; retaining last valid snapshot");
        Ok(false)
    }
    pub async fn refresh_month(&self,date:NaiveDate)->anyhow::Result<bool> {
        let key=date.format("%Y-%m").to_string();
        let updated:Option<i64>=sqlx::query_scalar("SELECT updated_at FROM calendar_months WHERE month=?").bind(&key).fetch_optional(&self.pool).await?;
        if updated.is_some_and(|t|now()-t<86400) || !self.begin_refresh(format!("month:{key}")).await {return Ok(false)}
        let query=format!("{}年{}月",date.year(),date.month());
        let mut url=reqwest::Url::parse("https://sp1.baidu.com/8aQDcjqpAAV3otqbppnN2DJv/api.php")?;
        url.query_pairs_mut().extend_pairs([("tn","wisetpl"),("format","json"),("resource_id","39043"),("query",&query)]);
        let raw=self.bytes(url.as_str()).await?;
        let value:Value=serde_json::from_slice(&raw).or_else(|_| {
            let (decoded,_,bad)=encoding_rs::GBK.decode(&raw);
            if bad {return Err(serde::de::Error::custom("invalid_gbk"))}
            serde_json::from_str(&decoded)
        })?;
        let display=parse_baidu(&value,date)?;
        sqlx::query("INSERT INTO calendar_months(month,payload,updated_at) VALUES(?,?,?) ON CONFLICT(month) DO UPDATE SET payload=excluded.payload,updated_at=excluded.updated_at")
            .bind(&key).bind(serde_json::to_string(&display)?).bind(now()).execute(&self.pool).await?;
        self.display.write().unwrap().extend(display); Ok(true)
    }
}

pub fn parse_holiday(raw:&[u8],expected:i32)->anyhow::Result<HolidayYear> {
    anyhow::ensure!(raw.len()<=2*1024*1024,"response_too_large");
    let input:Value=serde_json::from_slice(raw)?;
    anyhow::ensure!(!(input.get("days").is_some() && input.get("holiday").is_some()),"ambiguous_format");
    let mut days=Vec::new();
    if let Some(records)=input.get("days").and_then(Value::as_array) {
        anyhow::ensure!(input.get("year").and_then(Value::as_i64)==Some(expected as i64),"wrong_year");
        for r in records {days.push(parse_record(r,"isOffDay")?)}
    } else if input.get("holidays").is_some() {
        // vsme/chinese-days publishes per-year JSON in its npm distribution.
        // The Chinese name is the second CSV field; inLieuDays is a subset of
        // holidays, not an additional working-day classification.
        for (field,is_off_day) in [("holidays",true),("workdays",false)] {
            for (date,label) in input[field].as_object().ok_or_else(||anyhow::anyhow!("missing_day_map"))? {
                let date=date.parse::<NaiveDate>()?;
                let fields:Vec<_>=label.as_str().ok_or_else(||anyhow::anyhow!("invalid_day_label"))?.split(',').collect();
                anyhow::ensure!(fields.len()==3 && !fields[1].trim().is_empty() && fields[1].chars().count()<=120,"invalid_day_label");
                days.push(HolidayDay{date,name:fields[1].trim().into(),is_off_day});
            }
        }
    } else {
        anyhow::ensure!(input.get("code").and_then(Value::as_i64)==Some(0),"source_error");
        for (key,r) in input.get("holiday").and_then(Value::as_object).ok_or_else(||anyhow::anyhow!("missing_holiday"))? {
            let d=parse_record(r,"holiday")?;
            anyhow::ensure!(key==&d.date.format("%m-%d").to_string() || key==&d.date.to_string(),"date_key_mismatch");
            days.push(d);
        }
    }
    anyhow::ensure!(!days.is_empty() && (1901..=2101).contains(&expected),"empty_or_unpublished_year");
    let mut seen=HashSet::new();
    for d in &days {
        anyhow::ensure!(seen.insert(d.date),"duplicate_date");
        anyhow::ensure!(d.date.year()==expected || (d.date.year()==expected-1 && d.date.month()==12),"date_outside_year");
    }
    days.sort_by_key(|d|d.date);
    let version=hash(&serde_json::to_string(&days)?);
    Ok(HolidayYear{year:expected,source:String::new(),updated_at:now(),version,days})
}
fn parse_record(v:&Value,off:&str)->anyhow::Result<HolidayDay> {
    let date=v["date"].as_str().ok_or_else(||anyhow::anyhow!("missing_date"))?.parse::<NaiveDate>()?;
    let name=v["name"].as_str().filter(|s|!s.trim().is_empty() && s.chars().count()<=120).ok_or_else(||anyhow::anyhow!("invalid_name"))?.trim().to_string();
    let is_off_day=v[off].as_bool().ok_or_else(||anyhow::anyhow!("invalid_day_type"))?;
    Ok(HolidayDay{date,name,is_off_day})
}
fn parse_baidu(v:&Value,month:NaiveDate)->anyhow::Result<HashMap<String,Decorations>> {
    let entries=v["data"].as_array().and_then(|a|a.first()).and_then(|o|o["almanac"].as_array()).ok_or_else(||anyhow::anyhow!("missing_almanac"))?;
    let mut out=HashMap::new();
    for r in entries {
        let n=|k:&str|r[k].as_str().and_then(|s|s.parse::<u32>().ok()).or_else(||r[k].as_u64().map(|n|n as u32));
        let Some(date)=n("year").zip(n("month")).zip(n("day")).and_then(|((y,m),d)|NaiveDate::from_ymd_opt(y as i32,m,d)) else {continue};
        if date.year()!=month.year() || date.month()!=month.month() {continue}
        let text=|k:&str|max_text(r[k].as_str().unwrap_or_default(),120);
        let lunar=text("lDate"); if lunar.is_empty() {continue}
        let term=text("term");
        let festival=text("festivalList").split(',').find(|s|!s.is_empty() && *s!=term).unwrap_or("").to_string();
        anyhow::ensure!(out.insert(date.to_string(),Decorations{lunar,festival,term}).is_none(),"duplicate_calendar_date");
    }
    anyhow::ensure!(out.len()>=28,"incomplete_calendar_month"); Ok(out)
}
fn max_text(s:&str,max:usize)->String {s.chars().take(max).collect()}

#[cfg(test)] mod tests {
    use super::*;
    #[test] fn holiday_formats_and_validation() {
        let a=br#"{"year":2026,"days":[{"date":"2026-10-10","name":"work","isOffDay":false}]}"#;
        assert!(!parse_holiday(a,2026).unwrap().days[0].is_off_day);
        assert!(parse_holiday(a,2025).is_err());
        assert!(parse_holiday(br#"{"year":2027,"days":[]}"#,2027).is_err());
        let b=br#"{"code":0,"holiday":{"10-01":{"date":"2026-10-01","name":"off","holiday":true}}}"#;
        assert!(parse_holiday(b,2026).unwrap().days[0].is_off_day);
    }
    #[test] fn baidu_without_day_status_is_valid_display_only() {
        let entries:Vec<_>=(1..=31).map(|day|serde_json::json!({"year":"2026","month":"10","day":day.to_string(),"lDate":"test"})).collect();
        assert_eq!(parse_baidu(&serde_json::json!({"data":[{"almanac":entries}]}),"2026-10-01".parse().unwrap()).unwrap().len(),31);
    }
    #[test] fn chinese_days_holidays_and_makeup_days() {
        let raw=serde_json::to_vec(&serde_json::json!({"holidays":{"2026-10-01":"National Day,国庆节,3"},"workdays":{"2026-10-10":"National Day,国庆节,3"},"inLieuDays":{"2026-10-01":"National Day,国庆节,3"}})).unwrap();
        let y=parse_holiday(&raw,2026).unwrap();
        assert_eq!(y.days.len(),2);
        assert_eq!(y.days[0].name,"国庆节");assert!(y.days[0].is_off_day);assert!(!y.days[1].is_off_day);
        assert!(parse_holiday(&raw,2027).is_err());
        assert!(parse_holiday(br#"{"holidays":{},"workdays":{}}"#,2027).is_err());
        assert!(parse_holiday(br#"{"holidays":{"2026-10-01":"x,x,1"},"workdays":{"2026-10-01":"x,x,1"}}"#,2026).is_err());
    }
}

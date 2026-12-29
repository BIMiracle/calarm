use std::{net::SocketAddr,path::PathBuf};
use calarm_server::{AppState,db,scheduler};

#[tokio::main]
async fn main()->anyhow::Result<()> {
    tracing_subscriber::fmt().with_env_filter(tracing_subscriber::EnvFilter::try_from_default_env().unwrap_or_else(|_|"calarm_server=info,tower_http=warn".into())).init();
    let args:Vec<String>=std::env::args().skip(1).collect();
    if args.first().map(String::as_str)==Some("openapi") {use utoipa::OpenApi;println!("{}",calarm_server::ApiDoc::openapi().to_pretty_json()?);return Ok(())}
    let dir=PathBuf::from(std::env::var("CALARM_DATA_DIR").unwrap_or_else(|_|"data".into()));
    let pool=db::open(&dir.join("calarm.sqlite3")).await?;
    match args.first().map(String::as_str) {
        Some("invite")=>{
            let label=args.get(1).map(String::as_str).unwrap_or("invited-user");
            let token=db::invite(&pool,label,args.iter().any(|a|a=="--admin")).await?;
            println!("{}",serde_json::json!({"invite":token,"expiresInSeconds":86400}));return Ok(())
        },
        Some("backup")=>{
            let backup=PathBuf::from(std::env::var("CALARM_BACKUP_DIR").unwrap_or_else(|_|"backups".into()));
            tokio::fs::create_dir_all(&backup).await?;
            let path=backup.join(format!("calarm-{}.sqlite3",chrono::Utc::now().format("%Y%m%dT%H%M%SZ")));
            sqlx::query("VACUUM INTO ?").bind(path.to_string_lossy().as_ref()).execute(&pool).await?;
            let check=sqlx::SqlitePool::connect(&format!("sqlite:{}?mode=ro",path.to_string_lossy())).await?;
            let result:String=sqlx::query_scalar("PRAGMA integrity_check").fetch_one(&check).await?;anyhow::ensure!(result=="ok","backup_integrity_failed");check.close().await;
            println!("Backup verified: {}",path.display());return Ok(())
        },
        Some(other)=>anyhow::bail!("Unknown command: {other}"),None=>{},
    }
    let address:SocketAddr=std::env::var("CALARM_LISTEN").unwrap_or_else(|_|"127.0.0.1:39361".into()).parse()?;
    anyhow::ensure!(address.ip().is_loopback(),"CALARM_LISTEN must be a loopback address behind the HTTPS proxy");
    let state=AppState::new(pool).await?;
    tokio::spawn(scheduler::background(state.clone()));
    let listener=tokio::net::TcpListener::bind(address).await?;
    tracing::info!(%address,"Calarm server ready");
    axum::serve(listener,calarm_server::router(state)).with_graceful_shutdown(shutdown()).await?;
    Ok(())
}
async fn shutdown() {
    #[cfg(unix)] {
        let mut term=tokio::signal::unix::signal(tokio::signal::unix::SignalKind::terminate()).expect("SIGTERM handler");
        tokio::select! {_=tokio::signal::ctrl_c()=>{},_=term.recv()=>{}}
    }
    #[cfg(not(unix))] {let _=tokio::signal::ctrl_c().await;}
}

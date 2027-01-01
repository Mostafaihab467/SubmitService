#![windows_subsystem = "windows"]

mod bench;
mod config;
mod db;
mod eta;
mod json;
mod log;
mod mail;
mod pipeline;
mod receipt;
mod ui;
mod win;

use std::sync::atomic::Ordering;
use std::sync::Arc;
use std::time::{Duration, Instant};

/// `--headless billing|wincash [--one-batch | --seconds N]`: no window, log to standard output.
fn headless(args: &[String]) -> i32 {
    let settings = match config::Settings::load() {
        Ok(s) => s,
        Err(e) => {
            eprintln!("settings.xml: {e}");
            return 2;
        }
    };
    let client = Arc::new(eta::Client::new());
    match args.first().map(String::as_str) {
        Some("benchmark") => {
            let workers = [db::Source::Billing, db::Source::WinCash].map(|s| pipeline::Worker::new(s, client.clone()));
            println!("{}", bench::text(Some(&bench::test(&settings, &client, &workers)), &workers));
            return 0;
        }
        Some("indexes") => {
            println!("{}", bench::indexes(&settings));
            return 0;
        }
        _ => {}
    }
    let source = match args.first().map(String::as_str) {
        Some("billing") => db::Source::Billing,
        Some("wincash") => db::Source::WinCash,
        _ => {
            eprintln!("usage: SubmitServ --headless billing|wincash [--one-batch | --seconds N]");
            return 2;
        }
    };
    let seconds: Option<u64> = args.iter().position(|a| a == "--seconds").and_then(|i| args.get(i + 1)).and_then(|v| v.parse().ok());
    let worker = pipeline::Worker::new(source, client);
    worker.log.echo.store(true, Ordering::Relaxed);
    worker.start(settings, args.iter().any(|a| a == "--one-batch"));
    let started = Instant::now();
    while worker.busy.load(Ordering::SeqCst) {
        if seconds.is_some_and(|s| started.elapsed() >= Duration::from_secs(s)) {
            worker.request_stop();
        }
        std::thread::sleep(Duration::from_millis(50));
    }
    let stats = worker.stats();
    println!("{}", worker.timings.report());
    println!("done: claimed {} rejected {} seconds {:.1}", worker.claimed.load(Ordering::Relaxed), stats.rejected, started.elapsed().as_secs_f64());
    0
}

fn main() {
    let args: Vec<String> = std::env::args().skip(1).collect();
    if args.first().is_some_and(|a| a == "--headless") {
        std::process::exit(headless(&args[1..]));
    }
    ui::run();
}

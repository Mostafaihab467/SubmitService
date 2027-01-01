//! Step timings of a run, and the Benchmark and Indexes reports.
use crate::config::Settings;
use crate::db::{Db, Source, INDEXES};
use crate::eta::Client;
use crate::pipeline::Worker;
use crate::receipt::{self, Done, Outcome};
use std::fmt::Write;
use std::sync::atomic::Ordering;
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

/// Steps of the pipeline, in the order they happen.
#[derive(Clone, Copy)]
pub enum Step {
    Claim,
    Prepare,
    SaveDates,
    MarkSent,
    Eta,
    Save,
    Count,
}

const NAMES: [&str; 7] = ["Claim rows (DB)", "Prepare receipts", "Save new dates (DB)", "Mark as sent (DB)", "ETA request", "Save results (DB)", "Count rows (DB)"];

#[derive(Default, Clone, Copy)]
struct Stat {
    calls: u64,
    rows: u64,
    total: Duration,
    max: Duration,
    last: Duration,
}

/// What each step of the current (or last) run cost.
#[derive(Default)]
pub struct Timings {
    steps: Mutex<[Stat; 7]>,
    /// (start, end of a finished run, submitter threads)
    run: Mutex<Option<(Instant, Option<Instant>, usize)>>,
}

/// One step of a run; times in milliseconds.
pub struct Line {
    pub name: &'static str,
    pub calls: u64,
    pub rows: u64,
    pub last: f64,
    pub avg: f64,
    pub max: f64,
    /// Share of the run that the step's own threads spent in it, in percent.
    pub busy: f64,
}

pub struct Run {
    pub running: bool,
    pub seconds: f64,
    pub lines: Vec<Line>,
}

impl Run {
    pub fn busiest(&self) -> Option<&Line> {
        self.lines.iter().max_by(|a, b| a.busy.total_cmp(&b.busy))
    }
}

impl Timings {
    pub fn start(&self, submitters: usize) {
        *self.steps.lock().unwrap_or_else(|e| e.into_inner()) = Default::default();
        *self.run.lock().unwrap_or_else(|e| e.into_inner()) = Some((Instant::now(), None, submitters));
    }

    pub fn finish(&self) {
        if let Some(run) = self.run.lock().unwrap_or_else(|e| e.into_inner()).as_mut() {
            run.1 = Some(Instant::now());
        }
    }

    pub fn add(&self, step: Step, rows: usize, time: Duration) {
        let mut steps = self.steps.lock().unwrap_or_else(|e| e.into_inner());
        let s = &mut steps[step as usize];
        s.calls += 1;
        s.rows += rows as u64;
        s.total += time;
        s.max = s.max.max(time);
        s.last = time;
    }

    pub fn snapshot(&self) -> Option<Run> {
        let (start, end, submitters) = (*self.run.lock().unwrap_or_else(|e| e.into_inner()))?;
        let seconds = end.unwrap_or_else(Instant::now).duration_since(start).as_secs_f64().max(0.001);
        let steps = *self.steps.lock().unwrap_or_else(|e| e.into_inner());
        let ms = |d: Duration| d.as_secs_f64() * 1000.0;
        let lines = steps
            .iter()
            .enumerate()
            .filter(|(_, s)| s.calls > 0)
            .map(|(i, s)| {
                // submitter steps run in parallel; claim, count and save have one thread each
                let threads = if (1..=4).contains(&i) { submitters } else { 1 };
                Line {
                    name: NAMES[i],
                    calls: s.calls,
                    rows: s.rows,
                    last: ms(s.last),
                    avg: ms(s.total) / s.calls as f64,
                    max: ms(s.max),
                    busy: s.total.as_secs_f64() / (seconds * threads as f64) * 100.0,
                }
            })
            .collect();
        Some(Run { running: end.is_none(), seconds, lines })
    }

    pub fn report(&self) -> String {
        let Some(run) = self.snapshot() else {
            return "  no run yet - press Start or One Batch.\n".into();
        };
        let mut out = format!("  {:<22}{:>7}{:>10}{:>10}{:>10}{:>10}{:>7}\n", "step", "calls", "rows", "last ms", "avg ms", "max ms", "busy");
        for l in &run.lines {
            let _ = writeln!(out, "  {:<22}{:>7}{:>10}{:>10.1}{:>10.1}{:>10.1}{:>6.0}%", l.name, l.calls, l.rows, l.last, l.avg, l.max, l.busy);
        }
        let busiest = run.busiest().map_or(("-", 0.0), |l| (l.name, l.busy));
        let _ = writeln!(out, "  run time {:.1} s. Busiest step: {} ({:.0}%){}", run.seconds, busiest.0, busiest.1, if run.running { " - still running" } else { "" });
        out
    }
}

fn timed<T>(work: impl FnOnce() -> T) -> (T, f64) {
    let start = Instant::now();
    let value = work();
    (value, start.elapsed().as_secs_f64() * 1000.0)
}

const SAMPLE: usize = 100;

/// The database steps of one service, timed once.
#[derive(Default)]
pub struct DbTest {
    /// (step, milliseconds, note)
    pub steps: Vec<(&'static str, f64, String)>,
    pub error: Option<String>,
}

/// What the Test button measures.
pub struct Test {
    pub at: String,
    pub database: String,
    pub sign_in: Result<f64, String>,
    pub services: [DbTest; 2],
}

/// Times each database step on the real tables. Everything it writes is rolled back.
fn database(out: &mut DbTest, s: &Settings, source: Source, job: Option<i64>) -> Result<(), crate::db::DbError> {
    let steps = &mut out.steps;
    let (db, ms) = timed(|| Db::open(&s.connection, source, job));
    let db = db?;
    steps.push(("Connect", ms, String::new()));
    let mut ping = f64::MAX;
    for _ in 0..5 {
        let (r, ms) = timed(|| db.ping());
        r?;
        ping = ping.min(ms);
    }
    steps.push(("Round trip", ping, "best of 5".into()));
    let (counts, ms) = timed(|| db.counts());
    steps.push(("Count rows", ms, format!("{} rows", counts?.total)));
    let (claimed, ms) = timed(|| db.bench_claim(SAMPLE));
    steps.push(("Claim pending", ms, format!("{} found", claimed?)));
    let (rows, ms) = timed(|| db.bench_sample(SAMPLE));
    let rows = rows?;
    let kb: usize = rows.iter().map(|r| r.payload.len()).sum::<usize>() / 1024;
    steps.push(("Read receipts", ms, format!("{} rows, {kb} KB", rows.len())));
    let sample: Vec<Done> = rows
        .iter()
        .map(|r| Done {
            log_id: r.log_id,
            receipt_id: r.receipt_id,
            uuid: "x".repeat(64),
            qr: "x".repeat(200),
            response: "x".repeat(600),
            error: String::new(),
            outcome: Outcome::Accepted,
        })
        .collect();
    let count = rows.len();
    let (_, ms) = timed(|| {
        for row in rows {
            std::hint::black_box(receipt::prepare(row));
        }
    });
    steps.push(("Prepare receipts", ms, format!("{count} receipts")));
    if !sample.is_empty() {
        let (r, ms) = timed(|| db.bench_save(&sample));
        r?;
        steps.push(("Save results", ms, format!("{} rows", sample.len())));
    }
    Ok(())
}

/// Nothing is sent to ETA except a sign-in, and nothing is saved.
pub fn test(s: &Settings, client: &Client, workers: &[Arc<Worker>]) -> Test {
    let (token, ms) = timed(|| client.sign_in(s));
    let mut services: [DbTest; 2] = Default::default();
    for (out, worker) in services.iter_mut().zip(workers) {
        if worker.busy.load(Ordering::SeqCst) {
            out.error = Some("skipped while this service is running".into());
        } else {
            let job = *worker.job.lock().unwrap_or_else(|e| e.into_inner());
            if let Err(e) = database(out, s, worker.source, job) {
                out.error = Some(e.message);
            }
        }
    }
    Test {
        at: chrono::Local::now().format("%H:%M:%S").to_string(),
        database: crate::db::target(&s.connection),
        sign_in: token.map(|()| ms).map_err(|e| format!("{e} (after {ms:.0} ms)")),
        services,
    }
}

/// The benchmark as text, for Copy and the command line.
pub fn text(test: Option<&Test>, workers: &[Arc<Worker>]) -> String {
    let mut out = String::from("SubmitServ benchmark\n");
    if let Some(t) = test {
        let _ = writeln!(out, "Tested at {} on {}. Database writes are rolled back and no receipt is sent.", t.at, t.database);
        match &t.sign_in {
            Ok(ms) => { let _ = writeln!(out, "ETA sign-in: {ms:.1} ms"); }
            Err(e) => { let _ = writeln!(out, "ETA sign-in failed: {e}"); }
        }
    }
    for (i, worker) in workers.iter().enumerate() {
        let name = worker.source.name();
        if let Some(d) = test.map(|t| &t.services[i]) {
            let _ = writeln!(out, "\n{name} - database test ({SAMPLE} rows)");
            for (step, ms, note) in &d.steps {
                let _ = writeln!(out, "  {step:<24}{ms:>10.1} ms   {note}");
            }
            if let Some(e) = &d.error {
                let _ = writeln!(out, "  {e}");
            }
        }
        let _ = writeln!(out, "\n{name} - run");
        out.push_str(&worker.timings.report());
    }
    out
}

/// The Indexes report: what would speed the service up, and whether it exists. Reads only.
pub fn indexes(s: &Settings) -> String {
    let mut out = String::from(
        "-- Recommended indexes for SubmitServ. This window creates NOTHING.\n\
         -- Try them on a copy first, create them while the service is stopped (large tables take a while).\n\
         -- After a filtered index (WHERE ...) exists, anything that updates that table with QUOTED_IDENTIFIER OFF\n\
         -- (plain sqlcmd does) gets an error, so check your other jobs.\n\
         -- EReceipt_Basic needs nothing: its primary key on EReceiptID is what the service uses.\n",
    );
    for source in [Source::Billing, Source::WinCash] {
        let _ = writeln!(out, "\n-- ==================== {} ====================", source.name());
        let db = Db::open(&s.connection, source, None);
        if let Err(e) = &db {
            let _ = writeln!(out, "-- could not check what exists: {e}");
        }
        for index in INDEXES.iter().filter(|i| i.source == source) {
            let state = match &db {
                Ok(db) => match db.has_index(index.name) {
                    Ok(true) => "EXISTS",
                    Ok(false) => "MISSING",
                    Err(_) => "unknown",
                },
                Err(_) => "unknown",
            };
            let _ = writeln!(out, "\n-- {} [{state}]\n-- {}\n{}\nGO", index.name, index.why, index.sql);
        }
    }
    out
}

//! claim (small chunks) -> queue -> N submitters -> results -> one writer
use crate::bench::{Step, Timings};
use crate::config::{clamped, folder, Settings};
use crate::db::{target, Counts, Db, DbError, Source};
use crate::eta::{Client, Submit};
use crate::log::Log;
use crate::receipt::{self, Done, Outcome, Prepared, Ready, Row, RowId};
use crossbeam_channel::{bounded, Receiver, RecvTimeoutError, Sender};
use serde_json::{json, Value};
use std::collections::{HashMap, HashSet};
use std::io::Write;
use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, AtomicI64, AtomicUsize, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

const FLUSH_COUNT: usize = 200;
const FLUSH: Duration = Duration::from_millis(250);
const FILL: Duration = Duration::from_millis(300); // how long a submitter waits for a full batch
const MAX_BODY: usize = 1_400_000; // ETA limit is 1.5 MB
const PENALTY: Duration = Duration::from_secs(30);
/// Totals are counted at the start and end of a run; in between the session counters are added to them.
pub const RECOUNT: Duration = Duration::from_secs(300);

fn lock<T>(m: &Mutex<T>) -> std::sync::MutexGuard<'_, T> {
    m.lock().unwrap_or_else(|e| e.into_inner())
}

/// State shared between a worker's threads and the window.
pub struct Worker {
    pub source: Source,
    pub log: Arc<Log>,
    pub timings: Timings,
    client: Arc<Client>,
    /// A run is active (claiming or draining).
    pub busy: AtomicBool,
    pub stop: Arc<AtomicBool>,
    pub claimed: AtomicUsize,
    queued: AtomicUsize,
    in_flight: AtomicUsize,
    accepted: AtomicI64,
    rejected: AtomicI64,
    failed: AtomicI64,
    started: Mutex<Instant>,
    penalty: Mutex<Option<Instant>>,
    pub job: Mutex<Option<i64>>,
    /// DB totals and the session counters they already contain.
    db_counts: Mutex<(Counts, i64, i64)>,
    /// Message for the user when results cannot be saved: (text, database full).
    pub alert: Mutex<Option<(String, bool)>>,
    alerted: AtomicBool,
}

#[derive(Clone, Copy)]
pub struct Stats {
    pub total: i64,
    pub accepted: i64,
    pub rejected: i64,
    pub failed: i64,
    pub rate: f64,
}

impl Worker {
    pub fn new(source: Source, client: Arc<Client>) -> Arc<Worker> {
        Arc::new(Worker {
            source,
            log: Arc::default(),
            timings: Timings::default(),
            client,
            busy: AtomicBool::new(false),
            stop: Arc::default(),
            claimed: AtomicUsize::new(0),
            queued: AtomicUsize::new(0),
            in_flight: AtomicUsize::new(0),
            accepted: AtomicI64::new(0),
            rejected: AtomicI64::new(0),
            failed: AtomicI64::new(0),
            started: Mutex::new(Instant::now()),
            penalty: Mutex::new(None),
            job: Mutex::new(None),
            db_counts: Mutex::default(),
            alert: Mutex::new(None),
            alerted: AtomicBool::new(false),
        })
    }

    pub fn stats(&self) -> Stats {
        let (db, base_accepted, base_failed) = *lock(&self.db_counts);
        let (a, r, f) = (self.accepted.load(Ordering::Relaxed), self.rejected.load(Ordering::Relaxed), self.failed.load(Ordering::Relaxed));
        let accepted = db.accepted + a - base_accepted;
        let failed = db.failed + r + f - base_failed;
        let seconds = lock(&self.started).elapsed().as_secs_f64();
        Stats { total: db.total.max(accepted + failed), accepted, rejected: r, failed, rate: if seconds > 0.0 { (a + r + f) as f64 / seconds } else { 0.0 } }
    }

    pub fn progress(&self) -> String {
        let paused = lock(&self.penalty).is_some_and(|p| p > Instant::now());
        format!(
            "{} pipeline | claimed {} | queued {} | requests in flight {} | OK {} / rejected {} / failed {} | {:.1} receipts/s{}",
            self.source.name(),
            self.claimed.load(Ordering::Relaxed),
            self.queued.load(Ordering::Relaxed),
            self.in_flight.load(Ordering::Relaxed),
            self.accepted.load(Ordering::Relaxed),
            self.rejected.load(Ordering::Relaxed),
            self.failed.load(Ordering::Relaxed),
            self.stats().rate,
            if paused { " | ETA unavailable - paused" } else { "" }
        )
    }

    /// Reads the DB totals in the background; keeps the old values on error.
    pub fn refresh_counts(self: &Arc<Self>, settings: &Settings) {
        let (worker, connection) = (self.clone(), settings.connection.clone());
        if connection.trim().is_empty() {
            return;
        }
        std::thread::spawn(move || {
            let job = *lock(&worker.job);
            let base = (worker.accepted.load(Ordering::Relaxed), worker.rejected.load(Ordering::Relaxed) + worker.failed.load(Ordering::Relaxed));
            if let Ok(counts) = Db::open(&connection, worker.source, job).and_then(|db| db.counts()) {
                *lock(&worker.db_counts) = (counts, base.0, base.1);
            }
        });
    }

    /// Starts a run in the background. `one_shot` claims the "limit" once.
    pub fn start(self: &Arc<Self>, settings: Settings, one_shot: bool) {
        if self.busy.swap(true, Ordering::SeqCst) {
            self.log.event(&format!("{}: a run is already active (or still draining) - wait for it.", self.source.name()));
            return;
        }
        self.stop.store(false, Ordering::SeqCst);
        for counter in [&self.accepted, &self.rejected, &self.failed] {
            counter.store(0, Ordering::SeqCst);
        }
        self.claimed.store(0, Ordering::SeqCst);
        self.alerted.store(false, Ordering::SeqCst);
        {
            let mut counts = lock(&self.db_counts);
            *counts = (counts.0, 0, 0);
        }
        *lock(&self.started) = Instant::now();
        *lock(&self.penalty) = None;
        self.refresh_counts(&settings);

        let worker = self.clone();
        std::thread::spawn(move || {
            let outcome = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| worker.run(&settings, one_shot)));
            if outcome.is_err() {
                worker.log.event("Pipeline error - see eta_errors.log; claimed rows may need to be released.");
            }
            worker.queued.store(0, Ordering::SeqCst);
            worker.in_flight.store(0, Ordering::SeqCst);
            let s = worker.stats();
            worker.log.status(&format!(
                "{} idle at {}. Session: OK {}, rejected {}, failed {}.",
                worker.source.name(),
                chrono::Local::now().format("%H:%M:%S"),
                worker.accepted.load(Ordering::Relaxed),
                s.rejected,
                worker.failed.load(Ordering::Relaxed)
            ));
            worker.busy.store(false, Ordering::SeqCst);
            worker.refresh_counts(&settings);
        });
    }

    pub fn request_stop(&self) {
        self.stop.store(true, Ordering::SeqCst);
    }

    /// Runs one step and adds its time to the benchmark table.
    fn timed<T>(&self, step: Step, rows: usize, work: impl FnOnce() -> T) -> T {
        let start = Instant::now();
        let value = work();
        self.timings.add(step, rows, start.elapsed());
        value
    }

    fn sleep(&self, time: Duration) {
        let until = Instant::now() + time;
        while Instant::now() < until && !self.stop.load(Ordering::Relaxed) {
            std::thread::sleep(Duration::from_millis(25));
        }
    }

    fn raise_alert(&self, full: bool, detail: &str, connection: &str) {
        if self.alerted.swap(true, Ordering::SeqCst) {
            return;
        }
        let cause = if full { "SQL Server has no free space (data file, log file or disk is full)." } else { "Results could not be saved." };
        *lock(&self.alert) = Some((format!("{cause}\r\n\r\nDatabase: {}\r\n{detail}", target(connection)), full));
    }

    // ---- one run

    fn run(self: &Arc<Self>, s: &Settings, one_shot: bool) {
        let billing = self.source == Source::Billing;
        let concurrency = if billing { s.billing_concurrency } else { s.wincash_concurrency }.clamp(1, 64);
        let batch = if billing { s.billing_batch } else { s.wincash_batch }.clamp(1, 500);
        let limit = clamped(&s.limit, 10, 1, 100_000);
        // one batch per submitter ready, never more than "limit" per claim: keeps memory and stranded rows small
        let low_water = batch * concurrency;
        let job = *lock(&self.job);
        self.log.event(&format!(
            "{} run STARTED, {}. limit={limit}, receipts per ETA request={batch}, concurrency={concurrency}.",
            self.source.name(),
            job.map_or("all jobs".to_string(), |j| format!("JobID {j}"))
        ));
        if !s.hold_accepted {
            self.log.event("WARNING: 'Hold receipts ETA already accepted' is OFF - old ones are sent again with a new UUID and counted twice by ETA.");
        }
        self.replay_spill(s);
        self.timings.start(concurrency);

        let (row_tx, row_rx) = bounded::<Row>(low_water * 2);
        let (done_tx, done_rx) = bounded::<Vec<Done>>(concurrency * 2);
        let leftover = Mutex::new(Vec::<i64>::new());
        std::thread::scope(|scope| {
            scope.spawn(|| self.write_loop(s, done_rx));
            for _ in 0..concurrency {
                let (rows, results) = (row_rx.clone(), done_tx.clone());
                let leftover = &leftover;
                std::thread::Builder::new()
                    .stack_size(512 * 1024)
                    .spawn_scoped(scope, move || self.submit_loop(s, rows, results, batch, leftover))
                    .expect("cannot start a thread");
            }
            drop(done_tx);
            self.fetch_loop(s, row_tx, one_shot, limit, low_water);
        });

        self.timings.finish();

        // claimed but never sent: back to pending
        let mut ids = leftover.into_inner().unwrap_or_else(|e| e.into_inner());
        ids.extend(row_rx.try_iter().map(|r| r.log_id));
        if !ids.is_empty() {
            match Db::open(&s.connection, self.source, None).and_then(|db| db.release(&ids)) {
                Ok(()) => self.log.event(&format!("Drain complete: released {} unsent claimed row(s).", ids.len())),
                Err(e) => self.log.event(&format!("Release failed: {e}")),
            }
        }
    }

    fn fetch_loop(&self, s: &Settings, rows: Sender<Row>, one_shot: bool, limit: usize, low_water: usize) {
        let chunk = limit.min(low_water);
        let mut db: Option<Db> = None;
        let (mut report_claim, mut report_empty) = (true, true);
        let mut remaining = limit; // one batch only
        let mut last_counts = Instant::now();
        let server = target(&s.connection);
        let worker_job = *lock(&self.job);
        while !self.stop.load(Ordering::Relaxed) {
            if last_counts.elapsed() > RECOUNT {
                last_counts = Instant::now();
                if let Some(open) = &db {
                    let base = (self.accepted.load(Ordering::Relaxed), self.rejected.load(Ordering::Relaxed) + self.failed.load(Ordering::Relaxed));
                    if let Ok(counts) = self.timed(Step::Count, 0, || open.counts()) {
                        *lock(&self.db_counts) = (counts, base.0, base.1);
                    }
                }
            }
            if lock(&self.penalty).is_some_and(|p| p > Instant::now()) {
                self.sleep(Duration::from_millis(500));
                continue;
            }
            if rows.len() >= low_water {
                self.sleep(Duration::from_millis(25));
                continue;
            }
            let want = if one_shot { chunk.min(remaining) } else { chunk };
            let started = Instant::now();
            let claimed = match &db {
                Some(open) => open.claim(want),
                None => Db::open(&s.connection, self.source, worker_job).and_then(|mut open| {
                    open.resend_accepted = !s.hold_accepted;
                    let result = open.claim(want);
                    db = Some(open);
                    result
                }),
            };
            if let Ok(c) = &claimed {
                if !c.is_empty() {
                    self.timings.add(Step::Claim, c.len(), started.elapsed());
                }
            }
            let claimed = match claimed {
                Ok(c) => c,
                Err(e) => {
                    db = None;
                    self.log.event(&format!("Claim failed on {server}: {e}. Retrying in 5 s."));
                    if e.full {
                        self.raise_alert(true, "Nothing was claimed.", &s.connection);
                    }
                    if one_shot {
                        break;
                    }
                    self.sleep(Duration::from_secs(5));
                    continue;
                }
            };
            if claimed.is_empty() {
                if report_empty {
                    report_empty = false;
                    report_claim = true;
                    let done = self.claimed.load(Ordering::Relaxed);
                    if done == 0 {
                        let why = db.as_ref().map(|d| d.describe().unwrap_or_else(|e| format!("could not count the rows: {e}")));
                        self.log.event(&format!("No receipts to claim on {server}: {}.", why.unwrap_or_default()));
                    } else {
                        self.log.event(&format!("No more pending receipts ({done} claimed in this run)."));
                    }
                }
                if one_shot {
                    break;
                }
                self.sleep(Duration::from_secs(1));
                continue;
            }
            if report_claim {
                report_claim = false;
                report_empty = true;
                self.log.event(&format!("Claimed {} receipt(s) in {:.1} s from {server}.", claimed.len(), started.elapsed().as_secs_f64()));
            }
            let count = claimed.len();
            self.claimed.fetch_add(count, Ordering::Relaxed);
            for row in claimed {
                self.queued.fetch_add(1, Ordering::Relaxed);
                let _ = rows.send(row); // the queue holds two claims, and we only claim below one
            }
            if one_shot {
                remaining = remaining.saturating_sub(count);
                if remaining == 0 || count < want {
                    break;
                }
            }
        }
    }

    fn submit_loop(&self, s: &Settings, rows: Receiver<Row>, results: Sender<Vec<Done>>, batch: usize, leftover: &Mutex<Vec<i64>>) {
        let mut db: Option<Db> = None;
        loop {
            if self.stop.load(Ordering::Relaxed) {
                return;
            }
            let first = match rows.recv_timeout(Duration::from_millis(100)) {
                Ok(row) => row,
                Err(RecvTimeoutError::Timeout) => continue,
                Err(RecvTimeoutError::Disconnected) => return,
            };
            let mut taken = vec![first];
            let until = Instant::now() + FILL;
            while taken.len() < batch && !self.stop.load(Ordering::Relaxed) {
                match rows.recv_deadline(until) {
                    Ok(row) => taken.push(row),
                    Err(_) => break,
                }
            }
            self.queued.fetch_sub(taken.len().min(self.queued.load(Ordering::Relaxed)), Ordering::Relaxed);
            if self.stop.load(Ordering::Relaxed) {
                lock(leftover).extend(taken.iter().map(|r| r.log_id));
                return;
            }
            let mut unresolved: HashSet<i64> = taken.iter().map(|r| r.log_id).collect();
            let outcome = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| self.process(s, &mut db, taken, &results, &mut unresolved)));
            let error = match outcome {
                Ok(Ok(())) => continue,
                Ok(Err(e)) => e.message,
                Err(_) => "unexpected program error".into(),
            };
            // Not an answer from ETA about a receipt: never mark them failed. Give them back and pause.
            db = None;
            self.log.event(&format!(
                "Internal error while processing a batch - {error}. {} receipt(s) were NOT marked failed; they are released back to pending and claiming pauses for 30 s.",
                unresolved.len()
            ));
            *lock(&self.penalty) = Some(Instant::now() + PENALTY);
            let ids: Vec<i64> = unresolved.into_iter().collect();
            if let Err(e) = Db::open(&s.connection, self.source, None).and_then(|db| db.release(&ids)) {
                self.log.event(&format!("Release failed: {e}"));
            }
        }
    }

    fn count(&self, results: &[Done]) {
        for r in results {
            match r.outcome {
                Outcome::Accepted => &self.accepted,
                Outcome::Rejected => &self.rejected,
                Outcome::Failed => &self.failed,
            }
            .fetch_add(1, Ordering::Relaxed);
        }
    }

    fn hold(&self, db: &Db, ids: &[i64], note: &str, unresolved: &mut HashSet<i64>) -> Result<(), DbError> {
        db.hold(ids, note)?;
        for id in ids {
            unresolved.remove(id);
        }
        let shown: Vec<String> = ids.iter().take(20).map(i64::to_string).collect();
        self.log.event(&format!("{} receipt(s) held - {note}. LogID: {}", ids.len(), shown.join(", ")));
        Ok(())
    }

    /// Queues results for the writer. A refused resend of a receipt ETA accepted before is held instead, so the
    /// saved acceptance is not erased.
    fn deliver(&self, db: &Db, mut done: Vec<Done>, rows: &HashMap<i64, RowId>, results: &Sender<Vec<Done>>, unresolved: &mut HashSet<i64>) -> Result<(), DbError> {
        let keep: Vec<i64> = done
            .iter()
            .filter(|d| d.outcome != Outcome::Accepted && rows.get(&d.log_id).is_some_and(|r| r.accepted_before))
            .map(|d| d.log_id)
            .collect();
        if !keep.is_empty() {
            done.retain(|d| !keep.contains(&d.log_id));
            self.hold(db, &keep, receipt::HELD_ACCEPTED, unresolved)?;
        }
        if done.is_empty() {
            return Ok(());
        }
        self.count(&done);
        for d in &done {
            unresolved.remove(&d.log_id);
        }
        let _ = results.send(done);
        Ok(())
    }

    fn process(&self, s: &Settings, db: &mut Option<Db>, taken: Vec<Row>, results: &Sender<Vec<Done>>, unresolved: &mut HashSet<i64>) -> Result<(), DbError> {
        if db.is_none() {
            *db = Some(Db::open(&s.connection, self.source, *lock(&self.job))?);
        }
        let db = db.as_ref().expect("just opened");

        let mut rows = HashMap::new();
        let mut prepared = Vec::with_capacity(taken.len());
        let mut failed = Vec::new();
        let mut held: HashMap<&str, Vec<i64>> = HashMap::new();
        let mut payloads = Vec::new();
        let preparing = Instant::now();
        let total = taken.len();
        for mut row in taken {
            // box unticked: treat it like any other pending receipt
            row.accepted_before &= s.hold_accepted;
            rows.insert(row.log_id, RowId { log_id: row.log_id, receipt_id: row.receipt_id, accepted_before: row.accepted_before });
            match receipt::prepare(row) {
                Ready::Send(p, payload) => {
                    if let Some(text) = payload {
                        payloads.push((p.row.log_id, text));
                    }
                    prepared.push(p);
                }
                Ready::Fail(done) => failed.push(done),
                Ready::Hold(id, note) => held.entry(note).or_default().push(id.log_id),
            }
        }
        self.timings.add(Step::Prepare, total, preparing.elapsed());
        for (note, ids) in held {
            self.hold(db, &ids, note, unresolved)?;
        }
        // a new date/UUID is stored before sending
        if !payloads.is_empty() {
            self.timed(Step::SaveDates, payloads.len(), || db.save_payloads(&payloads))?;
        }
        drop(payloads);
        for d in &failed {
            self.log.event(&format!("LogID {} not sent: {}", d.log_id, d.error));
        }
        self.deliver(db, failed, &rows, results, unresolved)?;

        // split by receipt count and size
        let batch = if self.source == Source::Billing { s.billing_batch } else { s.wincash_batch }.clamp(1, 500);
        let mut groups: Vec<Vec<Prepared>> = Vec::new();
        let (mut current, mut bytes) = (Vec::new(), 0);
        for p in prepared {
            if !current.is_empty() && (p.solo || current.len() >= batch || bytes + p.body.len() + 1 > MAX_BODY) {
                groups.push(std::mem::take(&mut current));
                bytes = 0;
            }
            if p.solo {
                groups.push(vec![p]);
            } else {
                bytes += p.body.len() + 1;
                current.push(p);
            }
        }
        if !current.is_empty() {
            groups.push(current);
        }

        for mut group in groups {
            let ids: Vec<i64> = group.iter().map(|p| p.row.log_id).collect();
            // noted before the POST, so even a crash cannot lead to a second UUID; if this fails nothing is sent
            self.timed(Step::MarkSent, ids.len(), || db.note(&ids, receipt::SENT))?;
            let mut release = Vec::new();
            let done = self.submit_group(s, &(0..group.len()).collect::<Vec<_>>(), &mut group, &mut release);
            self.deliver(db, done, &rows, results, unresolved)?;
            if !release.is_empty() {
                let not_received: Vec<i64> = release.iter().filter(|&&i| !group[i].maybe_received).map(|&i| group[i].row.log_id).collect();
                if !not_received.is_empty() {
                    if let Err(e) = db.note(&not_received, "") {
                        self.log.event(&format!("Could not clear the 'sent' note: {e}"));
                    }
                }
                let ids: Vec<i64> = release.iter().map(|&i| group[i].row.log_id).collect();
                db.release(&ids)?;
                for id in &ids {
                    unresolved.remove(id);
                }
                self.log.event(&format!("Released {} receipt(s) back to pending.", ids.len()));
            }
        }
        Ok(())
    }

    /// Submits the receipts `which` of a group; splits it when ETA refuses the whole request.
    fn submit_group(&self, s: &Settings, which: &[usize], group: &mut [Prepared], release: &mut Vec<usize>) -> Vec<Done> {
        let items: Vec<&Prepared> = which.iter().map(|&i| &group[i]).collect();
        let body = receipt::body(&items);
        self.in_flight.fetch_add(1, Ordering::Relaxed);
        let outcome = self.timed(Step::Eta, which.len(), || self.client.submit(s, &body, &self.stop, &self.log));
        self.in_flight.fetch_sub(1, Ordering::Relaxed);
        drop(body);
        match outcome {
            Submit::Ok(response) => {
                let (mut done, unmatched) = receipt::map_response(&items, &response, &s.qr_url);
                if !unmatched.is_empty() {
                    // ETA judged only some receipts: the others were not rejected, send them again, smaller
                    let again: Vec<usize> = unmatched.iter().map(|&i| which[i]).collect();
                    self.log.event(&format!("ETA gave no verdict for {} of {} receipt(s) in one request; resubmitting them separately.", again.len(), which.len()));
                    if again.len() == which.len() {
                        let (left, right) = again.split_at(again.len() / 2);
                        done.extend(self.submit_group(s, left, group, release));
                        done.extend(self.submit_group(s, right, group, release));
                    } else {
                        done.extend(self.submit_group(s, &again, group, release));
                    }
                }
                done
            }
            Submit::NotSent => {
                release.extend_from_slice(which);
                Vec::new()
            }
            Submit::Transient { error, maybe_received } => {
                *lock(&self.penalty) = Some(Instant::now() + PENALTY);
                self.log.event(&format!("ETA unavailable ({error}); {} receipt(s) will be retried later.", which.len()));
                if maybe_received {
                    for &i in which {
                        group[i].maybe_received = true;
                    }
                }
                release.extend_from_slice(which);
                Vec::new()
            }
            Submit::Permanent(error) => {
                if which.len() > 1 && !group[which[0]].solo {
                    self.log.event(&format!("ETA refused a request of {} receipts ({error}); splitting to isolate the bad receipt(s).", which.len()));
                    let (left, right) = which.split_at(which.len() / 2);
                    let mut done = self.submit_group(s, left, group, release);
                    done.extend(self.submit_group(s, right, group, release));
                    return done;
                }
                which.iter().map(|&i| receipt::failed(&group[i].row, &error)).collect()
            }
        }
    }

    // ---- writer

    fn write_loop(&self, s: &Settings, results: Receiver<Vec<Done>>) {
        let mut db: Option<Db> = None;
        let mut buffer: Vec<Done> = Vec::new();
        let mut flushed = Instant::now();
        loop {
            let open = match results.recv_timeout(FLUSH) {
                Ok(list) => {
                    buffer.extend(list);
                    true
                }
                Err(RecvTimeoutError::Timeout) => true,
                Err(RecvTimeoutError::Disconnected) => false,
            };
            if !buffer.is_empty() && (!open || buffer.len() >= FLUSH_COUNT || flushed.elapsed() >= FLUSH) {
                let (unwritten, full) = self.timed(Step::Save, buffer.len(), || self.write(s, &mut db, &buffer));
                if !unwritten.is_empty() {
                    let path = self.spill_path();
                    self.spill(&unwritten);
                    let text = format!("{} result(s) were sent to ETA but are not saved in the database (kept in {}).", unwritten.len(), path.display());
                    self.log.event(&format!("DB write failed: {text} They are replayed at the next Start."));
                    self.raise_alert(full, &text, &s.connection);
                }
                buffer.clear();
                flushed = Instant::now();
            }
            if !open {
                return;
            }
        }
    }

    /// Three attempts, the batch first and then row by row. Returns what could not be written.
    fn write(&self, s: &Settings, db: &mut Option<Db>, results: &[Done]) -> (Vec<Done>, bool) {
        let mut pending = results.to_vec();
        let mut full = false;
        for attempt in 1..=3u64 {
            if db.is_none() {
                match Db::open(&s.connection, self.source, None) {
                    Ok(open) => *db = Some(open),
                    Err(e) => self.log.event(&format!("DB write attempt {attempt}/3 failed: {e}")),
                }
            }
            if let Some(open) = db.as_ref() {
                match open.save(&pending) {
                    Ok(()) => return (Vec::new(), false),
                    Err(e) => {
                        full |= e.full;
                        self.log.event(&format!("Batch write failed, writing row by row: {e}"));
                        pending.retain(|r| match open.save(std::slice::from_ref(r)) {
                            Ok(()) => false,
                            Err(e) => {
                                full |= e.full;
                                true
                            }
                        });
                    }
                }
            }
            if pending.is_empty() {
                return (pending, false);
            }
            *db = None;
            if attempt < 3 {
                std::thread::sleep(Duration::from_millis(500 * attempt));
            }
        }
        (pending, full)
    }

    // ---- spill file: results ETA gave but the database did not take

    fn spill_path(&self) -> PathBuf {
        folder().join(if self.source == Source::Billing { "billing_unwritten.jsonl" } else { "wincash_unwritten.jsonl" })
    }

    fn spill(&self, results: &[Done]) {
        let path = self.spill_path();
        let _ = std::fs::create_dir_all(folder());
        let written = std::fs::OpenOptions::new().create(true).append(true).open(&path).and_then(|mut file| {
            for r in results {
                // same field names as the .NET app, so either can replay the file
                let line = json!({"LogID": r.log_id, "EReceiptID": r.receipt_id, "ETAUUID": r.uuid, "ETAQRCode": r.qr,
                    "ETAResponsePayload": r.response, "Error": r.error, "Outcome": r.outcome as u8});
                writeln!(file, "{line}")?;
            }
            file.sync_all()
        });
        if let Err(e) = written {
            self.log.event(&format!("Could not save results to {}: {e}", path.display()));
        }
    }

    fn replay_spill(&self, s: &Settings) {
        let path = self.spill_path();
        let Ok(text) = std::fs::read_to_string(&path) else { return };
        let results: Vec<Done> = text
            .lines()
            .filter_map(|line| serde_json::from_str::<Value>(line).ok())
            .filter_map(|v| {
                let string = |name: &str| v[name].as_str().unwrap_or("").to_string();
                Some(Done {
                    log_id: v["LogID"].as_i64()?,
                    receipt_id: v["EReceiptID"].as_i64()?,
                    uuid: string("ETAUUID"),
                    qr: string("ETAQRCode"),
                    response: string("ETAResponsePayload"),
                    error: string("Error"),
                    outcome: Outcome::Failed,
                })
            })
            .collect();
        self.log.event(&format!("Replaying {} result(s) saved locally from an earlier DB failure...", results.len()));
        let (unwritten, _) = self.write(s, &mut None, &results);
        if unwritten.is_empty() {
            let _ = std::fs::remove_file(path);
        } else {
            // keep only what is still unsaved
            let _ = std::fs::remove_file(&path);
            self.spill(&unwritten);
            self.log.event(&format!("{} result(s) still could not be written; kept in {}.", unwritten.len(), path.display()));
        }
    }
}

//! ETA client: cached token, retries with backoff.
use crate::config::Settings;
use crate::log::{eta_error, eta_error_file, Log};
use serde_json::Value;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Mutex;
use std::time::{Duration, Instant, SystemTime};
use ureq::Agent;

const MAX_ATTEMPTS: u32 = 6;
const TIMEOUT: Duration = Duration::from_secs(100);

pub enum Submit {
    /// ETA judged at least one receipt.
    Ok(Value),
    /// The whole request was refused; the same body will not help.
    Permanent(String),
    /// Retries ran out. `maybe_received`: ETA may have the receipts.
    Transient { error: String, maybe_received: bool },
    /// Stopped before anything was posted.
    NotSent,
}

#[derive(Default)]
struct Token {
    /// client_id and URL the token belongs to
    owner: String,
    value: String,
    expires: Option<Instant>,
    failure: Option<(Instant, String)>,
}

pub struct Client {
    agent: Agent,
    token: Mutex<Token>,
}

fn truncate(text: &str) -> String {
    match text.char_indices().nth(500) {
        Some((i, _)) => format!("{}...", &text[..i]),
        None => text.to_string(),
    }
}

fn backoff(attempt: u32, retry_after: Option<u64>) -> Duration {
    if let Some(seconds) = retry_after.filter(|s| *s > 0) {
        return Duration::from_secs(seconds.min(120));
    }
    let seconds = 2f64.powi(attempt as i32 - 1).min(30.0);
    let nanos = SystemTime::now().duration_since(SystemTime::UNIX_EPOCH).map(|d| d.subsec_nanos()).unwrap_or(0);
    Duration::from_secs_f64(seconds * (0.8 + f64::from(nanos % 1000) / 2500.0))
}

fn wait(delay: Duration, stop: &AtomicBool) {
    let until = Instant::now() + delay;
    while Instant::now() < until && !stop.load(Ordering::Relaxed) {
        std::thread::sleep(Duration::from_millis(100));
    }
}

impl Client {
    pub fn new() -> Client {
        let config = Agent::config_builder()
            .timeout_global(Some(TIMEOUT))
            .http_status_as_error(false)
            .max_idle_connections(64)
            .max_idle_connections_per_host(64)
            .build();
        Client { agent: config.into(), token: Mutex::new(Token::default()) }
    }

    fn token(&self, s: &Settings) -> Result<String, String> {
        // the lock is held during the request: one refresh at a time
        let mut t = self.token.lock().unwrap_or_else(|e| e.into_inner());
        let owner = format!("{}|{}|{}", s.client_id, s.client_secret, s.token_url);
        if t.owner != owner {
            *t = Token { owner, ..Token::default() };
        }
        if t.expires.is_some_and(|e| Instant::now() < e) {
            return Ok(t.value.clone());
        }
        if let Some((at, error)) = &t.failure {
            if at.elapsed() < Duration::from_secs(3) {
                return Err(error.clone());
            }
        }
        let result = (|| {
            let mut response = self
                .agent
                .post(&s.token_url)
                .header("pososversion", &s.pososversion)
                .header("posserial", &s.posserial)
                .send_form([("grant_type", "client_credentials"), ("client_id", &s.client_id), ("client_secret", &s.client_secret)])
                .map_err(|e| e.to_string())?;
            let status = response.status().as_u16();
            let body = response.body_mut().read_to_string().map_err(|e| e.to_string())?;
            let json: Value = serde_json::from_str(&body).unwrap_or(Value::Null);
            match json["access_token"].as_str() {
                Some(value) if (200..300).contains(&status) && !value.is_empty() => {
                    Ok((value.to_string(), json["expires_in"].as_u64().filter(|v| *v > 0).unwrap_or(3600)))
                }
                _ => Err(format!("Token request failed: HTTP {status}")),
            }
        })();
        match result {
            Ok((value, seconds)) => {
                // refresh 5 minutes before expiry
                t.expires = Some(Instant::now() + Duration::from_secs(seconds.saturating_sub(300)));
                t.value = value.clone();
                t.failure = None;
                Ok(value)
            }
            Err(error) => {
                t.failure = Some((Instant::now(), error.clone()));
                Err(error)
            }
        }
    }

    /// Gets a fresh token, to time the round trip.
    pub fn sign_in(&self, s: &Settings) -> Result<(), String> {
        *self.token.lock().unwrap_or_else(|e| e.into_inner()) = Token::default();
        self.token(s).map(|_| ())
    }

    /// POSTs one submission. `stop` ends the retry loop; a request already on the wire is not cancelled.
    pub fn submit(&self, s: &Settings, body: &str, stop: &AtomicBool, log: &Log) -> Submit {
        if s.client_id.trim().is_empty() || s.client_secret.trim().is_empty() {
            return Submit::Transient { error: "Configuration error: client_id or client_secret is empty (Settings).".into(), maybe_received: false };
        }
        let url = format!("{}v1/receiptsubmissions", s.api_url);
        let kb = body.len() / 1024;
        let (mut last, mut maybe_received) = (String::from("unknown error"), false);
        for attempt in 1..=MAX_ATTEMPTS {
            let retry = |stop: &AtomicBool| attempt < MAX_ATTEMPTS && !stop.load(Ordering::Relaxed);
            let token = match self.token(s) {
                Ok(t) => t,
                Err(e) => {
                    last = e;
                    if retry(stop) {
                        let delay = backoff(attempt, None);
                        log.event(&format!("ETA request failed ({last}); retry {attempt}/{} in {:.1}s.", MAX_ATTEMPTS - 1, delay.as_secs_f64()));
                        wait(delay, stop);
                        continue;
                    }
                    break;
                }
            };
            if stop.load(Ordering::Relaxed) {
                if attempt == 1 {
                    return Submit::NotSent;
                }
                break;
            }
            let started = Instant::now();
            let sent = self
                .agent
                .post(&url)
                .header("Authorization", &format!("Bearer {token}"))
                .header("Content-Type", "application/json; charset=utf-8")
                .send(body.as_bytes())
                .and_then(|mut r| {
                    let status = r.status().as_u16();
                    let retry_after = r.headers().get("retry-after").and_then(|v| v.to_str().ok()).and_then(|v| v.trim().parse::<u64>().ok());
                    let text = r.body_mut().read_to_string()?;
                    Ok((status, retry_after, text))
                });
            let (status, retry_after, text) = match sent {
                Ok(answer) => answer,
                Err(e) => {
                    maybe_received = true;
                    last = e.to_string();
                    if retry(stop) {
                        let delay = backoff(attempt, None);
                        log.event(&format!(
                            "ETA request failed ({last}; {} s, {kb} KB); retry {attempt}/{} in {:.1}s.",
                            started.elapsed().as_secs(), MAX_ATTEMPTS - 1, delay.as_secs_f64()
                        ));
                        wait(delay, stop);
                        continue;
                    }
                    break;
                }
            };
            if status == 401 {
                let mut t = self.token.lock().unwrap_or_else(|e| e.into_inner());
                if t.value == token {
                    t.expires = None;
                }
                last = "HTTP 401 Unauthorized (token refreshed)".into();
                if attempt < MAX_ATTEMPTS {
                    continue;
                }
            } else if status == 408 || status == 422 || status == 429 || status >= 500 {
                // 422 = ETA already has this exact submission: never mark the receipts failed for it
                last = format!("HTTP {status}: {}", truncate(&text));
                maybe_received |= status != 429;
                if status == 422 {
                    eta_error(&format!("HTTP 422, attempt {attempt}/{MAX_ATTEMPTS}, {kb} KB sent"), &text);
                    let shown = if text.trim().is_empty() { "(empty body)".into() } else { truncate(&text) };
                    log.event(&format!("ETA answered HTTP 422: {shown} [full text: {}]", eta_error_file().display()));
                }
                if retry(stop) {
                    let delay = backoff(attempt, retry_after);
                    log.event(&format!("ETA returned HTTP {status}; retry {attempt}/{} in {:.1}s.", MAX_ATTEMPTS - 1, delay.as_secs_f64()));
                    wait(delay, stop);
                    continue;
                }
            } else if (200..300).contains(&status) || status == 400 {
                let json: Value = serde_json::from_str(&text).unwrap_or(Value::Null);
                let has = |name: &str| json[name].as_array().is_some_and(|a| !a.is_empty());
                return if has("acceptedDocuments") || has("rejectedDocuments") {
                    Submit::Ok(json)
                } else if status == 400 {
                    Submit::Permanent(format!("HTTP 400: {}", truncate(&text)))
                } else {
                    Submit::Permanent("Unknown response structure".into())
                };
            } else {
                return Submit::Permanent(format!("HTTP {status}: {}", truncate(&text)));
            }
            break;
        }
        Submit::Transient { error: last, maybe_received }
    }
}

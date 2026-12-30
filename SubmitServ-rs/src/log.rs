//! On-screen log of one worker (capped), and the ETA error file.
use chrono::Local;
use std::collections::VecDeque;
use std::io::Write;
use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
use std::sync::Mutex;

const MAX_LINES: usize = 40;

#[derive(Default)]
pub struct Log {
    lines: Mutex<(VecDeque<String>, String)>,
    version: AtomicUsize,
    /// Also print to standard output (headless mode).
    pub echo: AtomicBool,
}

impl Log {
    pub fn event(&self, text: &str) {
        let line = format!("[{}] {}", Local::now().format("%Y-%m-%d %H:%M:%S"), text.trim());
        if self.echo.load(Ordering::Relaxed) {
            let _ = writeln!(std::io::stdout(), "{line}");
        }
        let mut lines = self.lines.lock().unwrap_or_else(|e| e.into_inner());
        lines.0.push_back(line);
        if lines.0.len() > MAX_LINES {
            lines.0.pop_front();
        }
        self.version.fetch_add(1, Ordering::Relaxed);
    }

    /// The line under the events that is replaced all the time (progress).
    pub fn status(&self, text: &str) {
        let mut lines = self.lines.lock().unwrap_or_else(|e| e.into_inner());
        if lines.1 != text {
            lines.1 = text.to_string();
            self.version.fetch_add(1, Ordering::Relaxed);
        }
    }

    pub fn clear(&self) {
        let mut lines = self.lines.lock().unwrap_or_else(|e| e.into_inner());
        lines.0.clear();
        lines.1.clear();
        self.version.fetch_add(1, Ordering::Relaxed);
    }

    pub fn version(&self) -> usize {
        self.version.load(Ordering::Relaxed)
    }

    /// Text for a Windows edit control.
    pub fn render(&self) -> String {
        let lines = self.lines.lock().unwrap_or_else(|e| e.into_inner());
        let mut text = lines.0.iter().cloned().collect::<Vec<_>>().join("\r\n");
        if !lines.1.is_empty() {
            if !text.is_empty() {
                text.push_str("\r\n-----\r\n");
            }
            text.push_str(&lines.1);
        }
        text.replace("\r\n", "\n").replace('\n', "\r\n")
    }
}

pub fn eta_error_file() -> std::path::PathBuf {
    crate::config::folder().join("eta_errors.log")
}

pub fn eta_error(context: &str, body: &str) {
    let path = eta_error_file();
    let _ = std::fs::create_dir_all(crate::config::folder());
    if std::fs::metadata(&path).is_ok_and(|m| m.len() > 5_000_000) {
        let _ = std::fs::rename(&path, path.with_extension("old.log"));
    }
    if let Ok(mut file) = std::fs::OpenOptions::new().create(true).append(true).open(path) {
        let body = if body.trim().is_empty() { "(empty body)" } else { body };
        let _ = writeln!(file, "[{}] {context}\r\n{body}\r\n", Local::now().format("%Y-%m-%d %H:%M:%S"));
    }
}

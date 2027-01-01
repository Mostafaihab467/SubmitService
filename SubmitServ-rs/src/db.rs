//! SQL Server through ODBC. Nothing newer than SQL Server 2008 is used.
use crate::receipt::{Done, Row, HELD_ACCEPTED, HELD_UNANSWERED, SENT};
use odbc_api::{parameter::{InputParameter, VarWCharBox, WithDataType}, Connection, ConnectionOptions, Cursor, CursorRow, Environment};
use odbc_api::DataType;
use std::num::NonZeroUsize;
use std::sync::OnceLock;

#[derive(Clone, Copy, PartialEq)]
pub enum Source {
    Billing,
    WinCash,
}

impl Source {
    pub fn name(self) -> &'static str {
        if self == Source::Billing { "Billing" } else { "WinCash" }
    }
    fn table(self) -> &'static str {
        if self == Source::Billing { "EReceipt_Logs_Billing" } else { "EReceipt_Logs" }
    }
    fn filter(self) -> &'static str {
        if self == Source::Billing { "EReceiptSource = 2" } else { "EReceiptSource = 1 AND IsWincashSubmit = 1" }
    }
}

#[derive(Debug)]
pub struct DbError {
    pub message: String,
    /// Data file, log file or disk full.
    pub full: bool,
    /// SQL Server rolled the statement back; running it again is safe.
    pub deadlock: bool,
}

impl std::fmt::Display for DbError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str(&self.message)
    }
}

impl From<odbc_api::Error> for DbError {
    fn from(e: odbc_api::Error) -> Self {
        let full = matches!(&e, odbc_api::Error::Diagnostics { record, .. } if [1101, 1105, 9002, 1121, 5149].contains(&record.native_error));
        let deadlock = matches!(&e, odbc_api::Error::Diagnostics { record, .. } if record.native_error == 1205);
        DbError { message: e.to_string(), full, deadlock }
    }
}

type Result<T> = std::result::Result<T, DbError>;

fn environment() -> Result<&'static Environment> {
    static ENV: OnceLock<Environment> = OnceLock::new();
    if let Some(env) = ENV.get() {
        return Ok(env);
    }
    let env = Environment::new()?;
    Ok(ENV.get_or_init(|| env))
}

/// "(?,?),(?,?)" for a VALUES list.
fn rows_of(rows: usize, columns: usize) -> String {
    let row = format!("({})", vec!["?"; columns].join(","));
    vec![row; rows].join(",")
}

pub struct Index {
    pub source: Source,
    pub name: &'static str,
    pub why: &'static str,
    pub sql: &'static str,
}

pub const INDEXES: [Index; 4] = [
    Index {
        source: Source::Billing,
        name: "IX_Billing_Pending",
        why: "Finding the next rows to send: holds only pending rows, so finished ones are never read.",
        sql: "CREATE NONCLUSTERED INDEX IX_Billing_Pending ON EReceipt_Logs_Billing (LogID)\n    INCLUDE (EReceiptSource, EReceiptID, JobID)\n    WHERE SubmitStatus = 1 AND IsSendTosubmit = 0;",
    },
    Index {
        source: Source::Billing,
        name: "IX_Billing_Counts",
        why: "The Total / Accepted / Failed numbers: counted from a small index instead of the whole table.",
        sql: "CREATE NONCLUSTERED INDEX IX_Billing_Counts ON EReceipt_Logs_Billing (EReceiptSource, SubmitStatus)\n    INCLUDE (IsSendTosubmit, JobID);",
    },
    Index {
        source: Source::WinCash,
        name: "IX_WinCash_Pending",
        why: "Finding the next rows to send: holds only pending rows, so finished ones are never read.",
        sql: "CREATE NONCLUSTERED INDEX IX_WinCash_Pending ON EReceipt_Logs (LogID)\n    INCLUDE (EReceiptSource, IsWincashSubmit, EReceiptID, JobID)\n    WHERE SubmitStatus = 1 AND IsSendTosubmit = 0;",
    },
    Index {
        source: Source::WinCash,
        name: "IX_WinCash_Counts",
        why: "The Total / Accepted / Failed numbers: counted from a small index instead of the whole table.",
        sql: "CREATE NONCLUSTERED INDEX IX_WinCash_Counts ON EReceipt_Logs (EReceiptSource, IsWincashSubmit, SubmitStatus)\n    INCLUDE (IsSendTosubmit, JobID);",
    },
];

/// Newest driver first; "SQL Server" ships with every Windows.
fn driver() -> Result<String> {
    if let Ok(forced) = std::env::var("SUBMITSERV_ODBC_DRIVER") {
        return Ok(forced);
    }
    let installed: Vec<String> = environment()?.drivers()?.into_iter().map(|d| d.description).collect();
    ["ODBC Driver 18 for SQL Server", "ODBC Driver 17 for SQL Server", "ODBC Driver 13 for SQL Server", "SQL Server Native Client 11.0", "SQL Server Native Client 10.0", "SQL Server"]
        .into_iter()
        .find(|d| installed.iter().any(|i| i == d))
        .map(str::to_string)
        .ok_or_else(|| DbError { message: "no SQL Server ODBC driver is installed".into(), full: false, deadlock: false })
}

fn retry_deadlock<T>(mut work: impl FnMut() -> Result<T>) -> Result<T> {
    for attempt in 1..8u64 {
        match work() {
            Err(e) if e.deadlock => std::thread::sleep(std::time::Duration::from_millis(30 * attempt)),
            other => return other,
        }
    }
    work()
}

/// (server, database) and the ODBC form of a .NET connection string.
fn convert(ado: &str, driver: &str) -> (String, String, String) {
    let mut get = std::collections::HashMap::new();
    let mut rest = ado;
    while let Some((key, after)) = rest.split_once('=') {
        let after = after.trim_start();
        let (value, next) = match after.chars().next() {
            Some(q @ ('"' | '\'')) => {
                let inner = &after[1..];
                let end = inner.find(q).unwrap_or(inner.len());
                (inner[..end].to_string(), inner[end..].split_once(';').map_or("", |x| x.1))
            }
            _ => {
                let (v, n) = after.split_once(';').unwrap_or((after, ""));
                (v.trim().to_string(), n)
            }
        };
        get.insert(key.trim().trim_start_matches(';').trim().to_ascii_lowercase(), value);
        rest = next;
    }
    let pick = |names: &[&str]| names.iter().find_map(|n| get.get(*n)).cloned().unwrap_or_default();
    let yes = |v: &str| ["true", "yes", "sspi", "mandatory", "strict"].iter().any(|t| v.eq_ignore_ascii_case(t));
    let braced = |v: &str| format!("{{{}}}", v.replace('}', "}}"));
    let server = pick(&["server", "data source", "address", "addr"]);
    let database = pick(&["database", "initial catalog"]);
    // the old built-in driver reaches a local server without TCP only as "(local)"
    let address = match server.split_once('\\') {
        _ if driver != "SQL Server" => server.clone(),
        Some((host, instance)) if host.eq_ignore_ascii_case("localhost") => format!("(local)\\{instance}"),
        None if server.eq_ignore_ascii_case("localhost") => "(local)".into(),
        _ => server.clone(),
    };
    let mut out = format!("Driver={{{driver}}};Server={address};Database={database};APP=SubmitServ;");
    if yes(&pick(&["integrated security", "trusted_connection"])) {
        out.push_str("Trusted_Connection=yes;");
    } else {
        out.push_str(&format!("UID={};PWD={};", braced(&pick(&["user id", "uid", "user"])), braced(&pick(&["password", "pwd"]))));
    }
    if driver.starts_with("ODBC Driver") {
        let encrypt = pick(&["encrypt"]);
        out.push_str(if encrypt.is_empty() || yes(&encrypt) { "Encrypt=yes;" } else { "Encrypt=no;" });
        if yes(&pick(&["trustservercertificate", "trust server certificate"])) {
            out.push_str("TrustServerCertificate=yes;");
        }
    }
    (server, database, out)
}

/// "server/database", for messages. Never contains credentials.
pub fn target(ado: &str) -> String {
    let (server, database, _) = convert(ado, "");
    format!("{server}/{database}")
}

fn wide(text: &str) -> VarWCharBox {
    VarWCharBox::from_vec(text.encode_utf16().collect())
}

/// A text parameter of a VALUES list. The old "SQL Server" driver rejects a size of 0, so empty text declares 1.
fn text_value(value: VarWCharBox, empty: bool) -> Box<dyn InputParameter> {
    if empty {
        Box::new(WithDataType { value, data_type: DataType::WVarchar { length: NonZeroUsize::new(1) } })
    } else {
        Box::new(value)
    }
}

fn int(row: &mut CursorRow<'_>, column: u16) -> Result<i64> {
    let mut value = 0i64;
    row.get_data(column, &mut value)?;
    Ok(value)
}

fn string(row: &mut CursorRow<'_>, column: u16, buffer: &mut Vec<u16>) -> Result<String> {
    buffer.clear();
    buffer.reserve(256);
    Ok(if row.get_wide_text(column, buffer)? { String::from_utf16_lossy(buffer) } else { String::new() })
}

fn id_list(ids: &[i64]) -> String {
    ids.iter().map(i64::to_string).collect::<Vec<_>>().join(",")
}

#[derive(Default, Clone, Copy)]
pub struct Counts {
    pub total: i64,
    pub accepted: i64,
    pub failed: i64,
}

/// One connection, owned by one thread.
pub struct Db {
    conn: Connection<'static>,
    source: Source,
    job: Option<i64>,
    /// Also claim rows held because ETA accepted them before.
    pub resend_accepted: bool,
    /// Characters the Error column holds.
    error_width: usize,
}

impl Db {
    pub fn open(connection: &str, source: Source, job: Option<i64>) -> Result<Db> {
        let (_, _, odbc) = convert(connection, &driver()?);
        let options = ConnectionOptions { login_timeout_sec: Some(15), ..ConnectionOptions::default() };
        let conn = environment()?.connect_with_connection_string(&odbc, options)?;
        let mut db = Db { conn, source, job, resend_accepted: false, error_width: usize::MAX };
        let width = db.scalar(&format!(
            "SELECT CAST(ISNULL(CHARACTER_MAXIMUM_LENGTH, -1) AS bigint) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = '{}' AND COLUMN_NAME = 'Error'",
            source.table()
        ))?;
        if width > 0 {
            db.error_width = width as usize;
        }
        Ok(db)
    }

    fn scope(&self) -> String {
        match self.job {
            Some(job) => format!("{} AND JobID = {job}", self.source.filter()),
            None => self.source.filter().to_string(),
        }
    }

    fn run(&self, sql: &str) -> Result<()> {
        retry_deadlock(|| {
            self.conn.execute(sql, (), Some(120))?;
            Ok(())
        })
    }

    fn scalar(&self, sql: &str) -> Result<i64> {
        if let Some(mut cursor) = self.conn.execute(sql, (), Some(120))? {
            if let Some(mut row) = cursor.next_row()? {
                return int(&mut row, 1);
            }
        }
        Ok(0)
    }

    /// Runs `work` in one transaction, again if it lost a deadlock.
    fn transaction<T>(&self, mut work: impl FnMut() -> Result<T>) -> Result<T> {
        retry_deadlock(|| {
            self.conn.set_autocommit(false)?;
            let result = work().and_then(|value| {
                self.conn.commit()?;
                Ok(value)
            });
            if result.is_err() {
                let _ = self.conn.rollback();
            }
            let _ = self.conn.set_autocommit(true);
            result
        })
    }

    /// Notes that keep a pending row from being claimed.
    fn held_notes(&self) -> String {
        if self.resend_accepted {
            format!("'{HELD_UNANSWERED}'")
        } else {
            format!("'{HELD_UNANSWERED}', '{HELD_ACCEPTED}'")
        }
    }

    fn ready(&self) -> String {
        format!(
            "{} AND IsSendTosubmit = 0 AND SubmitStatus = 1 AND EReceiptID > 0 AND ETARequestPayload IS NOT NULL \
             AND (Error IS NULL OR Error NOT IN ({}))",
            self.scope(),
            self.held_notes()
        )
    }

    fn claim_sql(&self, limit: usize, mark: &str) -> String {
        let table = self.source.table();
        format!(
            "SET NOCOUNT ON; DECLARE @c TABLE (LogID bigint PRIMARY KEY); \
             WITH r AS (SELECT TOP ({limit}) LogID, IsSendTosubmit FROM {table} WITH (UPDLOCK, ROWLOCK, READPAST) WHERE {} ORDER BY LogID) \
             UPDATE r SET IsSendTosubmit = {mark} OUTPUT inserted.LogID INTO @c; \
             SELECT t.LogID, t.EReceiptID, t.EReceiptNumber, t.Error, \
             CAST(CASE WHEN t.ETAResponsePayload LIKE N'%\"acceptedDocuments\":![{{%' ESCAPE '!' THEN 1 ELSE 0 END AS bigint), \
             t.ETARequestPayload FROM {table} t JOIN @c c ON c.LogID = t.LogID ORDER BY t.LogID;",
            self.ready()
        )
    }

    fn read_rows(&self, sql: &str) -> Result<Vec<Row>> {
        let mut rows = Vec::new();
        let mut buffer = Vec::new();
        if let Some(mut cursor) = self.conn.execute(sql, (), Some(120))? {
            while let Some(mut row) = cursor.next_row()? {
                // columns are read in order: older drivers require it
                let log_id = int(&mut row, 1)?;
                let receipt_id = int(&mut row, 2)?;
                let number = string(&mut row, 3, &mut buffer)?;
                let error = string(&mut row, 4, &mut buffer)?;
                let accepted_before = int(&mut row, 5)? == 1;
                let payload = string(&mut row, 6, &mut buffer)?;
                rows.push(Row { log_id, receipt_id, number, payload, sent_unanswered: error == SENT, accepted_before });
            }
        }
        Ok(rows)
    }

    /// Marks the oldest ready rows IsSendTosubmit = 1 and returns them. The update locks them, so two callers never
    /// get the same row.
    pub fn claim(&self, limit: usize) -> Result<Vec<Row>> {
        let sql = self.claim_sql(limit, "1");
        self.transaction(|| self.read_rows(&sql))
    }

    // ---- benchmark: nothing here is ever committed

    fn rolled_back<T>(&self, work: impl FnOnce() -> Result<T>) -> Result<T> {
        self.conn.set_autocommit(false)?;
        let result = work();
        let undone = self.conn.rollback();
        let _ = self.conn.set_autocommit(true);
        undone?;
        result
    }

    pub fn ping(&self) -> Result<()> {
        self.scalar("SELECT CAST(1 AS bigint)").map(|_| ())
    }

    /// The claim without marking anything; returns how many rows it found.
    pub fn bench_claim(&self, limit: usize) -> Result<usize> {
        let sql = self.claim_sql(limit, "IsSendTosubmit");
        self.rolled_back(|| Ok(self.read_rows(&sql)?.len()))
    }

    /// The newest receipts of the source, whatever their state.
    pub fn bench_sample(&self, limit: usize) -> Result<Vec<Row>> {
        self.read_rows(&format!(
            "SELECT TOP ({limit}) LogID, EReceiptID, EReceiptNumber, CAST('' AS varchar(1)), CAST(0 AS bigint), ETARequestPayload FROM {} WHERE {} AND ETARequestPayload IS NOT NULL ORDER BY LogID DESC",
            self.source.table(),
            self.scope()
        ))
    }

    pub fn bench_save(&self, results: &[Done]) -> Result<()> {
        self.rolled_back(|| self.write_results(results))
    }

    pub fn has_index(&self, name: &str) -> Result<bool> {
        Ok(self.scalar(&format!("SELECT COUNT_BIG(*) FROM sys.indexes WHERE name = '{name}' AND object_id = OBJECT_ID('{}')", self.source.table()))? > 0)
    }

    pub fn describe(&self) -> Result<String> {
        let (table, scope) = (self.source.table(), self.scope());
        let count = |extra: &str| self.scalar(&format!("SELECT COUNT_BIG(*) FROM {table} WHERE {scope}{extra}"));
        let all = count("")?;
        let ready = self.scalar(&format!("SELECT COUNT_BIG(*) FROM {table} WHERE {}", self.ready()))?;
        let held = count(&format!(" AND SubmitStatus = 1 AND IsSendTosubmit = 0 AND Error IN ({})", self.held_notes()))?;
        let claimed = count(" AND SubmitStatus = 1 AND IsSendTosubmit = 1")?;
        let unsendable = count(" AND SubmitStatus = 1 AND IsSendTosubmit = 0 AND (EReceiptID <= 0 OR ETARequestPayload IS NULL)")?;
        Ok(format!(
            "{all} row(s) in the source; waiting for a result (SubmitStatus 1): {ready} ready to send, {held} held (see the Error column), \
             {claimed} already claimed (IsSendTosubmit = 1), {unsendable} without payload or EReceiptID"
        ))
    }

    fn cut(&self, text: &str) -> VarWCharBox {
        if self.error_width == usize::MAX {
            wide(text)
        } else {
            wide(&text.chars().take(self.error_width).collect::<String>())
        }
    }

    /// One statement per table for up to 200 rows: a few round trips instead of two per receipt.
    fn write_results(&self, results: &[Done]) -> Result<()> {
        let table = self.source.table();
        for part in results.chunks(200) {
            let mut log: Vec<Box<dyn InputParameter>> = Vec::with_capacity(part.len() * 6);
            let mut basic: Vec<Box<dyn InputParameter>> = Vec::with_capacity(part.len() * 3);
            for r in part {
                let status: i32 = if r.error.is_empty() { 2 } else { 3 };
                log.push(Box::new(r.log_id));
                log.push(Box::new(status));
                log.push(text_value(wide(&r.uuid), r.uuid.is_empty()));
                log.push(text_value(wide(&r.qr), r.qr.is_empty()));
                log.push(text_value(self.cut(&r.error), r.error.is_empty()));
                log.push(text_value(wide(&r.response), r.response.is_empty()));
                basic.push(Box::new(r.receipt_id));
                basic.push(text_value(wide(&r.uuid), r.uuid.is_empty()));
                basic.push(text_value(wide(&r.qr), r.qr.is_empty()));
            }
            self.conn.execute(
                &format!(
                    "UPDATE t SET SubmitStatus = v.s, IsSendTosubmit = 1, ETAUUID = v.u, ETAQRCode = v.q, Error = v.e, ETAResponsePayload = v.p \
                     FROM {table} t JOIN (VALUES {}) v(id, s, u, q, e, p) ON t.LogID = v.id",
                    rows_of(part.len(), 6)
                ),
                &log[..],
                Some(120),
            )?;
            self.conn.execute(
                &format!("UPDATE b SET ETAUUID = v.u, ETAQRCode = v.q FROM EReceipt_Basic b JOIN (VALUES {}) v(id, u, q) ON b.EReceiptID = v.id", rows_of(part.len(), 3)),
                &basic[..],
                Some(120),
            )?;
        }
        Ok(())
    }

    /// Writes results to the log rows and EReceipt_Basic in one transaction.
    pub fn save(&self, results: &[Done]) -> Result<()> {
        self.transaction(|| self.write_results(results))
    }

    /// Stores rebuilt request payloads before they are sent.
    pub fn save_payloads(&self, payloads: &[(i64, String)]) -> Result<()> {
        let table = self.source.table();
        self.transaction(|| {
            for part in payloads.chunks(100) {
                let mut values: Vec<Box<dyn InputParameter>> = Vec::with_capacity(part.len() * 2);
                for (log_id, payload) in part {
                    values.push(Box::new(*log_id));
                    values.push(Box::new(wide(payload)));
                }
                self.conn.execute(
                    &format!("UPDATE t SET ETARequestPayload = v.p FROM {table} t JOIN (VALUES {}) v(id, p) ON t.LogID = v.id", rows_of(part.len(), 2)),
                    &values[..],
                    Some(120),
                )?;
            }
            Ok(())
        })
    }

    fn update_ids(&self, ids: &[i64], set: &str, extra: &str) -> Result<()> {
        for part in ids.chunks(1000) {
            self.run(&format!("UPDATE {} SET {set} WHERE LogID IN ({}) AND SubmitStatus = 1{extra}", self.source.table(), id_list(part)))?;
        }
        Ok(())
    }

    /// Gives claimed rows without a result back to pending.
    pub fn release(&self, ids: &[i64]) -> Result<()> {
        self.update_ids(ids, "IsSendTosubmit = 0", " AND IsSendTosubmit = 1")
    }

    /// Sets (or clears, with "") the note of rows without a result.
    pub fn note(&self, ids: &[i64], note: &str) -> Result<()> {
        self.update_ids(ids, &format!("Error = '{note}'"), "")
    }

    /// Gives claimed rows back with a note, so they are not claimed again.
    pub fn hold(&self, ids: &[i64], note: &str) -> Result<()> {
        self.update_ids(ids, &format!("Error = '{note}', IsSendTosubmit = 0"), " AND IsSendTosubmit = 1")
    }

    pub fn counts(&self) -> Result<Counts> {
        let (table, scope) = (self.source.table(), self.scope());
        let count = |extra: &str| self.scalar(&format!("SELECT COUNT_BIG(*) FROM {table} WHERE {scope}{extra}"));
        Ok(Counts { total: count("")?, accepted: count(" AND SubmitStatus = 2")?, failed: count(" AND SubmitStatus NOT IN (1, 2)")? })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn connection_string() {
        let (server, database, odbc) = convert("Server=s;Database=d;User Id=u;Password=\"a;}b\";TrustServerCertificate=True", "SQL Server");
        assert_eq!((server.as_str(), database.as_str()), ("s", "d"));
        assert!(odbc.contains("UID={u};PWD={a;}}b};"), "{odbc}");
    }
}

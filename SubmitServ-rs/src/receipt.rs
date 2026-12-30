//! Preparing claimed rows for sending and reading ETA's answer back into row results.
use crate::json::{quote, Node};
use chrono::{DateTime, Local, NaiveDateTime, TimeZone};
use serde_json::{json, Value};

const MAX_AGE_HOURS: i64 = 23;

/// Notes kept in the Error column of rows that are still pending.
pub const SENT: &str = "Sent to ETA, no answer saved";
pub const HELD_UNANSWERED: &str = "Held: sent without answer, check ETA portal";
pub const HELD_ACCEPTED: &str = "Held: accepted before, check ETA portal";

pub struct Row {
    pub log_id: i64,
    pub receipt_id: i64,
    pub number: String,
    pub payload: String,
    pub sent_unanswered: bool,
    pub accepted_before: bool,
}

/// What the pipeline still needs about a row after its payload was consumed.
#[derive(Clone, Copy)]
pub struct RowId {
    pub log_id: i64,
    pub receipt_id: i64,
    pub accepted_before: bool,
}

pub struct Prepared {
    pub row: RowId,
    /// One receipt object, or (solo) the whole payload.
    pub body: String,
    pub solo: bool,
    pub uuid: String,
    pub number: String,
    qr_date: String,
    qr_total: String,
    qr_rin: String,
    pub maybe_received: bool,
}

#[derive(Clone, Copy, PartialEq, Debug)]
pub enum Outcome {
    Accepted = 0,
    Rejected = 1,
    Failed = 2,
}

#[derive(Clone)]
pub struct Done {
    pub log_id: i64,
    pub receipt_id: i64,
    pub uuid: String,
    pub qr: String,
    pub response: String,
    pub error: String,
    pub outcome: Outcome,
}

pub enum Ready {
    Send(Prepared, Option<String>),
    Fail(Done),
    Hold(RowId, &'static str),
}

pub fn failed(row: &RowId, error: &str) -> Done {
    Done {
        log_id: row.log_id,
        receipt_id: row.receipt_id,
        uuid: String::new(),
        qr: String::new(),
        response: String::new(),
        error: if error.is_empty() { "Unknown error".into() } else { error.into() },
        outcome: Outcome::Failed,
    }
}

fn field(node: &Node, path: &[&str]) -> String {
    path.iter().try_fold(node, |n, p| n.get(p)).map(Node::text).unwrap_or_default()
}

fn parse_date(text: &str) -> Option<DateTime<Local>> {
    if let Ok(d) = DateTime::parse_from_rfc3339(text) {
        return Some(d.with_timezone(&Local));
    }
    let naive = NaiveDateTime::parse_from_str(text, "%Y-%m-%dT%H:%M:%S%.f").ok()?;
    Local.from_local_datetime(&naive).earliest()
}

/// Older than ETA accepts, or without a UUID.
fn needs_new_uuid(receipt: &Node, now: DateTime<Local>) -> bool {
    match parse_date(&field(receipt, &["header", "dateTimeIssued"])) {
        Some(issued) => (now - issued).num_seconds() > MAX_AGE_HOURS * 3600 || field(receipt, &["header", "uuid"]).is_empty(),
        None => false,
    }
}

/// New issue date and UUID; only those (and paymentMethod) change.
fn rebuild(receipt: &mut Node, now: DateTime<Local>) -> Result<(), String> {
    let date = (now - chrono::Duration::hours(4)).format("%Y-%m-%dT%H:%M:%S").to_string();
    let header = receipt.get_mut("header").ok_or("the receipt has no header")?;
    header.set("dateTimeIssued", Node::Str(quote(&date)));
    header.set("uuid", Node::Str("\"\"".into()));
    if receipt.get("paymentMethod").is_some() {
        receipt.set("paymentMethod", Node::Str("\"C\"".into()));
    }
    let uuid = receipt.eta_hash();
    receipt.get_mut("header").ok_or("the receipt has no header")?.set("uuid", Node::Str(quote(&uuid)));
    Ok(())
}

/// Index of the first line with a negative amount (discount larger than the sale).
fn negative_line(receipt: &Node) -> Option<usize> {
    let Some(Node::Arr(lines)) = receipt.get("itemData") else { return None };
    lines.iter().position(|line| {
        ["netSale", "totalSale", "total"].iter().any(|name| field(line, &[name]).parse::<f64>().is_ok_and(|v| v < 0.0))
    })
}

/// Returns what to do with a claimed row. The second value of Send is the rebuilt payload to save first.
pub fn prepare(row: Row) -> Ready {
    let id = RowId { log_id: row.log_id, receipt_id: row.receipt_id, accepted_before: row.accepted_before };
    let bad = |e: String| Ready::Fail(failed(&id, &e));
    if row.payload.trim().is_empty() {
        return bad("ETARequestPayload is empty".into());
    }
    let mut root = match Node::parse(&row.payload) {
        Ok(n) => n,
        Err(e) => return bad(format!("Invalid ETARequestPayload: {e}")),
    };
    let now = Local::now();
    let Some(Node::Arr(receipts)) = root.get_mut("receipts") else {
        return bad("ETARequestPayload has no receipts".into());
    };
    if receipts.is_empty() {
        return bad("ETARequestPayload has no receipts".into());
    }
    let stale: Vec<usize> = (0..receipts.len()).filter(|&i| needs_new_uuid(&receipts[i], now)).collect();
    if row.accepted_before && !stale.is_empty() {
        return Ready::Hold(id, HELD_ACCEPTED); // a new UUID would register the same sale twice
    }
    if let Some(line) = receipts.iter().find_map(negative_line) {
        return bad(format!("Negative line, discount > sale @ #/itemData[{line}]"));
    }
    if row.sent_unanswered && !stale.is_empty() {
        return Ready::Hold(id, HELD_UNANSWERED);
    }
    for &i in &stale {
        if let Err(e) = rebuild(&mut receipts[i], now) {
            return bad(format!("UUID generation failed: {e}"));
        }
    }
    let solo = receipts.len() != 1;
    let first = &receipts[0];
    let mut prepared = Prepared {
        row: id,
        body: String::new(),
        solo,
        uuid: field(first, &["header", "uuid"]),
        number: match field(first, &["header", "receiptNumber"]) {
            n if n.is_empty() => row.number,
            n => n,
        },
        qr_date: field(first, &["header", "dateTimeIssued"]),
        qr_total: field(first, &["totalAmount"]),
        qr_rin: field(first, &["seller", "rin"]),
        maybe_received: row.sent_unanswered,
    };
    if !solo {
        first.compact(&mut prepared.body);
    }
    let mut new_payload = None;
    if !stale.is_empty() {
        let mut text = String::new();
        root.compact(&mut text);
        new_payload = Some(text);
    }
    if solo {
        prepared.body = new_payload.clone().unwrap_or(row.payload);
    }
    Ready::Send(prepared, new_payload)
}

pub fn body(items: &[&Prepared]) -> String {
    if items.len() == 1 && items[0].solo {
        return items[0].body.clone();
    }
    let mut out = String::with_capacity(items.iter().map(|i| i.body.len() + 1).sum::<usize>() + 16);
    out.push_str("{\"receipts\":[");
    for (i, item) in items.iter().enumerate() {
        if i > 0 {
            out.push(',');
        }
        out.push_str(&item.body);
    }
    out.push_str("]}");
    out
}

fn text<'a>(v: &'a Value, name: &str) -> &'a str {
    v.get(name).and_then(Value::as_str).unwrap_or("")
}

fn documents<'a>(response: &'a Value, name: &str) -> &'a [Value] {
    response.get(name).and_then(Value::as_array).map(Vec::as_slice).unwrap_or(&[])
}

/// "ArrayItemNotValid @ #/itemData[3]"; several details are joined.
fn rejection(doc: &Value) -> String {
    let error = doc.get("error").cloned().unwrap_or(Value::Null);
    let parts: Vec<String> = documents(&error, "details")
        .iter()
        .filter(|d| !text(d, "message").is_empty())
        .take(5)
        .map(|d| match text(d, "propertyPath") {
            "" => text(d, "message").to_string(),
            path => format!("{} @ {path}", text(d, "message")),
        })
        .collect();
    if !parts.is_empty() {
        return parts.join("; ").chars().take(600).collect();
    }
    match text(&error, "message") {
        "" => "Rejected".into(),
        m => m.into(),
    }
}

impl Prepared {
    fn qr(&self, portal: &str, uuid: &str) -> String {
        let mut date = self.qr_date.clone();
        if !date.is_empty() && !date.ends_with('Z') {
            date.push('Z');
        }
        format!("{portal}{uuid}/share/{date}#Total:{},IssuerRIN:{}", self.qr_total, self.qr_rin)
    }

    fn matches(&self, doc: &Value, by: &str) -> bool {
        let mine = if by == "uuid" { &self.uuid } else { &self.number };
        !mine.is_empty() && text(doc, by).eq_ignore_ascii_case(mine)
    }

    fn find<'a>(&self, docs: &'a [Value]) -> Option<&'a Value> {
        if self.solo {
            return docs.first();
        }
        docs.iter().find(|d| self.matches(d, "uuid")).or_else(|| docs.iter().find(|d| self.matches(d, "receiptNumber")))
    }
}

/// Maps one response back to the receipts of its request. The indexes returned second got no verdict: resend them.
pub fn map_response(items: &[&Prepared], response: &Value, portal: &str) -> (Vec<Done>, Vec<usize>) {
    let (accepted, rejected) = (documents(response, "acceptedDocuments"), documents(response, "rejectedDocuments"));
    let submission = response.get("submissionId").cloned().unwrap_or(Value::Null);
    let header = response.get("header").cloned().unwrap_or(Value::Null);
    let (mut done, mut unmatched) = (Vec::new(), Vec::new());
    for (index, item) in items.iter().enumerate() {
        let mut d = failed(&item.row, "");
        if let Some(doc) = item.find(accepted) {
            d.outcome = Outcome::Accepted;
            d.uuid = text(doc, "uuid").into();
            d.qr = item.qr(portal, &d.uuid);
            d.response = json!({"submissionId": submission, "acceptedDocuments": [doc], "header": header}).to_string();
            d.error.clear();
        } else if let Some(doc) = item.find(rejected) {
            d.outcome = Outcome::Rejected;
            d.uuid = text(doc, "uuid").into();
            d.qr = item.qr(portal, &d.uuid);
            d.response = json!({"submissionId": submission, "rejectedDocuments": [doc], "header": header}).to_string();
            d.error = rejection(doc);
        } else if !item.solo && items.len() > 1 {
            unmatched.push(index);
            continue;
        } else {
            d.response = response.to_string();
            d.error = "Unknown response structure: ETA returned no accepted/rejected entry for this receipt".into();
        }
        done.push(d);
    }
    (done, unmatched)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn row(date: &str, net: &str, accepted_before: bool) -> Row {
        Row {
            log_id: 1,
            receipt_id: 1,
            number: "N1".into(),
            payload: format!(r#"{{"receipts":[{{"header":{{"dateTimeIssued":"{date}","uuid":"u1"}},"itemData":[{{"netSale":{net}}}]}}]}}"#),
            sent_unanswered: false,
            accepted_before,
        }
    }

    #[test]
    fn old_receipts() {
        assert!(matches!(prepare(row("2020-01-01T00:00:00", "1.0", true)), Ready::Hold(_, HELD_ACCEPTED)));
        assert!(matches!(prepare(row("2020-01-01T00:00:00", "-1.0", false)), Ready::Fail(_)));
        match prepare(row("2020-01-01T00:00:00", "1.0", false)) {
            Ready::Send(p, Some(payload)) => {
                assert_eq!(p.uuid.len(), 64);
                assert!(payload.contains(&p.uuid) && payload.contains("\"netSale\":1.0}"));
            }
            _ => panic!("expected a rebuilt receipt"),
        }
    }
}

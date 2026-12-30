//! settings.xml, the same file the .NET app uses. No credentials are built in.
use std::path::PathBuf;

pub const TOKEN_URL: &str = "https://id.eta.gov.eg/connect/token";
pub const API_URL: &str = "https://api.invoicing.eta.gov.eg/api/";
const QR_URL: &str = "https://invoicing.eta.gov.eg/receipts/search/";

#[derive(Clone)]
pub struct Settings {
    pub client_id: String,
    pub client_secret: String,
    pub posserial: String,
    pub pososversion: String,
    pub limit: String,
    pub connection: String,
    pub qr_url: String,
    pub email_alerts: bool,
    pub smtp_server: String,
    pub smtp_port: u16,
    pub sender: String,
    pub recipients: String,
    pub schedule_start: String,
    pub schedule_stop: String,
    pub billing_batch: usize,
    pub billing_concurrency: usize,
    pub wincash_batch: usize,
    pub wincash_concurrency: usize,
    pub claim_chunk: usize,
    /// Never send a receipt again as new when ETA already accepted it.
    pub hold_accepted: bool,
    pub token_url: String,
    pub api_url: String,
}

impl Default for Settings {
    fn default() -> Self {
        Settings {
            client_id: String::new(),
            client_secret: String::new(),
            posserial: String::new(),
            pososversion: "Windows".into(),
            limit: "10".into(),
            connection: String::new(),
            qr_url: QR_URL.into(),
            email_alerts: true,
            smtp_server: "NC-E2K16MBX-02.MOBCORP.INTRT.COM".into(),
            smtp_port: 25,
            sender: "Ereceipt@orange.com".into(),
            recipients: "enterprisebackofficesupport-eg@orange.com".into(),
            schedule_start: "04:00".into(),
            schedule_stop: "02:00".into(),
            billing_batch: 100,
            billing_concurrency: 8,
            wincash_batch: 100,
            wincash_concurrency: 8,
            claim_chunk: 500,
            hold_accepted: true,
            token_url: TOKEN_URL.into(),
            api_url: API_URL.into(),
        }
    }
}

/// %APPDATA%\SubmitServ (SUBMITSERV_HOME overrides it, for tests).
pub fn folder() -> PathBuf {
    if let Some(home) = std::env::var_os("SUBMITSERV_HOME") {
        return PathBuf::from(home);
    }
    PathBuf::from(std::env::var_os("APPDATA").unwrap_or_else(|| ".".into())).join("SubmitServ")
}

pub fn clamped(text: &str, fallback: usize, min: usize, max: usize) -> usize {
    text.trim().parse::<i64>().map(|v| v.clamp(min as i64, max as i64) as usize).unwrap_or(fallback)
}

/// "H:mm" or "HH:mm" as minutes after midnight.
pub fn time_of_day(text: &str) -> Option<u32> {
    let (h, m) = text.trim().split_once(':')?;
    if h.is_empty() || h.len() > 2 || m.len() != 2 {
        return None;
    }
    let (h, m): (u32, u32) = (h.parse().ok()?, m.parse().ok()?);
    (h < 24 && m < 60).then_some(h * 60 + m)
}

impl Settings {
    pub fn load() -> Result<Settings, String> {
        let mut s = Settings::default();
        let path = folder().join("settings.xml");
        if !path.exists() {
            return Ok(s);
        }
        let text = std::fs::read_to_string(&path).map_err(|e| e.to_string())?;
        let doc = roxmltree::Document::parse(text.trim_start_matches('\u{feff}')).map_err(|e| e.to_string())?;
        let get = |name: &str| {
            doc.root_element()
                .children()
                .find(|n| n.has_tag_name(name))
                .and_then(|n| n.text())
                .filter(|t| !t.trim().is_empty())
                .map(str::to_string)
        };
        let set = |target: &mut String, name: &str| {
            if let Some(v) = get(name) {
                *target = v;
            }
        };
        set(&mut s.client_id, "client_id");
        set(&mut s.client_secret, "client_secret");
        set(&mut s.posserial, "posserial");
        set(&mut s.pososversion, "pososversion");
        set(&mut s.limit, "limit");
        set(&mut s.connection, "server");
        set(&mut s.qr_url, "qrURL");
        set(&mut s.smtp_server, "SmtpServer");
        set(&mut s.sender, "SenderEmail");
        set(&mut s.recipients, "RecipientEmails");
        set(&mut s.token_url, "ETATokenURL");
        set(&mut s.api_url, "ETAApiURL");
        s.email_alerts = !get("EnableEmailAlerts").is_some_and(|v| v.eq_ignore_ascii_case("false"));
        s.hold_accepted = !get("HoldAcceptedBefore").is_some_and(|v| v.eq_ignore_ascii_case("false"));
        s.smtp_port = get("SmtpPort").and_then(|v| v.trim().parse().ok()).filter(|p| *p > 0).unwrap_or(25);
        if let Some(v) = get("ScheduleStartTime").filter(|v| time_of_day(v).is_some()) {
            s.schedule_start = v;
        }
        if let Some(v) = get("ScheduleStopTime").filter(|v| time_of_day(v).is_some()) {
            s.schedule_stop = v;
        }
        let num = |name: &str, fallback, min, max| get(name).map(|v| clamped(&v, fallback, min, max)).unwrap_or(fallback);
        s.billing_batch = num("BillingBatchSize", 100, 1, 500);
        s.billing_concurrency = num("BillingConcurrency", 8, 1, 64);
        s.wincash_batch = num("WinCashBatchSize", 100, 1, 500);
        s.wincash_concurrency = num("WinCashConcurrency", 8, 1, 64);
        s.claim_chunk = num("BillingClaimChunk", 500, 10, 5000);
        Ok(s)
    }

    pub fn save(&self) -> std::io::Result<()> {
        let esc = |v: &str| v.replace('&', "&amp;").replace('<', "&lt;").replace('>', "&gt;");
        let mut items: Vec<(&str, String)> = vec![
            ("client_id", self.client_id.clone()),
            ("client_secret", self.client_secret.clone()),
            ("posserial", self.posserial.clone()),
            ("pososversion", self.pososversion.clone()),
            ("limit", self.limit.clone()),
            ("server", self.connection.clone()),
            ("qrURL", self.qr_url.clone()),
            ("EnableEmailAlerts", self.email_alerts.to_string()),
            ("SmtpServer", self.smtp_server.clone()),
            ("SmtpPort", self.smtp_port.to_string()),
            ("SenderEmail", self.sender.clone()),
            ("RecipientEmails", self.recipients.clone()),
            ("ScheduleStartTime", self.schedule_start.clone()),
            ("ScheduleStopTime", self.schedule_stop.clone()),
            ("BillingBatchSize", self.billing_batch.to_string()),
            ("BillingConcurrency", self.billing_concurrency.to_string()),
            ("WinCashBatchSize", self.wincash_batch.to_string()),
            ("WinCashConcurrency", self.wincash_concurrency.to_string()),
            ("BillingClaimChunk", self.claim_chunk.to_string()),
            ("HoldAcceptedBefore", self.hold_accepted.to_string()),
        ];
        if self.token_url != TOKEN_URL {
            items.push(("ETATokenURL", self.token_url.clone()));
        }
        if self.api_url != API_URL {
            items.push(("ETAApiURL", self.api_url.clone()));
        }
        let mut xml = String::from("<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<Settings>\r\n");
        for (name, value) in items {
            xml.push_str(&format!("  <{name}>{}</{name}>\r\n", esc(&value)));
        }
        xml.push_str("</Settings>");
        std::fs::create_dir_all(folder())?;
        std::fs::write(folder().join("settings.xml"), xml)
    }
}

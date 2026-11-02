# submitServWinCASH

Avalonia submit service with two independent workers:

| Worker | For-submit proc | Submitted proc | Stats table / filter |
|---|---|---|---|
| Billing | `EReceipt_Logs_ForSubmit_Billing` | `EReceipt_Logs_Submitted_Billing` | `EReceipt_Logs_Billing`, `EReceiptSource = 2` |
| WinCash (EReceipt_Logs table) | `EReceipt_Logs_ForSubmit` | `EReceipt_Logs_Submitted` | `EReceipt_Logs`, `EReceiptSource = 1 AND IsWincashSubmit = 1` |

Each worker has its own Start/Stop buttons, log and statistics panel (Success = `SubmitStatus = 2`,
Failed = `SubmitStatus NOT IN (1,2)`, Total = Success + Failed).

## WinCash schedule (local time, configurable via the **Config** button)
Default: auto-resume 04:00, auto-stop 02:00 (runs 04:00 -> 02:00 next day, off 02:00-04:00).
* **Nothing starts automatically.** Both workers are Stopped when the app opens.
* The schedule is only **armed** after you click **Start WinCash**.
  * Clicked inside the run window -> the worker starts immediately.
  * Clicked during the off window (e.g. 02:00-04:00) -> the schedule is armed, the worker waits (status "Armed - Waiting for 04:00") and starts by itself at 04:00.
* While armed: auto-stop at 02:00 and auto-resume at 04:00, every day (each sends an email).
* **Stop WinCash** disarms the schedule completely - no auto-resume until you click Start WinCash again.
* Saving new times in Config is applied immediately (only affects an armed schedule).
## Email alerts (WinCash worker only)
Sent via `System.Net.Mail.SmtpClient` (no auth) on start/stop (scheduled, manual, or application closed).
Defaults: `NC-E2K16MBX-02.MOBCORP.INTRT.COM:25`, sender `Ereceipt@orange.com`,
recipient `enterprisebackofficesupport-eg@orange.com`. Failures are written to the worker's UI log.

## Settings
Stored in `%APPDATA%\SubmitServ\settings.xml` (folder name kept from the old project name so the saved DB
connection keeps working). New keys: `EnableEmailAlerts`, `SmtpServer`, `SmtpPort`, `SenderEmail`,
`RecipientEmails`, `ScheduleStartTime`, `ScheduleStopTime` (defaults are used if missing).
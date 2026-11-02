# submitServWinCASH

Avalonia submit service with two independent workers:

| Worker | For-submit proc | Submitted proc | Stats table / filter |
|---|---|---|---|
| Billing | `EReceipt_Logs_ForSubmit_Billing` | `EReceipt_Logs_Submitted_Billing` | `EReceipt_Logs_Billing`, `EReceiptSource = 2` |
| EReceipt_Logs (WinCash) | `EReceipt_Logs_ForSubmit` | `EReceipt_Logs_Submitted` | `EReceipt_Logs`, `EReceiptSource = 1 AND IsWincashSubmit = 1` |

Each worker has its own Start/Stop buttons, log and statistics panel (Success = `SubmitStatus = 2`,
Failed = `SubmitStatus NOT IN (1,2)`, Total = Success + Failed).

## EReceipt_Logs schedule (local time, configurable via the **Config** button)
Default: auto-start 04:00, auto-stop 02:00 (runs 04:00 -> 02:00 next day, off 02:00-04:00).
* App launched inside the window -> worker starts automatically; outside -> waits for the start time.
* A manual **Stop** inside the window is respected: it is not restarted until the next scheduled start time (or until you press **Start**).
* A manual **Start** outside the window is allowed and runs until the next scheduled stop time.
* Saving new times in Config is applied immediately.

## Email alerts (EReceipt_Logs worker only)
Sent via `System.Net.Mail.SmtpClient` (no auth) on start/stop (scheduled, manual, or application closed).
Defaults: `NC-E2K16MBX-02.MOBCORP.INTRT.COM:25`, sender `Ereceipt@orange.com`,
recipient `enterprisebackofficesupport-eg@orange.com`. Failures are written to the worker's UI log.

## Settings
Stored in `%APPDATA%\SubmitServ\settings.xml` (folder name kept from the old project name so the saved DB
connection keeps working). New keys: `EnableEmailAlerts`, `SmtpServer`, `SmtpPort`, `SenderEmail`,
`RecipientEmails`, `ScheduleStartTime`, `ScheduleStopTime` (defaults are used if missing).
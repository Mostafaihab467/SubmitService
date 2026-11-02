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

## Billing performance pipeline (Billing worker only)

The Billing worker (`Services/BillingPipelineWorker.cs`) is a continuous pipeline: **claim -> queue -> N concurrent submitters -> bulk writer**.

* Receipts are sent to ETA in **batches** (default 100 receipts per request, hard limits 500 receipts / ~1.4 MB), results are mapped back per receipt and written to the DB with **one bulk call per flush** (`EReceipt_Logs_Submitted_Billing_Bulk`).
* Concurrency, batch size and claim chunk are configurable in **Config -> Billing Performance** (defaults 8 / 100 / 500, applied at the next *Start Billing*). The `limit` setting only caps **One Batch**.
* **Stop Billing is graceful**: requests already sent finish and are written to the DB, claimed-but-unsent rows are released (`EReceipt_Logs_Release_Billing`). Rows claimed more than 30 min ago by a crashed run are released at the next Start. Results that could not be written (DB down) are kept in `%APPDATA%\SubmitServ\billing_unwritten.jsonl` and replayed at the next Start.
* 429 / 5xx / timeouts are retried with back-off (honouring `Retry-After`) and never recorded as failed.
* **WinCash is unchanged** and still uses `SubmitWorker` and the existing `EReceipt_Logs_*` procs.

### Database script: `sql/billing_performance.sql`
Idempotent, Billing only. Creates: column `ClaimedAt`; filtered indexes `IX_EReceipt_Logs_Billing_Pending`, `_Status`, `_Claimed`; table types `dbo.BillingSubmitResult`, `dbo.BillingLogIdList`; procs `EReceipt_Logs_ForSubmit_Billing_Slim` (claim), `EReceipt_Logs_Submitted_Billing_Bulk` (write-back), `EReceipt_Logs_Release_Billing`, `EReceipt_Logs_ReleaseStale_Billing`; and a **commented-out** one-off reset of the rows stranded by the old worker. The app works without the script (it falls back to the old Billing procs) but only reaches the new throughput once the script is applied.

Run order: back up / test on a copy -> stop Billing everywhere -> run the script -> (optional) the commented one-off reset -> start the new build -> test with *One Batch* and a small batch size -> *Start Billing*. Details, throughput estimate and risks: `PERFORMANCE_REPORT.md`.

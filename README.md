# SubmitServ

Avalonia submit service with two independent workers:

| Worker | For-submit proc | Submitted proc | Stats table / filter |
|---|---|---|---|
| Billing | EF LINQ (`ReceiptStore`) | EF LINQ (`ReceiptStore`) | `EReceipt_Logs_Billing`, `EReceiptSource = 2` |
| WinCash (EReceipt_Logs table) | EF LINQ (`ReceiptStore`) | EF LINQ (`ReceiptStore`) | `EReceipt_Logs`, `EReceiptSource = 1 AND IsWincashSubmit = 1` |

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

* Receipts are sent to ETA in **batches** (default 100 receipts per request, hard limits 500 receipts / ~1.4 MB), results are mapped back per receipt and written to the DB in **one Entity Framework transaction per flush**.
* Concurrency, batch size and claim chunk are configurable in **Config -> Billing Performance** (defaults 8 / 100 / 500, applied at the next *Start Billing*). The `limit` setting only caps **One Batch**.
* **Stop Billing is graceful**: requests already sent finish and are written to the DB, claimed-but-unsent rows are released. Rows claimed by a crashed run stay claimed. Results that could not be written (DB down) are kept in `%APPDATA%\SubmitServ\billing_unwritten.jsonl` and replayed at the next Start.
* 429 / 5xx / timeouts are retried with back-off (honouring `Retry-After`) and never recorded as failed.
* **WinCash is unchanged** and still uses `SubmitWorker` and the existing `EReceipt_Logs_*` procs.

### Database script: `sql/billing_performance.sql`
The app no longer calls any stored procedure; database access is Entity Framework LINQ (`Repository/ReceiptStore.cs`). Only the filtered indexes in `sql/billing_performance.sql` are still useful; its procedures and table types are not used.

Details, throughput estimate and risks of the earlier design: `PERFORMANCE_REPORT.md`.

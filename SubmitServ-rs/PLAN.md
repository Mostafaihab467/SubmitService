# SubmitServ: conversion to Rust

## Goal

Rewrite SubmitServ (.NET 9 / Avalonia) in Rust and ship **one `SubmitServ.exe`** that runs on the production server with no Rust and no .NET installed. Behaviour stays the same: same database, same `settings.xml`, same ETA calls, same screen.

**Target server:** Windows Server, reported as "2010" (read here as **2008 R2**; confirm with `winver`). One exe must run on 2008 R2 SP1 and everything newer, against most SQL Server versions.

> The current .NET 9 app cannot be relied on there: .NET 9 does not support Windows Server 2008 R2. This is the reason for the rewrite.
> Windows Server 2008 R2 no longer gets security updates from Microsoft.

## Feasibility: what was checked

| Question | Result |
|---|---|
| Can Rust produce the ETA UUID without the .NET toolkit? | **Yes.** The toolkit (3.1.0) was reverse engineered with REA 6.7.0 and ILSpy. The rule below gave the same result as the toolkit's own code in 2,002 of 2,002 cases, including rebuilt receipts, and reproduced 1,000 of 1,000 stored UUIDs. |
| What else does the app use the toolkit for? | Nothing. The app builds the QR text itself (`ReceiptRebuilder.BuildQr`). |
| Toolchain on the development PC | Rust nightly (rustup) and Visual Studio 2022 C++ Build Tools, installed. |

### UUID rule

From `Json.NormalizeReceipt` and `ToolkitHelper.GenerateUuid` in `IntegrationToolKit.Infrastructure.dll`.

1. Set `header.uuid` to `""`. Hash one receipt object, not the `{"receipts":[...]}` wrapper.
2. Walk it in its original property order. For each property write `"NAME"` (upper case), then its value. Skip a property named `signatures`.
3. String: the **raw JSON text**, with its own quotes and escapes (`\"`, `\\`, `\u0041` are not decoded).
4. Number, `true`, `false`, `null`: the raw text inside quotes (`null` becomes `"null"`).
5. Object: its properties, the same way. Array: the property name once, then the name again before each element (a nested array element uses an empty name, `""`).
6. SHA-256 of the UTF-8 text, as lower-case hex.

Hash exactly the text that will be sent. Parse with `serde_json` `RawValue` (or a small tokenizer) so that order, numbers and escapes stay as written.

## Performance and memory goals

- **Speed:** ETA's response time is the main limit. Keep several requests in flight (same `Concurrency` and `BatchSize` settings), reuse connections, and write results in batches.
- **Memory:** hold only a few batches of payloads at a time (bounded queues), release each payload once its result is saved, cap the on-screen log, and do not copy JSON more than needed.
- **Build:** release profile with `lto = true`, `codegen-units = 1`, `strip = true`; small thread pool.
- **Measure:** record receipts per second and peak memory against a fake ETA server, and compare with the .NET app on the same data.

## How the exe runs on the server

- Build target `x86_64-win7-windows-msvc`: the standard Rust Windows target needs Server 2016 or newer. This one is tier 3, so it needs the **nightly** toolchain and `-Z build-std`. Pin the nightly date.
- C runtime linked in (`-C target-feature=+crt-static`): no VC++ redistributable.
- Nothing to install on the server. It needs network access to SQL Server, `id.eta.gov.eg`, `api.invoicing.eta.gov.eg` and the SMTP relay.
- Settings stay in `%APPDATA%\SubmitServ\settings.xml`, the same file as today.
- The exe is unsigned: antivirus or AppLocker may need an exception.

## Libraries

| Need | .NET today | Rust |
|---|---|---|
| Window | Avalonia | Win32 and GDI through `windows-sys`, drawn with the .NET colors and sizes |
| SQL Server | EF Core | `odbc-api`, newest installed ODBC driver, else the built-in `SQL Server` |
| HTTP and TLS | HttpClient | `ureq` with `rustls` |
| JSON | Newtonsoft | own parser that keeps the raw text, `serde_json` |
| Hash | ETA toolkit | `sha2` |
| Threads, queues | Task, Channels | `std` threads, `crossbeam-channel` |
| Settings XML | XDocument | `roxmltree` |
| E-mail | SmtpClient | small SMTP client (port 25, no auth, no TLS) |
| Time | DateTime | `chrono` |

**SQL Server:** support 2008 and newer. Use the newest installed ODBC driver, else the built-in one. Production signs in with a **SQL user**: the exe reads the connection string from `settings.xml`, as the .NET app does, and converts it to ODBC form. No password is compiled in. Windows login also works (used for local testing).

**Risk to test first:** every library must run on the old target. Phase 0 proves it.

There is no LINQ in Rust: queries become parameterized SQL. Use nothing newer than SQL Server 2008 (no `OPENJSON`, no `STRING_SPLIT`, no `OFFSET`).

## Project layout

```
SubmitServ-rs/
  src/main.rs       window, or --headless billing|wincash [--one-batch | --seconds N]
  src/config.rs     settings.xml
  src/json.rs       raw-text JSON and the ETA UUID
  src/receipt.rs    prepare, rebuild, negative line, QR, read ETA's answer
  src/db.rs         claim, save, release, hold, counts, connection string
  src/eta.rs        token, submit, retry
  src/pipeline.rs   claim -> submit -> write, drain, spill file
  src/ui.rs, win.rs main window, Config dialog, WinCash schedule
  src/mail.rs, log.rs
  tests/e2e.js      the exe against tempdb tables and a fake ETA
  tests/perf.js     speed and peak memory
  dist/SubmitServ.exe
```

Build: `cargo build --release` (the target and static C runtime are in `.cargo/config.toml`).

## Rules that must be carried over

**Claim**
- `IsSendTosubmit = 0`, `SubmitStatus = 1`, `EReceiptID > 0`, payload not null, not held, optional JobID, oldest `LogID` first.
- Billing: `EReceipt_Logs_Billing`, `EReceiptSource = 2`. WinCash: `EReceipt_Logs`, `EReceiptSource = 1 AND IsWincashSubmit = 1`.
- Two callers never get the same row (one transaction: `UPDLOCK, ROWLOCK` + update of the flag).

**Before sending**
- Older than 23 hours or empty UUID: new date (now - 4 h) and new UUID, saved before the POST.
- Accepted before (saved `acceptedDocuments`) and stale: hold `Held: accepted before, check ETA portal`. **Never a new UUID.**
- Sent without answer and stale: hold `Held: sent without answer, check ETA portal`.
- Negative line: fail with `Negative line, discount > sale @ #/itemData[i]`.
- Note `Sent to ETA, no answer saved` is written before every POST.
- Billing `Error` is `varchar(50)`: cut every text to fit.

**Sending**
- Token cached, refreshed 5 minutes early, one refresh at a time.
- At most 500 receipts and about 1.4 MB per request.
- 408 / 422 / 429 / 5xx / timeout: up to 6 attempts with backoff and `Retry-After`; 100 s request timeout. Never mark failed for these.
- 401: new token. 422 full text goes to `eta_errors.log`.
- Whole request refused: split in halves. Receipts with no verdict: send again in a smaller group.
- Accepted-before receipt refused on resend: hold, do not overwrite the saved acceptance.

**Saving and running**
- `SubmitStatus` 2 accepted, 3 failed. Update `EReceipt_Basic` UUID and QR too.
- Batched writes; row by row on error; spill to `billing_unwritten.jsonl` / `wincash_unwritten.jsonl` and replay at start.
- Stop: no new claims, finish requests in flight, release unsent rows.
- Database full (errors 1101, 1105, 1121, 5149, 9002): alert and stop.
- WinCash schedule (default 04:00 to 02:00), start/stop e-mails, One Batch, Job ID filter.

**Security**
- No `client_id`, `client_secret` or `posserial` in the source. Read them from `settings.xml` only.

## Phases

Each phase ends with a check that must pass before the next.

| # | Work | Done when |
|---|---|---|
| 0 | Install Rust nightly and C++ Build Tools. Build a test exe with every library: opens a window, reads SQL Server, reaches the ETA token URL. | Runs on this PC, and imports no Windows function newer than 2008 R2. |
| 1 | UUID, receipt rebuild, negative check, QR. | Matches stored UUIDs and the toolkit results on edge cases. |
| 2 | Settings and database layer. | Tests on tempdb tables pass, including parallel claims with no duplicates. |
| 3 | ETA client and pipeline. | Every scenario of the rules above passes against a fake ETA server. |
| 4 | Window, config dialog, scheduler, e-mail. | Same controls as today, checked side by side. |
| 5 | Release build and local trial. | Runs on this PC against test data; then on a copy of the server (2008 R2) before production. |
| 6 | Cutover. | See below. |

## Cutover

1. Stop the .NET app and let it finish. **Never run both against the same database.**
2. Back up the database and `%APPDATA%\SubmitServ`.
3. Run One Batch with a small limit and compare the results with the ETA portal.
4. Start the workers.
5. To roll back: stop the Rust app and start the .NET one. Both use the same tables and files.

## Decisions and status

| Item | Answer |
|---|---|
| Windows Server | "2010": treated as 2008 R2 SP1 and newer. Confirm with `winver`. |
| SQL Server | 2008 and newer |
| Login | SQL user, from the same `settings.xml` as the .NET app |
| Window or service | Window |

### Done (30 December 2026)

- Phases 0 to 4, and the local part of phase 5.
- 3 unit tests and the end-to-end scenarios pass for both tables.
- 20,000 receipts of 2,450 characters on this PC, 8 requests x 100: 2,151 receipts/s with a fake ETA answering in 300 ms, 2,894 with no delay, peak memory 34 MB. The .NET app was not measured on the same data (running idle at the time: 158 MB, peak 282 MB).
- `dist/SubmitServ.exe`: 3.9 MB, none of the newer Windows functions checked for.

### Added (1 January 2027)

- Benchmark window (live step timings per service, rolled-back database test) and Indexes window (SQL only, creates nothing).
- Results saved with one statement per table for up to 200 rows; totals recounted at start, end and every 5 minutes.
- Fixed: with the built-in `SQL Server` ODBC driver results could not be saved (empty text declared size 0). All end-to-end checks pass with that driver and with Driver 18.
- 20,000 receipts, fake ETA answering in 300 ms: 2,218/s with no finished rows; 548/s with 2,000,000 finished rows and no index; 2,110/s with the pending-rows index.

### Not verified

- Not run on Windows Server 2008 R2.
- Not run against the real ETA API, so TLS to it from the server is unproven.
- SQL login: only Windows login was tested.
- SMTP sending was not tested (no relay here).
- SQL Server 2008: tested on the local, newer SQL Server only.

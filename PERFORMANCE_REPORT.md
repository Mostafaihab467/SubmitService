# SubmitServ – Submission pipeline performance report (target: ~35 receipts/s)

Date: 2026-11-02 (Africa/Cairo) · Branch `feature/SubmitServ` · **Original analysis: report only – no code, procs, indexes or data were changed at that time (see the update below for the Billing fixes).**
DB inspection was strictly read-only (SELECT / DMVs / `SET SHOWPLAN_XML` on SELECTs only; no EXEC of any write proc).

## Update 2026-11-02 (turn 3) – Billing performance fixes implemented

Everything below applies to the **Billing worker only**. The WinCash worker (`Services/SubmitWorker.cs`, `Repository/ETAApiRepository.cs`, `Repository/EreciptsRepository.cs`, the `EReceipt_Logs_ForSubmit` / `EReceipt_Logs_Submitted` procs, schedule and e-mails) was **not modified**: it runs through exactly the same code path as before. Billing now has its own pipeline (`BillingPipelineWorker`) and ETA client; the sections that follow (§1–§8) are the original analysis and are kept unchanged for reference.

### What was fixed (bottleneck # → fix → file)

| # | Fix | Where |
|---|---|---|
| 1 | Receipts are **batched per ETA request** (default 100, max 500 receipts / ≈1.4 MB, split by size as well as by count); configurable **concurrency** (default 8, 1-64). Response `acceptedDocuments` / `rejectedDocuments` are mapped **per receipt** by uuid, then receiptNumber. A permanently refused whole request (HTTP 400/413/…) is **bisected** so one bad receipt cannot fail its neighbours. | `Services/BillingReceiptPreparer.cs` (`BuildBody`, `MapResponse`), `Services/BillingPipelineWorker.cs` |
| 2 | **Bulk write-back**: one TVP call (`EReceipt_Logs_Submitted_Billing_Bulk`) per flush (≤ 200 results or 250 ms) on a **separate writer task** – ETA slots are never held by DB I/O. Falls back to the old per-row `EReceipt_Logs_Submitted_Billing` if the new proc is not installed. | `Repository/BillingBatchRepository.cs` (`WriteBackAsync`), `sql/billing_performance.sql` |
| 3 | **Continuous pipeline** (`System.Threading.Channels`): claimer → queue → N submitters → writer. No 2 s timer gap, no `Task.WhenAll` barrier; the claimer prefetches while requests are in flight and only sleeps when the queue is empty. | `Services/BillingPipelineWorker.cs` |
| 4 | **UUID regeneration**: each payload is parsed **once** into a `JObject` (was 5-6 parse/serialize round-trips); regeneration is serialized behind a gate (the ETA toolkit service is shared and not known to be thread-safe) and runs off the UI thread. | `Services/BillingReceiptPreparer.cs` |
| 5 | `ServicePointManager…+=` accumulation: the Billing client does not use it (one shared `SocketsHttpHandler`/`HttpClient`, certificate callback configured once if needed). WinCash still uses the old repository (unchanged, so it still has this leak). | `Services/BillingEtaClient.cs` |
| 6 | **Slim claim proc** `EReceipt_Logs_ForSubmit_Billing_Slim` (4 columns, no table variable/tempdb copy, `READPAST/UPDLOCK/ROWLOCK`, `ORDER BY LogID`, stamps `ClaimedAt`) + filtered index `IX_EReceipt_Logs_Billing_Pending` (seek instead of scanning from LogID = 1). No `smallint idx`. Falls back to `EReceipt_Logs_ForSubmit_Billing` if the new proc is missing. | `sql/billing_performance.sql`, `BillingBatchRepository.ClaimAsync` |
| 7 | **No stranded rows**: small claims (default 500 rows, never the whole `limit`), **release** of every claimed-but-unsent row on Stop / end of run (`EReceipt_Logs_Release_Billing`), **stale-lease reset** at every Start (`EReceipt_Logs_ReleaseStale_Billing`, 30 min), one-off reset of the 9,917 old rows (commented-out section 8 of the SQL file). | `BillingPipelineWorker`, `BillingBatchRepository`, SQL |
| 8 | **Graceful drain on Stop** (and on window close, ≤ 15 s): requests already sent finish and **their responses are written to the DB**; nothing queued is sent after Stop. If the DB write itself fails the results are **spilled to `%APPDATA%\SubmitServ\billing_unwritten.jsonl`** and replayed at the next Start. | `BillingPipelineWorker`, `BillingBatchRepository`, `MainWindow.axaml.cs` |
| 9 | **Retry/back-off** for 429 (honours `Retry-After`), 5xx, 408 and timeouts (60 s per request, up to 6 attempts, exponential back-off + jitter). A transient failure **never writes `SubmitStatus = 3`**: the rows are released and retried later and the claimer pauses 30 s. Only permanent ETA rejections / refusals are recorded as failed. | `Services/BillingEtaClient.cs`, `BillingPipelineWorker` |
| 10 | **CPU/JSON off the UI thread** (`Task.Run`, `ConfigureAwait(false)` throughout); UI stats/log updates are **throttled to every 500 ms** from atomic counters; no per-receipt `Console.WriteLine`. | `BillingPipelineWorker` |
| 11 | **Stats**: one combined `COUNT` query (new filtered index), refreshed off the Start path with a command timeout; errors are logged instead of silently showing 0. | `BillingBatchRepository.GetStatsAsync` |
| 12 | **Token**: single-flight refresh behind a semaphore, refreshed 5 min before expiry, reused `HttpClient`, short negative cache after a failed token call. | `Services/BillingEtaClient.cs` |
| 13 | `Convert.ToInt16(limit)` overflow: Billing no longer uses it (`limit` only caps **One Batch**); claim chunk is an `int` (10-5000). | `BillingPipelineWorker`, `Models/AppSettings.cs` |

New settings (Config dialog → *Billing Performance*, saved to `settings.xml`, applied at the next *Start Billing*): `BillingBatchSize` (1-500, default 100), `BillingConcurrency` (1-64, default 8), `BillingClaimChunk` (10-5000, default 500).

### Expected throughput (estimate – the ETA API was never called during this work)

`throughput ≈ concurrency × receipts_per_request ÷ request_latency`, with `latency` = ETA time for one multi-receipt request (unknown; assumptions below).

| ETA latency per request (100 receipts) | 8 concurrent × 100/request | Notes |
|---|---|---|
| 1 s | ≈ 800/s theoretical | ETA/DB become the limit long before this |
| 3 s | ≈ 270/s theoretical | |
| 10 s (slow ETA) | ≈ 80/s theoretical | still above 35/s |

Realistic ceilings: DB bulk write-back (a 100-row TVP update ≈ tens of ms locally), ETA rate limits (429 → handled by back-off), and – for stale backlogs (>23 h old payloads, i.e. today's whole backlog) – the **serialized UUID-regeneration gate**: regeneration runs one receipt at a time through the ETA toolkit; if it costs ≈ 10 ms/receipt that caps the *stale* backlog at ≈ 100/s, if ≈ 40 ms/receipt ≈ 25/s (then raise nothing – measure first, see below). Fresh receipts (<23 h, uuid present) skip regeneration entirely. For comparison the old design was capped at ≈ `6 / latency` ≈ 6–12/s. **35/s needs only ≈ 0.35 requests/s of 100 receipts**, so with typical ETA latency (0.5-3 s) the target should be reachable with the defaults; measure with the pipeline log line refreshed every 500 ms (`… receipts/s`) and tune batch size / concurrency from the Config dialog.

### Behaviour changes to be aware of
* The **QR code** for Billing receipts now uses the *submitted* receipt's date/uuid (previously the original payload's date even after regeneration).
* `limit` (Config) no longer limits a continuous Billing run; it only caps *One Batch*. Claim size is `BillingClaimChunk`.
* Transient ETA errors (429/5xx/timeouts) no longer create `SubmitStatus = 3` rows; they are retried.
* Payloads whose `receipts` array does not contain exactly one receipt are sent **alone and unchanged**.

### Verification done
* `dotnet build`: 0 errors. `sql/billing_performance.sql` was checked with `SET PARSEONLY ON` (12 batches, 0 parse errors; a guard confirmed no statement executed; afterwards `OBJECT_ID/TYPE_ID/COL_LENGTH` confirm that **nothing was created**).
* Read-only checks: the table has **no triggers** (so `OUTPUT` to the client is legal); every existing `EReceipt_Logs_*` proc has `QUOTED_IDENTIFIER ON` / `ANSI_NULLS ON` (required for writes to a table with filtered indexes); column types match the TVP (`ETAUUID/ETAQRCode/Error` are `varchar(max)`, as with the old proc's `nvarchar(max)` parameters); the 9,917 stranded rows all have empty `ETAUUID` and NULL `ETAResponsePayload` (= never sent).
* **Not done by design**: the app was not run, the ETA API was not called, no DDL/DML was executed, so real throughput is unmeasured.

### Run order
1. Back up the DB (or test on a copy). 2. Stop Billing on every machine. 3. Review and run `sql/billing_performance.sql` (creates the column, 3 filtered indexes, 2 table types, 4 procs; idempotent). 4. Optionally run the commented-out section 8 (one-off reset of the stranded rows) after checking its SELECT. 5. Start the new build, open **Config → Billing Performance**, start with batch 20 / concurrency 2 and use **One Batch** with a small `limit`, check the log and the DB rows. 6. Then *Start Billing* with the defaults (100 / 8) and watch the rate and any 429 warnings.

### Risks
* **Ambiguous timeout**: if ETA processed a request but the response was lost (timeout), a later release + resubmission may be refused by ETA as a duplicate (the receipt would then be recorded as rejected/duplicate rather than lost). Rare, documented.
* If `EReceipt_Logs_Release_Billing` is not installed, unsent rows stay claimed until the one-off reset / stale reset (needs the new SQL).
* Filtered indexes need `QUOTED_IDENTIFIER ON` for **every** session that writes `EReceipt_Logs_Billing` (checked: all current procs and SqlClient are fine; old tools using `sqlcmd` without `-I` or ODBC defaults may fail with error 1934).
* The filtered-index predicate includes `ETARequestPayload IS NOT NULL` on an `nvarchar(max)` column; if SQL Server rejects it, drop that single predicate (comment in the SQL file).
* The UUID gate may cap throughput for stale backlogs (see above).
* The first real runs against ETA are the real test: use small batches first.

---

## 0. Environment caveats (read first)

* The connection in `%APPDATA%\SubmitServ\settings.xml` points at a **local** SQL Server 2025 *Enterprise Evaluation* on Windows 10 Home (4 CPU, ~16 GB RAM), database `TaxTech_Production` (456 MB data / 1.7 GB log, FULL recovery, RCSI **off**, compat 170). Latency/cost numbers below are therefore *local-machine* numbers; a remote production DB will be slower per round trip (which makes the N+1 findings worse, not better).
* `EReceipt_Logs` (WinCash table) has **0 rows** right now → its plans/cardinalities are theoretical. `EReceipt_Logs_Billing` has 15,001 rows and was used for measurements.
* I did **not** call the ETA API (rules), so ETA latency is unknown. All throughput maths below are expressed in terms of ETA latency `L` and are marked as estimates.
* `settings.xml` has `limit = 5000` (UI/code default is 10).

## 1. Executive summary

| | |
|---|---|
| Is 35/s feasible? | **Yes, but not with the current design.** Today every receipt = 1 HTTP request + 1 DB round-trip (2 UPDATEs), with hard concurrency of 6. Ceiling ≈ `6 / L` receipts/s → with L = 0.5 s ≈ 12/s, L = 1 s ≈ 6/s. Indirect evidence from the DB (83 Billing receipts completed between 14:36:33 and 14:36:47 today ≈ 6–7/s) is consistent with that ceiling. |
| What gets you to 35/s | (1) **batch several receipts per ETA request** (ETA allows up to **500 receipts / 1.5 MB** per submission; yours average ~5.7 KB each), (2) raise concurrency / make it adaptive, (3) **set-based DB write-back** (TVP / bulk) instead of one proc call per receipt, (4) a **continuous pipeline** (fetch → submit → write-back via channels) instead of timer + `Task.WhenAll` barrier, (5) fix the claim proc + add filtered indexes, (6) take CPU work off the UI thread. |
| Biggest non-performance risks found | Rows **stranded** as `IsSendTosubmit=1, SubmitStatus=1` after Stop/crash (9,917 such rows exist in Billing right now), ETA **responses dropped** when Stop is pressed mid-flight (relevant to the daily 02:00 auto-stop), transient HTTP errors **permanently marked failed** (SubmitStatus 3, no retry), and `Convert.ToInt16(limit)` / `smallint idx` overflow above 32,767. |

## 2. Bottlenecks ranked by impact

Impact = effect on achievable receipts/s at the 35/s target (H = blocks target by itself, M = significant, L = minor).

| # | Impact | Bottleneck | Evidence |
|---|---|---|---|
| 1 | **H** | **One ETA request per receipt + hard-coded concurrency 6.** Throughput ceiling = 6 / (ETA latency + DB write). No use of ETA multi-receipt submissions. | `Services/SubmitWorker.cs:352` `new SemaphoreSlim(6)`; `:377-378` one `SendEReceiptSubmitDirect(log.ETARequestPayload)` per log; `Repository/ETAApiRepository.cs:508-515` one `POST v1/receiptsubmissions` per call; payload is a `receiptsModel` with a single element (`ExtractFirstReceipt` uses `receipts[0]`, `:77-96`, `:425`). Original code on `main` (`MainWindow.axaml.cs`) is identical. |
| 2 | **H** | **N+1 write-back, executed *inside* the semaphore slot.** Every receipt: new `SqlConnection` + `EReceipt_Logs_Submitted(_Billing)` (2 autocommit UPDATEs: `Logs` by LogID, `EReceipt_Basic` by EReceiptID, each with its own log flush) + resending the `nvarchar(max)` ETA response. The slot stays occupied for the whole DB round trip, lowering effective concurrency. | `SubmitWorker.cs:415, 425, 434` (`await _repository.ETALogsAsync(...)` inside the per-receipt lambda); `Repository/EreciptsRepository.cs:105-121`; procs in `/workspace/stored_procedures.sql` (`EReceipt_Logs_Submitted`: two UPDATEs, no `SET NOCOUNT ON`). Write amplification: `EReceipt_Logs` has 8 nonclustered indexes (see §4); the UPDATE touches `SubmitStatus`/`Error`, which sit in `IX_EReceipt_Logs_SubmitStatus` and in the covering `IX_EReceiptLogs` (includes `Error, SubmitStatus, …`) on both tables. At 35/s this is 35 connection opens, 35 RPCs, ~70 log flushes/s plus the large LOB write for `ETAResponsePayload`. Cheap on a local SSD; much worse over a network. |
| 3 | **H (small `limit`) / M (large `limit`)** | **Batch barrier + 2 s timer between batches.** Cycle = fetch → `Task.WhenAll` (waits for the slowest request) → re-arm a 2 s `DispatcherTimer` → fetch again. With `limit=10` (code default) this alone limits you to ≈ 2–4 receipts/s; with `limit=5000` the gap is amortized but see #7 (stranding) and memory. | `SubmitWorker.cs:83` `Interval = TimeSpan.FromSeconds(2)`; `:250` `_timer.IsEnabled = false`; `:282` re-enable only after the whole batch; `:453` `await Task.WhenAll(tasks)`; `:337` `Convert.ToInt16(AppSettings.StatusLimit)`. |
| 4 | **M–H (data dependent)** | **UUID regeneration path.** If `dateTimeIssued` is >23 h old or `uuid` is empty, each receipt is re-parsed/re-serialized ~5–6 times and goes through the ETA toolkit via MediatR. In the Billing backlog **200 of 200 sampled pending receipts were older than 23 h**, so for stale backlogs *every* receipt takes this path. The toolkit service is resolved **once from the root provider** and shared by all concurrent tasks (scoped service used as singleton → possible thread-safety problems at higher concurrency). | `ETAApiRepository.cs:77-96` (`ExtractFirstReceipt` = full deserialize), `:107-123` (`ClearUuidAndUpdateDate` deserialize+serialize), `:135-150`, `:161-186` (serialize receipt → toolkit → deserialize payload → serialize), `:425-482` (decision/flow), `:36-60` (`_etaToolsService` resolved once), `App.axaml.cs` (`ReplaceServiceLifetimeByName("ICodesService", Scoped)`), plus `SubmitWorker.cs:377` deserializes the payload **yet again**. Fresh receipts (<23 h, uuid present) skip this path. |
| 5 | **M** | **`ServicePointManager.ServerCertificateValidationCallback += …` executed on every receipt (and every token call).** Delegates accumulate (multicast `+=` copies the invocation list each time → O(n) per call, O(n²) overall) and, on .NET Core, this callback does not even affect `HttpClient`. At 35/s that is ~126k appends/hour → growing memory/CPU and GC pressure for the life of the process. (Not measured; derived from code.) | `ETAApiRepository.cs:513` (per receipt), `:219` (per token fetch). |
| 6 | **M** | **Fetch proc design (WinCash).** `EReceipt_Logs_ForSubmit`: no `SET NOCOUNT ON`, **no `ORDER BY`**, **no `READPAST`/`ROWLOCK`/`UPDLOCK`**, `SELECT DISTINCT TOP` on the PK (extra sort/aggregate for nothing), `WHERE LogID IN (subquery)`, and outputs **all 18 columns, 11 of them `(n)varchar(max)` incl. the payload columns** into a table variable (tempdb write) and then selects them back (second copy). The app only needs `LogID, EReceiptID, EReceiptNumber, ETARequestPayload`. Measured on Billing (SELECT only, local): 5000 rows × all columns ≈ **0.26–0.32 s / 36 MB**; same rows with 4 needed columns ≈ **0.17 s / 25 MB**; 10 rows ≈ 18 ms. The Billing version (CTE + `READPAST` + `ORDER BY LogID` + `SET NOCOUNT ON`) is the better pattern but still returns all columns and its plan is a **clustered-index scan with cost 10.69** for 15k rows (no usable index; see §4) – it scans from `LogID=1` over all already-processed rows on every fetch, so it degrades linearly as the table grows. Table variable has `idx smallint IDENTITY` → breaks above 32,767 rows. | `/workspace/stored_procedures.sql` (both procs); SHOWPLAN results §4.3; reader code `EreciptsRepository.cs:57-83` (18 `GetOrdinal` calls per row). |
| 7 | **M (correctness)** | **Claim-before-process stranding.** The fetch proc flips `IsSendTosubmit=1` for the *whole* batch up front. If the worker is stopped/cancelled/crashes, the unprocessed rows stay `IsSendTosubmit=1, SubmitStatus=1` and are never fetched again. Evidence: Billing right now = **9,917 rows** in that state vs 83 submitted and 5,001 not yet claimed (two 5000-row claims, 83 completed before Stop). The new daily 02:00 auto-stop will strand up to `limit` rows every day with `limit=5000`. | DB query §4.4; `SubmitWorker.cs:360-368` (early `return` on cancel) |
| 8 | **M (correctness)** | **ETA response dropped on cancel.** After the HTTP call returns, `if (cancellationToken.IsCancellationRequested) return;` discards the result → receipt was accepted by ETA but `ETAUUID/QR/SubmitStatus` are never written. `SendEReceiptSubmitDirect` does not take the cancellation token, so up to 6 in-flight requests are lost per Stop (every 02:00). | `SubmitWorker.cs:378-383`; `ETAApiRepository.cs:242` (signature has no `CancellationToken`) |
| 9 | **M** | **No retry / back-pressure for transient ETA errors.** Any HTTP status other than 2xx/202/400 → `IsSuccess=false, error="HTTP …"`, then the worker calls the Submitted proc with a non-empty `@Error` → `SubmitStatus=3` (final). 429 (rate-limit), 5xx and timeouts therefore turn into permanent failures, and at higher request rates 429s become likely. Default `HttpClient.Timeout` is 100 s, so a hung request holds one of the 6 slots for up to 100 s. | `ETAApiRepository.cs:515-530`; `SubmitWorker.cs:428-436`; `EReceipt_Logs_Submitted*` (`if @Error!='' set @SubmitStatus=3`) |
| 10 | **L–M** | **CPU work on the UI thread.** The cycle starts from a `DispatcherTimer` tick and awaits without `ConfigureAwait(false)`, so every continuation (JSON parse/serialize, hashing, building DTOs, stats posting) runs on the Avalonia UI thread. Probably fine at 6–10/s; at 35/s with UUID regeneration it will stall the UI and serialize all CPU work on one core. | `SubmitWorker.cs:248-285` (tick handler), `:371-445` (lambda continuations), no `ConfigureAwait`. |
| 11 | **L** | **Stats `COUNT(*)` queries.** Run only on app start, Start button and One-Batch (not per cycle) – good. But `StartAsync` **awaits** them (so Start / the 04:00 scheduled resume is delayed by them), they have a 30 s default timeout and **return 0 on any error** (so a timeout silently shows 0). Plans: Billing uses `SubmitStatus` index seek + **clustered-index lookup per row** to read `EReceiptSource` (cost 0.40 / 0.08); WinCash plans are full clustered scans (cost 0.0033 only because the table is empty) – at millions of rows they scan LOB-bearing pages. Billing COUNT ran in ~0 ms locally. | `SubmitWorker.cs:140-159`; `EreciptsRepository.cs:140-185`; `ReceiptSourceConfig.cs` (count SQL); SHOWPLAN §4.3 |
| 12 | **L** | **Token handling.** Token is cached (good, `ETAApiRepository.cs:191-196`) but (a) the cache check is outside the lock → at expiry all concurrent receipts fetch a token at once; (b) `new HttpClient()` per token fetch, never disposed (`:201`); (c) a failed token fetch is not cached, so during an outage *every* receipt retries the token endpoint first; (d) `HttpClient` default handler: HTTP/1.1, no `PooledConnectionLifetime`, no explicit timeout. | `ETAApiRepository.cs:24-27, 191-240, 499-506` |
| 13 | **L** | **Logging.** `Console.WriteLine` per receipt in `ETALogsAsync` (includes `Error`/UUID) and up to 3 lines per regenerated receipt; UI log updates are per batch (fine) but each stats change posts a UI update per receipt (35 posts/s – trivial). | `EreciptsRepository.cs:122`; `ETAApiRepository.cs:440-476`; `SubmitWorker.cs:137-140` |
| 14 | **L** | **Connection pattern.** New `SqlConnection` per call is fine *with pooling* (default max 100, 6 concurrent callers) – not a bottleneck today; `AddWithValue` with variable-length strings yields varying parameter types (harmless for proc calls). | `EreciptsRepository.cs:45, 105, 144, 168` |

## 3. Pipeline walk-through (current)

1. **Timer tick (UI thread)** every 2 s after the previous batch finishes (`SubmitWorker.cs:83,248-285`).
2. **Fetch** `EReceipt_Logs_ForSubmit[_Billing] @CountOfRecoreds = limit` (one proc call, claims *all* rows, returns every column).
3. `list.Select(async log => …)` creates one task per row; `SemaphoreSlim(6)` lets 6 run.
4. Per receipt: JSON deserialize (`SubmitWorker.cs:377`) → `SendEReceiptSubmitDirect`: deserialize again, maybe regenerate UUID, `GetTokenAsync()` (cached), build `HttpRequestMessage`, **POST 1 receipt**, read response, deserialize `SuccessModel` → back in worker: build QR string → `ETALogsAsync` (new connection, proc call, 2 UPDATEs) → stats update.
5. `Task.WhenAll` → batch end → re-arm timer.

Effective throughput ≈ `min(6 / (L_eta + L_db), …)` inside a batch, minus the per-batch gap (`2 s + fetch + slowest-request tail`). For `limit = 10` the gap dominates (~2.5–4 receipts/s); for `limit = 5000` the gap is negligible and the ceiling is `6 / L`.

## 4. Database findings (read-only)

### 4.1 Sizes
| Table | Rows | Reserved MB | In-row MB | LOB MB |
|---|---|---|---|---|
| EReceipt_Basic | 15,001 | 7 | 6 | 0 |
| EReceipt_Logs (WinCash) | **0** | 0 | 0 | 0 |
| EReceipt_Logs_Billing | 15,001 | 131 | 118 | 11 |

Payload sizes (500 newest Billing rows): `ETARequestPayload` avg **5,714 B**, `ReuestPayload` 2,367 B, `ResponsePayload` 114 B. → ~5.7 KB per receipt on the wire; 1.5 MB ETA limit ≈ 260 receipts/request.

### 4.2 Indexes (sys.indexes / index_columns) and usage
`EReceipt_Logs` (all columns incl. `IsWincashSubmit bit NOT NULL default 0`; payloads are `nvarchar(max)`/`varchar(max)`, **no triggers, no FKs**):

| Index | Type | Key | Include |
|---|---|---|---|
| PK_EReceipt_Logs | CLUSTERED (unique) | LogID | – |
| IX_EReceipt_Logs__EReceiptID | NC | EReceiptID, LogDatetime | – |
| IX_EReceipt_Logs__LogDatetime | NC | LogDatetime, SubmitStatus | – |
| IX_EReceipt_Logs_EReceiptSource | NC | EReceiptSource, IsRecovery, EReceiptID, LogDatetime | – |
| IX_EReceipt_Logs_IsRecovery | NC | IsRecovery, EReceiptID, LogDatetime | – |
| IX_EReceipt_Logs_IsSendTosubmit | NC | IsSendTosubmit, LogDatetime | EReceiptSource |
| IX_EReceipt_Logs_SubmitStatus | NC | SubmitStatus, LogDatetime | – |
| IX_EReceiptLogs | NC | EReceiptID, LogDatetime DESC | Error, LogTypeID, Type, EReceiptNumber, SubmitStatus, EReceiptStatus, IsRefund, IsRecovery, JobID |
| IX_EReceiptLogs_JobID_LogTypeID | NC | JobID, LogTypeID | – |

`EReceipt_Logs_Billing`: `PK_EReceipt_Logs_Billing` (LogID, clustered), `IX_EReceiptLogs` (same shape as above), `Number_JobID` (EReceiptNumber, JobID; **84.7 % fragmented**), `SubmitStatus` (SubmitStatus, JobID).
`EReceipt_Basic`: `PK_EReceipt_Basic` (EReceiptID, clustered) + 4 NC indexes (JobID ×2, receiptNumber, receiptNumber+JobID).

Coverage of the hot predicates:

| Statement | Needs | Covered? |
|---|---|---|
| WinCash fetch `IsSendTosubmit=0 AND EReceiptSource=1 AND SubmitStatus=1 AND EReceiptID>0 AND IsWincashSubmit=1 AND ETARequestPayload IS NOT NULL` | seek on pending rows | **No.** Only `IX_EReceipt_Logs_IsSendTosubmit (IsSendTosubmit, LogDatetime) INCLUDE (EReceiptSource)` partially helps (and that index also contains every non-WinCash row that stays `IsSendTosubmit=0` forever – `IsWincashSubmit` is not in it), remaining filters require a **clustered-index key lookup per candidate row**. With the table empty the estimated plan is a clustered scan + filter. |
| Billing fetch (…`ORDER BY LogID` + READPAST) | seek on pending rows | **No** – no index leads with `IsSendTosubmit`; plan = **Clustered Index Scan + Filter + Top, cost 10.69** (rows scanned from LogID 1 upward past all processed rows). |
| `UPDATE …_Logs[_Billing] … WHERE LogID = @LogID` | PK seek | **Yes** (Clustered Index Seek). Cost is write amplification from NC indexes containing `SubmitStatus`/`Error`. |
| `UPDATE EReceipt_Basic … WHERE EReceiptID = @id` | PK seek | **Yes** (Clustered Index Seek). |
| Stats `COUNT(*)` Billing | `SubmitStatus` + `EReceiptSource` | Partially: `SubmitStatus` NC seek + key lookup to read `EReceiptSource`. |
| Stats `COUNT(*)` WinCash | `SubmitStatus`, `EReceiptSource`, `IsWincashSubmit` | **No** (clustered scan in the estimated plan). |

Index usage (DMV, since last instance restart – small numbers because this is a dev instance): `PK_EReceipt_Logs` 87 seeks/93 scans/87 updates; **`IX_EReceipt_Logs_IsSendTosubmit` 0 reads, 87 updates** (maintained but never read); Billing `SubmitStatus` 10 seeks/83 updates; Billing `IX_EReceiptLogs` 0 reads/83 updates (pure write overhead for the submit path); `Number_JobID` not used.

Missing-index DMVs (`sys.dm_db_missing_index_*`): **0 rows** for the database (the DMV is empty because little workload has been observed; do not read this as "no index needed" – re-check after a realistic load test on the real server).

### 4.3 Estimated plans (SET SHOWPLAN_XML, SELECT statements only; nothing executed)
| Statement | Operators | Est. cost |
|---|---|---|
| WinCash fetch inner SELECT (DISTINCT TOP 5000 …) | Top → Filter → Clustered Index Scan [PK_EReceipt_Logs] | 0.0033 (empty table) |
| Billing fetch inner SELECT (TOP 5000 … ORDER BY LogID, READPAST) | Top → Filter → Clustered Index Scan [PK_EReceipt_Logs_Billing] | **10.69** |
| Billing accepted COUNT | Stream Aggregate → Nested Loops → Index Seek [SubmitStatus] + Clustered Index Seek (lookup) | 0.40 |
| Billing failed COUNT | same | 0.077 |
| WinCash accepted / failed COUNT | Stream Aggregate → Clustered Index Scan [PK_EReceipt_Logs] | 0.0033 (empty) |
| `SELECT … WHERE LogID = 1` (proxy for Submitted UPDATE) | Clustered Index Seek | 0.0033 |
| `SELECT … WHERE EReceiptID = 1` on EReceipt_Basic | Clustered Index Seek | 0.0033 |

No MissingIndex hints were emitted in any plan. (I deliberately did not request plans for the `UPDATE`/`EXEC` of the write procs.)

### 4.4 Row-state distribution (Billing)
| IsSendTosubmit | SubmitStatus | EReceiptSource | rows |
|---|---|---|---|
| 0 | 1 | 2 | 5,001 (pending) |
| 1 | 1 | 2 | **9,917 (claimed but never completed → stranded)** |
| 1 | 2 | 2 | 83 (submitted) |

Sampling the 200 oldest pending Billing rows: 0 with empty UUID, **200 older than 23 h**, 0 with more than one receipt in the array (so each log row = exactly one receipt – good for batching).

### 4.5 Other DB observations
* `EReceipt_Logs_ForSubmit` = `UPDATE … WHERE LogID IN (SELECT DISTINCT TOP(n) …)` without `ORDER BY`/`READPAST`/`UPDLOCK`: two concurrent callers (two app instances, or WinCash + a second window) can select the same TOP rows; the second UPDATE blocks and then *also* returns them → **duplicate submission risk**. Billing version uses `READPAST` and is safe in that respect.
* `LogID` vs `EReceiptID`: both seek paths exist (PK on each table).
* `@result` table variable has `smallint IDENTITY` and `varchar(max)` columns → tempdb LOB copy of every batch, and hard failure above 32,767 rows. Also `Convert.ToInt16(limit)` in C# (`SubmitWorker.cs:337`) overflows above 32,767.
* Waits observed (instance lifetime, dev box): `LCK_M_X` 2.4 s / 31 waits, `PAGEIOLATCH_SH` 1.4 s, `WRITELOG` 0.46 s – nothing alarming locally; re-measure on the real server.
* DB log file is 1.7 GB, FULL recovery: at 35/s each receipt generates log for two UPDATEs + index maintenance + `ETAResponsePayload` LOB; keep log backups frequent and log file pre-sized.
* Fragmentation (LIMITED): Billing PK 0 %, `IX_EReceiptLogs` 1.6 %, `SubmitStatus` 7 %, `Number_JobID` 84.7 %.

## 5. Is 35 receipts/s feasible?

Target: 35/s = 126,000/hour = ~3 M/day (about 3.1 M over the 22-hour WinCash window).

* **Per-receipt requests (current model):** needs concurrency ≈ 35 × L. L = 0.3 s → 11, L = 0.5 s → 18, L = 1 s → 35 simultaneous HTTPS requests, i.e. ≥ 35 req/s against ETA (rate limits are not published for submit, but ETA returns 429 + `X-Rate-Limit-*` headers; today a 429 is recorded as a permanent failure). Possible but fragile and hard on the UI-thread/DB design.
* **Batched requests (recommended):** ETA accepts up to **500 receipts / 1.5 MB per submission** (https://sdk.invoicing.eta.gov.eg/ereceiptapi/02-submit-receipt/ – `MaximumSizeExceeded` is returned above the limit). With ~5.7 KB/receipt, **50–100 receipts per request (≈0.3–0.6 MB)** means **0.35–0.7 requests/s** for 35 receipts/s – easily sustainable with 4–8 concurrent requests and generous latency headroom (even L = 5 s per request).
* **DB side:** 35 rows/s claim + 35 rows/s write-back is trivial for SQL Server *if set-based* (one TVP/bulk update per batch, filtered index for the queue). The N+1 pattern (35 connections/proc calls/s, 70 commits/s) is still survivable locally but is the next limit after batching.

Conclusion: **35/s is realistic with batching + set-based write-back + a continuous pipeline.** Without batching it is borderline and operationally risky.

## 6. Prioritized recommendations

### P0 – correctness issues that become acute at higher volume / with the 02:00 auto-stop
1. **Don't strand claimed rows.** Claim only what you can process now (chunk = batch size × concurrency, e.g. 200–500, not 5000), and add a lease/recovery: e.g. a `ClaimedAt` timestamp (or reuse `LogDatetime`-style column) and a periodic/at-start reset of `IsSendTosubmit=1 AND SubmitStatus=1 AND ClaimedAt < now-15min`. On Stop, finish in-flight work and **release unprocessed claimed rows** (`IsSendTosubmit=0`).
2. **Never drop an ETA response.** Pass a *separate* cancellation token (or none) to the HTTP call, and always persist results for requests already sent; on Stop, drain in-flight requests before reporting "stopped".
3. **Retry/backoff for 429/5xx/timeouts** (honour `Retry-After`); do not write `SubmitStatus=3` for transient errors; set `HttpClient.Timeout` to ~30 s.
4. Fix the WinCash fetch proc's concurrency hole (add `READPAST, UPDLOCK, ROWLOCK` + `ORDER BY LogID` like the Billing proc).
5. Replace `Convert.ToInt16` / `smallint idx` limit (use `int`, and cap the claim size).

### P1 – the changes that actually deliver 35/s
6. **Batch ETA submissions:** group N log rows (start with 50–100, ≤ 1.5 MB, ≤ 500) into a single `{"receipts":[…]}` POST; map `acceptedDocuments` / `rejectedDocuments` back to each LogID by `uuid`/`receiptNumber` (today the code uses `FirstOrDefault()`, valid only for 1-receipt requests).
7. **Set-based write-back:** one call per batch with a table-valued parameter (`LogID, EReceiptID, ETAUUID, ETAQRCode, ETAResponsePayload, Error`) → one `UPDATE … FROM @tvp JOIN …` for `EReceipt_Logs` and one for `EReceipt_Basic`, `SET NOCOUNT ON`, in one transaction. Run the writer as a **separate consumer** so ETA slots are never held by DB I/O.
8. **Continuous pipeline** with `System.Threading.Channels`: producer (prefetch next claim while current batch is in flight) → N submit workers (configurable concurrency, default 4–8) → writer. Remove the 2 s `DispatcherTimer` gap and the `Task.WhenAll` barrier; keep the DispatcherTimer only for UI refresh (e.g. every 500 ms from atomic counters).
9. **Slim the fetch:** return only `LogID, EReceiptID, EReceiptNumber, ETARequestPayload`; output directly to the client (the tables have **no triggers**, so `OUTPUT` without `INTO @table` is allowed) – removes the tempdb table-variable copy and ~30 % of the transferred bytes.
10. Remove per-call `ServicePointManager…+=` lines (`ETAApiRepository.cs:219, 513`); if certificate bypass is really needed, configure it once on a `SocketsHttpHandler`.

### P2 – CPU/UI and HTTP tuning
11. Run all non-UI work with `ConfigureAwait(false)` / `Task.Run`; parse each payload **once** (reuse the parsed object for UUID check, regeneration and QR construction); build the merged batch JSON with a single serializer pass.
12. UUID regeneration: verify thread-safety of the toolkit service under concurrency (currently resolved once from the root provider, scoped lifetime forced); consider generating UUIDs in the producer stage with a bounded degree of parallelism, or at receipt creation time so stale receipts are not the norm.
13. `SocketsHttpHandler { PooledConnectionLifetime = 5 min, EnableMultipleHttp2Connections = true }`, enable HTTP/2 if ETA supports it (`DefaultRequestVersion`), `AutomaticDecompression`, one shared `HttpClient`.
14. Token: single-flight refresh under a `SemaphoreSlim`, refresh proactively 5 min before expiry, reuse the shared `HttpClient`, short negative-cache on failures.
15. Stats: compute from counters + one count at start **off the Start path** (don't `await` it before starting; use a command timeout and *show an error instead of 0* on failure).
16. Logging: drop per-receipt `Console.WriteLine`; log per batch.

### P3 – database
17. Add the filtered "work queue" indexes below and re-test plans on the real server with a production-like row count (the WinCash table is empty here, so the optimizer's choices are not representative).
18. Review the 8 nonclustered indexes on `EReceipt_Logs` using production index-usage stats; every one containing `SubmitStatus`, `Error`, `IsSendTosubmit` is maintained on each submit. Candidates for review (do **not** drop blindly): `IX_EReceipt_Logs_IsSendTosubmit` (0 reads), `IX_EReceipt_Logs_SubmitStatus`, `IX_EReceiptLogs` (wide covering index with `Error`/`SubmitStatus` includes – 0 reads on Billing). Rebuild `Number_JobID` (84.7 % fragmented) in a maintenance window.
19. Check the log/data file sizing, log-backup frequency and `ETAResponsePayload` row-overflow/LOB growth for ~3 M rows/day.

## 7. Suggested DDL / T-SQL (NOT executed – suggestions only; test in non-prod first)

```sql
-- 7.1 Work-queue index for the WinCash fetch (tiny: contains only pending rows).
--     If SQL Server rejects the nvarchar(max) predicate, remove "ETARequestPayload IS NOT NULL" here AND keep it in the proc WHERE.
CREATE NONCLUSTERED INDEX IX_EReceipt_Logs_WinCash_Pending
    ON dbo.EReceipt_Logs (LogID)
    WHERE IsSendTosubmit = 0 AND SubmitStatus = 1 AND EReceiptSource = 1
      AND IsWincashSubmit = 1 AND EReceiptID > 0 AND ETARequestPayload IS NOT NULL;

-- 7.2 Same idea for Billing (removes the clustered scan from LogID=1 on every fetch).
CREATE NONCLUSTERED INDEX IX_EReceipt_Logs_Billing_Pending
    ON dbo.EReceipt_Logs_Billing (LogID)
    WHERE IsSendTosubmit = 0 AND SubmitStatus = 1 AND EReceiptSource = 2
      AND EReceiptID > 0 AND ETARequestPayload IS NOT NULL;

-- 7.3 Stats counts (narrow, filtered; replaces scan / key-lookup plans).
CREATE NONCLUSTERED INDEX IX_EReceipt_Logs_WinCash_Status
    ON dbo.EReceipt_Logs (SubmitStatus)
    WHERE EReceiptSource = 1 AND IsWincashSubmit = 1;

CREATE NONCLUSTERED INDEX IX_EReceipt_Logs_Billing_Status
    ON dbo.EReceipt_Logs_Billing (SubmitStatus)
    WHERE EReceiptSource = 2;

-- 7.4 Slimmer, safer WinCash fetch proc (tables have no triggers, so OUTPUT can go straight to the client).
--     The C# reader must be changed accordingly (it currently reads all 18 columns).
CREATE OR ALTER PROC dbo.EReceipt_Logs_ForSubmit
    @CountOfRecoreds int
AS
BEGIN
    SET NOCOUNT ON;
    ;WITH CTE AS (
        SELECT TOP (@CountOfRecoreds) LogID, EReceiptID, EReceiptNumber, ETARequestPayload, IsSendTosubmit
        FROM dbo.EReceipt_Logs WITH (ROWLOCK, READPAST, UPDLOCK)
        WHERE IsSendTosubmit = 0 AND EReceiptSource = 1 AND SubmitStatus = 1
          AND EReceiptID > 0 AND IsWincashSubmit = 1 AND ETARequestPayload IS NOT NULL
        ORDER BY LogID
    )
    UPDATE CTE SET IsSendTosubmit = 1
    OUTPUT inserted.LogID, inserted.EReceiptID, inserted.EReceiptNumber, inserted.ETARequestPayload;
END
GO

-- 7.5 Set-based write-back (one call per ETA batch instead of one per receipt).
CREATE TYPE dbo.EReceiptSubmitResult AS TABLE
(
    LogID bigint NOT NULL PRIMARY KEY,
    EReceiptID bigint NOT NULL,
    ETAUUID nvarchar(max) NULL,
    ETAQRCode nvarchar(max) NULL,
    ETAResponsePayload nvarchar(max) NULL,
    Error nvarchar(max) NULL
);
GO
CREATE OR ALTER PROC dbo.EReceipt_Logs_Submitted_Bulk @Results dbo.EReceiptSubmitResult READONLY
AS
BEGIN
    SET NOCOUNT ON; SET XACT_ABORT ON;
    BEGIN TRAN;
    UPDATE l SET SubmitStatus = CASE WHEN ISNULL(r.Error,'') <> '' THEN 3 ELSE 2 END,
                 ETAUUID = r.ETAUUID, ETAQRCode = r.ETAQRCode, Error = ISNULL(r.Error,''), ETAResponsePayload = r.ETAResponsePayload
    FROM dbo.EReceipt_Logs l JOIN @Results r ON r.LogID = l.LogID;

    UPDATE b SET ETAUUID = r.ETAUUID, ETAQRCode = r.ETAQRCode
    FROM dbo.EReceipt_Basic b JOIN @Results r ON r.EReceiptID = b.EReceiptID;
    COMMIT;
END
GO

-- 7.6 One-off recovery of stranded rows (REVIEW FIRST – do not run while a worker is active).
--     Billing currently has 9,917 such rows.
-- UPDATE dbo.EReceipt_Logs_Billing SET IsSendTosubmit = 0
-- WHERE IsSendTosubmit = 1 AND SubmitStatus = 1 AND EReceiptSource = 2;
```

Notes: filtered indexes are only used when the query predicate matches the filter exactly (the proc `WHERE` above is written to match); parameterized filtered-index columns are not an issue here because every filtered predicate is a literal. Validate with `SET STATISTICS IO/TIME` and an actual plan on a production-sized copy. Add **retry/ordering** semantics to the bulk proc if the same LogID may be written twice.

## 8. What to measure next (before and after the change)

1. ETA request latency distribution (p50/p95/p99) and the rate-limit headers (`X-Rate-Limit-Remaining/Reset`) for single vs batched requests – the single most important unknown.
2. Receipts/s over a 10-minute run with `limit` = 500: current code vs batched pipeline; also CPU on the UI thread (Avalonia dispatcher) and GC count.
3. Proc runtimes on the real server (`sys.dm_exec_procedure_stats`) for the two fetch and two submitted procs; Query Store if enabled.
4. After 7.1–7.3: re-check `sys.dm_db_index_usage_stats` and missing-index DMVs under load.

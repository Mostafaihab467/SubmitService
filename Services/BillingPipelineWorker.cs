using Avalonia.Threading;
using SubmitServ.Repository;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace SubmitServ.Services
{
    public enum WorkerChangeReason
    {
        Manual,
        Scheduled,
        Shutdown
    }

    /// <summary>Immutable copy of a worker's counters (what the stats panel shows).</summary>
    public sealed class StatsSnapshot
    {
        public int Total { get; set; }
        public int Accepted { get; set; }
        public int Rejected { get; set; }
        public int Failed { get; set; }
        public double Rate { get; set; }
    }

    /// <summary>
    /// Submit worker of one receipt source (Billing or WinCash) as a continuous pipeline:
    ///
    ///   claim (small chunks) --> [queue] --> N submitters --> [results] --> bulk writer
    ///
    ///  * Claim: only a few seconds of work at a time (never more than the "limit" of the main window), only when the
    ///    queue is running low, and idles only when there is no pending work.
    ///  * Submitters (<c>BillingConcurrency</c>): each takes up to <c>BillingBatchSize</c> rows, prepares them
    ///    (single JSON parse, UUID regeneration only when needed), splits by size (&lt;= ~1.4 MB, &lt;= 500 receipts),
    ///    POSTs ONE request per batch with retry/backoff, and maps accepted/rejected documents back per receipt.
    ///    A request rejected as a whole is bisected so one bad receipt cannot fail its neighbours.
    ///  * Writer: one batched EF transaction per flush (200 results / 250 ms), row by row if that fails.
    ///    If the DB is unreachable the results are spilled to a local file and replayed
    ///    at the next Start - an ETA response is never discarded.
    ///  * Stop = graceful drain: no new claims, requests already sent finish and their results are written, claimed rows
    ///    that were never sent are released (IsSendTosubmit = 0). Rows claimed by a crashed run stay claimed.
    /// All CPU/JSON/HTTP/DB work runs on thread-pool threads; the UI is updated at most every 500 ms.
    /// </summary>
    public sealed class BillingPipelineWorker
    {
        private const int IdlePollMs = 1000;
        private const int FlushCount = 200;
        private const int FlushMs = 250;
        private const int FillMs = 300;               // how long a submitter waits for a full batch
        private const int MaxBodyBytes = 1_400_000;   // ETA limit is 1.5 MB per submission
        private const int MaxReceiptsPerRequest = 500; // ETA limit

        private readonly BillingBatchRepository _repo;
        private readonly bool _isBilling;
        private bool _dbAlertRaised;

        // run state
        private CancellationTokenSource _stopCts = new CancellationTokenSource();
        private int _activeRuns;
        private readonly ConcurrentDictionary<long, BillingClaimedRow> _unsent = new ConcurrentDictionary<long, BillingClaimedRow>();
        private int _queued;
        private int _inFlight;
        private long _lastAnswerTicks;        // last time ETA answered (or the first request of a wait was sent)
        private int _claimedTotal;
        private long _penaltyUntilTicks;       // after an exhausted retry loop: stop claiming for a while
        private int _unwritten;

        // stats (db baseline + session)
        private int _dbAccepted, _dbFailed, _dbTotal;
        private int _baseAccepted, _baseFailed;     // session counters already contained in the last DB read
        private int _statsRefreshing;
        private bool _statsErrorLogged;
        private int _sessionSubmitted, _sessionAccepted, _sessionRejected, _sessionFailed;
        private DateTime _sessionStart = DateTime.Now;
        private readonly object _statsLock = new object();

        public string Name { get; }
        /// <summary>Job filter (null = all jobs). Set it only while the worker is idle.</summary>
        public long? JobId
        {
            get => _repo.JobId;
            set => _repo.JobId = value;
        }
        private string JobText => JobId.HasValue ? $"JobID {JobId}" : "all jobs";
        public bool IsRunning { get; private set; }
        public bool IsBatchActive => Volatile.Read(ref _activeRuns) > 0;
        public WorkerLog LogTarget { get; set; }
        /// <summary>Completes when the current/last run has fully drained (used on application close).</summary>
        public Task DrainTask { get; private set; } = Task.CompletedTask;

        public event Action<BillingPipelineWorker, StatsSnapshot> StatsChanged;
        public event Action<BillingPipelineWorker, bool, WorkerChangeReason, string> StateChanged;

        public BillingPipelineWorker(string name, ReceiptSourceConfig source)
        {
            Name = name;
            _isBilling = source == ReceiptSourceConfig.Billing;
            _repo = new BillingBatchRepository(source);
        }

        private int Concurrency => Math.Max(1, Math.Min(64, _isBilling ? AppSettings.BillingConcurrency : AppSettings.WinCashConcurrency));
        /// <summary>Receipts per request.</summary>
        private int BatchSize => Math.Max(1, Math.Min(MaxReceiptsPerRequest,
            _isBilling ? AppSettings.BillingBatchSize : AppSettings.WinCashBatchSize));

        /// <summary>When true a mail is sent whenever this worker starts or stops.</summary>
        public bool SendEmailAlerts { get; set; }
        /// <summary>The most recent alert e-mail send (so the app can wait briefly for it on shutdown).</summary>
        public Task PendingAlert { get; private set; } = Task.CompletedTask;
        /// <summary>Raised once per run when results cannot be written (title, message, disk full).</summary>
        public event Action<string, string, bool> DbWriteFailed;

        private void OnStateChanged(bool started, WorkerChangeReason reason, string detail)
        {
            try { StateChanged?.Invoke(this, started, reason, detail); }
            catch (Exception ex) { Console.WriteLine($"[{Name}] StateChanged handler error: {ex.Message}"); }

            if (SendEmailAlerts)
            {
                var snap = GetSnapshot();
                // Fire-and-forget; SendWorkerAlertAsync never throws (failures go to the UI log).
                PendingAlert = EmailAlertService.SendWorkerAlertAsync(Name, started, detail, snap.Accepted, snap.Failed, snap.Total, msg => LogEvent(msg));
            }
        }

        private void RaiseDbAlert(Exception ex, string detail)
        {
            if (_dbAlertRaised) return;
            _dbAlertRaised = true;

            bool full = EreciptsRepository.IsOutOfSpace(ex);
            string title = full ? "Database is FULL - cannot write" : "Cannot write to the database";
            string message = (full ? "SQL Server has no free space (data file, log file or disk is full)." : "Results could not be saved.")
                             + $"\n\nDatabase: {EreciptsRepository.TargetDescription()}\n{detail}\n\n{ex?.GetBaseException().Message}"
                             + (full ? $"\n\n{Name} is being stopped. Free space, then start it again." : "");
            DbWriteFailed?.Invoke(title, message, full);
        }

        // ------------------------------------------------------------------ logging / stats

        public void Log(string text, bool replace = false) => LogTarget?.Cycle(text, replace);
        public void LogEvent(string text) => LogTarget?.Event(text);

        public StatsSnapshot GetSnapshot()
        {
            int accepted, failed, rejected, submitted;
            DateTime start;
            lock (_statsLock)
            {
                accepted = _dbAccepted + (_sessionAccepted - _baseAccepted);
                failed = _dbFailed + (_sessionFailed - _baseFailed);
                rejected = _sessionRejected;
                submitted = _sessionSubmitted;
                start = _sessionStart;
            }
            double elapsed = (DateTime.Now - start).TotalSeconds;
            return new StatsSnapshot
            {
                Accepted = accepted,
                Failed = failed,
                Total = Math.Max(_dbTotal, accepted + failed),   // all rows of the source, not only the processed ones
                Rejected = rejected,
                Rate = elapsed > 0 ? submitted / elapsed : 0
            };
        }

        private void PushStats()
        {
            var snap = GetSnapshot();
            Dispatcher.UIThread.Post(() => StatsChanged?.Invoke(this, snap));
        }

        /// <summary>Reads the DB baseline (one cheap read-only query). Never blocks Start; keeps old values on error.</summary>
        public async Task RefreshDbCountsAsync()
        {
            if (Interlocked.Exchange(ref _statsRefreshing, 1) == 1) return;   // one refresh at a time
            try
            {
                int sessAccAtStart, sessFailAtStart;
                lock (_statsLock) { sessAccAtStart = _sessionAccepted; sessFailAtStart = _sessionFailed; }

                var stats = await _repo.GetStatsAsync().ConfigureAwait(false);
                if (stats != null)
                {
                    lock (_statsLock)
                    {
                        _dbAccepted = stats.Accepted;
                        _dbFailed = stats.Failed;
                        _dbTotal = stats.Total;
                        // results counted before the query started are already in the DB numbers
                        _baseAccepted = sessAccAtStart;
                        _baseFailed = sessFailAtStart;
                    }
                    _statsErrorLogged = false;
                }
                else if (!_statsErrorLogged)
                {
                    _statsErrorLogged = true;
                    LogEvent($"Could not read the {Name} statistics from the DB (keeping previous values).");
                }
            }
            finally { Interlocked.Exchange(ref _statsRefreshing, 0); }
            PushStats();
        }

        private void ResetSession()
        {
            lock (_statsLock)
            {
                _sessionSubmitted = _sessionAccepted = _sessionRejected = _sessionFailed = 0;
                _baseAccepted = _baseFailed = 0;
                _sessionStart = DateTime.Now;
            }
            PushStats();
        }

        private void CountResults(IEnumerable<BillingResult> results)
        {
            lock (_statsLock)
            {
                foreach (var r in results)
                {
                    _sessionSubmitted++;
                    if (r.Outcome == BillingOutcome.Accepted) _sessionAccepted++;
                    else if (r.Outcome == BillingOutcome.Rejected) _sessionRejected++;
                    else _sessionFailed++;
                }
            }
        }

        // ------------------------------------------------------------------ start / stop

        public async Task StartAsync(WorkerChangeReason reason, string detail)
        {
            if (IsRunning) return;
            IsRunning = true;

            // A previous run may still be draining after Stop: wait for it.
            try { await DrainTask.ConfigureAwait(true); } catch { }
            if (!IsRunning) return; // stopped again while waiting

            try
            {
                var cts = new CancellationTokenSource();
                _stopCts = cts;
                ResetSession();

                // DB baseline in the background: Start never waits for the COUNT query.
                _ = Task.Run(RefreshDbCountsAsync);

                var run = Task.Run(() => RunAsync(oneShot: false, oneShotCount: 0, cts: cts));
                DrainTask = run;
            }
            catch (Exception ex)
            {
                IsRunning = false;
                LogEvent($"{Name} could not start - {ex.GetType().Name}: {ex.Message}");
                return;
            }

            LogEvent($"{Name} worker STARTED ({detail}), {JobText}. limit={ParseLimit()}, receipts per ETA request={BatchSize}, concurrency={Concurrency}.");
            OnStateChanged(true, reason, detail);
        }

        /// <summary>Graceful stop: no new claims; in-flight requests finish and are written; unsent rows are released.</summary>
        public void Stop(WorkerChangeReason reason, string detail)
        {
            if (!IsRunning) return;
            IsRunning = false;
            try { _stopCts.Cancel(); } catch { }
            LogEvent($"{Name} worker STOPPED ({detail}) - draining in-flight requests (results will be written), releasing unsent rows...");
            OnStateChanged(false, reason, detail);
        }

        /// <summary>Cancels a One Batch run (same graceful drain).</summary>
        public void CancelBatch()
        {
            if (!IsBatchActive) return;
            try { _stopCts.Cancel(); } catch { }
            LogEvent($"{Name}: cancellation requested - draining in-flight requests...");
        }

        /// <summary>Claims <c>limit</c> rows once and processes them through the same pipeline (the "One Batch" button).</summary>
        public async Task RunOneBatchAsync()
        {
            if (IsRunning || IsBatchActive)
            {
                Log($"\n[!] {Name}: a run is already active - stop the worker / wait for it before running one batch.");
                return;
            }
            var cts = new CancellationTokenSource();
            _stopCts = cts;
            ResetSession();
            _ = Task.Run(RefreshDbCountsAsync);

            int limit = ParseLimit();
            Log($"One Batch Started: {DateTimeOffset.Now} (up to {limit} rows, {JobText})", replace: true);
            var run = Task.Run(() => RunAsync(oneShot: true, oneShotCount: limit, cts: cts));
            DrainTask = run;
            await run.ConfigureAwait(true);
        }

        /// <summary>The "limit" setting as an int (the old Int16 conversion overflowed above 32,767).</summary>
        private static int ParseLimit()
        {
            return Helpers.SettingsManager.ParseClamped(AppSettings.StatusLimit, 10, 1, 100000);
        }

        // ------------------------------------------------------------------ the pipeline

        private async Task RunAsync(bool oneShot, int oneShotCount, CancellationTokenSource cts)
        {
            Interlocked.Increment(ref _activeRuns);
            var stop = cts.Token;
            Volatile.Write(ref _penaltyUntilTicks, 0);
            Interlocked.Exchange(ref _claimedTotal, 0);
            Interlocked.Exchange(ref _queued, 0);
            Interlocked.Exchange(ref _inFlight, 0);
            _unsent.Clear();

            int concurrency = Concurrency;
            int batchSize = BatchSize;
            _dbAlertRaised = false;
            // Keep one batch per submitter ready, never more than the "limit" per claim: rows that are claimed
            // earlier only sit there (and are stranded if the app is killed).
            int lowWater = batchSize * concurrency;
            int chunk = Math.Min(ParseLimit(), lowWater);

            var queue = Channel.CreateUnbounded<BillingClaimedRow>(new UnboundedChannelOptions { SingleWriter = true });
            var results = Channel.CreateUnbounded<List<BillingResult>>(new UnboundedChannelOptions { SingleReader = true });

            bool pipelineFailed = false;
            using (var progressCts = new CancellationTokenSource())
            {
                var progress = ProgressLoopAsync(progressCts.Token);
                try
                {
                    await RecoverAsync().ConfigureAwait(false);

                    var fetcher = FetchLoopAsync(queue.Writer, oneShot, oneShotCount, chunk, lowWater, stop);
                    var writer = WriteLoopAsync(results.Reader);
                    var submitters = Enumerable.Range(0, concurrency)
                        .Select(_ => SubmitLoopAsync(queue.Reader, results.Writer, batchSize, stop))
                        .ToArray();

                    await fetcher.ConfigureAwait(false);          // ends on stop / one-shot done
                    await Task.WhenAll(submitters).ConfigureAwait(false);
                    results.Writer.TryComplete();
                    await writer.ConfigureAwait(false);

                    await ReleaseUnsentAsync(queue.Reader).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    pipelineFailed = true;
                    var root = ex is TypeInitializationException && ex.InnerException != null ? ex.InnerException : ex;
                    LogEvent($"{Name} pipeline error - {root.GetType().Name}: {root.Message}. Unsent claimed rows are being released.");
                    stopLocal(cts);
                    try { await ReleaseUnsentAsync(queue.Reader).ConfigureAwait(false); } catch { }
                }
                finally
                {
                    progressCts.Cancel();
                    try { await progress.ConfigureAwait(false); } catch { }
                    PushStats();
                    _ = Task.Run(RefreshDbCountsAsync);   // final DB numbers (Total / Success / Failed)
                    var snap = GetSnapshot();
                    Log($"{Name} idle at {DateTimeOffset.Now:HH:mm:ss}. Session: OK {snap.Accepted - _dbAccepted}, rejected {snap.Rejected}, failed {snap.Failed - _dbFailed}.", replace: true);
                    Interlocked.Decrement(ref _activeRuns);
                }
            }

            // A fatal pipeline error must not leave the UI saying "Running" while nothing runs.
            if (pipelineFailed && !oneShot && IsRunning)
            {
                IsRunning = false;
                Dispatcher.UIThread.Post(() =>
                {
                    OnStateChanged(false, WorkerChangeReason.Manual, "pipeline error - see the log, then Start again");
                });
            }
        }

        private static void stopLocal(CancellationTokenSource cts)
        {
            try { cts.Cancel(); } catch { }   // make the other pipeline stages end after a fatal error
        }

        /// <summary>At the start of every run: replay results that could not be written.</summary>
        private async Task RecoverAsync()
        {
            var spilled = _repo.TakeSpilled();
            if (spilled.Count > 0)
            {
                LogEvent($"Replaying {spilled.Count} result(s) saved locally from an earlier DB failure...");
                var failed = await WriteWithRetryAsync(spilled).ConfigureAwait(false);
                if (failed.Count > 0) { _repo.Spill(failed); LogEvent($"{failed.Count} result(s) still could not be written; kept in {_repo.SpillFilePath}."); }
            }
        }

        // ---- stage 1: claim

        private async Task FetchLoopAsync(ChannelWriter<BillingClaimedRow> writer, bool oneShot, int oneShotCount, int chunk, int lowWater, CancellationToken stop)
        {
            // The event log says where rows come from and why there are none: once per run and again after work ran out.
            bool reportClaim = true, reportEmpty = true;
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    long penalty = Volatile.Read(ref _penaltyUntilTicks);
                    if (penalty > DateTime.UtcNow.Ticks)
                    {
                        await DelayAsync(500, stop).ConfigureAwait(false);
                        continue;
                    }

                    if (!oneShot && Volatile.Read(ref _queued) >= lowWater)
                    {
                        await DelayAsync(25, stop).ConfigureAwait(false);   // queue is full enough
                        continue;
                    }

                    List<BillingClaimedRow> rows;
                    var claimTime = System.Diagnostics.Stopwatch.StartNew();
                    try
                    {
                        rows = await _repo.ClaimAsync(oneShot ? oneShotCount : chunk, stop).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (stop.IsCancellationRequested)
                    {
                        LogEvent($"Stopped while still claiming rows ({claimTime.Elapsed.TotalSeconds:F1} s, {EreciptsRepository.TargetDescription()}); nothing was claimed. [{ex.GetType().Name}]");
                        break;
                    }
                    catch (Exception ex)
                    {
                        LogEvent($"Claim failed on {EreciptsRepository.TargetDescription()}: {ex.GetBaseException().Message}. Retrying in 5 s.");
                        if (EreciptsRepository.IsOutOfSpace(ex)) RaiseDbAlert(ex, "Nothing was claimed.");
                        if (oneShot) break;
                        await DelayAsync(5000, stop).ConfigureAwait(false);
                        continue;
                    }

                    if (rows.Count == 0)
                    {
                        if (reportEmpty)
                        {
                            reportEmpty = false;
                            reportClaim = true;
                            int done = Volatile.Read(ref _claimedTotal);
                            if (done == 0) await ReportNothingToClaimAsync().ConfigureAwait(false);
                            else LogEvent($"No more pending receipts ({done} claimed in this run).");
                        }
                        if (oneShot)
                        {
                            Log($"No data to process at {DateTimeOffset.Now}", replace: true);
                            break;
                        }
                        await DelayAsync(IdlePollMs, stop).ConfigureAwait(false); // only idle when nothing is pending
                        continue;
                    }

                    if (reportClaim)
                    {
                        reportClaim = false;
                        reportEmpty = true;
                        LogEvent($"Claimed {rows.Count} receipt(s) in {claimTime.Elapsed.TotalSeconds:F1} s from {EreciptsRepository.TargetDescription()}.");
                    }

                    foreach (var row in rows)
                    {
                        _unsent[row.LogID] = row;
                        Interlocked.Increment(ref _queued);
                        writer.TryWrite(row);
                    }
                    Interlocked.Add(ref _claimedTotal, rows.Count);

                    if (oneShot) break;
                }
            }
            finally
            {
                writer.TryComplete();
            }
        }

        private async Task ReportNothingToClaimAsync()
        {
            var text = $"No receipts to claim on {EreciptsRepository.TargetDescription()}, {JobText}";
            try { LogEvent($"{text}: {await _repo.DescribePendingAsync().ConfigureAwait(false)}."); }
            catch (Exception ex) { LogEvent($"{text} (could not count the rows: {ex.GetBaseException().Message})."); }
        }

        private static async Task DelayAsync(int ms, CancellationToken ct)
        {
            try { await Task.Delay(ms, ct).ConfigureAwait(false); } catch (OperationCanceledException) { }
        }

        // ---- stage 2: submit

        private async Task SubmitLoopAsync(ChannelReader<BillingClaimedRow> reader, ChannelWriter<List<BillingResult>> resultWriter, int batchSize, CancellationToken stop)
        {
            while (true)
            {
                var taken = new List<BillingClaimedRow>(batchSize);
                var handled = new HashSet<long>();   // LogIDs that already have a result queued or were released
                try
                {
                    if (stop.IsCancellationRequested) break;
                    if (!await reader.WaitToReadAsync(stop).ConfigureAwait(false)) break; // completed & empty
                    // Claims can be small ("limit"): wait a moment for a full batch instead of sending many small requests.
                    var fill = System.Diagnostics.Stopwatch.StartNew();
                    while (true)
                    {
                        while (taken.Count < batchSize && reader.TryRead(out var row)) taken.Add(row);
                        if (taken.Count >= batchSize || reader.Completion.IsCompleted || fill.ElapsedMilliseconds >= FillMs) break;
                        await Task.Delay(20, stop).ConfigureAwait(false);   // stopped here: the rows are still in _unsent
                    }
                }
                catch (OperationCanceledException) { break; }
                if (taken.Count == 0) continue;

                foreach (var r in taken)
                {
                    _unsent.TryRemove(r.LogID, out _);   // from here on the row is "sent": it will be written, never released
                    Interlocked.Decrement(ref _queued);
                }

                try
                {
                    await ProcessTakenAsync(taken, resultWriter, handled).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // An INTERNAL error (not an answer from ETA about a receipt): never mark the receipts as failed
                    // (SubmitStatus 3 is final). Give every unresolved row back to pending, pause claiming and say why.
                    var unresolved = taken.Where(r => !handled.Contains(r.LogID)).Select(r => r.LogID).ToList();
                    var root = ex is TypeInitializationException && ex.InnerException != null ? ex.InnerException : ex;
                    LogEvent($"Internal error while processing a batch - {root.GetType().Name}: {root.Message}. " +
                             $"{unresolved.Count} receipt(s) were NOT marked failed; they are released back to pending and claiming pauses for 30 s.");
                    Volatile.Write(ref _penaltyUntilTicks, DateTime.UtcNow.AddSeconds(30).Ticks);
                    await ReleaseIdsAsync(unresolved).ConfigureAwait(false);
                }
            }
        }

        private async Task ProcessTakenAsync(List<BillingClaimedRow> taken, ChannelWriter<List<BillingResult>> resultWriter, HashSet<long> handled)
        {
            // 1) prepare (parse once, regenerate UUID only when needed)
            var prepared = new List<PreparedReceipt>(taken.Count);
            var immediate = new List<BillingResult>();
            var held = new List<PreparedReceipt>();
            foreach (var row in taken)
            {
                var p = await BillingReceiptPreparer.PrepareAsync(row).ConfigureAwait(false);
                if (p.HoldNote != null) held.Add(p);
                else if (p.PrepareError != null) immediate.Add(BillingReceiptPreparer.FailedResult(row, p.PrepareError));
                else prepared.Add(p);
            }
            foreach (var sameNote in held.GroupBy(p => p.HoldNote))
            {
                await _repo.HoldAsync(sameNote.Select(p => p.Row.LogID).ToList(), sameNote.Key).ConfigureAwait(false);
                foreach (var p in sameNote) handled.Add(p.Row.LogID);
                LogEvent($"{sameNote.Count()} receipt(s) NOT sent - {sameNote.Key}. LogID: {string.Join(", ", sameNote.Take(20).Select(p => p.Row.LogID))}{(sameNote.Count() > 20 ? ", ..." : "")}");
            }

            // A new date/UUID is stored before sending. If this fails, the catch in SubmitLoopAsync releases the rows.
            var rebuilt = prepared.Where(p => p.NewPayload != null).Select(p => (p.Row.LogID, p.NewPayload)).ToList();
            if (rebuilt.Count > 0) await _repo.SavePayloadsAsync(rebuilt).ConfigureAwait(false);

            await KeepAcceptanceAsync(immediate, taken, handled).ConfigureAwait(false);
            if (immediate.Count > 0)
            {
                CountResults(immediate);
                resultWriter.TryWrite(immediate);
                foreach (var r in immediate)
                {
                    handled.Add(r.LogID);
                    LogEvent($"LogID {r.LogID} marked FAILED, not sent: {r.Error}");
                }
            }

            // 2) split by receipt count and size
            var requests = new List<List<PreparedReceipt>>();
            var current = new List<PreparedReceipt>();
            long bytes = 0;
            foreach (var p in prepared)
            {
                if (p.Solo)
                {
                    if (current.Count > 0) { requests.Add(current); current = new List<PreparedReceipt>(); bytes = 0; }
                    requests.Add(new List<PreparedReceipt> { p });
                    continue;
                }
                if (current.Count > 0 && (current.Count >= MaxReceiptsPerRequest || bytes + p.ByteCount + 1 > MaxBodyBytes))
                {
                    requests.Add(current); current = new List<PreparedReceipt>(); bytes = 0;
                }
                current.Add(p);
                bytes += p.ByteCount + 1;
            }
            if (current.Count > 0) requests.Add(current);

            // 3) one request per group
            foreach (var group in requests)
            {
                var toRelease = new List<PreparedReceipt>();
                // Noted in the DB before the POST, so even a crash cannot lead to a second UUID. If this fails nothing is sent.
                await _repo.MarkSentAsync(group.Select(p => p.Row.LogID).ToList()).ConfigureAwait(false);
                var res = await SubmitGroupAsync(group, toRelease).ConfigureAwait(false);
                await KeepAcceptanceAsync(res, taken, handled).ConfigureAwait(false);
                if (res.Count > 0)
                {
                    CountResults(res);
                    resultWriter.TryWrite(res);
                    foreach (var r in res) handled.Add(r.LogID);
                }
                if (toRelease.Count > 0)
                {
                    await ReleaseAfterTransientAsync(toRelease).ConfigureAwait(false);
                    foreach (var p in toRelease) handled.Add(p.Row.LogID);
                }
            }
        }

        /// <summary>
        /// A refused resend of a receipt ETA accepted before is held, not written as failed: that would erase the saved
        /// acceptance, and after the next reset the receipt would get a new UUID.
        /// </summary>
        private async Task KeepAcceptanceAsync(List<BillingResult> results, List<BillingClaimedRow> taken, HashSet<long> handled)
        {
            if (results.All(r => r.Outcome == BillingOutcome.Accepted)) return;
            var before = taken.Where(r => r.AcceptedBefore).Select(r => r.LogID).ToHashSet();
            var keep = results.Where(r => r.Outcome != BillingOutcome.Accepted && before.Contains(r.LogID)).ToList();
            if (keep.Count == 0) return;

            var ids = keep.Select(r => r.LogID).ToList();
            await _repo.HoldAsync(ids, PendingNote.HeldAccepted).ConfigureAwait(false);
            foreach (var r in keep) { results.Remove(r); handled.Add(r.LogID); }
            LogEvent($"{keep.Count} receipt(s) accepted before were refused now ({keep[0].Error}); {PendingNote.HeldAccepted}. LogID: {string.Join(", ", ids.Take(20))}{(ids.Count > 20 ? ", ..." : "")}");
        }

        /// <summary>Submits one group; bisects it when ETA refuses the whole request; collects rows to release on transient failure.</summary>
        private async Task<List<BillingResult>> SubmitGroupAsync(List<PreparedReceipt> group, List<PreparedReceipt> toRelease)
        {
            string body = BillingReceiptPreparer.BuildBody(group);
            if (Interlocked.Increment(ref _inFlight) == 1) Volatile.Write(ref _lastAnswerTicks, DateTime.UtcNow.Ticks);
            EtaSubmitOutcome outcome;
            try
            {
                Func<bool> stopping = () => _stopCts.IsCancellationRequested;
                outcome = await BillingEtaClient.Instance.SubmitAsync(body, stopping, msg => LogEvent(msg)).ConfigureAwait(false);
            }
            finally
            {
                Volatile.Write(ref _lastAnswerTicks, DateTime.UtcNow.Ticks);
                Interlocked.Decrement(ref _inFlight);
            }

            if (outcome.MaybeReceived) foreach (var p in group) p.MaybeReceived = true;

            switch (outcome.Kind)
            {
                case EtaOutcomeKind.Ok:
                {
                    var unmatched = new List<PreparedReceipt>();
                    var mapped = BillingReceiptPreparer.MapResponse(group, outcome.Result, unmatched);
                    if (unmatched.Count > 0)
                    {
                        // ETA judged only some receipts of this request (typically it rejects the invalid ones and does not
                        // process the rest). Receipts without an answer were NOT rejected - send them again, smaller, instead
                        // of marking them failed. Every retry group is strictly smaller than its parent, so this terminates.
                        LogEvent($"ETA gave no verdict for {unmatched.Count} of {group.Count} receipt(s) in one request (other receipts of that request were rejected); resubmitting them separately.");
                        if (unmatched.Count == group.Count)
                        {
                            int half = group.Count / 2;
                            mapped.AddRange(await SubmitGroupAsync(group.GetRange(0, half), toRelease).ConfigureAwait(false));
                            mapped.AddRange(await SubmitGroupAsync(group.GetRange(half, group.Count - half), toRelease).ConfigureAwait(false));
                        }
                        else
                        {
                            mapped.AddRange(await SubmitGroupAsync(unmatched, toRelease).ConfigureAwait(false));
                        }
                    }
                    return mapped;
                }

                case EtaOutcomeKind.NotSent:
                    toRelease.AddRange(group);   // stopped before the POST
                    return new List<BillingResult>();

                case EtaOutcomeKind.Transient:
                    // Not recorded as failed: give the rows back and pause claiming for 30 s.
                    Volatile.Write(ref _penaltyUntilTicks, DateTime.UtcNow.AddSeconds(30).Ticks);
                    LogEvent($"ETA unavailable ({outcome.Error}); {group.Count} receipt(s) will be retried later.");
                    toRelease.AddRange(group);
                    return new List<BillingResult>();

                default: // Permanent
                    if (group.Count > 1 && !group[0].Solo)
                    {
                        int half = group.Count / 2;
                        LogEvent($"ETA refused a request of {group.Count} receipts ({outcome.Error}); splitting to isolate the bad receipt(s).");
                        var left = await SubmitGroupAsync(group.GetRange(0, half), toRelease).ConfigureAwait(false);
                        var right = await SubmitGroupAsync(group.GetRange(half, group.Count - half), toRelease).ConfigureAwait(false);
                        left.AddRange(right);
                        return left;
                    }
                    return group.Select(p => BillingReceiptPreparer.FailedResult(p.Row, outcome.Error)).ToList();
            }
        }

        private async Task ReleaseAfterTransientAsync(List<PreparedReceipt> items)
        {
            var notReceived = items.Where(i => !i.MaybeReceived).Select(i => i.Row.LogID).ToList();
            if (notReceived.Count > 0)
            {
                // If this fails the note stays: the receipt keeps its UUID, which is the safe side.
                try { await _repo.ClearSentAsync(notReceived).ConfigureAwait(false); }
                catch (Exception ex) { LogEvent("Could not clear the 'sent' note: " + ex.Message); }
            }
            await ReleaseIdsAsync(items.Select(i => i.Row.LogID).ToList()).ConfigureAwait(false);
        }

        private async Task ReleaseIdsAsync(List<long> ids)
        {
            if (ids.Count == 0) return;
            try
            {
                int n = await _repo.ReleaseAsync(ids).ConfigureAwait(false);
                LogEvent($"Released {n} receipt(s) back to pending.");
            }
            catch (Exception ex) { LogEvent("Release failed: " + ex.Message); }
        }

        // ---- stage 3: bulk write-back

        private async Task WriteLoopAsync(ChannelReader<List<BillingResult>> reader)
        {
            var buffer = new List<BillingResult>(FlushCount);
            var lastFlush = DateTime.UtcNow;
            while (true)
            {
                bool more;
                using (var wait = new CancellationTokenSource(FlushMs))
                {
                    try { more = await reader.WaitToReadAsync(wait.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { more = true; /* flush interval elapsed */ }
                }

                while (reader.TryRead(out var list)) buffer.AddRange(list);

                bool due = buffer.Count >= FlushCount || (DateTime.UtcNow - lastFlush).TotalMilliseconds >= FlushMs;
                if (buffer.Count > 0 && (due || !more))
                {
                    var failed = await WriteWithRetryAsync(buffer).ConfigureAwait(false);
                    if (failed.Count > 0)
                    {
                        _repo.Spill(failed);
                        Interlocked.Add(ref _unwritten, failed.Count);
                        LogEvent($"DB write failed for {failed.Count} result(s) - saved to {_repo.SpillFilePath} and will be replayed at the next Start.");
                        RaiseDbAlert(_repo.LastWriteError, $"{failed.Count} result(s) were sent to ETA but are not saved in the database (kept in {_repo.SpillFilePath}).");
                    }
                    buffer = new List<BillingResult>(FlushCount);
                    lastFlush = DateTime.UtcNow;
                }
                if (!more) break; // channel completed and drained
            }
        }

        private async Task<List<BillingResult>> WriteWithRetryAsync(IList<BillingResult> results)
        {
            IList<BillingResult> pending = results;
            for (int attempt = 1; attempt <= 3 && pending.Count > 0; attempt++)
            {
                try
                {
                    var failed = await _repo.WriteBackAsync(pending).ConfigureAwait(false);
                    pending = failed;
                }
                catch (Exception ex)
                {
                    LogEvent($"DB write attempt {attempt}/3 failed: {ex.Message}");
                }
                if (pending.Count > 0 && attempt < 3) await Task.Delay(500 * attempt).ConfigureAwait(false);
            }
            return pending.ToList();
        }

        // ---- cleanup

        /// <summary>Rows that were claimed but never sent (stop requested) go back to pending.</summary>
        private async Task ReleaseUnsentAsync(ChannelReader<BillingClaimedRow> reader)
        {
            while (reader.TryRead(out _)) { }
            var ids = _unsent.Keys.ToList();
            _unsent.Clear();
            Interlocked.Exchange(ref _queued, 0);
            if (ids.Count == 0) return;

            int n = await _repo.ReleaseAsync(ids).ConfigureAwait(false);
            LogEvent($"Drain complete: released {n} unsent claimed row(s).");
        }

        // ---- UI progress (throttled)

        private int _progressTicks;

        /// <summary>Shows that the run is alive while ETA has not answered (nothing else on the line changes then).</summary>
        private string WaitingText()
        {
            if (Volatile.Read(ref _inFlight) == 0) return "";
            var seconds = TimeSpan.FromTicks(DateTime.UtcNow.Ticks - Volatile.Read(ref _lastAnswerTicks)).TotalSeconds;
            return seconds < 5 ? "" : $" (no answer from ETA for {seconds:F0} s)";
        }

        private async Task ProgressLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try { await Task.Delay(500, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
                PushStats();
                if (++_progressTicks % 20 == 0) _ = Task.Run(RefreshDbCountsAsync);   // re-read the DB totals about every 10 s
                var s = GetSnapshot();
                Log($"{Name} pipeline | claimed {Volatile.Read(ref _claimedTotal)} | queued {Volatile.Read(ref _queued)} | requests in flight {Volatile.Read(ref _inFlight)}{WaitingText()} | " +
                    $"OK {s.Accepted - _dbAccepted} / rejected {s.Rejected} / failed {s.Failed - _dbFailed} | {s.Rate:F1} receipts/s" +
                    (Volatile.Read(ref _penaltyUntilTicks) > DateTime.UtcNow.Ticks ? " | ETA unavailable - paused" : ""), replace: true);
            }
        }
    }
}

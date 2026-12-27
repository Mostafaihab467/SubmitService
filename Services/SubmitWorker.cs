using Avalonia.Threading;
using Newtonsoft.Json;
using SubmitServ.Models;
using SubmitServ.Repository;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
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
    /// One independent submit worker (timer + batch processing + stats) for a single receipt source.
    /// Several instances can run side by side (Billing and EReceipt_Logs); each one has its own
    /// repository, timer, cancellation token, counters and log, so stopping one never affects the other.
    /// Must be created and driven from the UI thread.
    /// </summary>
    public sealed class SubmitWorker
    {
        private readonly EreciptsRepository _repository;
        private readonly DispatcherTimer _timer;

        private CancellationTokenSource _cts;
        private readonly object _ctsLock = new object();
        private int _activeCycles;              // batches currently in flight (cycle or one-batch)

        private int _dbAccepted;
        private int _dbFailed;
        private int _dbTotal;
        private readonly object _dbStatsLock = new object();

        private int _sessionSubmitted;
        private int _sessionAccepted;
        private int _sessionRejected;
        private int _sessionFailed;
        private DateTime _sessionStartTime = DateTime.Now;
        private readonly object _statsLock = new object();

        public string Name { get; }
        public ReceiptSourceConfig Source { get; }

        /// <summary>Job filter (null = all jobs). Set it only while the worker is idle.</summary>
        public long? JobId
        {
            get => _repository.JobId;
            set => _repository.JobId = value;
        }

        private string JobText => JobId.HasValue ? $"JobID {JobId}" : "all jobs";

        /// <summary>True between Start and Stop (the cycle timer is armed).</summary>
        public bool IsRunning { get; private set; }

        /// <summary>When true a mail is sent whenever this worker starts or stops.</summary>
        public bool SendEmailAlerts { get; set; }

        /// <summary>The most recent alert e-mail send (so the app can wait briefly for it on shutdown).</summary>
        public Task PendingAlert { get; private set; } = Task.CompletedTask;

        /// <summary>The UI log this worker writes to (set by the window).</summary>
        public WorkerLog LogTarget { get; set; }

        /// <summary>Raised once per batch when the database cannot be written (title, message, disk full).</summary>
        public event Action<string, string, bool> DbWriteFailed;
        private bool _dbAlertRaised;

        /// <summary>Raised on every stats change (always on the UI thread).</summary>
        public event Action<SubmitWorker, StatsSnapshot> StatsChanged;

        /// <summary>Raised after the worker started (true) or stopped (false), with the reason.</summary>
        public event Action<SubmitWorker, bool, WorkerChangeReason, string> StateChanged;

        public SubmitWorker(string name, ReceiptSourceConfig source)
        {
            Name = name;
            Source = source;
            _repository = new EreciptsRepository(source);

            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _timer.Tick += Timer_Tick;
        }

        // ------------------------------------------------------------------ logging

        /// <summary>Per-cycle log text (replace=true overwrites the cycle text, false appends).</summary>
        public void Log(string text, bool replace = false)
        {
            LogTarget?.Cycle(text, replace);
        }

        /// <summary>Persistent, timestamped log line (start/stop, e-mail alert results).</summary>
        public void LogEvent(string text)
        {
            LogTarget?.Event(text);
        }

        // ------------------------------------------------------------------ stats

        public StatsSnapshot GetSnapshot()
        {
            int accepted, failed, _dbTotalSnapshot;
            lock (_dbStatsLock)
            {
                accepted = _dbAccepted;
                failed = _dbFailed;
                _dbTotalSnapshot = _dbTotal;
            }

            int rejected, submitted;
            DateTime start;
            lock (_statsLock)
            {
                accepted += _sessionAccepted;
                failed += _sessionFailed;
                rejected = _sessionRejected;
                submitted = _sessionSubmitted;
                start = _sessionStartTime;
            }

            double rate = 0;
            var elapsed = (DateTime.Now - start).TotalSeconds;
            if (elapsed > 0) rate = submitted / elapsed;

            return new StatsSnapshot
            {
                Accepted = accepted,
                Failed = failed,
                Total = Math.Max(_dbTotalSnapshot, accepted + failed),   // all rows of the source, not only the processed ones
                Rejected = rejected,
                Rate = rate
            };
        }

        private void RaiseStatsChanged()
        {
            Dispatcher.UIThread.Post(() => StatsChanged?.Invoke(this, GetSnapshot()));
        }

        public async Task RefreshDbCountsAsync()
        {
            try
            {
                var accepted = await _repository.GetAcceptedCountAsync();
                var failed = await _repository.GetFailedCountAsync();
                var total = await _repository.GetTotalCountAsync();
                lock (_dbStatsLock)
                {
                    _dbAccepted = accepted;
                    _dbFailed = failed;
                    if (total >= 0) _dbTotal = total;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[{Name}] Error reloading stats: {ex.Message}");
            }
            RaiseStatsChanged();
        }

        private void ResetSession()
        {
            lock (_statsLock)
            {
                _sessionSubmitted = 0;
                _sessionAccepted = 0;
                _sessionRejected = 0;
                _sessionFailed = 0;
                _sessionStartTime = DateTime.Now;
            }
            RaiseStatsChanged();
        }

        private void UpdateSubmissionStats(bool accepted, bool rejected, bool failed)
        {
            lock (_statsLock)
            {
                _sessionSubmitted++;
                if (accepted) _sessionAccepted++;
                else if (rejected) _sessionRejected++;
                else if (failed) _sessionFailed++;
            }
            RaiseStatsChanged();
        }

        // ------------------------------------------------------------------ start / stop

        /// <summary>Starts the continuous worker loop. No-op if already running.</summary>
        public async Task StartAsync(WorkerChangeReason reason, string detail)
        {
            if (IsRunning) return;
            IsRunning = true;

            CancellationTokenSource cts;
            lock (_ctsLock)
            {
                _cts?.Dispose();
                _cts = new CancellationTokenSource();
                cts = _cts;
            }

            // Reload DB counts so accepted/failed reflect latest data (read-only SELECTs).
            await RefreshDbCountsAsync();

            // Stop may have been requested while we were reading the counts.
            if (!IsRunning || cts.IsCancellationRequested) return;

            ResetSession();

            _timer.Start();
            LogEvent($"{Name} worker STARTED ({detail}), {JobText}.");
            OnStateChanged(true, reason, detail);
        }

        /// <summary>Stops the worker loop and cancels any in-flight batch. No-op if not running.</summary>
        public void Stop(WorkerChangeReason reason, string detail)
        {
            if (!IsRunning) return;
            IsRunning = false;

            _timer.Stop();
            lock (_ctsLock)
            {
                if (_cts != null && !_cts.IsCancellationRequested)
                {
                    _cts.Cancel();
                }
            }
            LogEvent($"{Name} worker STOPPED ({detail}) - cancellation requested, stopping all operations...");
            OnStateChanged(false, reason, detail);
        }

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

        // ------------------------------------------------------------------ cycle

        private async void Timer_Tick(object sender, EventArgs e)
        {
            _timer.IsEnabled = false;

            // A cancelled batch from a previous run may still be finishing: wait for it.
            if (Volatile.Read(ref _activeCycles) > 0)
            {
                if (IsRunning) _timer.IsEnabled = true;
                return;
            }

            CancellationToken token;
            lock (_ctsLock)
            {
                token = _cts?.Token ?? CancellationToken.None;
            }

            if (token.IsCancellationRequested)
            {
                Log($"Operation cancelled at {DateTimeOffset.Now}", replace: true);
                return;
            }

            Interlocked.Increment(ref _activeCycles);
            try
            {
                Log($"Cycle Started: {DateTimeOffset.Now}", replace: true);
                await ProcessBatchAsync(token, "Cycle");
            }
            finally
            {
                Interlocked.Decrement(ref _activeCycles);
                if (IsRunning && !token.IsCancellationRequested)
                {
                    _timer.IsEnabled = true;
                }
            }
        }

        /// <summary>Processes a single batch without starting the loop (the "One Batch" button).</summary>
        public async Task RunOneBatchAsync()
        {
            if (IsRunning || Volatile.Read(ref _activeCycles) > 0)
            {
                Log($"\n[!] {Name}: a batch is already running - stop the worker / wait for it before running one batch.");
                return;
            }

            CancellationTokenSource batchCts;
            lock (_ctsLock)
            {
                _cts?.Dispose();
                _cts = new CancellationTokenSource();
                batchCts = _cts;
            }

            Interlocked.Increment(ref _activeCycles);
            try
            {
                await RefreshDbCountsAsync();
                ResetSession();
                Log($"One Batch Started: {DateTimeOffset.Now}", replace: true);
                await ProcessBatchAsync(batchCts.Token, "One Batch");
            }
            finally
            {
                Interlocked.Decrement(ref _activeCycles);
            }
        }

        /// <summary>Cancels an in-flight one-batch run (used by the Stop button when the loop is not running).</summary>
        public void CancelBatch()
        {
            lock (_ctsLock)
            {
                if (_cts != null && !_cts.IsCancellationRequested)
                {
                    _cts.Cancel();
                    Log($"\n[!] {Name}: cancellation requested - stopping all operations...");
                }
            }
        }

        public bool IsBatchActive => Volatile.Read(ref _activeCycles) > 0;

        /// <summary>Writes one ETA result to the source table (3 attempts); failures are shown in the UI log.</summary>
        private async Task<bool> SaveResultAsync(EReceiptLogsForSubmit log, string uuid, string qrCode, string responsePayload, string error)
        {
            Exception failure = null;
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                if (await _repository.ETALogsAsync(log.LogID, log.EReceiptID, uuid, qrCode, responsePayload, error, ex => failure = ex))
                    return true;

                if (EreciptsRepository.IsOutOfSpace(failure)) break;   // retrying cannot help
                if (attempt < 3) await Task.Delay(TimeSpan.FromSeconds(attempt));
            }

            Log($"\n[!] DB write FAILED for receipt {log.EReceiptNumber} (LogID {log.LogID}, ETA UUID {uuid}): {failure?.Message}");
            RaiseDbAlert(failure, $"Receipt {log.EReceiptNumber} (LogID {log.LogID}) was sent to ETA but its result is not saved.");
            return false;
        }

        private void RaiseDbAlert(Exception ex, string detail)
        {
            if (_dbAlertRaised) return;   // one popup per batch, not one per receipt
            _dbAlertRaised = true;

            bool full = EreciptsRepository.IsOutOfSpace(ex);
            string title = full ? "Database is FULL - cannot write" : "Cannot write to the database";
            string message = (full ? "SQL Server has no free space (data file, log file or disk is full)." : "A result could not be saved.")
                             + $"\n\nDatabase: {EreciptsRepository.TargetDescription()}\n{detail}\n\n{ex?.Message}"
                             + (full ? "\n\nWinCash is being stopped. Free space, then start it again." : "");
            DbWriteFailed?.Invoke(title, message, full);
        }

        private async Task ProcessBatchAsync(CancellationToken cancellationToken, string kind)
        {
            try
            {
                _dbAlertRaised = false;
                List<EReceiptLogsForSubmit> list = await _repository.GetEReceiptLogsAsync(Convert.ToInt16(AppSettings.StatusLimit));

                if (_repository.LastFetchError != null)
                {
                    Exception fetchError = _repository.LastFetchError;
                    Log($"\n[!] Cannot read/claim receipts on {EreciptsRepository.TargetDescription()}: {fetchError.Message}");
                    if (EreciptsRepository.IsOutOfSpace(fetchError))
                        RaiseDbAlert(fetchError, "Nothing was sent to ETA.");
                    return;
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    Log("\n[!] Cancelled after fetch.");
                    return;
                }

                if (list != null && list.Count > 0)
                {
                    // Show which job, rows and database this batch uses.
                    Log($"\nFetched {list.Count} receipts (LogID {list.Min(x => x.LogID)} to {list.Max(x => x.LogID)}) from {EreciptsRepository.TargetDescription()}, {JobText}. Starting parallel submittion...");

                    int successCount = 0;
                    int failCount = 0;

                    // Rows that ETA was called for. All other claimed rows go back to pending after the batch.
                    var handled = new System.Collections.Concurrent.ConcurrentDictionary<long, bool>();

                    using (SemaphoreSlim semaphore = new SemaphoreSlim(6))
                    {
                        var tasks = list.Select(async log =>
                        {
                            if (cancellationToken.IsCancellationRequested)
                            {
                                return;
                            }

                            try
                            {
                                await semaphore.WaitAsync(cancellationToken);
                            }
                            catch (OperationCanceledException)
                            {
                                return;
                            }

                            try
                            {
                                if (cancellationToken.IsCancellationRequested)
                                {
                                    return;
                                }

                                string sentPayload = log.ETARequestPayload;
                                var response = await ETAApiRepository.Get().SendEReceiptSubmitDirect(log.ETARequestPayload, async newPayload =>
                                {
                                    // New date/UUID: stored before sending, so the table holds what ETA receives.
                                    await _repository.SavePayloadAsync(log.LogID.Value, newPayload);
                                    sentPayload = newPayload;
                                });
                                if (response != null && response.NotSent)
                                {
                                    // Left unhandled: it goes back to pending after the batch.
                                    Log($"\n[!] Receipt {log.EReceiptNumber} not sent: {response.error}");
                                    return;
                                }
                                handled[log.LogID.Value] = true;

                                // No cancellation check here: ETA already has the receipt, so the result must be saved.
                                UpdateSubmitResponseDTO updateSubmit = new UpdateSubmitResponseDTO();
                                updateSubmit.LogID = log.LogID;
                                updateSubmit.EReceiptID = log.EReceiptID;

                                if (response != null && response.Result != null)
                                {
                                    string uuid = "";
                                    string error = "Unknown response structure";
                                    bool accepted = false;

                                    if (response.Result.acceptedDocuments != null && response.Result.acceptedDocuments.Any())
                                    {
                                        uuid = response.Result.acceptedDocuments.FirstOrDefault().uuid;
                                        updateSubmit.ETAResponsePayload = JsonConvert.SerializeObject(response.Result);
                                        error = response.error ?? "";
                                        accepted = true;
                                    }
                                    else if (response.Result.rejectedDocuments != null && response.Result.rejectedDocuments.Any())
                                    {
                                        uuid = response.Result.rejectedDocuments.FirstOrDefault().uuid;
                                        updateSubmit.ETAResponsePayload = JsonConvert.SerializeObject(response.Result);
                                        error = response.Result.rejectedDocuments.FirstOrDefault().error?.details?.FirstOrDefault()?.message;
                                        if (string.IsNullOrWhiteSpace(error)) error = "Rejected";   // empty would be saved as accepted
                                    }
                                    else
                                    {
                                        bool stored = await SaveResultAsync(log, uuid, "", "", error);
                                        UpdateSubmissionStats(accepted: false, rejected: false, failed: true);
                                        Interlocked.Increment(ref failCount);
                                        if (!stored) Console.WriteLine($"[{Name}] LogID={log.LogID} not saved.");
                                        return;
                                    }

                                    updateSubmit.ETAUUID = uuid;
                                    // Null-safe: a missing field must not stop the result from being saved.
                                    updateSubmit.ETAQRCode = ReceiptRebuilder.BuildQr(ReceiptRebuilder.FirstReceipt(sentPayload), uuid);
                                    updateSubmit.Error = error;

                                    // Count only after the database write, so the panel matches the table.
                                    bool saved = await SaveResultAsync(log, updateSubmit.ETAUUID, updateSubmit.ETAQRCode, updateSubmit.ETAResponsePayload, updateSubmit.Error);
                                    accepted &= saved;
                                    UpdateSubmissionStats(accepted: accepted, rejected: saved && !accepted, failed: !saved);
                                    if (accepted) Interlocked.Increment(ref successCount);
                                    else Interlocked.Increment(ref failCount);
                                }
                                else
                                {
                                    updateSubmit.ETAUUID = "";
                                    updateSubmit.ETAQRCode = "";
                                    updateSubmit.ETAResponsePayload = "";
                                    updateSubmit.Error = response?.error ?? "Unknown error or null response";

                                    await SaveResultAsync(log, updateSubmit.ETAUUID, updateSubmit.ETAQRCode, updateSubmit.ETAResponsePayload, updateSubmit.Error);
                                    UpdateSubmissionStats(accepted: false, rejected: false, failed: true);
                                    Interlocked.Increment(ref failCount);
                                }
                            }
                            catch (OperationCanceledException)
                            {
                            }
                            catch (Exception ex)
                            {
                                Interlocked.Increment(ref failCount);
                                Console.WriteLine($"[{Name}] Error processing receipt {log.EReceiptNumber}: {ex}");
                                Log($"\n[!] Receipt {log.EReceiptNumber}: {ex.GetBaseException().Message}");
                                if (EreciptsRepository.IsOutOfSpace(ex)) RaiseDbAlert(ex, $"Receipt {log.EReceiptNumber} was not sent to ETA.");
                            }
                            finally
                            {
                                semaphore.Release();
                            }
                        });

                        await Task.WhenAll(tasks);
                    }

                    var unsent = list.Where(x => !handled.ContainsKey(x.LogID.Value)).Select(x => x.LogID.Value).ToList();
                    if (unsent.Count > 0)
                    {
                        try { Log($"\n[!] {await _repository.ReleaseAsync(unsent)} unsent receipts put back to pending."); }
                        catch (Exception ex) { Log($"\n[!] Could not put {unsent.Count} unsent receipts back to pending: {ex.Message}"); }
                    }

                    if (cancellationToken.IsCancellationRequested)
                    {
                        Log($"\n[!] Batch Cancelled. {successCount} Success, {failCount} Failed before cancellation.");
                    }
                    else
                    {
                        Log($"\n[OK] Batch Complete: {successCount} Success, {failCount} Failed.");
                    }
                }
                else
                {
                    Log($"No data to process ({JobText}) at {DateTimeOffset.Now}", replace: true);
                }
            }
            catch (OperationCanceledException)
            {
                Log($"[!] Batch Cancelled at {DateTimeOffset.Now}", replace: true);
            }
            catch (Exception ex)
            {
                Log($"System Error: {ex.Message}", replace: true);
            }
        }
    }
}

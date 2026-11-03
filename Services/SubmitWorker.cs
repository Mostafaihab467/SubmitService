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

        /// <summary>True between Start and Stop (the cycle timer is armed).</summary>
        public bool IsRunning { get; private set; }

        /// <summary>When true a mail is sent whenever this worker starts or stops.</summary>
        public bool SendEmailAlerts { get; set; }

        /// <summary>The most recent alert e-mail send (so the app can wait briefly for it on shutdown).</summary>
        public Task PendingAlert { get; private set; } = Task.CompletedTask;

        /// <summary>The UI log this worker writes to (set by the window).</summary>
        public WorkerLog LogTarget { get; set; }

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
            LogEvent($"{Name} worker STARTED ({detail}).");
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

        private async Task ProcessBatchAsync(CancellationToken cancellationToken, string kind)
        {
            try
            {
                List<EReceiptLogsForSubmit> list = await _repository.GetEReceiptLogsAsync(Convert.ToInt16(AppSettings.StatusLimit));

                if (cancellationToken.IsCancellationRequested)
                {
                    Log("\n[!] Cancelled after fetch.");
                    return;
                }

                if (list != null && list.Count > 0)
                {
                    Log($"\nFetched {list.Count} receipts. Starting parallel submittion...");

                    int successCount = 0;
                    int failCount = 0;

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

                                receiptsModel etaRequest = JsonConvert.DeserializeObject<receiptsModel>(log.ETARequestPayload);
                                var response = await ETAApiRepository.Get().SendEReceiptSubmitDirect(log.ETARequestPayload);

                                if (cancellationToken.IsCancellationRequested)
                                {
                                    return;
                                }

                                UpdateSubmitResponseDTO updateSubmit = new UpdateSubmitResponseDTO();
                                updateSubmit.LogID = log.LogID;
                                updateSubmit.EReceiptID = log.EReceiptID;

                                if (response != null && response.Result != null)
                                {
                                    string uuid = "";
                                    string error = "Unknown response structure";

                                    if (response.Result.acceptedDocuments != null && response.Result.acceptedDocuments.Any())
                                    {
                                        uuid = response.Result.acceptedDocuments.FirstOrDefault().uuid;
                                        updateSubmit.ETAResponsePayload = JsonConvert.SerializeObject(response.Result);
                                        error = response.error ?? "";
                                        updateSubmit.Error = error;
                                        UpdateSubmissionStats(accepted: true, rejected: false, failed: false);
                                        Interlocked.Increment(ref successCount);
                                    }
                                    else if (response.Result.rejectedDocuments != null && response.Result.rejectedDocuments.Any())
                                    {
                                        uuid = response.Result.rejectedDocuments.FirstOrDefault().uuid;
                                        updateSubmit.ETAResponsePayload = JsonConvert.SerializeObject(response.Result);
                                        error = response.Result.rejectedDocuments.FirstOrDefault().error?.details?.FirstOrDefault()?.message ?? "Rejected";
                                        UpdateSubmissionStats(accepted: false, rejected: true, failed: false);
                                        Interlocked.Increment(ref failCount);
                                    }
                                    else
                                    {
                                        UpdateSubmissionStats(accepted: false, rejected: false, failed: true);
                                        Interlocked.Increment(ref failCount);
                                        await _repository.ETALogsAsync(updateSubmit.LogID, updateSubmit.EReceiptID, uuid, "", "", error);
                                        return;
                                    }

                                    updateSubmit.ETAUUID = uuid;
                                    var dateIssued = etaRequest.receipts[0].header.dateTimeIssued;
                                    if (!dateIssued.EndsWith("Z")) dateIssued += "Z";
                                    updateSubmit.ETAQRCode = $"{AppSettings.qrURL}{uuid}/share/{dateIssued}#Total:{etaRequest.receipts[0].itemData.FirstOrDefault().total},IssuerRIN:{etaRequest.receipts[0].seller.rin}";
                                    updateSubmit.Error = error;

                                    await _repository.ETALogsAsync(updateSubmit.LogID, updateSubmit.EReceiptID, updateSubmit.ETAUUID, updateSubmit.ETAQRCode, updateSubmit.ETAResponsePayload, updateSubmit.Error);
                                }
                                else
                                {
                                    updateSubmit.ETAUUID = "";
                                    updateSubmit.ETAQRCode = "";
                                    updateSubmit.ETAResponsePayload = "";
                                    updateSubmit.Error = response?.error ?? "Unknown error or null response";

                                    await _repository.ETALogsAsync(updateSubmit.LogID, updateSubmit.EReceiptID, updateSubmit.ETAUUID, updateSubmit.ETAQRCode, updateSubmit.ETAResponsePayload, updateSubmit.Error);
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
                            }
                            finally
                            {
                                semaphore.Release();
                            }
                        });

                        await Task.WhenAll(tasks);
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
                    Log($"No data to process at {DateTimeOffset.Now}", replace: true);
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

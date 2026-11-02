using Avalonia.Threading;
using submitServWinCASH.Helpers;
using System;

namespace submitServWinCASH.Services
{
    /// <summary>
    /// Daily start/stop schedule for one worker (local time). With the defaults (start 04:00,
    /// stop 02:00) the worker is ON from 04:00 until 02:00 of the next day and OFF between 02:00 and 04:00.
    ///
    /// Behaviour:
    ///  * App launch INSIDE the window  -> worker starts automatically (reason "Scheduled").
    ///  * App launch OUTSIDE the window -> worker stays stopped until the next start time.
    ///  * Reaching the start time       -> start (even if the user had stopped it manually earlier).
    ///  * Reaching the stop time        -> stop (reason "Scheduled").
    ///  * Manual Stop inside the window -> respected: the scheduler will NOT restart it until the next
    ///                                     scheduled start time (or until the user presses Start again).
    ///  * Manual Start outside the window -> allowed; it keeps running until the next scheduled stop time.
    ///  * Changing the times in the Config dialog is applied immediately (see <see cref="ApplyConfig"/>).
    /// Boundaries are detected as "outside -> inside" / "inside -> outside" transitions of a 15 s poll,
    /// so a PC sleep or a clock jump that skips a boundary is still handled on the next tick.
    /// </summary>
    public sealed class WorkerScheduler
    {
        private readonly SubmitWorker _worker;
        private readonly DispatcherTimer _timer;

        private bool? _lastInWindow;       // null until the first evaluation
        private bool _manualStopped;       // user stopped inside the window -> no auto-restart until next start boundary
        private bool _manualOutsideRun;    // user started outside the window -> not killed by schedule edits
        private bool _reconcile;           // schedule was edited: re-evaluate the current state once

        public TimeSpan StartTime { get; private set; }
        public TimeSpan StopTime { get; private set; }

        /// <summary>Raised whenever the schedule state/text changes (for the status label).</summary>
        public event Action<string> StatusChanged;

        public WorkerScheduler(SubmitWorker worker)
        {
            _worker = worker;
            LoadTimesFromSettings();

            _worker.StateChanged += Worker_StateChanged;

            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
            _timer.Tick += (s, e) => Evaluate();
        }

        public void Start()
        {
            _timer.Start();
            Evaluate();
        }

        public void Dispose()
        {
            _timer.Stop();
        }

        /// <summary>Re-reads the times from AppSettings and re-evaluates immediately.</summary>
        public void ApplyConfig()
        {
            LoadTimesFromSettings();
            _reconcile = true;
            Evaluate();
        }

        public static bool IsInWindow(TimeSpan now, TimeSpan start, TimeSpan stop)
        {
            if (start == stop) return true;                       // degenerate: always on
            if (start < stop) return now >= start && now < stop;  // same-day window
            return now >= start || now < stop;                    // wraps past midnight (default 04:00 -> 02:00)
        }

        public string Describe()
        {
            var inWindow = IsInWindow(DateTime.Now.TimeOfDay, StartTime, StopTime);
            return $"Schedule: auto-start {StartTime:hh\\:mm}, auto-stop {StopTime:hh\\:mm} (local time). " +
                   (inWindow ? "Now inside the run window." : "Now outside the run window (waiting for start).") +
                   (_manualStopped ? " Manually stopped - waits for the next scheduled start." : "");
        }

        private void LoadTimesFromSettings()
        {
            if (!SettingsManager.TryParseTimeOfDay(AppSettings.ScheduleStartTime, out var start)) start = new TimeSpan(4, 0, 0);
            if (!SettingsManager.TryParseTimeOfDay(AppSettings.ScheduleStopTime, out var stop)) stop = new TimeSpan(2, 0, 0);
            StartTime = start;
            StopTime = stop;
        }

        private void Worker_StateChanged(SubmitWorker w, bool started, WorkerChangeReason reason, string detail)
        {
            if (reason != WorkerChangeReason.Manual) return;

            var inWindow = IsInWindow(DateTime.Now.TimeOfDay, StartTime, StopTime);
            if (started)
            {
                _manualStopped = false;
                _manualOutsideRun = !inWindow;
            }
            else
            {
                _manualStopped = true;
                _manualOutsideRun = false;
            }
            RaiseStatus();
        }

        private async void Evaluate()
        {
            try
            {
                var inWindow = IsInWindow(DateTime.Now.TimeOfDay, StartTime, StopTime);
                var previous = _lastInWindow;
                _lastInWindow = inWindow;

                if (previous == null)
                {
                    // First evaluation after app launch.
                    if (inWindow && !_worker.IsRunning)
                        await _worker.StartAsync(WorkerChangeReason.Scheduled, $"Scheduled - app launched inside the run window ({StartTime:hh\\:mm}-{StopTime:hh\\:mm})");
                }
                else if (inWindow && !previous.Value)
                {
                    // Start boundary crossed: a new run window begins; a manual stop no longer applies.
                    _manualStopped = false;
                    _manualOutsideRun = false;
                    if (!_worker.IsRunning)
                        await _worker.StartAsync(WorkerChangeReason.Scheduled, $"Scheduled start {StartTime:hh\\:mm}");
                }
                else if (!inWindow && previous.Value)
                {
                    // Stop boundary crossed.
                    _manualOutsideRun = false;
                    if (_worker.IsRunning)
                        _worker.Stop(WorkerChangeReason.Scheduled, $"Scheduled stop {StopTime:hh\\:mm}");
                }
                else if (_reconcile)
                {
                    // Schedule edited while nothing crossed a boundary: bring the worker in line right away.
                    if (inWindow && !_worker.IsRunning && !_manualStopped)
                        await _worker.StartAsync(WorkerChangeReason.Scheduled, $"Scheduled - schedule updated ({StartTime:hh\\:mm}-{StopTime:hh\\:mm}), now inside the run window");
                    else if (!inWindow && _worker.IsRunning && !_manualOutsideRun)
                        _worker.Stop(WorkerChangeReason.Scheduled, $"Scheduled - schedule updated ({StartTime:hh\\:mm}-{StopTime:hh\\:mm}), now outside the run window");
                }
                _reconcile = false;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[{_worker.Name}] Scheduler error: {ex.Message}");
            }
            RaiseStatus();
        }

        private void RaiseStatus()
        {
            StatusChanged?.Invoke(Describe());
        }
    }
}

using Avalonia.Threading;
using SubmitServ.Helpers;
using System;
using System.Threading.Tasks;

namespace SubmitServ.Services
{
    /// <summary>
    /// Daily auto-stop / auto-resume schedule for the WinCash worker (local time).
    /// With the defaults (start 04:00, stop 02:00) the worker is ON from 04:00 until 02:00 of the
    /// next day and OFF between 02:00 and 04:00.
    ///
    /// The scheduler is DISARMED when the app opens: nothing starts automatically.
    ///  * "Start WinCash" -> <see cref="ArmAsync"/>: the schedule is armed and
    ///        - inside the run window  : the worker starts right away (reason "Manual start by user");
    ///        - inside the off window  : the worker is NOT started; status shows "Waiting for 04:00" and
    ///                                   the worker starts by itself when the start time is reached
    ///                                   (reason "Scheduled").
    ///  * While armed: reaching the stop time stops the worker (reason "Scheduled", e-mail sent) and
    ///    reaching the start time resumes it (reason "Scheduled", e-mail sent).
    ///  * "Stop WinCash" -> <see cref="Disarm"/>: the schedule is disarmed completely, so there is no
    ///    auto-resume until the user clicks Start WinCash again.
    ///  * Changing the times in the Config dialog is applied immediately (see <see cref="ApplyConfig"/>);
    ///    it has no effect on a disarmed (stopped) worker.
    /// The state is re-evaluated every 15 s by comparing the clock with the window, so a PC sleep or a
    /// clock jump across a boundary is handled on the next tick.
    /// </summary>
    public sealed class WorkerScheduler
    {
        private readonly BillingPipelineWorker _worker;
        private readonly DispatcherTimer _timer;
        private bool _armed;

        public TimeSpan StartTime { get; private set; }
        public TimeSpan StopTime { get; private set; }

        public bool IsArmed => _armed;

        /// <summary>Raised whenever the schedule state/text changes (for the status label).</summary>
        public event Action<string> StatusChanged;

        public WorkerScheduler(BillingPipelineWorker worker)
        {
            _worker = worker;
            LoadTimesFromSettings();

            _worker.StateChanged += (w, started, reason, detail) => RaiseStatus();

            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
            _timer.Tick += (s, e) => Evaluate();
        }

        /// <summary>"Start WinCash": arm the schedule and start now if inside the run window.</summary>
        public async Task ArmAsync()
        {
            LoadTimesFromSettings();

            if (!_armed)
            {
                _armed = true;
                _timer.Start();
            }

            var inWindow = IsInWindow(DateTime.Now.TimeOfDay, StartTime, StopTime);
            if (inWindow)
            {
                if (!_worker.IsRunning)
                    await _worker.StartAsync(WorkerChangeReason.Manual, "Manual start by user");
            }
            else
            {
                _worker.LogEvent($"Armed - Waiting for {StartTime:hh\\:mm} (off window {StopTime:hh\\:mm}-{StartTime:hh\\:mm}); will start automatically.");
            }
            RaiseStatus();
        }

        /// <summary>"Stop WinCash": disarm completely (no auto-resume). The caller stops the worker.</summary>
        public void Disarm()
        {
            _armed = false;
            _timer.Stop();
            RaiseStatus();
        }

        public void Dispose()
        {
            _armed = false;
            _timer.Stop();
        }

        /// <summary>Re-reads the times from AppSettings and re-evaluates immediately (only if armed).</summary>
        public void ApplyConfig()
        {
            LoadTimesFromSettings();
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
            string times = $"daily run window {StartTime:hh\\:mm} -> {StopTime:hh\\:mm} (local time)";
            if (!_armed)
                return $"Schedule: not armed - WinCash is stopped. Click 'Start WinCash' to arm it ({times}).";

            if (_worker.IsRunning)
                return $"Schedule: armed, running. Auto-stop at {StopTime:hh\\:mm}, auto-resume at {StartTime:hh\\:mm}.";

            return $"Schedule: armed - Waiting for {StartTime:hh\\:mm} (worker is off until then and will start automatically).";
        }

        private void LoadTimesFromSettings()
        {
            if (!SettingsManager.TryParseTimeOfDay(AppSettings.ScheduleStartTime, out var start)) start = new TimeSpan(4, 0, 0);
            if (!SettingsManager.TryParseTimeOfDay(AppSettings.ScheduleStopTime, out var stop)) stop = new TimeSpan(2, 0, 0);
            StartTime = start;
            StopTime = stop;
        }

        private async void Evaluate()
        {
            try
            {
                if (_armed)
                {
                    var inWindow = IsInWindow(DateTime.Now.TimeOfDay, StartTime, StopTime);
                    if (inWindow && !_worker.IsRunning)
                        await _worker.StartAsync(WorkerChangeReason.Scheduled, $"Scheduled start {StartTime:hh\\:mm}");
                    else if (!inWindow && _worker.IsRunning)
                        _worker.Stop(WorkerChangeReason.Scheduled, $"Scheduled stop {StopTime:hh\\:mm} - waiting for {StartTime:hh\\:mm}");
                }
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

using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using SubmitServ.Helpers;
using SubmitServ.Repository;
using SubmitServ.Services;
using SubmitServ.Views;
using System;
using System.Threading.Tasks;

namespace SubmitServ
{
    public partial class MainWindow : Window
    {
        private bool _isDarkMode = true;

        // Two completely independent workers (own repository/timer/cancellation/stats/log).
        private readonly BillingPipelineWorker _billingWorker;   // batched, continuous pipeline
        private readonly BillingPipelineWorker _erlWorker;        // WinCash: same pipeline, own table
        private readonly WorkerLog _billingLog;
        private readonly WorkerLog _erlLog;

        // Daily auto-stop/auto-resume schedule - applies to the WinCash worker only and is only armed
        // after the user clicked "Start WinCash".
        private readonly WorkerScheduler _erlScheduler;

        public MainWindow()
        {
            InitializeComponent();

            SettingsManager.LoadSettings();
            LoadSettingsToUI();

            BillingStats.Title = "\U0001F4CA Billing - Submission Statistics";
            ERLStats.Title = "\U0001F4CA WinCash - Submission Statistics";

            _billingLog = new WorkerLog(text => txt_Status_Log.Text = text);
            _erlLog = new WorkerLog(text => txt_ERL_Log.Text = text);

            _billingWorker = new BillingPipelineWorker("Billing", ReceiptSourceConfig.Billing)
            {
                LogTarget = _billingLog
            };
            _erlWorker = new BillingPipelineWorker("WinCash", ReceiptSourceConfig.EReceiptLogs)
            {
                LogTarget = _erlLog,
                SendEmailAlerts = false  // e-mails switched off for now (set true for WinCash start/stop mails)
            };

            _billingWorker.StatsChanged += (w, s) => BillingStats.Update(s);
            _erlWorker.StatsChanged += (w, s) => ERLStats.Update(s);
            _billingWorker.StateChanged += (w, started, reason, detail) => UpdateStateLabel(txt_BillingState, started);
            _erlWorker.StateChanged += (w, started, reason, detail) => UpdateStateLabel(txt_ERLState, started);

            _erlScheduler = new WorkerScheduler(_erlWorker);
            _erlWorker.DbWriteFailed += (title, message, full) => Dispatcher.UIThread.Post(() =>
            {
                if (full)
                {
                    // Stop sending: results that cannot be saved must not keep going to ETA.
                    _erlScheduler.Disarm();
                    StopWorker(_erlWorker);
                }
                ShowAlert(title, message);
            });
            _billingWorker.DbWriteFailed += (title, message, full) => Dispatcher.UIThread.Post(() =>
            {
                if (full) StopWorker(_billingWorker);
                ShowAlert(title, message);
            });
            _erlScheduler.StatusChanged += text => txt_ScheduleInfo.Text = text;
            txt_ScheduleInfo.Text = _erlScheduler.Describe();

            // Initial stats (read-only SELECT COUNT(*) queries).
            _ = _billingWorker.RefreshDbCountsAsync();
            _ = _erlWorker.RefreshDbCountsAsync();

            // Nothing starts automatically: both workers are Stopped when the app opens and the
            // WinCash schedule is only armed after the user clicks "Start WinCash".
        }

        private void ShowAlert(string title, string message)
        {
            var ok = new Button { Content = "OK", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right };
            var panel = new StackPanel { Margin = new Thickness(20), Spacing = 16 };
            panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(ok);

            var dialog = new Window
            {
                Title = title,
                Width = 520,
                SizeToContent = SizeToContent.Height,
                CanResize = false,
                Topmost = true,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Content = panel
            };
            ok.Click += (s, e) => dialog.Close();
            dialog.Show(this);
        }

        private static void UpdateStateLabel(TextBlock label, bool running)
        {
            label.Text = running ? "Running" : "Stopped";
            label.Foreground = new SolidColorBrush(Color.Parse(running ? "#4CAF50" : "#F44336"));
        }

        protected override void OnClosing(WindowClosingEventArgs e)
        {
            base.OnClosing(e);

            try
            {
                _erlScheduler.Dispose();

                // Graceful drain: requests already sent finish and their results are written to the DB;
                // claimed rows that were never sent are released. Wait at most 15 s.
                foreach (var worker in new[] { _billingWorker, _erlWorker })
                {
                    if (worker.IsRunning) worker.Stop(WorkerChangeReason.Shutdown, "Application closed");
                    else worker.CancelBatch();
                }
                Task.WhenAny(Task.WhenAll(_billingWorker.DrainTask, _erlWorker.DrainTask, _erlWorker.PendingAlert),
                    Task.Delay(TimeSpan.FromSeconds(15))).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error while closing: {ex.Message}");
            }
        }

        private void ThemeToggle_Click(object sender, RoutedEventArgs e)
        {
            _isDarkMode = !_isDarkMode;

            Application.Current.RequestedThemeVariant = _isDarkMode 
                ? Avalonia.Styling.ThemeVariant.Dark 
                : Avalonia.Styling.ThemeVariant.Light;

            ThemeToggleBtn.Content = _isDarkMode ? "☀️  Light Mode" : "🌙  Dark Mode";
        }

        // ------------------------------------------------------------------ Config dialog

        private async void Config_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new ConfigWindow();
            dialog.SettingsSaved += () =>
            {
                // Apply immediately: new schedule times are evaluated right away, the new
                // SMTP/recipient values are read by the next alert.
                _erlScheduler.ApplyConfig();
                _billingLog.Event($"Concurrent requests saved: {AppSettings.BillingConcurrency} (next Start).");
                _erlLog.Event($"Concurrent requests saved: {AppSettings.WinCashConcurrency} (next Start).");
                _erlLog.Event("Config saved: " +
                              $"email alerts {(AppSettings.EnableEmailAlerts ? "ON" : "OFF")}, " +
                              $"schedule {AppSettings.ScheduleStartTime} -> {AppSettings.ScheduleStopTime}.");
            };
            await dialog.ShowDialog(this);
        }

        // ------------------------------------------------------------------ Billing worker

        private async void Billing_Start_Click(object sender, RoutedEventArgs e)
        {
            ApplySettingsFromUi();
            if (!ApplyBillingJobId()) return;
            await _billingWorker.StartAsync(WorkerChangeReason.Manual, "Manual start by user");
        }

        private void Billing_Stop_Click(object sender, RoutedEventArgs e)
        {
            StopWorker(_billingWorker);
        }

        private async void button1_Click(object sender, RoutedEventArgs e)
        {
            ApplySettingsFromUi();
            if (!ApplyBillingJobId()) return;
            await _billingWorker.RunOneBatchAsync();
        }

        private void Billing_Clear_Click(object sender, RoutedEventArgs e)
        {
            _billingLog.Clear();
        }

        // ------------------------------------------------------------------ WinCash worker (EReceipt_Logs table)

        private async void ERL_Start_Click(object sender, RoutedEventArgs e)
        {
            ApplySettingsFromUi();
            if (!ApplyWinCashJobId()) return;
            // Arms the daily schedule and starts the worker now (or waits for the start time if
            // clicked during the off window).
            await _erlScheduler.ArmAsync();
        }

        private void ERL_Stop_Click(object sender, RoutedEventArgs e)
        {
            // Disarms the schedule completely (no auto-resume) and stops the worker.
            _erlScheduler.Disarm();
            StopWorker(_erlWorker);
        }

        private async void ERL_OneBatch_Click(object sender, RoutedEventArgs e)
        {
            ApplySettingsFromUi();
            if (!ApplyWinCashJobId()) return;
            await _erlWorker.RunOneBatchAsync();
        }

        private void ERL_Clear_Click(object sender, RoutedEventArgs e)
        {
            _erlLog.Clear();
        }

        private static void StopWorker(BillingPipelineWorker worker)
        {
            if (worker.IsRunning)
                worker.Stop(WorkerChangeReason.Manual, "Manual stop by user");
            else if (worker.IsBatchActive)
                worker.CancelBatch();
        }

        // ------------------------------------------------------------------ Job ID filters

        // A running worker keeps the job it started with. A wrong entry blocks the start (it must never mean "all jobs").
        private bool ApplyBillingJobId()
        {
            if (_billingWorker.IsRunning || _billingWorker.IsBatchActive) return true;
            if (!TryReadJobId(BillingJobId.Text, out var jobId))
            {
                ShowAlert("Invalid Job ID", "Billing Job ID must be a whole number, or empty for all jobs.");
                return false;
            }
            _billingWorker.JobId = jobId;
            _ = _billingWorker.RefreshDbCountsAsync();
            return true;
        }

        private bool ApplyWinCashJobId()
        {
            if (_erlWorker.IsRunning || _erlWorker.IsBatchActive) return true;
            if (!TryReadJobId(WinCashJobId.Text, out var jobId))
            {
                ShowAlert("Invalid Job ID", "WinCash Job ID must be a whole number, or empty for all jobs.");
                return false;
            }
            _erlWorker.JobId = jobId;
            return true;
        }

        private static bool TryReadJobId(string text, out long? jobId)
        {
            jobId = null;
            if (string.IsNullOrWhiteSpace(text)) return true;
            if (!long.TryParse(text.Trim(), out var value) || value <= 0) return false;
            jobId = value;
            return true;
        }

        // ------------------------------------------------------------------ settings

        private void ApplySettingsFromUi()
        {
            AppSettings.client_secret = client_secret.Text;
            AppSettings.client_id = client_id.Text;
            AppSettings.posserial = posserial.Text;
            AppSettings.pososversion = pososversion.Text;
            AppSettings.StatusLimit = Limit.Text;
            AppSettings.connectionStr = Server.Text;
            AppSettings.qrURL = qrURLText.Text;
            ApplyPerformanceFromUi();
        }

        // Applied when the field is left, so a new rate limit also reaches a running worker (batch size: next Start).
        private void Performance_LostFocus(object sender, RoutedEventArgs e) => ApplyPerformanceFromUi();

        // An invalid entry keeps the previous value; the field always shows the value in use.
        private void ApplyPerformanceFromUi()
        {
            AppSettings.BillingBatchSize = ReadNumber(BillingBatch, AppSettings.BillingBatchSize, 500);
            AppSettings.BillingMaxPerSecond = ReadNumber(BillingRate, AppSettings.BillingMaxPerSecond, 1000);
            AppSettings.WinCashBatchSize = ReadNumber(WinCashBatch, AppSettings.WinCashBatchSize, 500);
            AppSettings.WinCashMaxPerSecond = ReadNumber(WinCashRate, AppSettings.WinCashMaxPerSecond, 1000);
        }

        private static int ReadNumber(TextBox box, int current, int max)
        {
            var value = SettingsManager.ParseClamped(box.Text, current, 1, max);
            box.Text = value.ToString();
            return value;
        }

        private void LoadSettingsToUI()
        {
            client_id.Text = AppSettings.client_id ?? "5ee13adf-d438-48ac-b6f9-d30c2b0a4a62";
            client_secret.Text = AppSettings.client_secret ?? "d2786429-f801-4b93-a709-353090a5a264";
            posserial.Text = AppSettings.posserial ?? "E1EA0240-3140-49CF-AFA6-25EC735E018A";
            pososversion.Text = AppSettings.pososversion ?? "Linux";
            Limit.Text = AppSettings.StatusLimit ?? "10";
            BillingBatch.Text = AppSettings.BillingBatchSize.ToString();
            BillingRate.Text = AppSettings.BillingMaxPerSecond.ToString();
            WinCashBatch.Text = AppSettings.WinCashBatchSize.ToString();
            WinCashRate.Text = AppSettings.WinCashMaxPerSecond.ToString();
            Server.Text = AppSettings.connectionStr ?? "Server=localhost;Database=TaxTech_Production;User Id=sa;Password=YourStrong@Passw0rd;TrustServerCertificate=True;MultipleActiveResultSets=true;";
            qrURLText.Text = AppSettings.qrURL ?? "https://invoicing.eta.gov.eg/receipts/search/";
        }

        private void SaveSettings_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                ApplySettingsFromUi();
                SettingsManager.SaveSettings();
                var msg = $"Settings saved successfully at {DateTime.Now:yyyy-MM-dd HH:mm:ss}";
                _billingLog.Event(msg);
                _erlLog.Event(msg);
            }
            catch (Exception ex)
            {
                var msg = $"Error saving settings: {ex.Message}";
                _billingLog.Event(msg);
                _erlLog.Event(msg);
            }
        }
    }
}

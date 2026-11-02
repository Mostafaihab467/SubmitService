using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using submitServWinCASH.Helpers;
using submitServWinCASH.Repository;
using submitServWinCASH.Services;
using submitServWinCASH.Views;
using System;
using System.Threading.Tasks;

namespace submitServWinCASH
{
    public partial class MainWindow : Window
    {
        private bool _isDarkMode = true;

        // Two completely independent workers (own repository/timer/cancellation/stats/log).
        private readonly BillingPipelineWorker _billingWorker;   // batched, continuous pipeline
        private readonly SubmitWorker _erlWorker;                 // WinCash: unchanged worker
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

            _billingWorker = new BillingPipelineWorker("Billing")
            {
                LogTarget = _billingLog
            };
            _erlWorker = new SubmitWorker("WinCash", ReceiptSourceConfig.EReceiptLogs)
            {
                LogTarget = _erlLog,
                SendEmailAlerts = true   // start/stop e-mails only for the WinCash worker
            };

            _billingWorker.StatsChanged += (w, s) => BillingStats.Update(s);
            _erlWorker.StatsChanged += (w, s) => ERLStats.Update(s);
            _billingWorker.StateChanged += (w, started, reason, detail) => UpdateStateLabel(txt_BillingState, started);
            _erlWorker.StateChanged += (w, started, reason, detail) => UpdateStateLabel(txt_ERLState, started);

            _erlScheduler = new WorkerScheduler(_erlWorker);
            _erlScheduler.StatusChanged += text => txt_ScheduleInfo.Text = text;
            txt_ScheduleInfo.Text = _erlScheduler.Describe();

            // Initial stats (read-only SELECT COUNT(*) queries).
            _ = _billingWorker.RefreshDbCountsAsync();
            _ = _erlWorker.RefreshDbCountsAsync();

            // Nothing starts automatically: both workers are Stopped when the app opens and the
            // WinCash schedule is only armed after the user clicks "Start WinCash".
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
                _erlWorker.CancelBatch();

                if (_erlWorker.IsRunning)
                {
                    // Tell the support mailbox that the worker went away. Wait a few seconds at most.
                    _erlWorker.Stop(WorkerChangeReason.Shutdown, "Application closed");
                    Task.WhenAny(_erlWorker.PendingAlert, Task.Delay(TimeSpan.FromSeconds(3))).GetAwaiter().GetResult();
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error while closing: {ex.Message}");
            }

            try
            {
                // Billing: graceful drain - requests already sent finish and their results are written to the DB;
                // claimed rows that were never sent are released. Wait at most 15 s.
                if (_billingWorker.IsRunning) _billingWorker.Stop(WorkerChangeReason.Shutdown, "Application closed");
                else _billingWorker.CancelBatch();
                Task.WhenAny(_billingWorker.DrainTask, Task.Delay(TimeSpan.FromSeconds(15))).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error while draining Billing: {ex.Message}");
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
                _billingLog.Event($"Billing performance settings saved (batch {AppSettings.BillingBatchSize}, concurrency {AppSettings.BillingConcurrency}, claim chunk {AppSettings.BillingClaimChunk}); they apply at the next Start Billing.");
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
            await _billingWorker.StartAsync(WorkerChangeReason.Manual, "Manual start by user");
        }

        private void Billing_Stop_Click(object sender, RoutedEventArgs e)
        {
            StopWorker(_billingWorker);
        }

        private async void button1_Click(object sender, RoutedEventArgs e)
        {
            ApplySettingsFromUi();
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

        private static void StopWorker(SubmitWorker worker)
        {
            if (worker.IsRunning)
                worker.Stop(WorkerChangeReason.Manual, "Manual stop by user");
            else if (worker.IsBatchActive)
                worker.CancelBatch();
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
        }

        private void LoadSettingsToUI()
        {
            client_id.Text = AppSettings.client_id ?? "5ee13adf-d438-48ac-b6f9-d30c2b0a4a62";
            client_secret.Text = AppSettings.client_secret ?? "d2786429-f801-4b93-a709-353090a5a264";
            posserial.Text = AppSettings.posserial ?? "E1EA0240-3140-49CF-AFA6-25EC735E018A";
            pososversion.Text = AppSettings.pososversion ?? "Linux";
            Limit.Text = AppSettings.StatusLimit ?? "10";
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

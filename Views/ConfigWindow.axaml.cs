using Avalonia.Controls;
using Avalonia.Interactivity;
using submitServWinCASH.Helpers;
using submitServWinCASH.Services;
using System;
using System.Globalization;
using System.Net.Mail;

namespace submitServWinCASH.Views
{
    /// <summary>
    /// Dialog to view/edit the email alert settings and the WinCash schedule times.
    /// Save persists through <see cref="SettingsManager"/> and raises <see cref="SettingsSaved"/>
    /// so the main window can apply the new values immediately.
    /// </summary>
    public partial class ConfigWindow : Window
    {
        /// <summary>Raised after the settings were validated, applied to AppSettings and saved.</summary>
        public event Action SettingsSaved;

        public ConfigWindow()
        {
            InitializeComponent();
            LoadFromSettings();
        }

        private void LoadFromSettings()
        {
            chkEnableEmailAlerts.IsChecked = AppSettings.EnableEmailAlerts;
            txtSmtpServer.Text = AppSettings.SmtpServer;
            txtSmtpPort.Text = AppSettings.SmtpPort.ToString(CultureInfo.InvariantCulture);
            txtSenderEmail.Text = AppSettings.SenderEmail;
            txtRecipientEmails.Text = AppSettings.RecipientEmails;
            txtScheduleStart.Text = AppSettings.ScheduleStartTime;
            txtScheduleStop.Text = AppSettings.ScheduleStopTime;
            txtBillingBatch.Text = AppSettings.BillingBatchSize.ToString(CultureInfo.InvariantCulture);
            txtBillingConcurrency.Text = AppSettings.BillingConcurrency.ToString(CultureInfo.InvariantCulture);
            txtBillingChunk.Text = AppSettings.BillingClaimChunk.ToString(CultureInfo.InvariantCulture);
        }

        private sealed class Values
        {
            public bool Enable;
            public string Server;
            public int Port;
            public string Sender;
            public string Recipients;
            public string Start;
            public string Stop;
            public int BillingBatch;
            public int BillingConcurrency;
            public int BillingChunk;
        }

        /// <summary>Validates the form. Returns null (and shows the error) when something is invalid.</summary>
        private Values ReadAndValidate()
        {
            txtError.Text = "";
            txtInfo.Text = "";

            var v = new Values
            {
                Enable = chkEnableEmailAlerts.IsChecked == true,
                Server = (txtSmtpServer.Text ?? "").Trim(),
                Sender = (txtSenderEmail.Text ?? "").Trim(),
                Recipients = (txtRecipientEmails.Text ?? "").Trim()
            };

            if (string.IsNullOrWhiteSpace(txtSmtpPort.Text) ||
                !int.TryParse(txtSmtpPort.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out v.Port) ||
                v.Port < 1 || v.Port > 65535)
            {
                txtError.Text = "SMTP port must be a number between 1 and 65535.";
                return null;
            }

            if (v.Enable)
            {
                if (v.Server.Length == 0) { txtError.Text = "SMTP server is required when email alerts are enabled."; return null; }
                if (!IsValidEmail(v.Sender)) { txtError.Text = "Sender email is not a valid email address."; return null; }

                var recipients = EmailAlertService.ParseRecipients(v.Recipients);
                if (recipients.Count == 0) { txtError.Text = "At least one recipient email is required when email alerts are enabled."; return null; }
                foreach (var r in recipients)
                {
                    if (!IsValidEmail(r)) { txtError.Text = $"Recipient '{r}' is not a valid email address."; return null; }
                }
            }

            if (!SettingsManager.TryParseTimeOfDay(txtScheduleStart.Text, out var start))
            {
                txtError.Text = "Auto-start time must be a time of day in HH:mm format (e.g. 04:00).";
                return null;
            }
            if (!SettingsManager.TryParseTimeOfDay(txtScheduleStop.Text, out var stop))
            {
                txtError.Text = "Auto-stop time must be a time of day in HH:mm format (e.g. 02:00).";
                return null;
            }
            if (!TryInt(txtBillingBatch.Text, 1, 500, out v.BillingBatch)) { txtError.Text = "Receipts / request must be a whole number between 1 and 500."; return null; }
            if (!TryInt(txtBillingConcurrency.Text, 1, 64, out v.BillingConcurrency)) { txtError.Text = "Concurrent requests must be a whole number between 1 and 64."; return null; }
            if (!TryInt(txtBillingChunk.Text, 10, 5000, out v.BillingChunk)) { txtError.Text = "DB claim chunk must be a whole number between 10 and 5000."; return null; }

            v.Start = start.ToString(@"hh\:mm");
            v.Stop = stop.ToString(@"hh\:mm");
            return v;
        }

        private static bool TryInt(string text, int min, int max, out int value)
        {
            return int.TryParse((text ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value) && value >= min && value <= max;
        }

        private static bool IsValidEmail(string text)
        {
            try
            {
                var a = new MailAddress(text);
                return string.Equals(a.Address, text.Trim(), StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private void Apply(Values v)
        {
            AppSettings.EnableEmailAlerts = v.Enable;
            AppSettings.SmtpServer = v.Server;
            AppSettings.SmtpPort = v.Port;
            AppSettings.SenderEmail = v.Sender;
            AppSettings.RecipientEmails = v.Recipients;
            AppSettings.ScheduleStartTime = v.Start;
            AppSettings.ScheduleStopTime = v.Stop;
            AppSettings.BillingBatchSize = v.BillingBatch;
            AppSettings.BillingConcurrency = v.BillingConcurrency;
            AppSettings.BillingClaimChunk = v.BillingChunk;
        }

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            var v = ReadAndValidate();
            if (v == null) return;

            try
            {
                Apply(v);
                SettingsManager.SaveSettings();
            }
            catch (Exception ex)
            {
                txtError.Text = $"Could not save settings: {ex.Message}";
                return;
            }

            SettingsSaved?.Invoke();
            Close();
        }

        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        /// <summary>Sends a test mail with the values currently typed in the form (nothing is saved).</summary>
        private async void TestEmail_Click(object sender, RoutedEventArgs e)
        {
            var v = ReadAndValidate();
            if (v == null) return;

            btnTestEmail.IsEnabled = false;
            try
            {
                string error = null;
                bool ok = await EmailAlertService.SendAsync(
                    v.Server, v.Port, v.Sender, v.Recipients,
                    "[submitServWinCASH] Test email",
                    $"This is a test message from submitServWinCASH on {Environment.MachineName} sent at {DateTime.Now:yyyy-MM-dd HH:mm:ss}.",
                    msg => error = msg);
                if (ok) txtInfo.Text = "Test email sent.";
                else txtError.Text = error ?? "Test email was not sent.";
            }
            finally
            {
                btnTestEmail.IsEnabled = true;
            }
        }
    }
}

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Mail;
using System.Threading.Tasks;

namespace submitServWinCASH.Services
{
    /// <summary>
    /// Sends the worker start/stop alert e-mails through System.Net.Mail.SmtpClient
    /// (anonymous relay: no credentials, no SSL). Never throws - failures are reported via the
    /// supplied log callback and the method returns false.
    /// </summary>
    public static class EmailAlertService
    {
        private const int SmtpTimeoutMs = 30000;

        public static List<string> ParseRecipients(string recipients)
        {
            var list = new List<string>();
            if (string.IsNullOrWhiteSpace(recipients)) return list;
            foreach (var part in recipients.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var s = part.Trim();
                if (s.Length > 0) list.Add(s);
            }
            return list;
        }

        public static string BuildWorkerAlertBody(string workerName, bool started, DateTime timestamp, string reason, int success, int failed, int total)
        {
            return
                $"Worker:    {workerName}\r\n" +
                $"Status:    {(started ? "Started" : "Stopped")}\r\n" +
                $"Time:      {timestamp:yyyy-MM-dd HH:mm:ss} (local time, {Environment.MachineName})\r\n" +
                $"Reason:    {reason}\r\n" +
                "\r\n" +
                "Current statistics:\r\n" +
                $"  Success: {success}\r\n" +
                $"  Failed:  {failed}\r\n" +
                $"  Total:   {total}\r\n";
        }

        /// <summary>
        /// Sends a worker started/stopped alert if alerts are enabled. Returns true if a mail was sent.
        /// </summary>
        public static Task<bool> SendWorkerAlertAsync(string workerName, bool started, string reason, int success, int failed, int total, Action<string> log)
        {
            if (!AppSettings.EnableEmailAlerts) return Task.FromResult(false);

            var now = DateTime.Now;
            string subject = $"[submitServWinCASH] {workerName} worker {(started ? "Started" : "Stopped")} - {reason}";
            string body = BuildWorkerAlertBody(workerName, started, now, reason, success, failed, total);
            return SendAsync(subject, body, log);
        }

        /// <summary>Sends an arbitrary mail using the current email settings (ignores EnableEmailAlerts).</summary>
        public static Task<bool> SendAsync(string subject, string body, Action<string> log)
        {
            return SendAsync(AppSettings.SmtpServer, AppSettings.SmtpPort, AppSettings.SenderEmail, AppSettings.RecipientEmails, subject, body, log);
        }

        /// <summary>Sends a mail using explicit SMTP values (used by the Config dialog's test button).</summary>
        public static async Task<bool> SendAsync(string smtpServer, int smtpPort, string sender, string recipientList, string subject, string body, Action<string> log)
        {
            try
            {
                var recipients = ParseRecipients(recipientList);
                if (recipients.Count == 0)
                {
                    log?.Invoke("Email alert skipped: no recipients configured.");
                    return false;
                }
                if (string.IsNullOrWhiteSpace(smtpServer) || string.IsNullOrWhiteSpace(sender))
                {
                    log?.Invoke("Email alert skipped: SMTP server or sender address not configured.");
                    return false;
                }

                // Task.Run so DNS resolution / connect never blocks the UI thread.
                await Task.Run(async () =>
                {
                    using (var message = new MailMessage())
                    using (var client = new SmtpClient(smtpServer, smtpPort))
                    {
                        message.From = new MailAddress(sender);
                        foreach (var r in recipients) message.To.Add(new MailAddress(r));
                        message.Subject = subject;
                        message.Body = body;
                        message.IsBodyHtml = false;

                        client.DeliveryMethod = SmtpDeliveryMethod.Network;
                        client.EnableSsl = false;
                        client.UseDefaultCredentials = false;
                        client.Credentials = null; // no authentication
                        client.Timeout = SmtpTimeoutMs;

                        await client.SendMailAsync(message).ConfigureAwait(false);
                    }
                }).ConfigureAwait(false);

                log?.Invoke($"Email alert sent to {string.Join(", ", recipients)} ({subject}).");
                return true;
            }
            catch (Exception ex)
            {
                try
                {
                    var inner = ex.InnerException != null ? $" -> {ex.InnerException.Message}" : "";
                    log?.Invoke($"Email alert FAILED: {ex.Message}{inner}");
                }
                catch { /* logging must never throw */ }
                return false;
            }
        }
    }
}

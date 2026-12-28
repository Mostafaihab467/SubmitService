using System;
using System.Globalization;
using System.IO;
using System.Xml.Linq;
using System.Configuration;
using SubmitServ.Models;

namespace SubmitServ.Helpers
{
    public static class SettingsManager
    {
        // NOTE: the settings folder is "SubmitServ" (the original project name, also used by main),
        // so the existing settings.xml - including the
        // saved DB connection - keeps being used and nothing needs to be migrated.
        private static readonly string AppDataFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), 
            "SubmitServ");
        
        private static readonly string SettingsFilePath = Path.Combine(AppDataFolder, "settings.xml");

        static SettingsManager()
        {
            if (!Directory.Exists(AppDataFolder))
            {
                Directory.CreateDirectory(AppDataFolder);
            }
        }

        public static void LoadSettings()
        {
            try
            {
                if (File.Exists(SettingsFilePath))
                {
                    var doc = XDocument.Load(SettingsFilePath);
                    var root = doc.Root;

                    AppSettings.client_id = GetXmlValue(root, "client_id", "5ee13adf-d438-48ac-b6f9-d30c2b0a4a62");
                    AppSettings.client_secret = GetXmlValue(root, "client_secret", "d2786429-f801-4b93-a709-353090a5a264");
                    AppSettings.posserial = GetXmlValue(root, "posserial", "E1EA0240-3140-49CF-AFA6-25EC735E018A");
                    AppSettings.pososversion = GetXmlValue(root, "pososversion", "Windows");
                    AppSettings.StatusLimit = GetXmlValue(root, "limit", "10");
                    AppSettings.connectionStr = GetXmlValue(root, "server", "Server=localhost;Database=TaxTech_Production;User Id=sa;Password=YourStrong@Passw0rd;TrustServerCertificate=True;MultipleActiveResultSets=true;");
                    AppSettings.qrURL = GetXmlValue(root, "qrURL", "https://invoicing.eta.gov.eg/receipts/search/");

                    // New settings (older settings.xml files simply don't have them -> defaults)
                    LoadAlertAndScheduleSettings(root);
                }
                else
                {
                    SetDefaults();
                    SaveSettings();
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error loading settings: {ex.Message}");
                SetDefaults();
            }
        }

        public static void SaveSettings()
        {
            try
            {
                var doc = new XDocument(
                    new XElement("Settings",
                        new XElement("client_id", AppSettings.client_id ?? string.Empty),
                        new XElement("client_secret", AppSettings.client_secret ?? string.Empty),
                        new XElement("posserial", AppSettings.posserial ?? string.Empty),
                        new XElement("pososversion", AppSettings.pososversion ?? string.Empty),
                        new XElement("limit", AppSettings.StatusLimit ?? "10"),
                        new XElement("server", AppSettings.connectionStr ?? string.Empty),
                        new XElement("qrURL", AppSettings.qrURL ?? string.Empty),

                        new XElement("EnableEmailAlerts", AppSettings.EnableEmailAlerts ? "true" : "false"),
                        new XElement("SmtpServer", AppSettings.SmtpServer ?? string.Empty),
                        new XElement("SmtpPort", AppSettings.SmtpPort.ToString(CultureInfo.InvariantCulture)),
                        new XElement("SenderEmail", AppSettings.SenderEmail ?? string.Empty),
                        new XElement("RecipientEmails", AppSettings.RecipientEmails ?? string.Empty),
                        new XElement("ScheduleStartTime", AppSettings.ScheduleStartTime ?? "04:00"),
                        new XElement("ScheduleStopTime", AppSettings.ScheduleStopTime ?? "02:00"),

                        new XElement("BillingBatchSize", AppSettings.BillingBatchSize.ToString(CultureInfo.InvariantCulture)),
                        new XElement("BillingConcurrency", AppSettings.BillingConcurrency.ToString(CultureInfo.InvariantCulture)),
                        new XElement("BillingMaxPerSecond", AppSettings.BillingMaxPerSecond.ToString(CultureInfo.InvariantCulture)),
                        new XElement("WinCashBatchSize", AppSettings.WinCashBatchSize.ToString(CultureInfo.InvariantCulture)),
                        new XElement("WinCashConcurrency", AppSettings.WinCashConcurrency.ToString(CultureInfo.InvariantCulture)),
                        new XElement("WinCashMaxPerSecond", AppSettings.WinCashMaxPerSecond.ToString(CultureInfo.InvariantCulture)),
                        new XElement("BillingClaimChunk", AppSettings.BillingClaimChunk.ToString(CultureInfo.InvariantCulture))
                    )
                );

                doc.Save(SettingsFilePath);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error saving settings: {ex.Message}");
                throw;
            }
        }

        /// <summary>
        /// Parses an "HH:mm" (or "H:mm") time of day. Returns false for anything else.
        /// </summary>
        public static bool TryParseTimeOfDay(string text, out TimeSpan time)
        {
            time = TimeSpan.Zero;
            if (string.IsNullOrWhiteSpace(text)) return false;
            if (!TimeSpan.TryParseExact(text.Trim(), new[] { @"h\:mm", @"hh\:mm" }, CultureInfo.InvariantCulture, out time))
                return false;
            return time >= TimeSpan.Zero && time < TimeSpan.FromHours(24);
        }

        private static void LoadAlertAndScheduleSettings(XElement root)
        {
            AppSettings.EnableEmailAlerts = !string.Equals(GetXmlValue(root, "EnableEmailAlerts", "true"), "false", StringComparison.OrdinalIgnoreCase);
            AppSettings.SmtpServer = GetXmlValue(root, "SmtpServer", "NC-E2K16MBX-02.MOBCORP.INTRT.COM");
            AppSettings.SmtpPort = int.TryParse(GetXmlValue(root, "SmtpPort", "25"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) && port > 0 && port <= 65535 ? port : 25;
            AppSettings.SenderEmail = GetXmlValue(root, "SenderEmail", "Ereceipt@orange.com");
            AppSettings.RecipientEmails = GetXmlValue(root, "RecipientEmails", "enterprisebackofficesupport-eg@orange.com");

            var start = GetXmlValue(root, "ScheduleStartTime", "04:00");
            var stop = GetXmlValue(root, "ScheduleStopTime", "02:00");
            AppSettings.ScheduleStartTime = TryParseTimeOfDay(start, out _) ? start : "04:00";
            AppSettings.ScheduleStopTime = TryParseTimeOfDay(stop, out _) ? stop : "02:00";

            AppSettings.BillingBatchSize = ParseClamped(GetXmlValue(root, "BillingBatchSize", "100"), 100, 1, 500);
            AppSettings.BillingConcurrency = ParseClamped(GetXmlValue(root, "BillingConcurrency", "8"), 8, 1, 64);
            AppSettings.BillingMaxPerSecond = ParseClamped(GetXmlValue(root, "BillingMaxPerSecond", "25"), 25, 1, 1000);
            AppSettings.WinCashBatchSize = ParseClamped(GetXmlValue(root, "WinCashBatchSize", "100"), 100, 1, 500);
            AppSettings.WinCashConcurrency = ParseClamped(GetXmlValue(root, "WinCashConcurrency", "8"), 8, 1, 64);
            AppSettings.WinCashMaxPerSecond = ParseClamped(GetXmlValue(root, "WinCashMaxPerSecond", "25"), 25, 1, 1000);
            AppSettings.BillingClaimChunk = ParseClamped(GetXmlValue(root, "BillingClaimChunk", "500"), 500, 10, 5000);
        }

        /// <summary>Parses an integer; falls back to <paramref name="fallback"/> if invalid and clamps to [min, max].</summary>
        public static int ParseClamped(string text, int fallback, int min, int max)
        {
            if (!int.TryParse(text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)) v = fallback;
            return Math.Max(min, Math.Min(max, v));
        }

        private static string GetXmlValue(XElement root, string elementName, string defaultValue)
        {
            var element = root?.Element(elementName);
            return !string.IsNullOrWhiteSpace(element?.Value) ? element.Value : defaultValue;
        }

        private static void SetDefaults()
        {
            AppSettings.client_id = "5ee13adf-d438-48ac-b6f9-d30c2b0a4a62";
            AppSettings.client_secret = "d2786429-f801-4b93-a709-353090a5a264";
            AppSettings.posserial = "E1EA0240-3140-49CF-AFA6-25EC735E018A";
            AppSettings.pososversion = "Windows";
            AppSettings.StatusLimit = "10";
            AppSettings.connectionStr = "Server=localhost;Database=TaxTech_Production;User Id=sa;Password=YourStrong@Passw0rd;TrustServerCertificate=True;MultipleActiveResultSets=true;";
            AppSettings.qrURL = "https://invoicing.eta.gov.eg/receipts/search/";

            AppSettings.EnableEmailAlerts = true;
            AppSettings.SmtpServer = "NC-E2K16MBX-02.MOBCORP.INTRT.COM";
            AppSettings.SmtpPort = 25;
            AppSettings.SenderEmail = "Ereceipt@orange.com";
            AppSettings.RecipientEmails = "enterprisebackofficesupport-eg@orange.com";
            AppSettings.ScheduleStartTime = "04:00";
            AppSettings.ScheduleStopTime = "02:00";

            AppSettings.BillingBatchSize = 100;
            AppSettings.BillingConcurrency = 8;
            AppSettings.BillingClaimChunk = 500;
            AppSettings.BillingMaxPerSecond = 25;
            AppSettings.WinCashBatchSize = 100;
            AppSettings.WinCashConcurrency = 8;
            AppSettings.WinCashMaxPerSecond = 25;
        }
    }
}

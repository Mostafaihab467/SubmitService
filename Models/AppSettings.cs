using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace SubmitServ
{
    public class AppSettings
    {
        public static string client_id { get; set; }
        public static string client_secret { get; set; }
        public static string posserial { get; set; }
        public static string pososversion { get; set; }
        public static string StatusLimit { get; set; }


        public static string ETAApiURL { get; set; } = "https://api.invoicing.eta.gov.eg/api/";
        public static string ETATokenURL { get; set; } = "https://id.eta.gov.eg/connect/token";
        public static string EreciptURL { get; set; }
        public static string connectionStr { get; set; }
        public static string qrURL { get; set; }

        // ---- Email alerts (EReceipt_Logs worker start/stop notifications) ----
        public static bool EnableEmailAlerts { get; set; } = true;
        public static string SmtpServer { get; set; } = "NC-E2K16MBX-02.MOBCORP.INTRT.COM";
        public static int SmtpPort { get; set; } = 25;
        public static string SenderEmail { get; set; } = "Ereceipt@orange.com";
        // Comma and/or semicolon separated list.
        public static string RecipientEmails { get; set; } = "enterprisebackofficesupport-eg@orange.com";

        // ---- EReceipt_Logs worker schedule (local time, "HH:mm") ----
        // The worker runs from ScheduleStartTime until ScheduleStopTime of the next day
        // (default 04:00 -> 02:00, i.e. it is OFF between 02:00 and 04:00).
        public static string ScheduleStartTime { get; set; } = "04:00";
        public static string ScheduleStopTime { get; set; } = "02:00";

        // ---- Worker performance (batched ETA submissions, pipeline). Applied at the next Start; the rate at once. ----
        /// <summary>Receipts per ETA submission request (1..500; also capped by the max receipts per second).</summary>
        public static int BillingBatchSize { get; set; } = 100;
        public static int WinCashBatchSize { get; set; } = 100;
        /// <summary>Concurrent ETA submission requests (1..64).</summary>
        public static int BillingConcurrency { get; set; } = 8;
        public static int WinCashConcurrency { get; set; } = 8;
        /// <summary>Maximum receipts per second sent to ETA by that worker (1..1000).</summary>
        public static int BillingMaxPerSecond { get; set; } = 25;
        public static int WinCashMaxPerSecond { get; set; } = 25;
        /// <summary>Kept for existing settings files; not used.</summary>
        public static int BillingClaimChunk { get; set; } = 500;
    }
}

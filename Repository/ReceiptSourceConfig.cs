namespace SubmitServ.Repository
{
    /// <summary>
    /// Describes one independent receipt source (which stored procedures feed/update it and
    /// which table/filter is used for the dashboard statistics). The repository and the worker
    /// are parameterized by this instead of being duplicated per source.
    /// All values are compile-time constants (never user input).
    /// </summary>
    public sealed class ReceiptSourceConfig
    {
        public string Name { get; }
        public string ForSubmitProcedure { get; }
        public string SubmittedProcedure { get; }
        public string StatsTable { get; }
        /// <summary>Extra WHERE predicate (without the leading AND) applied to both stats queries.</summary>
        public string StatsFilter { get; }

        public ReceiptSourceConfig(string name, string forSubmitProcedure, string submittedProcedure, string statsTable, string statsFilter)
        {
            Name = name;
            ForSubmitProcedure = forSubmitProcedure;
            SubmittedProcedure = submittedProcedure;
            StatsTable = statsTable;
            StatsFilter = statsFilter;
        }

        /// <summary>Original behaviour: EReceipt_Logs_Billing table (EReceiptSource = 2).</summary>
        public static readonly ReceiptSourceConfig Billing = new ReceiptSourceConfig(
            "Billing",
            "EReceipt_Logs_ForSubmit_Billing",
            "EReceipt_Logs_Submitted_Billing",
            "EReceipt_Logs_Billing",
            "EReceiptSource = 2");

        /// <summary>WinCash: EReceipt_Logs table (EReceiptSource = 1 AND IsWincashSubmit = 1).</summary>
        public static readonly ReceiptSourceConfig EReceiptLogs = new ReceiptSourceConfig(
            "EReceipt_Logs",
            "EReceipt_Logs_ForSubmit",
            "EReceipt_Logs_Submitted",
            "EReceipt_Logs",
            "EReceiptSource = 1 AND IsWincashSubmit = 1");

        /// <summary>SELECT COUNT(*) of accepted receipts (SubmitStatus = 2).</summary>
        public string AcceptedCountSql =>
            $"SELECT COUNT(*) FROM {StatsTable} WHERE SubmitStatus = 2 AND {StatsFilter}";

        /// <summary>SELECT COUNT(*) of ALL rows of the source (pending + claimed + accepted + failed) - the panel "Total".</summary>
        public string TotalCountSql =>
            $"SELECT COUNT(*) FROM {StatsTable} WHERE {StatsFilter}";

        /// <summary>SELECT COUNT(*) of failed receipts (SubmitStatus NOT IN (1, 2)).</summary>
        public string FailedCountSql =>
            $"SELECT COUNT(*) FROM {StatsTable} WHERE SubmitStatus NOT IN (1, 2) AND {StatsFilter}";
    }
}

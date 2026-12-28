namespace SubmitServ.Repository
{
    /// <summary>
    /// Describes one independent receipt source: which log table it uses and which rows of it belong to the source.
    /// The repository and the workers are parameterized by this instead of being duplicated per source.
    /// </summary>
    public sealed class ReceiptSourceConfig
    {
        public string Name { get; }
        public IReceiptStore Store { get; }

        public ReceiptSourceConfig(string name, IReceiptStore store)
        {
            Name = name;
            Store = store;
        }

        /// <summary>EReceipt_Logs_Billing table (EReceiptSource = 2).</summary>
        public static readonly ReceiptSourceConfig Billing = new ReceiptSourceConfig(
            "Billing",
            new ReceiptStore<BillingLog>(r => r.EReceiptSource == 2, "EReceiptSource = 2"));

        /// <summary>WinCash: EReceipt_Logs table (EReceiptSource = 1 AND IsWincashSubmit = 1).</summary>
        public static readonly ReceiptSourceConfig EReceiptLogs = new ReceiptSourceConfig(
            "EReceipt_Logs",
            new ReceiptStore<WinCashLog>(r => r.EReceiptSource == 1 && r.IsWincashSubmit, "EReceiptSource = 1 AND IsWincashSubmit = 1"));
    }
}

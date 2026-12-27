using Microsoft.EntityFrameworkCore;
using System;

namespace SubmitServ.Repository
{
    /// <summary>Columns shared by EReceipt_Logs and EReceipt_Logs_Billing that the service reads or writes.</summary>
    public abstract class ReceiptLog
    {
        public long LogID { get; set; }
        public long EReceiptID { get; set; }
        public string EReceiptNumber { get; set; }
        public bool IsSendTosubmit { get; set; }
        public byte SubmitStatus { get; set; }
        public byte EReceiptSource { get; set; }
        public bool IsWincashSubmit { get; set; }
        public long? JobID { get; set; }
        public string ETARequestPayload { get; set; }
        public string ETAResponsePayload { get; set; }
        public string ETAQRCode { get; set; }
        public string ETAUUID { get; set; }
        public string Error { get; set; }
    }

    public sealed class WinCashLog : ReceiptLog { }

    public sealed class BillingLog : ReceiptLog { }

    public sealed class ReceiptBasic
    {
        public long EReceiptID { get; set; }
        public string ETAUUID { get; set; }
        public string ETAQRCode { get; set; }
    }

    public sealed class ReceiptDbContext : DbContext
    {
        public DbSet<WinCashLog> WinCashLogs => Set<WinCashLog>();
        public DbSet<BillingLog> BillingLogs => Set<BillingLog>();
        public DbSet<ReceiptBasic> Receipts => Set<ReceiptBasic>();

        protected override void OnConfiguring(DbContextOptionsBuilder options)
        {
            // Read on every context, so a connection string changed in the UI applies to the next call.
            // Compatibility level 120: ids.Contains(...) becomes IN (1,2,...) instead of OPENJSON, which fails with
            // "Incorrect syntax near '$'" on databases below level 130 (the production database is one).
            options.UseSqlServer(AppSettings.connectionStr, sql => sql.CommandTimeout(120).UseCompatibilityLevel(120));
        }

        protected override void OnModelCreating(ModelBuilder model)
        {
            MapLog<WinCashLog>(model, "EReceipt_Logs", unicodeNumber: false);
            MapLog<BillingLog>(model, "EReceipt_Logs_Billing", unicodeNumber: true);

            model.Entity<ReceiptBasic>(e =>
            {
                e.ToTable("EReceipt_Basic");
                e.HasKey(x => x.EReceiptID);
                e.Property(x => x.EReceiptID).ValueGeneratedNever();
                e.Property(x => x.ETAUUID).IsUnicode(false);
                e.Property(x => x.ETAQRCode).IsUnicode(false);
            });
        }

        private static void MapLog<T>(ModelBuilder model, string table, bool unicodeNumber) where T : ReceiptLog
        {
            model.Entity<T>(e =>
            {
                e.ToTable(table);
                e.HasKey(x => x.LogID);
                e.Property(x => x.LogID).ValueGeneratedNever();
                // varchar columns must be declared, otherwise parameters are sent as nvarchar.
                e.Property(x => x.EReceiptNumber).IsUnicode(unicodeNumber);
                e.Property(x => x.ETAQRCode).IsUnicode(false);
                e.Property(x => x.ETAUUID).IsUnicode(false);
                e.Property(x => x.Error).IsUnicode(false);
            });
        }
    }
}

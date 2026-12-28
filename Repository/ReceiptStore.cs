using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using SubmitServ.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;

namespace SubmitServ.Repository
{
    /// <summary>LINQ replacement of the ForSubmit / Submitted stored procedures for one log table.</summary>
    public interface IReceiptStore
    {
        Task<List<EReceiptLogsForSubmit>> ClaimAsync(int limit, long? jobId, CancellationToken ct = default);
        Task<bool> SaveResultAsync(long logId, long receiptId, string uuid, string qrCode, string responsePayload, string error);
        Task SaveResultsAsync(IReadOnlyCollection<BillingResult> results);
        Task SavePayloadsAsync(IReadOnlyCollection<(long LogID, string Payload)> payloads);
        Task<bool> HasStatusAsync(long logId, byte status);
        Task<int> ReleaseAsync(IReadOnlyCollection<long> logIds);
        Task<int> CountAcceptedAsync(long? jobId);
        Task<int> CountFailedAsync(long? jobId);
        Task<int> CountAllAsync(long? jobId);
        Task<string> DescribePendingAsync(long? jobId);
    }

    public sealed class ReceiptStore<T> : IReceiptStore where T : ReceiptLog, new()
    {
        private readonly Expression<Func<T, bool>> _sourceFilter;
        private readonly string _sourceSql;

        /// <param name="sourceFilter">Which rows of the table belong to the source.</param>
        /// <param name="sourceSql">The same condition as SQL, for the claim statement.</param>
        public ReceiptStore(Expression<Func<T, bool>> sourceFilter, string sourceSql)
        {
            _sourceFilter = sourceFilter;
            _sourceSql = sourceSql;
        }

        private IQueryable<T> Source(ReceiptDbContext db, long? jobId)
        {
            var query = db.Set<T>().Where(_sourceFilter);
            return jobId.HasValue ? query.Where(r => r.JobID == jobId.Value) : query;
        }

        /// <summary>
        /// Same behaviour as the ForSubmit procedures: ONE statement selects the oldest pending rows, marks them
        /// IsSendTosubmit = 1 and returns them. READPAST skips rows somebody else holds a lock on (instead of waiting for
        /// them) and UPDLOCK keeps two callers from getting the same row. This is the only hand-written SQL: LINQ cannot
        /// express table hints.
        /// </summary>
        public async Task<List<EReceiptLogsForSubmit>> ClaimAsync(int limit, long? jobId, CancellationToken ct = default)
        {
            using var db = new ReceiptDbContext();
            var table = db.Model.FindEntityType(typeof(T)).GetTableName();
            var sql = $@"
WITH pending AS
(
    SELECT TOP (@limit) LogID, EReceiptID, EReceiptNumber, ETARequestPayload, IsSendTosubmit
    FROM {table} WITH (ROWLOCK, UPDLOCK, READPAST)
    WHERE IsSendTosubmit = 0 AND SubmitStatus = 1 AND EReceiptID > 0 AND ETARequestPayload IS NOT NULL
      AND {_sourceSql}{(jobId.HasValue ? " AND JobID = @jobId" : "")}
    ORDER BY LogID
)
UPDATE pending SET IsSendTosubmit = 1
OUTPUT inserted.LogID, inserted.EReceiptID, CAST(inserted.EReceiptNumber AS nvarchar(max)) AS EReceiptNumber, inserted.ETARequestPayload;";

            var parameters = new List<object> { new SqlParameter("@limit", limit) };
            if (jobId.HasValue) parameters.Add(new SqlParameter("@jobId", jobId.Value));

            // Cancelled or failed before the commit = nothing stays claimed.
            using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            var rows = await db.Database.SqlQueryRaw<ClaimRow>(sql, parameters.ToArray()).ToListAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);

            // OUTPUT has no guaranteed order.
            return rows.OrderBy(r => r.LogID).Select(r => new EReceiptLogsForSubmit
            {
                LogID = r.LogID,
                EReceiptID = r.EReceiptID,
                EReceiptNumber = r.EReceiptNumber,
                ETARequestPayload = r.ETARequestPayload
            }).ToList();
        }

        private sealed class ClaimRow
        {
            public long LogID { get; set; }
            public long EReceiptID { get; set; }
            public string EReceiptNumber { get; set; }
            public string ETARequestPayload { get; set; }
        }

        /// <summary>Why a claim can return nothing: row counts behind each condition of the claim.</summary>
        public async Task<string> DescribePendingAsync(long? jobId)
        {
            using var db = new ReceiptDbContext();
            var waiting = Source(db, jobId).Where(r => r.SubmitStatus == 1);
            int claimed = await waiting.CountAsync(r => r.IsSendTosubmit).ConfigureAwait(false);
            int notSendable = await waiting.CountAsync(r => !r.IsSendTosubmit && (r.EReceiptID <= 0 || r.ETARequestPayload == null)).ConfigureAwait(false);
            int ready = await waiting.CountAsync(r => !r.IsSendTosubmit && r.EReceiptID > 0 && r.ETARequestPayload != null).ConfigureAwait(false);
            int all = await Source(db, jobId).CountAsync().ConfigureAwait(false);
            return $"{all} row(s) in the source; waiting for a result (SubmitStatus 1): {ready} ready to send, " +
                   $"{claimed} already claimed (IsSendTosubmit = 1), {notSendable} without payload or EReceiptID";
        }

        /// <summary>Writes one result to the log row and EReceipt_Basic. False when the log row does not exist.</summary>
        public async Task<bool> SaveResultAsync(long logId, long receiptId, string uuid, string qrCode, string responsePayload, string error)
        {
            byte status = string.IsNullOrEmpty(error) ? (byte)2 : (byte)3;

            using var db = new ReceiptDbContext();
            using var tx = await db.Database.BeginTransactionAsync().ConfigureAwait(false);

            int rows = await db.Set<T>().Where(r => r.LogID == logId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.SubmitStatus, status)
                    .SetProperty(r => r.IsSendTosubmit, true)
                    .SetProperty(r => r.ETAUUID, uuid)
                    .SetProperty(r => r.ETAQRCode, qrCode)
                    .SetProperty(r => r.Error, error)
                    .SetProperty(r => r.ETAResponsePayload, responsePayload)).ConfigureAwait(false);
            if (rows == 0) return false;

            await db.Receipts.Where(b => b.EReceiptID == receiptId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(b => b.ETAUUID, uuid)
                    .SetProperty(b => b.ETAQRCode, qrCode)).ConfigureAwait(false);

            await tx.CommitAsync().ConfigureAwait(false);
            return true;
        }

        /// <summary>Writes a batch in one transaction (EF groups the updates into few round trips). Throws if any row is missing.</summary>
        public async Task SaveResultsAsync(IReadOnlyCollection<BillingResult> results)
        {
            using var db = new ReceiptDbContext();
            var receipts = new Dictionary<long, ReceiptBasic>();
            foreach (var result in results)
            {
                var log = new T { LogID = result.LogID };
                var entry = db.Attach(log);
                log.SubmitStatus = string.IsNullOrEmpty(result.Error) ? (byte)2 : (byte)3;
                log.IsSendTosubmit = true;
                log.ETAUUID = result.ETAUUID ?? "";
                log.ETAQRCode = result.ETAQRCode ?? "";
                log.Error = result.Error ?? "";
                log.ETAResponsePayload = result.ETAResponsePayload ?? "";
                entry.Property(x => x.SubmitStatus).IsModified = true;
                entry.Property(x => x.IsSendTosubmit).IsModified = true;
                entry.Property(x => x.ETAUUID).IsModified = true;
                entry.Property(x => x.ETAQRCode).IsModified = true;
                entry.Property(x => x.Error).IsModified = true;
                entry.Property(x => x.ETAResponsePayload).IsModified = true;

                if (!receipts.TryGetValue(result.EReceiptID, out var basic))
                {
                    basic = new ReceiptBasic { EReceiptID = result.EReceiptID };
                    db.Attach(basic);
                    receipts.Add(result.EReceiptID, basic);
                }
                basic.ETAUUID = log.ETAUUID;
                basic.ETAQRCode = log.ETAQRCode;
                db.Entry(basic).Property(x => x.ETAUUID).IsModified = true;
                db.Entry(basic).Property(x => x.ETAQRCode).IsModified = true;
            }
            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        /// <summary>Stores a rebuilt ETARequestPayload (new date and UUID), all rows in one transaction.</summary>
        public async Task SavePayloadsAsync(IReadOnlyCollection<(long LogID, string Payload)> payloads)
        {
            using var db = new ReceiptDbContext();
            foreach (var (logId, payload) in payloads)
            {
                var log = new T { LogID = logId };
                var entry = db.Attach(log);
                log.ETARequestPayload = payload;
                entry.Property(x => x.ETARequestPayload).IsModified = true;
            }
            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        public async Task<bool> HasStatusAsync(long logId, byte status)
        {
            using var db = new ReceiptDbContext();
            return await db.Set<T>().AnyAsync(r => r.LogID == logId && r.IsSendTosubmit && r.SubmitStatus == status).ConfigureAwait(false);
        }

        /// <summary>Gives claimed rows that have no result back to pending.</summary>
        public async Task<int> ReleaseAsync(IReadOnlyCollection<long> logIds)
        {
            using var db = new ReceiptDbContext();
            var ids = logIds.ToList();
            return await Source(db, null)
                .Where(r => ids.Contains(r.LogID) && r.IsSendTosubmit && r.SubmitStatus == 1)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.IsSendTosubmit, false)).ConfigureAwait(false);
        }

        public async Task<int> CountAcceptedAsync(long? jobId)
        {
            using var db = new ReceiptDbContext();
            return await Source(db, jobId).CountAsync(r => r.SubmitStatus == 2).ConfigureAwait(false);
        }

        public async Task<int> CountFailedAsync(long? jobId)
        {
            using var db = new ReceiptDbContext();
            return await Source(db, jobId).CountAsync(r => r.SubmitStatus != 1 && r.SubmitStatus != 2).ConfigureAwait(false);
        }

        public async Task<int> CountAllAsync(long? jobId)
        {
            using var db = new ReceiptDbContext();
            return await Source(db, jobId).CountAsync().ConfigureAwait(false);
        }
    }
}

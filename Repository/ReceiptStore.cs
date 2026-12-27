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
    }

    public sealed class ReceiptStore<T> : IReceiptStore where T : ReceiptLog, new()
    {
        private const int ClaimAttempts = 5;

        private readonly Expression<Func<T, bool>> _sourceFilter;

        public ReceiptStore(Expression<Func<T, bool>> sourceFilter)
        {
            _sourceFilter = sourceFilter;
        }

        private IQueryable<T> Source(ReceiptDbContext db, long? jobId)
        {
            var query = db.Set<T>().Where(_sourceFilter);
            return jobId.HasValue ? query.Where(r => r.JobID == jobId.Value) : query;
        }

        public async Task<List<EReceiptLogsForSubmit>> ClaimAsync(int limit, long? jobId, CancellationToken ct = default)
        {
            using var db = new ReceiptDbContext();
            for (int attempt = 0; attempt < ClaimAttempts; attempt++)
            {
                using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

                var rows = await Source(db, jobId)
                    .Where(r => !r.IsSendTosubmit && r.SubmitStatus == 1 && r.EReceiptID > 0 && r.ETARequestPayload != null)
                    .OrderBy(r => r.LogID)
                    .Take(limit)
                    .Select(r => new EReceiptLogsForSubmit
                    {
                        LogID = r.LogID,
                        EReceiptID = r.EReceiptID,
                        EReceiptNumber = r.EReceiptNumber,
                        ETARequestPayload = r.ETARequestPayload
                    })
                    .ToListAsync(ct).ConfigureAwait(false);
                if (rows.Count == 0) return rows;

                var ids = rows.Select(r => r.LogID.Value).ToList();
                int claimed = await db.Set<T>()
                    .Where(r => ids.Contains(r.LogID) && !r.IsSendTosubmit && r.SubmitStatus == 1)
                    .ExecuteUpdateAsync(s => s.SetProperty(r => r.IsSendTosubmit, true), ct).ConfigureAwait(false);

                // All or nothing: a smaller number means another caller took some of these rows first.
                if (claimed == ids.Count)
                {
                    await tx.CommitAsync(ct).ConfigureAwait(false);
                    return rows;
                }
                await tx.RollbackAsync(ct).ConfigureAwait(false);
            }
            return new List<EReceiptLogsForSubmit>();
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

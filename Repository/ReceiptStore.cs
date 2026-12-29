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
    /// <summary>
    /// Notes kept in the Error column of rows that are still pending (SubmitStatus = 1). A result (accepted/rejected)
    /// overwrites them. Error is varchar(50) in EReceipt_Logs_Billing: keep them short.
    /// </summary>
    public static class PendingNote
    {
        /// <summary>Written before a receipt is posted: ETA may have it, so it must never get another UUID.</summary>
        public const string Sent = "Sent to ETA, no answer saved";

        /// <summary>Not claimed until somebody checks the ETA portal and clears Error (or records the acceptance).</summary>
        public const string HeldUnanswered = "Held: sent without answer, check ETA portal";

        /// <summary>ETA accepted it before and it is too old to send unchanged (or the resend was refused): never a new UUID.</summary>
        public const string HeldAccepted = "Held: accepted before, check ETA portal";
    }

    /// <summary>LINQ replacement of the ForSubmit / Submitted stored procedures for one log table.</summary>
    public interface IReceiptStore
    {
        Task<List<EReceiptLogsForSubmit>> ClaimAsync(int limit, long? jobId, CancellationToken ct = default);
        Task<bool> SaveResultAsync(long logId, long receiptId, string uuid, string qrCode, string responsePayload, string error);
        Task SaveResultsAsync(IReadOnlyCollection<BillingResult> results);
        Task SavePayloadsAsync(IReadOnlyCollection<(long LogID, string Payload)> payloads);
        Task<bool> HasStatusAsync(long logId, byte status);
        Task<int> ReleaseAsync(IReadOnlyCollection<long> logIds);
        Task SetPendingNoteAsync(IReadOnlyCollection<long> logIds, string note);
        Task<int> HoldAsync(IReadOnlyCollection<long> logIds, string note);
        Task<int> CountAcceptedAsync(long? jobId);
        Task<int> CountFailedAsync(long? jobId);
        Task<int> CountAllAsync(long? jobId);
        Task<string> DescribePendingAsync(long? jobId);
    }

    public sealed class ReceiptStore<T> : IReceiptStore where T : ReceiptLog, new()
    {
        private readonly Expression<Func<T, bool>> _sourceFilter;
        private const int MaxClaimAttempts = 5;
        private const int IdsPerStatement = 1000;   // ids are written into the statement as IN (1,2,...)

        /// <param name="sourceFilter">Which rows of the table belong to the source.</param>
        public ReceiptStore(Expression<Func<T, bool>> sourceFilter)
        {
            _sourceFilter = sourceFilter;
        }

        private IQueryable<T> Source(ReceiptDbContext db, long? jobId)
        {
            var query = db.Set<T>().Where(_sourceFilter);
            return jobId.HasValue ? query.Where(r => r.JobID == jobId.Value) : query;
        }

        /// <summary>Rows that may be claimed: pending, not claimed, sendable and not held.</summary>
        private IQueryable<T> Ready(ReceiptDbContext db, long? jobId)
        {
            return Source(db, jobId).Where(r => !r.IsSendTosubmit && r.SubmitStatus == 1 && r.EReceiptID > 0
                && r.ETARequestPayload != null && (r.Error == null || (r.Error != PendingNote.HeldUnanswered && r.Error != PendingNote.HeldAccepted)));
        }

        /// <summary>
        /// Marks the oldest ready rows IsSendTosubmit = 1 and returns them. Two callers can never get the same row: the
        /// update only touches rows that are still unclaimed and locks them until the commit, and unless it took every
        /// selected row the whole claim is rolled back and tried again.
        /// </summary>
        public async Task<List<EReceiptLogsForSubmit>> ClaimAsync(int limit, long? jobId, CancellationToken ct = default)
        {
            for (int attempt = 1; attempt <= MaxClaimAttempts; attempt++)
            {
                using var db = new ReceiptDbContext();
                // Cancelled or failed before the commit = nothing stays claimed.
                using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

                var ids = await Ready(db, jobId).OrderBy(r => r.LogID).Select(r => r.LogID).Take(limit).ToListAsync(ct).ConfigureAwait(false);
                if (ids.Count == 0) return new List<EReceiptLogsForSubmit>();

                var rows = new List<EReceiptLogsForSubmit>(ids.Count);
                bool complete = true;
                foreach (var part in ids.Chunk(IdsPerStatement).Select(p => p.ToList()))
                {
                    int updated = await Ready(db, jobId).Where(r => part.Contains(r.LogID))
                        .ExecuteUpdateAsync(s => s.SetProperty(r => r.IsSendTosubmit, true), ct).ConfigureAwait(false);
                    if (updated != part.Count) { complete = false; break; }   // somebody else took some of them

                    // Read after the update: the rows are locked, so this is the payload that will be sent.
                    rows.AddRange(await db.Set<T>().AsNoTracking().Where(r => part.Contains(r.LogID))
                        .Select(r => new EReceiptLogsForSubmit
                        {
                            LogID = r.LogID,
                            EReceiptID = r.EReceiptID,
                            EReceiptNumber = r.EReceiptNumber,
                            ETARequestPayload = r.ETARequestPayload,
                            Error = r.Error,
                            // the saved answer of an earlier acceptance survives a reset of SubmitStatus
                            AcceptedBefore = r.ETAResponsePayload != null && r.ETAResponsePayload.Contains("\"acceptedDocuments\":[{")
                        }).ToListAsync(ct).ConfigureAwait(false));
                }

                if (complete)
                {
                    await tx.CommitAsync(ct).ConfigureAwait(false);
                    return rows.OrderBy(r => r.LogID).ToList();
                }
                await tx.RollbackAsync(ct).ConfigureAwait(false);
                await Task.Delay(Random.Shared.Next(20, 100) * attempt, ct).ConfigureAwait(false);
            }
            throw new InvalidOperationException("another process is claiming the same receipts; nothing was claimed");
        }

        /// <summary>Why a claim can return nothing: row counts behind each condition of the claim.</summary>
        public async Task<string> DescribePendingAsync(long? jobId)
        {
            using var db = new ReceiptDbContext();
            var waiting = Source(db, jobId).Where(r => r.SubmitStatus == 1);
            int claimed = await waiting.CountAsync(r => r.IsSendTosubmit).ConfigureAwait(false);
            int notSendable = await waiting.CountAsync(r => !r.IsSendTosubmit && (r.EReceiptID <= 0 || r.ETARequestPayload == null)).ConfigureAwait(false);
            int held = await waiting.CountAsync(r => !r.IsSendTosubmit && r.EReceiptID > 0 && r.ETARequestPayload != null
                && (r.Error == PendingNote.HeldUnanswered || r.Error == PendingNote.HeldAccepted)).ConfigureAwait(false);
            int ready = await Ready(db, jobId).CountAsync().ConfigureAwait(false);
            int all = await Source(db, jobId).CountAsync().ConfigureAwait(false);
            return $"{all} row(s) in the source; waiting for a result (SubmitStatus 1): {ready} ready to send, {held} held (see the Error column), " +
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

        /// <summary>Sets (or clears, with "") the note of rows that have no result yet. Throws when it cannot be written.</summary>
        public async Task SetPendingNoteAsync(IReadOnlyCollection<long> logIds, string note)
        {
            using var db = new ReceiptDbContext();
            var ids = logIds.ToList();
            await Source(db, null)
                .Where(r => ids.Contains(r.LogID) && r.SubmitStatus == 1)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.Error, note)).ConfigureAwait(false);
        }

        /// <summary>Gives claimed rows back with a note, so they are not claimed again.</summary>
        public async Task<int> HoldAsync(IReadOnlyCollection<long> logIds, string note)
        {
            using var db = new ReceiptDbContext();
            var ids = logIds.ToList();
            return await Source(db, null)
                .Where(r => ids.Contains(r.LogID) && r.IsSendTosubmit && r.SubmitStatus == 1)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.Error, note)
                    .SetProperty(r => r.IsSendTosubmit, false)).ConfigureAwait(false);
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

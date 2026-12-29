using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SubmitServ.Repository
{
    /// <summary>One claimed Billing row (only the columns the pipeline needs).</summary>
    public sealed class BillingClaimedRow
    {
        public long LogID { get; set; }
        public long EReceiptID { get; set; }
        public string EReceiptNumber { get; set; }
        public string ETARequestPayload { get; set; }
        /// <summary>An earlier POST of this row has no saved answer: ETA may already have the receipt under its current UUID.</summary>
        public bool SentUnanswered { get; set; }
        /// <summary>ETA accepted this row before: it must never get another UUID.</summary>
        public bool AcceptedBefore { get; set; }
    }

    public enum BillingOutcome { Accepted, Rejected, Failed }

    /// <summary>Row counts of the Billing source as they are in the DB right now.</summary>
    public sealed class BillingDbStats
    {
        public int Total { get; set; }
        public int Accepted { get; set; }
        public int Failed { get; set; }
    }

    /// <summary>Per-receipt result to write back (same values the legacy per-row proc received).</summary>
    public sealed class BillingResult
    {
        public long LogID { get; set; }
        public long EReceiptID { get; set; }
        public string ETAUUID { get; set; }
        public string ETAQRCode { get; set; }
        public string ETAResponsePayload { get; set; }
        public string Error { get; set; }
        public BillingOutcome Outcome { get; set; }
    }

    /// <summary>
    /// Data access used by the pipeline worker (Billing and WinCash), through the <see cref="ReceiptStore{T}"/> of its source.
    /// </summary>
    public sealed class BillingBatchRepository
    {
        private readonly ReceiptSourceConfig _source;
        private readonly EreciptsRepository _single;
        private IReceiptStore Store => _source.Store;

        public BillingBatchRepository(ReceiptSourceConfig source)
        {
            _source = source;
            _single = new EreciptsRepository(source);
            // One file per source: the two tables have overlapping LogIDs.
            SpillFilePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SubmitServ",
                (source == ReceiptSourceConfig.Billing ? "billing" : "wincash") + "_unwritten.jsonl");
        }

        /// <summary>Why the last row-by-row write failed (null when nothing failed).</summary>
        public Exception LastWriteError { get; private set; }

        /// <summary>When set, only receipts of this job are claimed and counted (null = all jobs).</summary>
        public long? JobId { get; set; }

        // ------------------------------------------------------------------ claim

        /// <summary>Claims up to <paramref name="count"/> pending rows (sets IsSendTosubmit = 1) and returns them.</summary>
        public async Task<List<BillingClaimedRow>> ClaimAsync(int count, CancellationToken ct)
        {
            var rows = await Store.ClaimAsync(count, JobId, ct).ConfigureAwait(false);
            return rows.Select(r => new BillingClaimedRow
            {
                LogID = r.LogID.Value,
                EReceiptID = r.EReceiptID.Value,
                EReceiptNumber = r.EReceiptNumber,
                ETARequestPayload = r.ETARequestPayload,
                SentUnanswered = r.Error == PendingNote.Sent,
                AcceptedBefore = r.AcceptedBefore
            }).ToList();
        }

        public Task<string> DescribePendingAsync() => Store.DescribePendingAsync(JobId);

        // ------------------------------------------------------------------ stats (read-only)

        /// <summary>Returns null on error (the caller keeps the previous values instead of showing 0).</summary>
        public async Task<BillingDbStats> GetStatsAsync()
        {
            try
            {
                return new BillingDbStats
                {
                    Total = await Store.CountAllAsync(JobId).ConfigureAwait(false),
                    Accepted = await Store.CountAcceptedAsync(JobId).ConfigureAwait(false),
                    Failed = await Store.CountFailedAsync(JobId).ConfigureAwait(false)
                };
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[{_source.Name}] Stats query error: {ex.Message}");
            }
            return null;
        }

        // ------------------------------------------------------------------ write-back

        /// <summary>
        /// Writes a whole batch in one transaction; if that fails, row by row so one bad row cannot block the
        /// others. Returns the results that could NOT be written.
        /// </summary>
        public async Task<List<BillingResult>> WriteBackAsync(IList<BillingResult> results)
        {
            var failed = new List<BillingResult>();
            if (results == null || results.Count == 0) return failed;

            try
            {
                await Store.SaveResultsAsync(results.ToList()).ConfigureAwait(false);
                return failed;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[{_source.Name}] Batch write failed, writing row by row: {ex.GetBaseException().Message}");
            }

            foreach (var r in results)
            {
                bool ok = await _single.ETALogsAsync(r.LogID, r.EReceiptID, r.ETAUUID, r.ETAQRCode, r.ETAResponsePayload, r.Error, ex => LastWriteError = ex).ConfigureAwait(false);
                if (!ok) failed.Add(r);
            }
            return failed;
        }

        /// <summary>Stores rebuilt request payloads (new date and UUID) before they are sent.</summary>
        public Task SavePayloadsAsync(IReadOnlyCollection<(long LogID, string Payload)> payloads) => Store.SavePayloadsAsync(payloads);

        // ------------------------------------------------------------------ release claimed rows

        /// <summary>Gives unprocessed claimed rows back (IsSendTosubmit = 0). Returns the number released.</summary>
        public async Task<int> ReleaseAsync(IReadOnlyCollection<long> logIds)
        {
            if (logIds == null || logIds.Count == 0) return 0;
            return await Store.ReleaseAsync(logIds).ConfigureAwait(false);
        }

        // ------------------------------------------------------------------ notes on pending rows

        /// <summary>Must succeed BEFORE the rows are posted; throws otherwise.</summary>
        public Task MarkSentAsync(IReadOnlyCollection<long> logIds) => Store.SetPendingNoteAsync(logIds, PendingNote.Sent);

        /// <summary>For rows that certainly did not reach ETA.</summary>
        public Task ClearSentAsync(IReadOnlyCollection<long> logIds) => Store.SetPendingNoteAsync(logIds, "");

        public Task<int> HoldAsync(IReadOnlyCollection<long> logIds, string note) => Store.HoldAsync(logIds, note);

        // ------------------------------------------------------------------ local spill file

        /// <summary>
        /// Results that were accepted/rejected by ETA but could not be written to the DB (DB down) are appended
        /// here and replayed at the next Start, so a response is never lost.
        /// </summary>
        public string SpillFilePath { get; }

        private static readonly object SpillLock = new object();

        public void Spill(IEnumerable<BillingResult> results)
        {
            try
            {
                lock (SpillLock)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(SpillFilePath));
                    File.AppendAllLines(SpillFilePath, results.Select(r => JsonConvert.SerializeObject(r)));
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[{_source.Name}] Could not spill results to {SpillFilePath}: {ex.Message}");
            }
        }

        /// <summary>Reads (and removes) the spill file. Returns an empty list if there is none.</summary>
        public List<BillingResult> TakeSpilled()
        {
            var list = new List<BillingResult>();
            try
            {
                lock (SpillLock)
                {
                    if (!File.Exists(SpillFilePath)) return list;
                    foreach (var line in File.ReadAllLines(SpillFilePath))
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        var r = JsonConvert.DeserializeObject<BillingResult>(line);
                        if (r != null) list.Add(r);
                    }
                    File.Delete(SpillFilePath);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[{_source.Name}] Could not read spill file: {ex.Message}");
            }
            return list;
        }
    }
}

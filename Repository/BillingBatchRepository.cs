using Microsoft.Data.SqlClient;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Data;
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
    /// Data access used ONLY by the Billing pipeline worker. The WinCash worker keeps using
    /// <see cref="EreciptsRepository"/> unchanged. Every new stored procedure is optional: if it does
    /// not exist yet (sql/billing_performance.sql not applied) the code falls back to the existing
    /// Billing procedures so the app keeps working.
    /// </summary>
    public sealed class BillingBatchRepository
    {
        private const string SlimClaimProc = "EReceipt_Logs_ForSubmit_Billing_Slim";
        private const string LegacyClaimProc = "EReceipt_Logs_ForSubmit_Billing";
        private const string BulkWriteProc = "EReceipt_Logs_Submitted_Billing_Bulk";
        private const string ReleaseProc = "EReceipt_Logs_Release_Billing";
        private const string ReleaseStaleProc = "EReceipt_Logs_ReleaseStale_Billing";

        // SQL error numbers meaning "object does not exist yet".
        private const int ErrProcNotFound = 2812;
        private const int ErrTypeNotFound = 2715;

        private readonly EreciptsRepository _legacy = new EreciptsRepository(ReceiptSourceConfig.Billing);

        private volatile bool _slimClaimMissing;
        private volatile bool _bulkWriteMissing;
        private volatile bool _releaseMissing;
        private volatile bool _releaseStaleMissing;

        /// <summary>Forget "proc missing" results (called at every Start so newly applied SQL is picked up).</summary>
        public void ResetProbes()
        {
            _slimClaimMissing = false;
            _bulkWriteMissing = false;
            _releaseMissing = false;
            _releaseStaleMissing = false;
        }

        public bool UsingSlimClaim => !_slimClaimMissing;
        public bool UsingBulkWrite => !_bulkWriteMissing;

        private static bool IsMissingObject(SqlException ex) =>
            ex.Number == ErrProcNotFound || ex.Number == ErrTypeNotFound ||
            ex.Errors.Cast<SqlError>().Any(e => e.Number == ErrProcNotFound || e.Number == ErrTypeNotFound);

        // ------------------------------------------------------------------ claim

        /// <summary>
        /// Claims up to <paramref name="count"/> pending rows (sets IsSendTosubmit = 1) and returns them.
        /// Uses the slim proc if installed, otherwise the existing EReceipt_Logs_ForSubmit_Billing.
        /// </summary>
        public async Task<List<BillingClaimedRow>> ClaimAsync(int count, CancellationToken ct)
        {
            if (!_slimClaimMissing)
            {
                try
                {
                    return await ExecClaimAsync(SlimClaimProc, count, ct).ConfigureAwait(false);
                }
                catch (SqlException ex) when (IsMissingObject(ex))
                {
                    _slimClaimMissing = true;
                }
            }
            return await ExecClaimAsync(LegacyClaimProc, count, ct).ConfigureAwait(false);
        }

        private static async Task<List<BillingClaimedRow>> ExecClaimAsync(string proc, int count, CancellationToken ct)
        {
            var rows = new List<BillingClaimedRow>(Math.Min(count, 5000));
            using (var connection = new SqlConnection(AppSettings.connectionStr))
            using (var command = new SqlCommand(proc, connection))
            {
                command.CommandType = CommandType.StoredProcedure;
                command.CommandTimeout = 120;
                command.Parameters.Add("@CountOfRecoreds", SqlDbType.Int).Value = count;

                await connection.OpenAsync(ct).ConfigureAwait(false);
                using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
                {
                    int oLog = reader.GetOrdinal("LogID");
                    int oRec = reader.GetOrdinal("EReceiptID");
                    int oNum = reader.GetOrdinal("EReceiptNumber");
                    int oPay = reader.GetOrdinal("ETARequestPayload");
                    while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        rows.Add(new BillingClaimedRow
                        {
                            LogID = reader.GetInt64(oLog),
                            EReceiptID = reader.GetInt64(oRec),
                            EReceiptNumber = reader.IsDBNull(oNum) ? null : reader.GetString(oNum),
                            ETARequestPayload = reader.IsDBNull(oPay) ? null : reader.GetString(oPay)
                        });
                    }
                }
            }
            return rows;
        }

        // ------------------------------------------------------------------ stats (read-only)

        /// <summary>
        /// One read-only query for both counters. Same numbers as the two legacy COUNT(*) queries:
        /// accepted = SubmitStatus = 2, failed = SubmitStatus NOT IN (1,2), both with EReceiptSource = 2.
        /// Returns null on error (the caller keeps the previous values instead of showing 0).
        /// </summary>
        public async Task<BillingDbStats> GetStatsAsync()
        {
            // Total = ALL rows of the source (pending + claimed + accepted + failed); it used to be accepted + failed only.
            const string sql =
                "SELECT COUNT(*), COUNT(CASE WHEN SubmitStatus = 2 THEN 1 END), COUNT(CASE WHEN SubmitStatus NOT IN (1, 2) THEN 1 END) " +
                "FROM EReceipt_Logs_Billing WHERE EReceiptSource = 2";
            try
            {
                using (var connection = new SqlConnection(AppSettings.connectionStr))
                using (var command = new SqlCommand(sql, connection))
                {
                    command.CommandTimeout = 120;
                    await connection.OpenAsync().ConfigureAwait(false);
                    using (var reader = await command.ExecuteReaderAsync().ConfigureAwait(false))
                    {
                        if (await reader.ReadAsync().ConfigureAwait(false))
                            return new BillingDbStats { Total = reader.GetInt32(0), Accepted = reader.GetInt32(1), Failed = reader.GetInt32(2) };
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Billing] Stats query error: {ex.Message}");
            }
            return null;
        }

        // ------------------------------------------------------------------ write-back

        private static DataTable BuildResultTable(IEnumerable<BillingResult> results)
        {
            var table = new DataTable();
            table.Columns.Add("LogID", typeof(long));
            table.Columns.Add("EReceiptID", typeof(long));
            table.Columns.Add("ETAUUID", typeof(string));
            table.Columns.Add("ETAQRCode", typeof(string));
            table.Columns.Add("ETAResponsePayload", typeof(string));
            table.Columns.Add("Error", typeof(string));
            foreach (var r in results)
            {
                table.Rows.Add(r.LogID, r.EReceiptID,
                    (object)r.ETAUUID ?? DBNull.Value, (object)r.ETAQRCode ?? DBNull.Value,
                    (object)r.ETAResponsePayload ?? DBNull.Value, (object)(r.Error ?? "") ?? DBNull.Value);
            }
            return table;
        }

        /// <summary>
        /// Writes a whole batch of results with ONE call (table-valued parameter) when
        /// EReceipt_Logs_Submitted_Billing_Bulk exists; otherwise falls back to the existing per-row
        /// EReceipt_Logs_Submitted_Billing. Returns the results that could NOT be written.
        /// </summary>
        public async Task<List<BillingResult>> WriteBackAsync(IList<BillingResult> results)
        {
            var failed = new List<BillingResult>();
            if (results == null || results.Count == 0) return failed;

            if (!_bulkWriteMissing)
            {
                try
                {
                    using (var connection = new SqlConnection(AppSettings.connectionStr))
                    using (var command = new SqlCommand(BulkWriteProc, connection))
                    {
                        command.CommandType = CommandType.StoredProcedure;
                        command.CommandTimeout = 120;
                        var p = command.Parameters.Add("@Results", SqlDbType.Structured);
                        p.TypeName = "dbo.BillingSubmitResult";
                        p.Value = BuildResultTable(results);

                        await connection.OpenAsync().ConfigureAwait(false);
                        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
                    }
                    return failed;
                }
                catch (SqlException ex) when (IsMissingObject(ex))
                {
                    _bulkWriteMissing = true;
                }
            }

            // Fallback: existing per-row procedure (a few rows in parallel).
            using (var gate = new SemaphoreSlim(4))
            {
                var tasks = results.Select(async r =>
                {
                    await gate.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        bool ok = await _legacy.ETALogsAsync(r.LogID, r.EReceiptID, r.ETAUUID ?? "", r.ETAQRCode ?? "", r.ETAResponsePayload ?? "", r.Error ?? "").ConfigureAwait(false);
                        if (!ok) lock (failed) failed.Add(r);
                    }
                    finally { gate.Release(); }
                }).ToList();
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            return failed;
        }

        // ------------------------------------------------------------------ release claimed rows

        /// <summary>
        /// Gives unprocessed claimed rows back (IsSendTosubmit = 0). Returns the number released, or -1 if
        /// EReceipt_Logs_Release_Billing is not installed (the rows then stay claimed until the stale-lease
        /// reset or the manual reset in sql/billing_performance.sql).
        /// </summary>
        public async Task<int> ReleaseAsync(IReadOnlyCollection<long> logIds)
        {
            if (logIds == null || logIds.Count == 0) return 0;
            if (_releaseMissing) return await ReleaseInlineAsync(logIds).ConfigureAwait(false);
            try
            {
                var table = new DataTable();
                table.Columns.Add("LogID", typeof(long));
                foreach (var id in logIds) table.Rows.Add(id);

                using (var connection = new SqlConnection(AppSettings.connectionStr))
                using (var command = new SqlCommand(ReleaseProc, connection))
                {
                    command.CommandType = CommandType.StoredProcedure;
                    command.CommandTimeout = 120;
                    var p = command.Parameters.Add("@LogIDs", SqlDbType.Structured);
                    p.TypeName = "dbo.BillingLogIdList";
                    p.Value = table;
                    await connection.OpenAsync().ConfigureAwait(false);
                    var scalar = await command.ExecuteScalarAsync().ConfigureAwait(false);
                    return scalar == null || scalar == DBNull.Value ? logIds.Count : Convert.ToInt32(scalar);
                }
            }
            catch (SqlException ex) when (IsMissingObject(ex))
            {
                _releaseMissing = true;
            }

            // The release proc is not installed yet (sql/billing_performance.sql not applied). Do NOT leave the rows
            // claimed forever (that is how thousands of rows got stranded before): hand the claim flag back directly.
            return await ReleaseInlineAsync(logIds).ConfigureAwait(false);
        }

        /// <summary>
        /// Fallback for a missing EReceipt_Logs_Release_Billing: clears ONLY the claim flag of rows that are still
        /// claimed and pending (IsSendTosubmit = 1, SubmitStatus = 1). Ids are numeric (no injection possible).
        /// </summary>
        private static async Task<int> ReleaseInlineAsync(IReadOnlyCollection<long> logIds)
        {
            int total = 0;
            var all = logIds.ToList();
            using (var connection = new SqlConnection(AppSettings.connectionStr))
            {
                await connection.OpenAsync().ConfigureAwait(false);
                for (int i = 0; i < all.Count; i += 500)
                {
                    var chunk = all.Skip(i).Take(500);
                    string sql = "UPDATE dbo.EReceipt_Logs_Billing SET IsSendTosubmit = 0 " +
                                 "WHERE IsSendTosubmit = 1 AND SubmitStatus = 1 AND EReceiptSource = 2 AND LogID IN (" +
                                 string.Join(",", chunk.Select(id => id.ToString(System.Globalization.CultureInfo.InvariantCulture))) + ")";
                    using (var command = new SqlCommand(sql, connection))
                    {
                        command.CommandTimeout = 120;
                        total += await command.ExecuteNonQueryAsync().ConfigureAwait(false);
                    }
                }
            }
            return total;
        }

        /// <summary>
        /// Crash recovery: releases rows claimed longer than <paramref name="olderThanMinutes"/> ago that never
        /// completed. Returns the number released, or -1 if the proc is not installed.
        /// </summary>
        public async Task<int> ReleaseStaleAsync(int olderThanMinutes)
        {
            if (_releaseStaleMissing) return -1;
            try
            {
                using (var connection = new SqlConnection(AppSettings.connectionStr))
                using (var command = new SqlCommand(ReleaseStaleProc, connection))
                {
                    command.CommandType = CommandType.StoredProcedure;
                    command.CommandTimeout = 120;
                    command.Parameters.Add("@OlderThanMinutes", SqlDbType.Int).Value = olderThanMinutes;
                    await connection.OpenAsync().ConfigureAwait(false);
                    var scalar = await command.ExecuteScalarAsync().ConfigureAwait(false);
                    return scalar == null || scalar == DBNull.Value ? 0 : Convert.ToInt32(scalar);
                }
            }
            catch (SqlException ex) when (IsMissingObject(ex))
            {
                _releaseStaleMissing = true;
                return -1;
            }
        }

        // ------------------------------------------------------------------ local spill file

        /// <summary>
        /// Results that were accepted/rejected by ETA but could not be written to the DB (DB down) are appended
        /// here and replayed at the next Start, so a response is never lost.
        /// </summary>
        public static readonly string SpillFilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SubmitServ", "billing_unwritten.jsonl");

        private static readonly object SpillLock = new object();

        public static void Spill(IEnumerable<BillingResult> results)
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
                Console.WriteLine($"[Billing] Could not spill results to {SpillFilePath}: {ex.Message}");
            }
        }

        /// <summary>Reads (and removes) the spill file. Returns an empty list if there is none.</summary>
        public static List<BillingResult> TakeSpilled()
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
                Console.WriteLine($"[Billing] Could not read spill file: {ex.Message}");
            }
            return list;
        }
    }
}

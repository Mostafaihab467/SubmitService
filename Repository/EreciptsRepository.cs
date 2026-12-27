using Microsoft.Data.SqlClient;
using System.Net.Http;
using System.Threading.Tasks;
using SubmitServ.ApiModels;
using SubmitServ.APIModels;
using SubmitServ.Helpers;
using SubmitServ.Models;
using System.Reflection;
using System.Collections.Generic;
using System;
using Newtonsoft.Json;
using DEFC.Util.DataValidation;

namespace SubmitServ.Repository
{
    /// <summary>
    /// Data access for one receipt source. The log table and row filter come from
    /// <see cref="ReceiptSourceConfig"/>, so the same class serves both the Billing and the
    /// EReceipt_Logs workers. All queries are Entity Framework LINQ (see <see cref="ReceiptStore{T}"/>).
    /// </summary>
    public class EreciptsRepository
    {
        private readonly ReceiptSourceConfig _source;

        public ReceiptSourceConfig Source => _source;

        /// <summary>Defaults to the Billing source (original behaviour).</summary>
        public EreciptsRepository() : this(ReceiptSourceConfig.Billing)
        {
        }

        public EreciptsRepository(ReceiptSourceConfig source)
        {
            _source = source ?? throw new ArgumentNullException(nameof(source));
        }


        /// <summary>When set, only receipts of this job are claimed and counted (null = all jobs).</summary>
        public long? JobId { get; set; }

        /// <summary>Why the last fetch failed (null when it succeeded).</summary>
        public Exception LastFetchError { get; private set; }

        /// <summary>"server / database" of the current connection string (no credentials).</summary>
        public static string TargetDescription()
        {
            try
            {
                var b = new SqlConnectionStringBuilder(AppSettings.connectionStr);
                return $"{b.DataSource} / {b.InitialCatalog}";
            }
            catch (Exception) { return "invalid connection string"; }
        }

        /// <summary>True when SQL Server could not write because a data file, log file or disk is full.</summary>
        public static bool IsOutOfSpace(Exception ex)
        {
            for (; ex != null; ex = ex.InnerException)   // EF wraps the SqlException
            {
                if (ex is SqlException sql)
                {
                    foreach (SqlError e in sql.Errors)
                    {
                        // 1101/1105: filegroup full, 9002: transaction log full, 1121/5149: no disk space to grow
                        if (e.Number == 1101 || e.Number == 1105 || e.Number == 9002 || e.Number == 1121 || e.Number == 5149)
                            return true;
                    }
                }
            }
            return false;
        }

        public async Task<List<EReceiptLogsForSubmit>> GetEReceiptLogsAsync(int limit)
        {
            LastFetchError = null;
            try
            {
                var models = await _source.Store.ClaimAsync(limit, JobId);
                Console.WriteLine($"[{_source.Name}] GetEReceiptLogsAsync retrieved {models.Count} records.");
                return models;
            }
            catch (Exception ex)
            {
                LastFetchError = ex;
                Console.WriteLine($"[{_source.Name}] GetEReceiptLogsAsync SQL ERROR: " + ex);
                return new List<EReceiptLogsForSubmit>();
            }
        }

        public async Task<bool> ETALogsAsync(long? LogID, long? EReceiptID, string ETAUUID, string ETAQRCode, string ETAResponsePayload, string Error, Action<Exception> onFailure = null)
        {
            if (DataType.IsNullOrEmptyOrWhiteSpace(Error))
                Error = "";

            try
            {
                bool saved = await _source.Store.SaveResultAsync(LogID.Value, EReceiptID.Value, ETAUUID ?? "", ETAQRCode ?? "", ETAResponsePayload ?? "", Error);

                // Read the row back: it must be IsSendTosubmit = 1 with SubmitStatus 2 (accepted) or 3 (failed).
                byte expected = Error.Length == 0 ? (byte)2 : (byte)3;
                if (!saved || !await _source.Store.HasStatusAsync(LogID.Value, expected))
                {
                    onFailure?.Invoke(new InvalidOperationException($"LogID {LogID} was not saved with SubmitStatus = {expected}."));
                    return false;
                }
                Console.WriteLine($"[{_source.Name}] ETALogsAsync saved. LogID={LogID}, EReceiptID={EReceiptID}, Error={Error}, UUID={ETAUUID}");
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[{_source.Name}] ETALogsAsync EXCEPTION: " + ex);
                onFailure?.Invoke(ex);
                return false;
            }
        }

        /// <summary>Stores the rebuilt ETARequestPayload of one row. Throws when it cannot be written.</summary>
        public Task SavePayloadAsync(long logId, string payload) => _source.Store.SavePayloadsAsync(new[] { (logId, payload) });

        public Task<int> ReleaseAsync(IReadOnlyCollection<long> logIds) => _source.Store.ReleaseAsync(logIds);

        /// <summary>Accepted receipts of the source (SubmitStatus = 2).</summary>
        public Task<int> GetAcceptedCountAsync() => CountAsync(() => _source.Store.CountAcceptedAsync(JobId), 0);

        /// <summary>ALL rows of the source (the panel "Total"). -1 on error (caller keeps the old value).</summary>
        public Task<int> GetTotalCountAsync() => CountAsync(() => _source.Store.CountAllAsync(JobId), -1);

        /// <summary>Failed receipts of the source (SubmitStatus not 1 or 2).</summary>
        public Task<int> GetFailedCountAsync() => CountAsync(() => _source.Store.CountFailedAsync(JobId), 0);

        private async Task<int> CountAsync(Func<Task<int>> query, int onError)
        {
            try
            {
                return await query();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[{_source.Name}] Stats query error: {ex.Message}");
                return onError;
            }
        }
        //public void UpdateReceipt(UpdateReceiptDTO model)
        //{


        //    using (SqlConnection connection = new SqlConnection(AppSettings.connectionStr))
        //    {
        //        using (SqlCommand command = new SqlCommand("EReceipt_UpdateStatus", connection))
        //        {
        //            try
        //            {
        //                command.CommandType = CommandType.StoredProcedure;
        //                // Add parameters if needed
        //                command.Parameters.AddWithValue("@LogID", model.logID);
        //                command.Parameters.AddWithValue("@EReceiptID", model.eReceiptID);
        //                command.Parameters.AddWithValue("@status", model.status);
        //                command.Parameters.AddWithValue("@uuid", model.uuid);

        //                connection.Open();
        //                command.ExecuteNonQuery();
        //                connection.Close();
        //            }
        //            catch (Exception ex)
        //            {
        //                if (connection.State == ConnectionState.Open)
        //                {
        //                    connection.Close();
        //                }
        //               // return (ex.Message.ToString());
        //            }
        //        }
        //    }
        //}

        //public async Task<GenericApiModel<EReceiptModel>> GetReceipt(int limit)
        //{
        //    HttpResponseMessage response = ApiTokenRepository.GetAPI().GetResponse($"v1/Receipt/Get/{limit}");
        //    ResponseResolver<EReceiptModel> responseResolver = new ResponseResolver<EReceiptModel>();
        //    return await responseResolver.ResolveResponse(response);
        //}

        //public async Task<PostApiModel<object>> UpdateReceipt(UpdateReceiptDTO model)
        //{
        //    HttpResponseMessage response = ApiTokenRepository.GetAPI().PostResponse("v1/Receipt/Erecipts", model);
        //    ResponseResolver<object> responseResolver = new ResponseResolver<object>();
        //    return await responseResolver.ResolvePostResponse(response);
        //}

    }
}


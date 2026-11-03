using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SubmitServ.Models.ETA;
using SubmitServ.IRepository.ETA;
using SubmitServ.Models;
using SubmitServ.Repository;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SubmitServ.Services
{
    /// <summary>A claimed row after parsing (and, when needed, UUID regeneration), ready to be put in a request body.</summary>
    public sealed class PreparedReceipt
    {
        public BillingClaimedRow Row;
        /// <summary>JSON of the single receipt object (what goes inside "receipts":[ ... ]).</summary>
        public string ReceiptJson;
        /// <summary>true when the payload does not contain exactly one receipt: it is sent alone, as-is.</summary>
        public bool Solo;
        public string SoloBody;
        public string Uuid;
        public string ReceiptNumber;
        public string DateIssued;
        public string TotalText;
        public string Rin;
        /// <summary>Set when the row cannot be submitted (invalid JSON ...). It is written back as failed.</summary>
        public string PrepareError;
        public int ByteCount;
    }

    /// <summary>
    /// An INTERNAL problem (toolkit unavailable / failing, not a bad receipt). The pipeline must NOT mark receipts as
    /// failed for it: it releases them back to pending and pauses.
    /// </summary>
    public sealed class BillingInternalException : Exception
    {
        public BillingInternalException(string message) : base(message) { }
    }

    /// <summary>
    /// Billing-only payload preparation. Compared with the old per-receipt path
    /// (ETAApiRepository.SendEReceiptSubmitDirect) the payload is parsed ONCE (the old code parsed/serialized it
    /// 4-6 times per receipt), the payload is only re-serialized when the UUID really has to be regenerated, and
    /// calls into the ETA toolkit are serialized through a gate because the toolkit service is a scoped service
    /// that is resolved once from the root provider (thread-safety is not guaranteed).
    /// </summary>
    public static class BillingReceiptPreparer
    {
        // Same rule as ETAApiRepository: regenerate when the issue date is older than 23 hours or the UUID is empty.
        private const double MaxTotalHoursSubmission = 23;
        // How many toolkit UUID generations may run at the same time.
        private const int UuidParallelism = 1;

        private static readonly SemaphoreSlim UuidGate = new SemaphoreSlim(UuidParallelism, UuidParallelism);
        private static IEReceiptToolsService _toolsService;
        private static readonly object ResolveLock = new object();
        // After this many UUID-generation failures in a row the toolkit is considered broken (internal error, rows are released).
        private const int UuidFailureCircuitBreaker = 5;
        private static int _uuidFailStreak;

        private static IEReceiptToolsService ResolveTools()
        {
            if (_toolsService != null) return _toolsService;
            lock (ResolveLock)
            {
                if (_toolsService != null) return _toolsService;
                try
                {
                    if (!Helpers.ServiceProvider.IsBuilt) return null;
                    if (!Helpers.ServiceProvider.IsRegistered<IEReceiptToolsService>()) return null;
                    _toolsService = Helpers.ServiceProvider.GetService<IEReceiptToolsService>();
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[Billing] Could not resolve IEReceiptToolsService: {ex.Message}");
                }
                return _toolsService;
            }
        }

        private static JObject ParseObject(string json)
        {
            // Decimal + no date conversion keep numbers/dates exactly as they are in the stored payload.
            using (var reader = new JsonTextReader(new StringReader(json))
            {
                FloatParseHandling = FloatParseHandling.Decimal,
                DateParseHandling = DateParseHandling.None
            })
            {
                return JObject.Load(reader);
            }
        }

        public static async Task<PreparedReceipt> PrepareAsync(BillingClaimedRow row)
        {
            var p = new PreparedReceipt { Row = row, ReceiptNumber = row.EReceiptNumber };
            try
            {
                if (string.IsNullOrWhiteSpace(row.ETARequestPayload))
                {
                    p.PrepareError = "ETARequestPayload is empty";
                    return p;
                }

                var root = ParseObject(row.ETARequestPayload);
                var receipts = root["receipts"] as JArray;
                if (receipts == null || receipts.Count == 0)
                {
                    p.PrepareError = "ETARequestPayload has no receipts";
                    return p;
                }

                if (receipts.Count != 1)
                {
                    // Not expected (one log row = one receipt). Send it alone, unchanged, like the old path did.
                    p.Solo = true;
                    p.SoloBody = row.ETARequestPayload;
                    p.ByteCount = Encoding.UTF8.GetByteCount(row.ETARequestPayload);
                    FillQrFields(p, (JObject)receipts[0]);
                    return p;
                }

                var rc = (JObject)receipts[0];
                var header = rc["header"] as JObject;
                string uuid = (string)header?["uuid"];
                string issued = (string)header?["dateTimeIssued"];

                bool regenerate = false;
                if (!string.IsNullOrEmpty(issued) && DateTime.TryParse(issued, out var issuedDate))
                {
                    regenerate = (DateTime.Now - issuedDate).TotalHours > MaxTotalHoursSubmission || string.IsNullOrEmpty(uuid);
                }

                var tools = regenerate ? ResolveTools() : null;
                if (regenerate && tools == null)
                {
                    // Sending a stale receipt unchanged would only get it rejected by ETA - and a rejection is final.
                    throw new BillingInternalException("UUID regeneration is needed but the ETA toolkit service (IEReceiptToolsService) is not available.");
                }
                if (tools != null)
                {
                    // 1) typed model (same normalisation the old regeneration path applied), uuid cleared, new date
                    var typed = rc.ToObject<EReceiptModel>();
                    typed.header.uuid = "";
                    typed.header.dateTimeIssued = DateTime.Now.AddHours(-4).ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);

                    // 2) hash through the toolkit (serialized - see class comment)
                    string newUuid = null;
                    string uuidProblem = null;
                    try
                    {
                        string hashJson = JsonConvert.SerializeObject(typed);
                        await UuidGate.WaitAsync().ConfigureAwait(false);
                        try
                        {
                            var res = await tools.GenerateUuidFromJson(hashJson).ConfigureAwait(false);
                            if (res != null && !string.IsNullOrEmpty(res.Uuid)) newUuid = res.Uuid;
                            else uuidProblem = "the toolkit returned no UUID";
                        }
                        finally { UuidGate.Release(); }
                    }
                    catch (Exception ex)
                    {
                        uuidProblem = ex.Message;
                        Console.WriteLine($"[Billing] UUID generation error for {row.EReceiptNumber}: {ex.Message}");
                    }

                    if (newUuid == null)
                    {
                        // Old behaviour sent the receipt with an empty UUID (ETA rejects it). Now: a clear per-receipt failure,
                        // unless it keeps happening - then the toolkit is broken and nothing is marked failed.
                        if (Interlocked.Increment(ref _uuidFailStreak) >= UuidFailureCircuitBreaker)
                            throw new BillingInternalException($"UUID generation failed {UuidFailureCircuitBreaker} times in a row ({uuidProblem}).");
                        p.PrepareError = "UUID generation failed: " + uuidProblem;
                        return p;
                    }
                    Interlocked.Exchange(ref _uuidFailStreak, 0);
                    typed.header.uuid = newUuid;

                    p.ReceiptJson = JsonConvert.SerializeObject(typed);
                    p.Uuid = typed.header.uuid;
                    p.ReceiptNumber = typed.header.receiptNumber ?? p.ReceiptNumber;
                    p.DateIssued = typed.header.dateTimeIssued;
                    var first = typed.itemData?.FirstOrDefault();
                    p.TotalText = first?.total?.ToString() ?? "";
                    p.Rin = typed.seller?.rin;
                }
                else
                {
                    p.ReceiptJson = rc.ToString(Formatting.None);
                    FillQrFields(p, rc);
                }

                p.ByteCount = Encoding.UTF8.GetByteCount(p.ReceiptJson);
                return p;
            }
            catch (BillingInternalException)
            {
                throw;   // not a receipt problem: the pipeline releases the rows instead of failing them
            }
            catch (Exception ex)
            {
                p.PrepareError = "Invalid ETARequestPayload: " + ex.Message;
                return p;
            }
        }

        private static void FillQrFields(PreparedReceipt p, JObject rc)
        {
            var header = rc?["header"] as JObject;
            p.Uuid = (string)header?["uuid"];
            p.ReceiptNumber = (string)header?["receiptNumber"] ?? p.ReceiptNumber;
            p.DateIssued = (string)header?["dateTimeIssued"];
            var total = rc?.SelectToken("itemData[0].total");
            p.TotalText = total == null || total.Type == JTokenType.Null ? "" : total.ToObject<decimal?>()?.ToString() ?? "";
            p.Rin = (string)rc?.SelectToken("seller.rin");
        }

        /// <summary>QR text exactly as the old worker built it (but from the receipt that was really submitted).</summary>
        public static string BuildQr(PreparedReceipt p, string uuid)
        {
            var date = p.DateIssued ?? "";
            if (!date.EndsWith("Z")) date += "Z";
            return $"{AppSettings.qrURL}{uuid}/share/{date}#Total:{p.TotalText},IssuerRIN:{p.Rin}";
        }

        /// <summary>Builds {"receipts":[...]} from already serialized receipts (no re-serialization).</summary>
        public static string BuildBody(IList<PreparedReceipt> items)
        {
            if (items.Count == 1 && items[0].Solo) return items[0].SoloBody;
            var sb = new StringBuilder(items.Sum(i => i.ByteCount) + 32);
            sb.Append("{\"receipts\":[");
            for (int i = 0; i < items.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(items[i].ReceiptJson);
            }
            sb.Append("]}");
            return sb.ToString();
        }

        // ------------------------------------------------------------------ response mapping

        /// <summary>Maps the accepted/rejected documents of one response back to the receipts of that request.</summary>
        public static List<BillingResult> MapResponse(IList<PreparedReceipt> items, SuccessModel response)
        {
            return MapResponse(items, response, null);
        }

        /// <summary>
        /// Same as above. When <paramref name="unmatched"/> is supplied, receipts of a multi-receipt request that ETA
        /// neither accepted nor rejected (it never judged them - e.g. because other receipts of the same request failed
        /// validation) are added to that list instead of being turned into final failures; the caller resubmits them.
        /// </summary>
        public static List<BillingResult> MapResponse(IList<PreparedReceipt> items, SuccessModel response, List<PreparedReceipt> unmatched)
        {
            var results = new List<BillingResult>(items.Count);
            var accepted = response.acceptedDocuments ?? new acceptedDocuments[0];
            var rejected = response.rejectedDocuments ?? new rejectedDocuments[0];

            var accByUuid = new Dictionary<string, acceptedDocuments>(StringComparer.OrdinalIgnoreCase);
            var accByNumber = new Dictionary<string, acceptedDocuments>(StringComparer.OrdinalIgnoreCase);
            foreach (var a in accepted)
            {
                if (!string.IsNullOrEmpty(a.uuid) && !accByUuid.ContainsKey(a.uuid)) accByUuid[a.uuid] = a;
                if (!string.IsNullOrEmpty(a.receiptNumber) && !accByNumber.ContainsKey(a.receiptNumber)) accByNumber[a.receiptNumber] = a;
            }
            var rejByUuid = new Dictionary<string, rejectedDocuments>(StringComparer.OrdinalIgnoreCase);
            var rejByNumber = new Dictionary<string, rejectedDocuments>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in rejected)
            {
                if (!string.IsNullOrEmpty(r.uuid) && !rejByUuid.ContainsKey(r.uuid)) rejByUuid[r.uuid] = r;
                if (!string.IsNullOrEmpty(r.receiptNumber) && !rejByNumber.ContainsKey(r.receiptNumber)) rejByNumber[r.receiptNumber] = r;
            }

            foreach (var item in items)
            {
                acceptedDocuments acc = null;
                rejectedDocuments rej = null;

                if (item.Solo)
                {
                    acc = accepted.FirstOrDefault();
                    if (acc == null) rej = rejected.FirstOrDefault();
                }
                else
                {
                    if (!string.IsNullOrEmpty(item.Uuid)) accByUuid.TryGetValue(item.Uuid, out acc);
                    if (acc == null && !string.IsNullOrEmpty(item.ReceiptNumber)) accByNumber.TryGetValue(item.ReceiptNumber, out acc);
                    if (acc == null)
                    {
                        if (!string.IsNullOrEmpty(item.Uuid)) rejByUuid.TryGetValue(item.Uuid, out rej);
                        if (rej == null && !string.IsNullOrEmpty(item.ReceiptNumber)) rejByNumber.TryGetValue(item.ReceiptNumber, out rej);
                    }
                }

                var result = new BillingResult { LogID = item.Row.LogID, EReceiptID = item.Row.EReceiptID };

                if (acc != null)
                {
                    result.Outcome = BillingOutcome.Accepted;
                    result.ETAUUID = acc.uuid ?? "";
                    result.ETAQRCode = BuildQr(item, result.ETAUUID);
                    result.ETAResponsePayload = JsonConvert.SerializeObject(new SuccessModel
                    {
                        submissionId = response.submissionId,
                        acceptedDocuments = new[] { acc },
                        header = response.header
                    });
                    result.Error = "";
                }
                else if (rej != null)
                {
                    result.Outcome = BillingOutcome.Rejected;
                    result.ETAUUID = rej.uuid ?? "";
                    result.ETAQRCode = BuildQr(item, result.ETAUUID);
                    result.ETAResponsePayload = JsonConvert.SerializeObject(new SuccessModel
                    {
                        submissionId = response.submissionId,
                        rejectedDocuments = new[] { rej },
                        header = response.header
                    });
                    result.Error = DescribeRejection(rej);
                }
                else
                {
                    if (unmatched != null && !item.Solo && items.Count > 1)
                    {
                        unmatched.Add(item);   // not judged by ETA: resubmit, do not fail
                        continue;
                    }
                    result.Outcome = BillingOutcome.Failed;
                    result.ETAUUID = "";
                    result.ETAQRCode = "";
                    // keep the raw ETA answer so the cause can be diagnosed later (it used to be stored empty)
                    result.ETAResponsePayload = JsonConvert.SerializeObject(response);
                    result.Error = "Unknown response structure: ETA returned no accepted/rejected entry for this receipt";
                }
                results.Add(result);
            }
            return results;
        }

        /// <summary>
        /// "ArrayItemNotValid @ #/itemData[3]" instead of only "ArrayItemNotValid" (the first detail message is still first,
        /// so existing text matching keeps working). Several details are joined; length is capped.
        /// </summary>
        private static string DescribeRejection(rejectedDocuments rej)
        {
            try
            {
                var details = rej?.error?.details;
                if (details != null && details.Length > 0)
                {
                    var parts = details.Where(d => d != null && !string.IsNullOrEmpty(d.message))
                        .Take(5)
                        .Select(d => string.IsNullOrEmpty(d.propertyPath) ? d.message : d.message + " @ " + d.propertyPath);
                    var text = string.Join("; ", parts);
                    if (text.Length > 0) return text.Length > 600 ? text.Substring(0, 600) : text;
                }
                if (!string.IsNullOrEmpty(rej?.error?.message)) return rej.error.message;
            }
            catch { }
            return "Rejected";
        }

        public static BillingResult FailedResult(BillingClaimedRow row, string error)
        {
            return new BillingResult
            {
                LogID = row.LogID,
                EReceiptID = row.EReceiptID,
                ETAUUID = "",
                ETAQRCode = "",
                ETAResponsePayload = "",
                Error = string.IsNullOrEmpty(error) ? "Unknown error" : error,
                Outcome = BillingOutcome.Failed
            };
        }
    }
}

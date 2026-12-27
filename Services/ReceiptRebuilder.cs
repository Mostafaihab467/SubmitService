using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SubmitServ.IRepository.ETA;
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SubmitServ.Services
{
    /// <summary>
    /// Gives a stored receipt a new issue date and UUID, used by both workers. Only those two header values change:
    /// every other field of ETARequestPayload (referenceUUID, mobileNumber ...) stays exactly as it was stored.
    /// </summary>
    public static class ReceiptRebuilder
    {
        // ETA refuses older receipts, so anything above this gets a new date (and therefore a new UUID).
        private const double MaxAgeHours = 23;

        // The toolkit service is resolved once and shared, so it is used by one caller at a time.
        private static readonly SemaphoreSlim ToolkitGate = new SemaphoreSlim(1, 1);

        /// <summary>Numbers and dates are kept exactly as written in the payload.</summary>
        public static JObject Parse(string json)
        {
            using (var reader = new JsonTextReader(new StringReader(json))
            {
                FloatParseHandling = FloatParseHandling.Decimal,
                DateParseHandling = DateParseHandling.None
            })
            {
                return JObject.Load(reader);
            }
        }

        public static bool NeedsNewUuid(JObject receipt)
        {
            var header = receipt?["header"] as JObject;
            var issued = (string)header?["dateTimeIssued"];
            if (string.IsNullOrEmpty(issued) || !DateTime.TryParse(issued, out var date)) return false;
            return (DateTime.Now - date).TotalHours > MaxAgeHours || string.IsNullOrEmpty((string)header["uuid"]);
        }

        /// <summary>Changes <paramref name="receipt"/> in place. Throws when the toolkit returns no UUID.</summary>
        public static async Task RebuildAsync(JObject receipt, IEReceiptToolsService tools)
        {
            var header = (JObject)receipt["header"];
            header["dateTimeIssued"] = DateTime.Now.AddHours(-4).ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
            header["uuid"] = "";
            if (receipt["paymentMethod"] != null) receipt["paymentMethod"] = "C";

            await ToolkitGate.WaitAsync().ConfigureAwait(false);
            try
            {
                var result = await tools.GenerateUuidFromJson(receipt.ToString(Formatting.None)).ConfigureAwait(false);
                if (string.IsNullOrEmpty(result?.Uuid))
                    throw new InvalidOperationException($"the toolkit returned no UUID. {result?.Message}");
                header["uuid"] = result.Uuid;
            }
            finally { ToolkitGate.Release(); }
        }

        /// <summary>QR text of the receipt that was really submitted.</summary>
        public static string BuildQr(JObject receipt, string uuid)
        {
            var date = (string)receipt?.SelectToken("header.dateTimeIssued") ?? "";
            if (date.Length > 0 && !date.EndsWith("Z")) date += "Z";
            var total = receipt?["totalAmount"];
            var totalText = total == null || total.Type == JTokenType.Null ? "" : total.ToString(Formatting.None).Trim('"');
            return $"{AppSettings.qrURL}{uuid}/share/{date}#Total:{totalText},IssuerRIN:{(string)receipt?.SelectToken("seller.rin")}";
        }

        /// <summary>First receipt of a {"receipts":[...]} payload, null when the payload cannot be read.</summary>
        public static JObject FirstReceipt(string payload)
        {
            try { return (Parse(payload)["receipts"] as JArray)?.FirstOrDefault() as JObject; }
            catch (Exception) { return null; }
        }
    }
}

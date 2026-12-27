using SubmitServ.Models.ETA;
using SubmitServ.Repository.ETA;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SubmitServ.Services;
using SubmitServ.IRepository.ETA;
using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;

namespace SubmitServ.Repository
{
    public class ETAApiRepository
    {
        private static ETAApiRepository _instance;
        private IEReceiptToolsService _etaToolsService;

        // Static fields for connection and token reuse
        private static readonly HttpClient _httpClient = new HttpClient();
        private static Token _cachedToken;
        private static DateTime _tokenExpiryTime;
        private static readonly object _tokenLock = new object();

        public static ETAApiRepository Get()
        {
            if (_instance == null)
            {
                _instance = new ETAApiRepository();
            }
            return _instance;
        }

        public ETAApiRepository()
        {
            TryResolveEtaToolsService();
        }

        private bool TryResolveEtaToolsService()
        {
            if (_etaToolsService != null)
                return true;

            if (!Helpers.ServiceProvider.IsBuilt)
                return false;

            if (!Helpers.ServiceProvider.IsRegistered<IEReceiptToolsService>())
            {
                Console.WriteLine("Warning: IEReceiptToolsService is not registered in ServiceProvider.");
                return false;
            }

            try
            {
                _etaToolsService = Helpers.ServiceProvider.GetService<IEReceiptToolsService>();
                return _etaToolsService != null;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Warning: Failed to resolve IEReceiptToolsService: {ex.Message}");
                _etaToolsService = null;
                return false;
            }
        }

        public async Task<Token> GetTokenAsync()
        {
            // Return cached token if still valid (adding 5 minute safety buffer)
            if (_cachedToken != null && DateTime.Now < _tokenExpiryTime.AddMinutes(-5))
            {
                return _cachedToken;
            }

            try
            {
                var client = new HttpClient();
                var form = new Dictionary<string,
                    string> {
                            {
                                "grant_type",
                                "client_credentials"
                            },
                            {
                                "client_id",AppSettings.client_id
                            },
                            {
                                "client_secret",AppSettings.client_secret
                            }

            };
                client.DefaultRequestHeaders.Add("pososversion", AppSettings.pososversion);
                client.DefaultRequestHeaders.Add("posserial", AppSettings.posserial);

                System.Net.ServicePointManager.ServerCertificateValidationCallback += (sender, certificate, chain, sslPolicyErrors) => true;
                var tokenResponse = await client.PostAsync(AppSettings.ETATokenURL, new FormUrlEncodedContent(form));
                var tokenJson = await tokenResponse.Content.ReadAsStringAsync();
                var token = JsonConvert.DeserializeObject<Token>(tokenJson);
                token.IsSuccess = true;

                // Cache the new token securely
                lock (_tokenLock)
                {
                    _cachedToken = token;
                    // Token expiresIn is usually seconds. Default to 1 hour if absent.
                    _tokenExpiryTime = DateTime.Now.AddSeconds(token.expires_in > 0 ? token.expires_in : 3600);
                }

                return token;
            }
            catch (Exception ex)
            {
                Token token = new Token();
                token.error = Convert.ToString(ex.InnerException ?? ex);
                return token;
            }
        }
        public async Task<ETASubmissionAPIResultModel> SendEReceiptSubmitDirect(string postData, Func<string, Task> onRebuilt = null)
        {


            #region Payload

            //            {
            //                "receipts": [
            //                  {
            //                    "header": {
            //                        "dateTimeIssued": "2026-02-19T18:26:07",
            //        "receiptNumber": "B0001583422122025",
            //        "uuid": "8e164dc471746f613fb64abd28bab872926cddc7994398b3c94ecc4548af8e8b",
            //        "previousUUID": "",
            //        "currency": "EGP",
            //        "exchangeRate": 0.00000
            //                    },
            //      "documentType": {
            //                        "receiptType": "S",
            //        "typeVersion": "1.2"
            //      },
            //      "seller": {
            //                        "rin": "205006930",
            //        "companyTradeName": "Orange Egypt Tele",
            //        "branchCode": "0",
            //        "branchAddress": {
            //                            "country": "EG",
            //          "governate": "Cairo",
            //          "regionCity": "Bulaq",
            //          "street": "\u0627\u0644\u0646\u064A\u0644",
            //          "buildingNumber": "2005"
            //        },
            //        "deviceSerialNumber": "E1EA0240-3140-49CF-AFA6-25EC735E018A",
            //        "activityCode": "6920"
            //      },
            //      "buyer": {
            //                        "type": "P",
            //        "id": "",
            //        "name": "",
            //        "mobileNumber": ""
            //      },
            //      "itemData": [
            //        {
            //                        "internalCode": "3",
            //          "description": "Stamps and SDF",
            //          "itemType": "EGS",
            //          "itemCode": "EG-205006930-OE-3",
            //          "unitType": "EA",
            //          "quantity": 1.00000,
            //          "unitPrice": 10.00000,
            //          "netSale": 10.00000,
            //          "totalSale": 10.00000,
            //          "taxableItems": [
            //            {
            //                            "taxType": "T1",
            //              "amount": 1.51200,
            //              "subType": "V001",
            //              "rate": 14.00
            //            },
            //            {
            //                            "taxType": "T2",
            //              "amount": 0.80000,
            //              "subType": "Tbl01",
            //              "rate": 8.00
            //            }
            //          ],
            //          "total": 12.31200
            //        },
            //        {
            //                        "internalCode": "4",
            //          "description": "Services Access Fees",
            //          "itemType": "EGS",
            //          "itemCode": "EG-205006930-OE-4",
            //          "unitType": "EA",
            //          "quantity": 1.00000,
            //          "unitPrice": 5.00000,
            //          "netSale": 5.00000,
            //          "totalSale": 5.00000,
            //          "taxableItems": [
            //            {
            //                            "taxType": "T1",
            //              "amount": 0.75600,
            //              "subType": "V001",
            //              "rate": 14.00
            //            },
            //            {
            //                            "taxType": "T2",
            //              "amount": 0.40000,
            //              "subType": "Tbl01",
            //              "rate": 8.00
            //            }
            //          ],
            //          "total": 6.15600
            //        },
            //        {
            //                        "internalCode": "4",
            //          "description": "Services Access Fees",
            //          "itemType": "EGS",
            //          "itemCode": "EG-205006930-OE-4",
            //          "unitType": "EA",
            //          "quantity": 1.00000,
            //          "unitPrice": 5.00000,
            //          "netSale": 5.00000,
            //          "totalSale": 5.00000,
            //          "taxableItems": [
            //            {
            //                            "taxType": "T1",
            //              "amount": 0.75600,
            //              "subType": "V001",
            //              "rate": 14.00
            //            },
            //            {
            //                            "taxType": "T2",
            //              "amount": 0.40000,
            //              "subType": "Tbl01",
            //              "rate": 8.00
            //            }
            //          ],
            //          "total": 6.15600
            //        },
            //        {
            //                        "internalCode": "1",
            //          "description": "Telephony Access Fees",
            //          "itemType": "EGS",
            //          "itemCode": "EG-205006930-OE-1",
            //          "unitType": "EA",
            //          "quantity": 1.00000,
            //          "unitPrice": 105.00000,
            //          "netSale": 105.00000,
            //          "totalSale": 105.00000,
            //          "taxableItems": [
            //            {
            //                            "taxType": "T1",
            //              "amount": 15.87600,
            //              "subType": "V001",
            //              "rate": 14.00
            //            },
            //            {
            //                            "taxType": "T2",
            //              "amount": 8.40000,
            //              "subType": "Tbl01",
            //              "rate": 8.00
            //            }
            //          ],
            //          "total": 129.27600
            //        }
            //      ],
            //      "totalSales": 125.00000,
            //      "netAmount": 125.00000,
            //      "totalAmount": 153.90000,
            //      "taxTotals": [
            //        {
            //                        "taxType": "T1",
            //          "amount": 18.90000
            //        },
            //        {
            //                        "taxType": "T2",
            //          "amount": 10.00000
            //        }
            //      ],
            //      "extraReceiptDiscountData": [
            //        {
            //                        "amount": 0.00000,
            //          "description": "Tax",
            //          "rate": 0.0
            //        }
            //      ],
            //      "paymentMethod": "C"
            //                  }
            //  ]
            //}

            #endregion

            // Old receipts get a new date and UUID. The caller stores the new payload BEFORE it is sent; if storing
            // fails the exception goes to the caller and nothing reaches ETA.
            JObject root = null;
            try { root = ReceiptRebuilder.Parse(postData); }
            catch (Exception ex) { Console.WriteLine($"Payload is not valid JSON: {ex.Message}"); }

            var stale = (root?["receipts"] as JArray)?.OfType<JObject>().Where(ReceiptRebuilder.NeedsNewUuid).ToList();
            if (stale != null && stale.Count > 0)
            {
                try
                {
                    if (!TryResolveEtaToolsService()) throw new InvalidOperationException("the ETA toolkit service is not available");
                    foreach (var receipt in stale)
                        await ReceiptRebuilder.RebuildAsync(receipt, _etaToolsService);
                }
                catch (Exception ex)
                {
                    return new ETASubmissionAPIResultModel { IsSuccess = false, NotSent = true, error = "UUID generation failed: " + ex.Message };
                }
                postData = root.ToString(Formatting.None);
                if (onRebuilt != null) await onRebuilt(postData);
            }

            ETASubmissionAPIResultModel _Result = new ETASubmissionAPIResultModel();
            Token _Token = new Token();
            try
            {
                _Token = await GetTokenAsync();
                _Result.expires_in = _Token.expires_in;
                _Result.TokenRequestDate = DateTime.Now;
                _Result.Token = _Token.access_token;
                if (_Token.IsSuccess)
                {
                    using (var requestMessage = new HttpRequestMessage(HttpMethod.Post, AppSettings.ETAApiURL + "v1/receiptsubmissions"))
                    {
                        requestMessage.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _Token.access_token);
                        requestMessage.Content = new StringContent(postData, Encoding.UTF8, "application/json");

                        System.Net.ServicePointManager.ServerCertificateValidationCallback += (sender, certificate, chain, sslPolicyErrors) => true;

                        HttpResponseMessage response = await _httpClient.SendAsync(requestMessage);
                        string jsonresponse = await response.Content.ReadAsStringAsync();

                        if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.BadRequest || response.StatusCode == HttpStatusCode.Accepted)
                        {
                             _Result.IsSuccess = true;
                             _Result.Result = JsonConvert.DeserializeObject<SuccessModel>(jsonresponse);
                             return _Result;
                        }
                        else
                        {
                            _Result.IsSuccess = false;
                            _Result.error = $"HTTP {response.StatusCode}: {jsonresponse}";
                            int status = (int)response.StatusCode;
                            _Result.NotSent = status == 401 || status == 403 || status == 429 || status == 502 || status == 503;
                            return _Result;
                        }
                    }
                }

                _Result.IsSuccess = false;
                _Result.error = _Token.error;
                _Result.NotSent = true;   // no token, nothing was posted

            }
            catch (WebException ex)
            {
                using (var stream = ex.Response.GetResponseStream())
                using (var reader = new StreamReader(stream))
                {
                    _Result.IsSuccess = false;
                    var x = reader.ReadToEnd();
                    //if (DEFC.Util.DataValidation.DataType.IsNullOrEmptyOrWhiteSpace(x))
                    _Result.error = Convert.ToString(ex.Message);
                    //else
                    //    _Result.error = JsonConvert.DeserializeObject<errorResponse>(reader.ReadToEnd()).error;
                }
            }
            catch (Exception ex)
            {
                _Result.IsSuccess = false;
                _Result.error = Convert.ToString(ex.Message);

            }
            return _Result;


        }
    }
}

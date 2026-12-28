using Newtonsoft.Json;
using SubmitServ.Models.ETA;
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SubmitServ.Services
{
    public enum EtaOutcomeKind
    {
        /// <summary>ETA answered with accepted/rejected documents that can be mapped back to receipts.</summary>
        Ok,
        /// <summary>The whole request was refused (bad structure, size, duplicate, ...). Retrying the same body will not help.</summary>
        Permanent,
        /// <summary>Retries were exhausted for 429 / 5xx / timeout / network errors. Nothing was recorded.</summary>
        Transient,
        /// <summary>Stopped before anything was posted.</summary>
        NotSent
    }

    public sealed class EtaSubmitOutcome
    {
        public EtaOutcomeKind Kind { get; set; }
        public SuccessModel Result { get; set; }
        public string Error { get; set; }
        public int StatusCode { get; set; }
        /// <summary>At least one POST ended without a clear answer (timeout, 408, 422, 5xx): ETA may have the receipts.</summary>
        public bool MaybeReceived { get; set; }
    }

    /// <summary>
    /// ETA client of the pipeline workers (Billing and WinCash):
    ///  - one shared HttpClient on a SocketsHttpHandler (pooled connections, HTTP/2 when offered, gzip);
    ///  - single-flight token cache (no thundering herd, short negative cache);
    ///  - retries 422/429/5xx/timeouts/network errors with exponential backoff + jitter, honouring Retry-After;
    ///  - no ServicePointManager callback at all: on .NET Core it never affected HttpClient, and adding it on every
    ///    call (old code) only made the delegate list grow. Default certificate validation is unchanged.
    /// </summary>
    public sealed class BillingEtaClient
    {
        // NOTE (bug fix): this used to be `public static readonly BillingEtaClient Instance = new BillingEtaClient();`
        // declared BEFORE the static readonly TimeSpan fields below. Static field initializers run in textual order, so the
        // constructor saw RequestTimeout == TimeSpan.Zero and HttpClient.Timeout threw ArgumentOutOfRangeException inside the
        // type initializer ("The type initializer for ... threw an exception"). Now no static initializer can throw:
        // constants are compile-time values and the instance is created lazily (a failure is NOT cached and is reported
        // with its real message).
        private const int MaxAttempts = 6;
        private const int RequestTimeoutSeconds = 100;   // the HttpClient default the old service ran with
        private const int TokenFailureCacheSeconds = 3;

        private static readonly object InstanceLock = new object();
        private static BillingEtaClient _instance;

        public static BillingEtaClient Instance
        {
            get
            {
                var existing = Volatile.Read(ref _instance);
                if (existing != null) return existing;
                lock (InstanceLock)
                {
                    if (_instance == null) _instance = new BillingEtaClient();
                    return _instance;
                }
            }
        }

        private readonly HttpClient _http;
        private readonly SemaphoreSlim _tokenGate = new SemaphoreSlim(1, 1);
        private string _token;
        private DateTime _tokenExpiryUtc = DateTime.MinValue;
        private DateTime _lastTokenFailureUtc = DateTime.MinValue;
        private string _lastTokenError;
        private readonly Random _rng = new Random();

        private BillingEtaClient()
        {
            var handler = new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
                MaxConnectionsPerServer = 64,
                EnableMultipleHttp2Connections = true,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
            };
            _http = new HttpClient(handler, disposeHandler: true)
            {
                Timeout = TimeSpan.FromSeconds(RequestTimeoutSeconds),
                DefaultRequestVersion = HttpVersion.Version20,
                DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
            };
        }

        // ------------------------------------------------------------------ token

        private void InvalidateToken(string failedToken)
        {
            if (_token != null && _token == failedToken)
            {
                _tokenExpiryUtc = DateTime.MinValue;
            }
        }

        /// <summary>Returns a valid token or throws <see cref="HttpRequestException"/> (treated as transient).</summary>
        private async Task<string> GetTokenAsync()
        {
            var cached = _token;
            if (cached != null && DateTime.UtcNow < _tokenExpiryUtc) return cached;

            await _tokenGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_token != null && DateTime.UtcNow < _tokenExpiryUtc) return _token;

                if (DateTime.UtcNow - _lastTokenFailureUtc < TimeSpan.FromSeconds(TokenFailureCacheSeconds) && _lastTokenError != null)
                    throw new HttpRequestException(_lastTokenError);

                try
                {
                    var form = new Dictionary<string, string>
                    {
                        { "grant_type", "client_credentials" },
                        { "client_id", AppSettings.client_id },
                        { "client_secret", AppSettings.client_secret }
                    };
                    using (var request = new HttpRequestMessage(HttpMethod.Post, AppSettings.ETATokenURL))
                    {
                        request.Headers.TryAddWithoutValidation("pososversion", AppSettings.pososversion);
                        request.Headers.TryAddWithoutValidation("posserial", AppSettings.posserial);
                        request.Content = new FormUrlEncodedContent(form);

                        using (var response = await _http.SendAsync(request).ConfigureAwait(false))
                        {
                            var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                            Token token = null;
                            try { token = JsonConvert.DeserializeObject<Token>(json); } catch { }

                            if (!response.IsSuccessStatusCode || token == null || string.IsNullOrEmpty(token.access_token))
                            {
                                throw new HttpRequestException($"Token request failed: HTTP {(int)response.StatusCode}");
                            }

                            _token = token.access_token;
                            // refresh 5 minutes before expiry (expires_in is in seconds; default 1 hour)
                            var seconds = token.expires_in > 0 ? token.expires_in : 3600;
                            _tokenExpiryUtc = DateTime.UtcNow.AddSeconds(seconds).AddMinutes(-5);
                            _lastTokenError = null;
                            return _token;
                        }
                    }
                }
                catch (Exception ex)
                {
                    _lastTokenFailureUtc = DateTime.UtcNow;
                    _lastTokenError = ex.Message;
                    throw;
                }
            }
            finally
            {
                _tokenGate.Release();
            }
        }

        // ------------------------------------------------------------------ submit

        private TimeSpan Backoff(int attempt, HttpResponseMessage response)
        {
            if (response?.Headers?.RetryAfter != null)
            {
                var ra = response.Headers.RetryAfter;
                TimeSpan? d = ra.Delta;
                if (d == null && ra.Date != null) d = ra.Date.Value - DateTimeOffset.UtcNow;
                if (d != null && d.Value > TimeSpan.Zero) return d.Value > TimeSpan.FromSeconds(120) ? TimeSpan.FromSeconds(120) : d.Value;
            }
            double seconds = Math.Min(30, Math.Pow(2, attempt - 1));
            double jitter = 0.8 + _rng.NextDouble() * 0.4; // +-20 %
            return TimeSpan.FromSeconds(seconds * jitter);
        }

        private static async Task BackoffWaitAsync(TimeSpan delay, Func<bool> isStopping)
        {
            var until = DateTime.UtcNow + delay;
            while (DateTime.UtcNow < until && !(isStopping?.Invoke() ?? false))
                await Task.Delay(200).ConfigureAwait(false);
        }

        /// <summary>
        /// POSTs one submission body. Never throws. <paramref name="isStopping"/> aborts the retry loop quickly
        /// (the request that is already on the wire is NOT cancelled, so its response can still be stored).
        /// </summary>
        public async Task<EtaSubmitOutcome> SubmitAsync(string body, Func<bool> isStopping, Action<string> log)
        {
            string lastError = "unknown error";
            int lastStatus = 0;
            bool maybeReceived = false;

            var configError = ValidateConfig();
            if (configError != null)
            {
                // Not a receipt problem: nothing is sent, the caller releases the rows and pauses.
                return new EtaSubmitOutcome { Kind = EtaOutcomeKind.Transient, Error = "Configuration error: " + configError };
            }

            for (int attempt = 1; attempt <= MaxAttempts; attempt++)
            {
                HttpResponseMessage response = null;
                string token = null;
                bool posting = false;
                var time = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    token = await GetTokenAsync().ConfigureAwait(false);

                    if (isStopping?.Invoke() ?? false)
                    {
                        if (attempt == 1) return new EtaSubmitOutcome { Kind = EtaOutcomeKind.NotSent, Error = "stopped" };
                        break;
                    }
                    time.Restart();

                    using (var request = new HttpRequestMessage(HttpMethod.Post, AppSettings.ETAApiURL + "v1/receiptsubmissions"))
                    {
                        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                        request.Content = new StringContent(body, Encoding.UTF8, "application/json");

                        posting = true;
                        response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead).ConfigureAwait(false);
                    }

                    int status = (int)response.StatusCode;
                    lastStatus = status;
                    string json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

                    if (status == 401)
                    {
                        InvalidateToken(token);
                        lastError = "HTTP 401 Unauthorized (token refreshed)";
                        if (attempt < MaxAttempts) continue; // retry immediately with a fresh token
                    }
                    // 422 = ETA already has this exact submission (e.g. resent after a timeout): wait and retry, never
                    // mark the receipts failed for it.
                    else if (status == 408 || status == 422 || status == 429 || status >= 500)
                    {
                        lastError = $"HTTP {status}: {Truncate(json)}";
                        if (status != 429) maybeReceived = true;
                        if (status == 422)
                        {
                            EtaErrorLog.Write($"HTTP 422, attempt {attempt}/{MaxAttempts}, {body.Length / 1024} KB sent", json);
                            log?.Invoke($"ETA answered HTTP 422: {(string.IsNullOrWhiteSpace(json) ? "(empty body)" : Truncate(json))} [full text: {EtaErrorLog.FilePath}]");
                        }
                        if (attempt < MaxAttempts && !(isStopping?.Invoke() ?? false))
                        {
                            var delay = Backoff(attempt, response);
                            log?.Invoke($"ETA returned HTTP {status}; retry {attempt}/{MaxAttempts - 1} in {delay.TotalSeconds:F1}s.");
                            await BackoffWaitAsync(delay, isStopping).ConfigureAwait(false);
                            continue;
                        }
                    }
                    else if ((status >= 200 && status < 300) || status == 400)
                    {
                        SuccessModel model = null;
                        try { model = JsonConvert.DeserializeObject<SuccessModel>(json); } catch { }

                        bool hasDocs = model != null &&
                                       ((model.acceptedDocuments != null && model.acceptedDocuments.Length > 0) ||
                                        (model.rejectedDocuments != null && model.rejectedDocuments.Length > 0));
                        if (hasDocs)
                        {
                            return new EtaSubmitOutcome { Kind = EtaOutcomeKind.Ok, Result = model, StatusCode = status };
                        }
                        return new EtaSubmitOutcome
                        {
                            Kind = EtaOutcomeKind.Permanent,
                            StatusCode = status,
                            Error = status == 400
                                ? $"HTTP 400: {Truncate(json)}"
                                : "Unknown response structure"
                        };
                    }
                    else
                    {
                        // other 4xx (403, 404 ...): the request itself is wrong
                        return new EtaSubmitOutcome { Kind = EtaOutcomeKind.Permanent, StatusCode = status, Error = $"HTTP {status}: {Truncate(json)}" };
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException || ex is TaskCanceledException || ex is System.IO.IOException || ex is OperationCanceledException)
                {
                    if (posting) maybeReceived = true;
                    lastError = ex is TaskCanceledException || ex is OperationCanceledException ? "request timed out" : ex.Message;
                    if (attempt < MaxAttempts && !(isStopping?.Invoke() ?? false))
                    {
                        var delay = Backoff(attempt, null);
                        log?.Invoke($"ETA request failed ({lastError}; {time.Elapsed.TotalSeconds:F0} s, {body.Length / 1024} KB); retry {attempt}/{MaxAttempts - 1} in {delay.TotalSeconds:F1}s.");
                        await BackoffWaitAsync(delay, isStopping).ConfigureAwait(false);
                        continue;
                    }
                }
                catch (Exception ex)
                {
                    // Unexpected (e.g. invalid body) - not retryable.
                    return new EtaSubmitOutcome { Kind = EtaOutcomeKind.Permanent, Error = ex.Message };
                }
                finally
                {
                    response?.Dispose();
                }

                break; // retries exhausted / stopping
            }

            return new EtaSubmitOutcome { Kind = EtaOutcomeKind.Transient, StatusCode = lastStatus, Error = lastError, MaybeReceived = maybeReceived };
        }

        /// <summary>Checks the settings the client needs; returns a clear message or null when everything is present.</summary>
        private static string ValidateConfig()
        {
            if (string.IsNullOrWhiteSpace(AppSettings.client_id)) return "client_id is empty (Settings).";
            if (string.IsNullOrWhiteSpace(AppSettings.client_secret)) return "client_secret is empty (Settings).";
            if (!Uri.TryCreate(AppSettings.ETATokenURL ?? "", UriKind.Absolute, out _)) return "ETA token URL is not a valid absolute URL.";
            if (!Uri.TryCreate(AppSettings.ETAApiURL ?? "", UriKind.Absolute, out _)) return "ETA API URL is not a valid absolute URL.";
            return null;
        }

        private static string Truncate(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Length <= 500 ? s : s.Substring(0, 500) + "...";
        }
    }
}

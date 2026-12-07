// Gemini Web UsagePageQuery protocol and error classification adapted from CodexBar
// (Sources/CodexBarCore/Resources/Plugins/gemini-web.ts, commit fb5adb1a53ef4e30bb6e76405c470d92de2103ac).
// Copyright (c) 2026 Peter Steinberger. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using TaskbarQuota.Browser;
using TaskbarQuota.Services;

namespace TaskbarQuota.Usage.Providers
{
    /// <summary>
    /// Independent Gemini Web usage provider reading 5-hour and weekly quota windows from
    /// gemini.google.com/usage using an explicitly user-authorized Firefox profile and
    /// Google web login slot (/u/0../u/3). Completely separate from Antigravity and Gemini CLI.
    /// </summary>
    public sealed class GeminiWebProvider : IUsageProvider
    {
        internal const string Domain = "gemini.google.com";
        internal const string UsagePageUrl = "https://gemini.google.com/usage";
        internal const string GraphQlPath = "/_/BardChatUi/graphql/schemas/GEMINI_WEB_GRAPHQL/executeQuery";
        internal const string QuerySignature = "2/dWbCvkVB0X16r9NPnxifeOAAqdCqMf0xeWvau9yPy7g=";
        internal const string QueryVariables =
            "{\"g1Request\":{\"entrypoints\":[\"GEMINI_USAGE_SETTINGS_UPGRADE_BANNER\"]}," +
            "\"workspaceRequest\":{\"recommendationsForSurfaceRequests\":[]}}";

        internal const string FiveHourPoolType = "GXU_FIVE_HOURLY";
        internal const string WeeklyPoolType = "GXU_WEEKLY";
        internal const int FiveHourWindowMinutes = 300;
        internal const int WeeklyWindowMinutes = 10080;
        internal const int MaxResponseBytes = 512 * 1024;

        private const int MaxTransientAttempts = 2;
        private static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan TransientRetryDelay = TimeSpan.FromMilliseconds(400);

        private static readonly Regex GoogleSorryRedirectRe = new(
            @"^https://(?:www\.)?google\.com/sorry(?:/|[?#]|$)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex GoogleAccountsRedirectRe = new(
            @"^https://accounts\.google\.com(?:/|$)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex IsoDatePrefixRe = new(
            @"^\d{4}-\d{2}-\d{2}T",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex XssiPrefixRe = new(
            @"^\)\]\}'\s*",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        // Disable auto-redirect and built-in CookieContainer so cookies are strictly scoped to
        // gemini.google.com and can never be forwarded across redirects or stored in shared state.
        private static readonly HttpClient SharedHttp = new(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
        })
        {
            Timeout = TimeSpan.FromSeconds(15),
        };

        private readonly HttpClient _http;
        private readonly Func<GeminiWebAccountContext> _contextReader;
        private readonly Func<GeminiWebAccountContext, bool> _isContextCurrent;
        private readonly Func<string, CookieExtractor.FirefoxProfileInfo?> _profileResolver;
        private readonly Func<string, Uri, IReadOnlyList<(string Name, string Value)>> _cookieReader;
        private readonly Func<DateTimeOffset> _clock;
        private readonly TimeSpan _retryDelay;
        private readonly TimeSpan _requestTimeout;

        public ProviderId Id => ProviderId.Gemini;
        public string DisplayName => "Gemini";
        public string SessionLabel => "5-hour";
        public string WeeklyLabel => "Weekly";
        public BillingKind Billing => BillingKind.Subscription;

        public GeminiWebProvider()
            : this(
                SharedHttp,
                GeminiWebSettingsService.GetContext,
                GeminiWebSettingsService.IsCurrent,
                id => CookieExtractor.FindFirefoxProfile(id),
                (profilePath, uri) => CookieExtractor.ReadFirefoxCookiesForRequestUrl(profilePath, uri),
                () => DateTimeOffset.UtcNow,
                TransientRetryDelay,
                DefaultRequestTimeout)
        {
        }

        internal GeminiWebProvider(
            HttpClient http,
            Func<GeminiWebAccountContext> contextReader,
            Func<GeminiWebAccountContext, bool> isContextCurrent,
            Func<string, CookieExtractor.FirefoxProfileInfo?> profileResolver,
            Func<string, Uri, IReadOnlyList<(string Name, string Value)>> cookieReader,
            Func<DateTimeOffset>? clock = null,
            TimeSpan? retryDelay = null,
            TimeSpan? requestTimeout = null)
        {
            _http = http;
            _contextReader = contextReader;
            _isContextCurrent = isContextCurrent;
            _profileResolver = profileResolver;
            _cookieReader = cookieReader;
            _clock = clock ?? (() => DateTimeOffset.UtcNow);
            _retryDelay = retryDelay ?? TimeSpan.Zero;
            _requestTimeout = requestTimeout ?? DefaultRequestTimeout;
        }

        public async Task<ProviderFetchResult> FetchUsageAsync(CancellationToken ct = default)
        {
            var context = _contextReader();
            if (!context.Authorized)
            {
                throw new ProviderException(
                    ProviderErrorKind.AuthRequired,
                    "Firefox session access for Gemini is not authorized. Enable it in Settings.");
            }

            if (string.IsNullOrWhiteSpace(context.ProfileId))
            {
                throw new ProviderException(
                    ProviderErrorKind.AuthRequired,
                    "Select a Firefox profile for Gemini in Settings.");
            }

            var profile = _profileResolver(context.ProfileId);
            if (profile is null || !profile.HasCookiesDb)
            {
                throw new ProviderException(
                    ProviderErrorKind.AuthRequired,
                    "Selected Firefox profile was not found. Choose a valid profile in Settings.");
            }

            var requestUri = BuildRequestUri(context.AccountIndex);
            // Read only request-URL-scoped cookies in memory; never persist or log them.
            var cookies = _cookieReader(profile.ProfilePath, requestUri);
            if (cookies.Count == 0)
            {
                throw new ProviderException(
                    ProviderErrorKind.AuthRequired,
                    "No Gemini session found in the selected Firefox profile. Sign in at gemini.google.com/usage.");
            }

            var cookieHeader = string.Join("; ", cookies.Select(c => $"{c.Name}={c.Value}"));
            var responseBody = await SendWithTransientRetryAsync(requestUri, cookieHeader, context, ct).ConfigureAwait(false);

            // Re-validate context before returning so a late response from an older profile/slot
            // or revoked authorization cannot pollute newer state.
            if (!_isContextCurrent(context))
                throw new OperationCanceledException("Gemini account context changed during fetch.");

            var snapshot = ParseUsageResponse(responseBody, _clock());
            snapshot.AccountKey = context.AccountKey;
            snapshot.UsageDashboardUrl = UsagePageUrl;

            return new ProviderFetchResult(snapshot, "firefox");
        }

        internal static Uri BuildRequestUri(int accountIndex)
        {
            int slot = Math.Clamp(accountIndex, GeminiWebSettingsService.MinAccountIndex, GeminiWebSettingsService.MaxAccountIndex);
            string prefix = slot == 0 ? string.Empty : $"/u/{slot}";
            string url =
                $"https://{Domain}{prefix}{GraphQlPath}" +
                $"?query_signature={Uri.EscapeDataString(QuerySignature)}" +
                $"&variables={Uri.EscapeDataString(QueryVariables)}";
            return new Uri(url, UriKind.Absolute);
        }

        private async Task<string> SendWithTransientRetryAsync(
            Uri requestUri,
            string cookieHeader,
            GeminiWebAccountContext context,
            CancellationToken ct)
        {
            for (int attempt = 0; attempt < MaxTransientAttempts; attempt++)
            {
                if (!_isContextCurrent(context))
                    throw new OperationCanceledException("Gemini account context changed before request.");

                try
                {
                    return await SendOnceAsync(requestUri, cookieHeader, ct).ConfigureAwait(false);
                }
                catch (TransientFetchException ex) when (attempt < MaxTransientAttempts - 1)
                {
                    if (!_isContextCurrent(context))
                        throw new OperationCanceledException("Gemini account context changed before retry.");

                    if (_retryDelay > TimeSpan.Zero)
                        await Task.Delay(_retryDelay, ct).ConfigureAwait(false);
                    _ = ex;
                }
                catch (TransientFetchException ex)
                {
                    throw ex.ToProviderException();
                }
            }

            throw new ProviderException(ProviderErrorKind.Other, "Gemini usage is temporarily unavailable.");
        }

        private async Task<string> SendOnceAsync(Uri requestUri, string cookieHeader, CancellationToken ct)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, requestUri);
            req.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
            req.Headers.TryAddWithoutValidation("Referer", UsagePageUrl);
            req.Headers.TryAddWithoutValidation("Accept", "application/json");
            req.Headers.TryAddWithoutValidation(
                "User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:138.0) Gecko/20100101 Firefox/138.0");

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(_requestTimeout);
            var requestCt = timeoutCts.Token;

            try
            {
                using var response = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, requestCt).ConfigureAwait(false);
                int statusCode = (int)response.StatusCode;

                if (statusCode is 301 or 302 or 303 or 307 or 308)
                {
                    var location = response.Headers.Location?.OriginalString ?? string.Empty;
                    if (GoogleSorryRedirectRe.IsMatch(location))
                    {
                        throw new ProviderException(
                            ProviderErrorKind.Other,
                            "Google requires browser verification. Open gemini.google.com/usage in Firefox, complete verification, then refresh.");
                    }

                    if (GoogleAccountsRedirectRe.IsMatch(location))
                    {
                        throw new ProviderException(
                            ProviderErrorKind.AuthRequired,
                            "Gemini session expired. Sign in again at gemini.google.com/usage in Firefox.");
                    }

                    throw new ProviderException(
                        ProviderErrorKind.Other,
                        $"Gemini returned an unexpected redirect (HTTP {statusCode}).");
                }

                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    throw new ProviderException(
                        ProviderErrorKind.AuthRequired,
                        "Gemini session expired. Sign in again at gemini.google.com/usage in Firefox.");
                }

                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    throw new ProviderException(
                        ProviderErrorKind.RateLimited,
                        "Gemini usage is rate limited. Try again later.");
                }

                if (statusCode >= 500)
                {
                    throw new TransientFetchException(
                        ProviderErrorKind.Other,
                        "Gemini usage is temporarily unavailable.");
                }

                if (response.StatusCode != HttpStatusCode.OK)
                {
                    throw new ProviderException(
                        ProviderErrorKind.Other,
                        $"Gemini returned HTTP {statusCode}.");
                }

                return await ReadBoundedUtf8Async(response.Content, MaxResponseBytes, requestCt).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                throw new TransientFetchException(ProviderErrorKind.Timeout, "Gemini usage request timed out.", ex);
            }
            catch (HttpRequestException ex)
            {
                throw new TransientFetchException(ProviderErrorKind.Other, "Gemini usage network request failed.", ex);
            }
            catch (IOException ex)
            {
                throw new TransientFetchException(ProviderErrorKind.Other, "Gemini usage network request failed.", ex);
            }
        }

        private static async Task<string> ReadBoundedUtf8Async(HttpContent content, int maxBytes, CancellationToken ct)
        {
            await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var ms = new MemoryStream();
            var buffer = new byte[8192];
            int total = 0;

            while (true)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                if (read == 0)
                    break;

                total += read;
                if (total > maxBytes)
                    throw new ProviderException(ProviderErrorKind.Parse, "Gemini usage response changed.");

                ms.Write(buffer, 0, read);
            }

            return Encoding.UTF8.GetString(ms.ToArray());
        }

        /// <summary>
        /// Parses a 200 UsagePageQuery response. Never echoes server response text into error messages.
        /// </summary>
        internal static UsageSnapshot ParseUsageResponse(string bodyText, DateTimeOffset? nowUtc = null)
        {
            var trimmed = (bodyText ?? string.Empty).Trim();
            if (trimmed.StartsWith('<'))
            {
                throw new ProviderException(
                    ProviderErrorKind.AuthRequired,
                    "Gemini session expired. Sign in again at gemini.google.com/usage in Firefox.");
            }

            var cleaned = XssiPrefixRe.Replace(trimmed, string.Empty);

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(cleaned);
            }
            catch (JsonException)
            {
                throw QueryChanged();
            }

            using (doc)
            {
                if (doc.RootElement.ValueKind != JsonValueKind.Array)
                    throw QueryChanged();

                JsonElement? viewerEntry = null;
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object
                        && item.TryGetProperty("data", out var data)
                        && data.ValueKind == JsonValueKind.Object
                        && data.TryGetProperty("viewer", out _))
                    {
                        viewerEntry = item;
                        break;
                    }
                }

                if (viewerEntry is not { } entry)
                    throw QueryChanged();

                var viewer = entry.GetProperty("data").GetProperty("viewer");
                if (viewer.ValueKind == JsonValueKind.Null)
                {
                    throw new ProviderException(
                        ProviderErrorKind.AuthRequired,
                        "Gemini session expired. Sign in again at gemini.google.com/usage in Firefox.");
                }

                if (viewer.ValueKind != JsonValueKind.Object
                    || !viewer.TryGetProperty("rpcs", out var rpcs)
                    || rpcs.ValueKind != JsonValueKind.Object
                    || !rpcs.TryGetProperty("getUsageInfo", out var rawUsage))
                {
                    throw QueryChanged();
                }

                if (rawUsage.ValueKind == JsonValueKind.Null)
                {
                    if (HasOnlyUsagePermissionOrAuthErrors(entry))
                    {
                        throw new ProviderException(
                            ProviderErrorKind.AuthRequired,
                            "Selected Google account has no active Gemini permission. Check the account slot in Settings or sign in at gemini.google.com/usage.");
                    }

                    throw QueryChanged();
                }

                if (rawUsage.ValueKind != JsonValueKind.Object
                    || !rawUsage.TryGetProperty("pools", out var poolsEl)
                    || poolsEl.ValueKind != JsonValueKind.Array)
                {
                    throw QueryChanged();
                }

                var now = nowUtc ?? DateTimeOffset.UtcNow;
                var primary = ParsePoolWindow(poolsEl, FiveHourPoolType, FiveHourWindowMinutes, now);
                var secondary = ParsePoolWindow(poolsEl, WeeklyPoolType, WeeklyWindowMinutes, now);

                if (primary is null && secondary is null)
                {
                    throw new ProviderException(
                        ProviderErrorKind.Other,
                        "This Google account reports no Gemini usage windows.");
                }

                var loginMethod = rawUsage.TryGetProperty("subscriptionTier", out var tierEl)
                    && tierEl.ValueKind == JsonValueKind.String
                    && string.Equals(tierEl.GetString(), "TIER1", StringComparison.Ordinal)
                        ? "Pro"
                        : null;

                var snapshot = primary is not null
                    ? new UsageSnapshot(primary) { HasPrimaryWindow = true }
                    : new UsageSnapshot(new RateWindow(0)) { HasPrimaryWindow = false };

                snapshot.Secondary = secondary;
                snapshot.LoginMethod = loginMethod;
                return snapshot;
            }
        }

        private static bool HasOnlyUsagePermissionOrAuthErrors(JsonElement entry)
        {
            if (!entry.TryGetProperty("errors", out var errorsEl) || errorsEl.ValueKind != JsonValueKind.Array)
                return false;

            int matchedCount = 0;
            foreach (var error in errorsEl.EnumerateArray())
            {
                if (error.ValueKind != JsonValueKind.Object)
                    continue;
                if (!IsGetUsageInfoPath(error))
                    continue;

                matchedCount++;
                if (!TryGetGrpcStatusCode(error, out int code) || (code != 7 && code != 16))
                    return false;
            }

            return matchedCount > 0;
        }

        private static bool IsGetUsageInfoPath(JsonElement error)
        {
            if (!error.TryGetProperty("path", out var path) || path.ValueKind != JsonValueKind.Array)
                return false;

            int i = 0;
            foreach (var seg in path.EnumerateArray())
            {
                if (seg.ValueKind != JsonValueKind.String)
                    return false;
                var s = seg.GetString();
                if (i == 0 && s != "viewer") return false;
                if (i == 1 && s != "rpcs") return false;
                if (i == 2 && s != "getUsageInfo") return false;
                if (i >= 3) return false;
                i++;
            }

            return i == 3;
        }

        private static bool TryGetGrpcStatusCode(JsonElement error, out int code)
        {
            code = 0;
            return error.TryGetProperty("extensions", out var ext)
                && ext.ValueKind == JsonValueKind.Object
                && ext.TryGetProperty("status", out var status)
                && status.ValueKind == JsonValueKind.Object
                && status.TryGetProperty("code", out var codeEl)
                && codeEl.ValueKind == JsonValueKind.Number
                && codeEl.TryGetInt32(out code);
        }

        private static RateWindow? ParsePoolWindow(JsonElement pools, string poolType, int windowMinutes, DateTimeOffset nowUtc)
        {
            foreach (var pool in pools.EnumerateArray())
            {
                if (pool.ValueKind != JsonValueKind.Object)
                    continue;
                if (!pool.TryGetProperty("poolType", out var typeEl)
                    || typeEl.ValueKind != JsonValueKind.String
                    || !string.Equals(typeEl.GetString(), poolType, StringComparison.Ordinal))
                {
                    continue;
                }

                if (!pool.TryGetProperty("percentageUsed", out var pctEl)
                    || pctEl.ValueKind != JsonValueKind.Number
                    || !pctEl.TryGetDouble(out double fraction)
                    || !double.IsFinite(fraction)
                    || fraction < 0)
                {
                    return null;
                }

                DateTimeOffset? resetAt = null;
                if (pool.TryGetProperty("gxu", out var gxu)
                    && gxu.ValueKind == JsonValueKind.Object
                    && gxu.TryGetProperty("windowRefreshesAt", out var resetEl)
                    && resetEl.ValueKind == JsonValueKind.String)
                {
                    resetAt = ParseResetTimestamp(resetEl.GetString());
                }

                double usedPercent = Math.Min(100.0, fraction * 100.0);
                string? resetDescription = FormatResetCountdown(resetAt, nowUtc);
                return new RateWindow(usedPercent, windowMinutes, resetAt, resetDescription);
            }

            return null;
        }

        internal static DateTimeOffset? ParseResetTimestamp(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw) || !IsoDatePrefixRe.IsMatch(raw))
                return null;

            return DateTimeOffset.TryParse(
                raw,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed)
                ? parsed
                : null;
        }

        private static string? FormatResetCountdown(DateTimeOffset? resetAt, DateTimeOffset nowUtc)
        {
            if (resetAt is not DateTimeOffset dt)
                return null;
            var diff = dt - nowUtc;
            if (diff <= TimeSpan.Zero)
                return "now";
            int hours = (int)diff.TotalHours;
            int mins = diff.Minutes;
            if (hours >= 24)
            {
                int days = hours / 24;
                int remH = hours % 24;
                return remH == 0 ? $"{days}d" : $"{days}d {remH}h";
            }
            if (hours > 0)
                return mins == 0 ? $"{hours}h" : $"{hours}h {mins}m";
            return $"{mins}m";
        }

        private static ProviderException QueryChanged()
            => new(ProviderErrorKind.Parse, "Gemini usage response changed.");

        private sealed class TransientFetchException : Exception
        {
            public ProviderErrorKind Kind { get; }

            public TransientFetchException(ProviderErrorKind kind, string message, Exception? inner = null)
                : base(message, inner)
            {
                Kind = kind;
            }

            public ProviderException ToProviderException()
                => InnerException is not null
                    ? new ProviderException(Kind, Message, InnerException)
                    : new ProviderException(Kind, Message);
        }
    }
}

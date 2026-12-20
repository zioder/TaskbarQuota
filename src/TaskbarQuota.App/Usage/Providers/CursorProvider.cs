using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using TaskbarQuota.Browser;

namespace TaskbarQuota.Usage.Providers
{
    /// <summary>
    /// Grok Build (Cursor) usage via cursor.com/api/usage-summary, authenticated with browser cookies
    /// (Edge/Chrome/Brave) or a manually pasted cookie header.
    /// </summary>
    public sealed class CursorProvider : IUsageProvider
    {
        private const string BaseUrl = "https://cursor.com";
        private const string AppApiBaseUrl = "https://api2.cursor.sh";
        private const string SandUsageAppPath = "/aiserver.v1.DashboardService/GetSandUsageStatus";
        private const string SandUsageWebUrl = "https://cursor.com/api/dashboard/get-sand-usage-status";
        internal const string GrokBotWindowId = "cursor-grok-bot";
        private static readonly TimeSpan GrokBotUsageTimeout = TimeSpan.FromSeconds(2);
        private const string CursorAuthClientId = "KbZUR41cY7W6zRSdpSUJ7I7mLYBKOCmB";
        private static readonly string[] CookieDomains = { "cursor.com", "cursor.sh" };
        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

        public ProviderId Id => ProviderId.Cursor;
        public string DisplayName => "Grok Build";
        public string SessionLabel => "Total usage";
        public string WeeklyLabel => "Build Models";
        public BillingKind Billing => BillingKind.Api;

        public async Task<ProviderFetchResult> FetchUsageAsync(CancellationToken ct = default)
        {
            var cliAuth = LoadCursorCliAuth();
            var appAuth = LoadCursorAppAuth() is { AccessToken.Length: > 0 } desktop ? desktop : cliAuth;
            if (appAuth?.AccessToken is { Length: > 0 })
            {
                try
                {
                    var fetch = await FetchUsageWithAppTokenAsync(appAuth, ct).ConfigureAwait(false);
                    await TryAttachDashboardHistoryAsync(fetch.Usage, HistoryCookies(appAuth, cliAuth), ct).ConfigureAwait(false);
                    return fetch;
                }
                catch (ProviderException)
                {
                    throw;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException ex)
                {
                    Diagnostics.Log.Debug($"Cursor app-token usage timed out; falling back to web cookies: {ex.Message}");
                }
                catch (Exception ex)
                {
                    Diagnostics.Log.Debug($"Cursor app-token usage failed; falling back to web cookies: {ex.Message}");
                }
            }

            string cookie = ResolveCookieHeader();

            var summaryTask = GetJson($"{BaseUrl}/api/usage-summary", cookie, ct);
            var meTask = GetJson($"{BaseUrl}/api/auth/me", cookie, ct);
            JsonDocument summary;
            try { summary = await summaryTask.ConfigureAwait(false); }
            catch (ProviderException) { throw; }
            JsonDocument? me = null;
            try { me = await meTask.ConfigureAwait(false); } catch { }

            using (summary)
            using (me)
            {
                var fetch = Build(summary.RootElement, me?.RootElement);
                await TryAttachGrokBotUsageAsync(fetch.Usage, cookie, bearerToken: null, ct).ConfigureAwait(false);
                await TryAttachDashboardHistoryAsync(fetch.Usage, new[] { cookie }, ct).ConfigureAwait(false);
                return fetch;
            }
        }

        /// <summary>
        /// Cookies that can read the account-wide dashboard history, best first: a browser
        /// session, then a session cookie built from the desktop app's or cursor-agent CLI's
        /// login (how T3 Code reads it). The dashboard covers desktop, CLI and headless usage.
        /// </summary>
        private static IEnumerable<string> HistoryCookies(CursorAppAuth? appAuth, CursorAppAuth? cliAuth)
        {
            if (TryResolveCookieHeader() is { } browser)
                yield return browser;
            if (DashboardSessionCookie(appAuth?.AccessToken) is { } app)
                yield return app;
            if (cliAuth?.AccessToken != appAuth?.AccessToken && DashboardSessionCookie(cliAuth?.AccessToken) is { } cli)
                yield return cli;
        }

        /// <summary>
        /// cursor.com accepts <c>WorkosCursorSessionToken=&lt;userId&gt;::&lt;accessToken&gt;</c>, where the
        /// user id is the last segment of the token's <c>sub</c> claim (e.g. <c>auth0|user_…</c>).
        /// </summary>
        internal static string? DashboardSessionCookie(string? accessToken)
        {
            if (string.IsNullOrWhiteSpace(accessToken))
                return null;
            var parts = accessToken.Split('.');
            if (parts.Length < 2)
                return null;
            try
            {
                var payload = parts[1].Replace('-', '+').Replace('_', '/');
                payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
                using var claims = JsonDocument.Parse(Convert.FromBase64String(payload));
                if (!claims.RootElement.TryGetProperty("sub", out var sub) || sub.ValueKind != JsonValueKind.String)
                    return null;
                var userId = sub.GetString()!.Split('|')[^1];
                return userId.Length == 0
                    ? null
                    : "WorkosCursorSessionToken=" + Uri.EscapeDataString($"{userId}::{accessToken.Trim()}");
            }
            catch (Exception ex) when (ex is FormatException or JsonException)
            {
                return null;
            }
        }

        private static async Task TryAttachDashboardHistoryAsync(
            UsageSnapshot usage,
            IEnumerable<string> cookies,
            CancellationToken cancellationToken)
        {
            foreach (var cookie in cookies)
            {
                try
                {
                    usage.UsageHistory = await CursorUsageEventsClient.FetchHistoryAsync(
                        cookie, DateTimeOffset.Now, cancellationToken).ConfigureAwait(false);
                    return;
                }
                catch (ProviderException ex) when (ex.Kind == ProviderErrorKind.AuthRequired)
                {
                    Diagnostics.Log.Debug("Cursor dashboard history rejected a credential; trying the next one.");
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    Diagnostics.Log.Debug("Cursor dashboard history unavailable: request timed out.");
                    return;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Diagnostics.Log.Debug($"Cursor dashboard history unavailable: {ex.Message}");
                    return;
                }
            }
        }

        /// <summary>
        /// Loads usage via the desktop app Connect API, then best-effort Grok Bot and profile enrichment.
        /// </summary>
        private static async Task<ProviderFetchResult> FetchUsageWithAppTokenAsync(CursorAppAuth auth, CancellationToken ct)
        {
            var token = auth.AccessToken ?? throw new ProviderException(ProviderErrorKind.AuthRequired, "Grok Build app token missing");
            JsonDocument usage;
            try
            {
                usage = await PostAppJson("/aiserver.v1.DashboardService/GetCurrentPeriodUsage", token, "{}", ct).ConfigureAwait(false);
            }
            catch (ProviderException ex) when (ex.Kind == ProviderErrorKind.AuthRequired && !string.IsNullOrWhiteSpace(auth.RefreshToken))
            {
                token = await RefreshAccessTokenAsync(auth.RefreshToken!, ct).ConfigureAwait(false);
                usage = await PostAppJson("/aiserver.v1.DashboardService/GetCurrentPeriodUsage", token, "{}", ct).ConfigureAwait(false);
            }

            using (usage)
            {
                var fetch = BuildFromAppUsage(usage.RootElement, auth.Email, auth.PlanType);

                try
                {
                    using var profile = await GetAppJson("/auth/full_stripe_profile", token, ct).ConfigureAwait(false);
                    EnrichFromAppProfile(fetch.Usage, profile.RootElement);
                }
                catch { }

                await TryAttachGrokBotUsageAsync(
                    fetch.Usage,
                    DashboardSessionCookie(token),
                    bearerToken: token,
                    ct).ConfigureAwait(false);
                return fetch;
            }
        }

        /// <summary>
        /// Grok Bot (Sand) weekly allowance — separate from plan auto/api meters; best-effort so
        /// missing entitlements never break the main Cursor fetch.
        /// </summary>
        private static async Task TryAttachGrokBotUsageAsync(
            UsageSnapshot usage,
            string? cookieHeader,
            string? bearerToken,
            CancellationToken ct)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(GrokBotUsageTimeout);
            try
            {
                JsonDocument? doc = null;
                if (bearerToken is { Length: > 0 })
                {
                    try { doc = await PostAppJson(SandUsageAppPath, bearerToken, "{}", deadline.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (OperationCanceledException ex)
                    {
                        Diagnostics.Log.Debug($"Cursor Grok Bot app API timed out: {ex.Message}");
                    }
                    catch (Exception ex)
                    {
                        Diagnostics.Log.Debug($"Cursor Grok Bot app API failed: {ex.Message}");
                    }
                }

                if (doc is null && !deadline.IsCancellationRequested && !string.IsNullOrWhiteSpace(cookieHeader))
                {
                    try { doc = await PostWebJson(SandUsageWebUrl, cookieHeader, "{}", deadline.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (OperationCanceledException ex)
                    {
                        Diagnostics.Log.Debug($"Cursor Grok Bot web API timed out: {ex.Message}");
                    }
                    catch (Exception ex)
                    {
                        Diagnostics.Log.Debug($"Cursor Grok Bot web API failed: {ex.Message}");
                    }
                }

                if (doc is null)
                {
                    ct.ThrowIfCancellationRequested();
                    return;
                }

                using (doc)
                {
                    if (ParseGrokBotWindow(doc.RootElement) is not { } window)
                        return;
                    usage.ExtraRateWindows.RemoveAll(w => w.Id == GrokBotWindowId);
                    usage.ExtraRateWindows.Add(window);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Diagnostics.Log.Debug($"Cursor Grok Bot usage unavailable: {ex.Message}");
            }
        }

        /// <summary>
        /// Parses <c>GetSandUsageStatus</c> (REST or Connect JSON). Returns null when the account has
        /// no Grok Bot grant or the payload is unusable.
        /// </summary>
        internal static NamedRateWindow? ParseGrokBotWindow(JsonElement root)
        {
            if (GetBool(root, "usesPooledEnterpriseAllowance", "uses_pooled_enterprise_allowance") == true)
                return null;
            if (GetBool(root, "includedLimitZero", "included_limit_zero") == true)
                return null;
            if (GetBool(root, "hasNonZeroIncludedLimit", "has_non_zero_included_limit") == false)
                return null;

            if (GetNumEither(root, "usagePercent", "usage_percent") is not double used)
                return null;

            var resetAt = ParseDateEither(root, "nextResetTimestampUtc", "next_reset_timestamp_utc");
            var resetDescription = CodexProvider.FormatResetCountdown(resetAt);
            var window = new RateWindow(
                DisplayPercent(used),
                QuotaWindowLength.Weekly,
                resetAt,
                resetDescription,
                label: "Grok Bot");
            return new NamedRateWindow(GrokBotWindowId, "Grok Bot", window);
        }

        /// <summary>POST JSON to a cursor.com dashboard route using a session cookie header.</summary>
        private static async Task<JsonDocument> PostWebJson(string url, string cookie, string jsonBody, CancellationToken ct)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(jsonBody, Encoding.UTF8, "application/json"),
            };
            req.Headers.TryAddWithoutValidation("Cookie", cookie);
            req.Headers.TryAddWithoutValidation("Origin", BaseUrl);
            req.Headers.TryAddWithoutValidation("Referer", BaseUrl + "/bot");
            req.Headers.Accept.ParseAdd("application/json");
            using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new ProviderException(ProviderErrorKind.AuthRequired, "Grok Build cookies expired. Sign in again.");
            if (!resp.IsSuccessStatusCode)
                throw new ProviderException(ProviderErrorKind.Other, $"Grok Build API returned {(int)resp.StatusCode}");
            var s = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            return await JsonDocument.ParseAsync(s, cancellationToken: ct).ConfigureAwait(false);
        }

        private static string ResolveCookieHeader()
            => TryResolveCookieHeader() ?? throw new ProviderException(ProviderErrorKind.AuthRequired,
                "No Grok Build cookies found. Sign in via Edge/Chrome, or paste a cookie header in credentials.json.");

        private static string? TryResolveCookieHeader()
        {
            var manual = CredentialStore.Instance.ManualCookieHeader(ProviderId.Cursor);
            if (manual != null) return manual;
            foreach (var d in CookieDomains)
            {
                var header = CookieExtractor.GetCookieHeader(d);
                if (!string.IsNullOrEmpty(header)) return header!;
            }
            return null;
        }

        private static async Task<JsonDocument> GetJson(string url, string cookie, CancellationToken ct)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Cookie", cookie);
            req.Headers.Accept.ParseAdd("application/json");
            using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new ProviderException(ProviderErrorKind.AuthRequired, "Grok Build cookies expired. Sign in again.");
            if (!resp.IsSuccessStatusCode)
                throw new ProviderException(ProviderErrorKind.Other, $"Grok Build API returned {(int)resp.StatusCode}");
            var s = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            return await JsonDocument.ParseAsync(s, cancellationToken: ct).ConfigureAwait(false);
        }

        private static async Task<JsonDocument> GetAppJson(string path, string token, CancellationToken ct)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, AppApiBaseUrl + path);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Headers.Accept.ParseAdd("application/json");
            using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new ProviderException(ProviderErrorKind.AuthRequired, "Grok Build app token expired. Sign in to Grok Build again.");
            if (!resp.IsSuccessStatusCode)
                throw new ProviderException(ProviderErrorKind.Other, $"Grok Build app API returned {(int)resp.StatusCode}");
            var s = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            return await JsonDocument.ParseAsync(s, cancellationToken: ct).ConfigureAwait(false);
        }

        private static async Task<JsonDocument> PostAppJson(string path, string token, string jsonBody, CancellationToken ct)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, AppApiBaseUrl + path)
            {
                Content = new StringContent(jsonBody, Encoding.UTF8, "application/json"),
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Headers.TryAddWithoutValidation("Connect-Protocol-Version", "1");
            req.Headers.Accept.ParseAdd("application/json");
            using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new ProviderException(ProviderErrorKind.AuthRequired, "Grok Build app token expired. Sign in to Grok Build again.");
            if (!resp.IsSuccessStatusCode)
                throw new ProviderException(ProviderErrorKind.Other, $"Grok Build app API returned {(int)resp.StatusCode}");
            var s = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            return await JsonDocument.ParseAsync(s, cancellationToken: ct).ConfigureAwait(false);
        }

        private static async Task<string> RefreshAccessTokenAsync(string refreshToken, CancellationToken ct)
        {
            var body = JsonSerializer.Serialize(new
            {
                grant_type = "refresh_token",
                client_id = CursorAuthClientId,
                refresh_token = refreshToken,
            });
            using var doc = await PostAppJson("/oauth/token", refreshToken, body, ct).ConfigureAwait(false);
            if (GetStr(doc.RootElement, "access_token") is { Length: > 0 } access)
                return access;
            throw new ProviderException(ProviderErrorKind.AuthRequired, "Grok Build refresh token expired. Sign in to Grok Build again.");
        }

        internal static ProviderFetchResult BuildFromAppUsage(JsonElement root, string? email = null, string? planType = null)
        {
            var hasPlan = TryGetPlanScope(root, out var usageScope, out var plan);
            var billingEnd = ParseCursorMillis(FindString(root, "billingCycleEnd", "cycleEnd", "renewAt", "renewsAt"));
            var resetDescription = CodexProvider.FormatResetCountdown(billingEnd);
            var cost = FindSpendCost(root, hasPlan ? usageScope : null, billingEnd, "On-demand");

            if (!hasPlan && cost is null)
                throw new ProviderException(ProviderErrorKind.Parse, "Grok Build app usage response did not include planUsage.");

            double total = 0;
            double? auto = null;
            double? api = null;
            if (hasPlan)
            {
                var metrics = ReadPlanMetrics(plan);
                total = metrics.Percent;
                auto = GetNum(plan, "autoPercentUsed");
                api = GetNum(plan, "apiPercentUsed");
            }
            else if (cost?.Limit is double costLimit && costLimit > 0)
            {
                total = cost.Amount / costLimit * 100.0;
            }

            var usage = new UsageSnapshot(new RateWindow(total, QuotaWindowLength.Monthly(billingEnd), billingEnd, resetDescription))
            {
                Secondary = auto is double autoPercent ? new RateWindow(DisplayPercent(autoPercent), QuotaWindowLength.Monthly(billingEnd), billingEnd, resetDescription) : null,
                ModelSpecific = api is double apiPercent ? new RateWindow(apiPercent, QuotaWindowLength.Monthly(billingEnd), billingEnd, resetDescription) : null,
                Cost = cost,
                LoginMethod = PlanDisplay(planType),
                Email = email,
            };

            return new ProviderFetchResult(usage, "cursor app");
        }

        private static void EnrichFromAppProfile(UsageSnapshot usage, JsonElement profile)
        {
            if (FindString(profile, "membershipType", "individualMembershipType") is { Length: > 0 } plan)
                usage.LoginMethod = PlanDisplay(plan);
        }

        internal static ProviderFetchResult Build(JsonElement summary, JsonElement? me)
        {
            DateTimeOffset? billingEnd = ParseDate(FindString(summary, "billingCycleEnd", "cycleEnd", "renewAt", "renewsAt"));
            var resetDescription = CodexProvider.FormatResetCountdown(billingEnd);

            double percent = 0; RateWindow? secondary = null, model = null; CostSnapshot? cost = null;

            var hasPlan = TryGetPlanScope(summary, out var usageScope, out var plan);
            cost = FindSpendCost(summary, hasPlan ? usageScope : null, billingEnd, "Monthly");

            if (hasPlan)
            {
                var metrics = ReadPlanMetrics(plan, preferSpendRatio: true);
                percent = metrics.Percent;

                if (GetNum(plan, "autoPercentUsed") is double auto)
                    secondary = new RateWindow(DisplayPercent(auto), QuotaWindowLength.Monthly(billingEnd), billingEnd, resetDescription);
                if (GetNum(plan, "apiPercentUsed") is double api)
                    model = new RateWindow(api, QuotaWindowLength.Monthly(billingEnd), billingEnd, resetDescription);

                if (cost == null)
                {
                    cost = new CostSnapshot(metrics.UsedCents / 100.0, "USD", "Monthly");
                    if (metrics.LimitCents > 0) cost.WithLimit(metrics.LimitCents / 100.0);
                    if (billingEnd is { } be) cost.WithResetsAt(be);
                }
            }
            else if (cost?.Limit is double costLimit && costLimit > 0)
            {
                percent = cost.Amount / costLimit * 100.0;
            }

            var primary = new RateWindow(percent, QuotaWindowLength.Monthly(billingEnd), billingEnd, resetDescription);
            var usage = new UsageSnapshot(primary) { Secondary = secondary, ModelSpecific = model, Cost = cost };

            var planText = FindString(summary, "membershipType", "planType", "planName", "plan", "subscriptionPlan")
                ?? (me is { } meRoot ? FindString(meRoot, "membershipType", "planType", "planName", "plan", "subscriptionPlan") : null);
            usage.LoginMethod = PlanDisplay(planText) is { } planDisplay
                ? $"Grok Build {planDisplay}"
                : null;

            if (me is { } m && m.TryGetProperty("email", out var em) && em.ValueKind == JsonValueKind.String)
                usage.Email = em.GetString();

            return new ProviderFetchResult(usage, "web");
        }

        /// <summary>
        /// Cursor/Electron user-data root: <c>%APPDATA%\Cursor</c> on Windows or
        /// <c>$XDG_CONFIG_HOME/Cursor</c> (else <c>~/.config/Cursor</c>) elsewhere.
        /// </summary>
        private static string CursorConfigDirectory()
        {
            if (OperatingSystem.IsWindows())
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Cursor");
            var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            return Path.Combine(
                !string.IsNullOrEmpty(xdg)
                    ? xdg
                    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config"),
                "Cursor");
        }

        /// <summary>
        /// Reads Cursor desktop login from <c>state.vscdb</c>, decrypting safe-storage envelopes when present.
        /// </summary>
        private static CursorAppAuth? LoadCursorAppAuth()
        {
            var appData = CursorConfigDirectory();
            var db = Path.Combine(appData, "User", "globalStorage", "state.vscdb");
            if (!File.Exists(db)) return null;

            try
            {
                using var conn = new SqliteConnection($"Data Source={db};Mode=ReadOnly;Cache=Private");
                conn.Open();
                var localState = Path.Combine(appData, "Local State");
                return new CursorAppAuth(
                    DecodeStoredAuthSecret(GetItem(conn, "cursorAuth/accessToken"), localState),
                    DecodeStoredAuthSecret(GetItem(conn, "cursorAuth/refreshToken"), localState, allowOpaque: true),
                    GetItem(conn, "cursorAuth/cachedEmail"),
                    GetItem(conn, "cursorAuth/stripeMembershipType"));
            }
            catch (Exception ex)
            {
                Diagnostics.Log.Debug($"Cursor app auth read failed: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Cursor 3.27+ stores tokens as <c>cursor-safe-storage:v1:</c> plus a base64
        /// Electron safeStorage blob (AES-GCM <c>v10</c> on Windows). Older builds kept a plain JWT.
        /// </summary>
        /// <param name="stored">Value from <c>state.vscdb</c> or <c>auth.json</c>.</param>
        /// <param name="localStatePath">Cursor profile <c>Local State</c> used to unwrap the blob.</param>
        /// <param name="allowOpaque">Whether to accept a legacy unwrapped refresh token.</param>
        /// <returns>The plaintext token, or null when the value is missing or cannot be decoded.</returns>
        internal static string? DecodeStoredAuthSecret(string? stored, string localStatePath, bool allowOpaque = false)
        {
            if (string.IsNullOrWhiteSpace(stored))
                return null;
            stored = stored.Trim();
            const string prefix = "cursor-safe-storage:v1:";
            if (!stored.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return allowOpaque || LooksLikeJwt(stored) ? stored : null;

            byte[] encrypted;
            try
            {
                encrypted = Convert.FromBase64String(stored[prefix.Length..]);
            }
            catch (FormatException)
            {
                return null;
            }

            return CookieExtractor.TryDecryptFromLocalState(localStatePath, encrypted);
        }

        /// <summary>Fast check for a legacy plain JWT (<c>eyJ…</c> with at least two dots).</summary>
        private static bool LooksLikeJwt(string value)
        {
            int dots = 0;
            foreach (var c in value)
                if (c == '.') dots++;
            if (dots < 2 || value.Length < 3)
                return false;
            return value[0] == 'e' && (value[1] == 'y' || value[1] == 'Y');
        }

        /// <summary>
        /// The cursor-agent CLI's saved login: <c>%APPDATA%\Cursor\auth.json</c> on Windows,
        /// <c>$XDG_CONFIG_HOME/cursor/auth.json</c> elsewhere. Unused when the CLI runs from
        /// <c>CURSOR_API_KEY</c>/<c>CURSOR_AUTH_TOKEN</c> instead of a saved login.
        /// </summary>
        private static CursorAppAuth? LoadCursorCliAuth()
        {
            var root = CursorConfigDirectory();
            var path = OperatingSystem.IsWindows()
                ? Path.Combine(root, "auth.json")
                : Path.Combine(
                    !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("XDG_CONFIG_HOME"))
                        ? Environment.GetEnvironmentVariable("XDG_CONFIG_HOME")!
                        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config"),
                    "cursor",
                    "auth.json");
            try
            {
                if (!File.Exists(path)) return null;
                using var document = JsonDocument.Parse(File.ReadAllText(path));
                string? Read(string name) => document.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString()
                    : null;
                var localState = Path.Combine(root, "Local State");
                var access = DecodeStoredAuthSecret(Read("accessToken"), localState);
                return access is { Length: > 0 }
                    ? new CursorAppAuth(access, DecodeStoredAuthSecret(Read("refreshToken"), localState, allowOpaque: true), null, null)
                    : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                Diagnostics.Log.Debug($"Cursor CLI auth read failed: {ex.Message}");
                return null;
            }
        }

        private static string? GetItem(SqliteConnection conn, string key)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT value FROM ItemTable WHERE key = $key LIMIT 1";
            cmd.Parameters.AddWithValue("$key", key);
            return cmd.ExecuteScalar() as string;
        }

        private static CostSnapshot? FindSpendCost(
            JsonElement root,
            JsonElement? primaryScope,
            DateTimeOffset? billingEnd,
            string label)
        {
            if (primaryScope is { } scope && TrySpendCostFromScope(scope, billingEnd, label) is { } scopedCost)
                return scopedCost;
            if (TryGetObject(root, "individualUsage", out var individual) && TrySpendCostFromScope(individual, billingEnd, label) is { } indCost)
                return indCost;
            if (TryGetObject(root, "teamUsage", out var team) && TrySpendCostFromScope(team, billingEnd, label) is { } teamCost)
                return teamCost;
            return TrySpendCostFromScope(root, billingEnd, label);
        }

        private static CostSnapshot? TrySpendCostFromScope(JsonElement scope, DateTimeOffset? billingEnd, string label)
        {
            if (TryGetObject(scope, "spendLimitUsage", out var spendLimit)
                && ParseSpendCost(spendLimit, billingEnd, label) is { } spendCost)
                return spendCost;
            if (TryGetObject(scope, "onDemand", out var onDemand)
                && ParseSpendCost(onDemand, billingEnd, label) is { } onDemandCost)
                return onDemandCost;
            return null;
        }

        private static CostSnapshot? ParseSpendCost(JsonElement obj, DateTimeOffset? billingEnd, string label)
        {
            if (obj.TryGetProperty("enabled", out var en) && en.ValueKind == JsonValueKind.False)
                return null;

            double? rawUsed = GetNum(obj, "used") ?? GetNum(obj, "current") ?? GetNum(obj, "spend");
            double? rawLimit = GetNum(obj, "limit") ?? GetNum(obj, "userLimit") ?? GetNum(obj, "pooledLimit");
            double? rawRemaining = GetNum(obj, "remaining");

            double used = rawUsed ?? (rawLimit is double l && rawRemaining is double r ? Math.Max(0, l - r) : 0);
            double? limit = rawLimit ?? (rawRemaining is double rem && rem + used > 0 ? rem + used : null);

            if (used <= 0 && limit is not > 0)
                return null;

            var cost = new CostSnapshot(used / 100.0, "USD", label);
            if (limit is > 0) cost.WithLimit(limit.Value / 100.0);
            if (billingEnd is { } end) cost.WithResetsAt(end);
            return cost;
        }

        private static (double UsedCents, double LimitCents, double Percent) ReadPlanMetrics(
            JsonElement plan,
            bool preferSpendRatio = false)
        {
            double? rawUsed = GetNum(plan, "used") ?? GetNum(plan, "totalSpend") ?? GetNum(plan, "spend");
            double? breakdownTotal = null;
            if (TryGetObject(plan, "breakdown", out var bd))
            {
                breakdownTotal = GetNum(bd, "total");
                if (breakdownTotal is not > 0)
                {
                    double included = GetNum(bd, "included") ?? 0;
                    double bonus = GetNum(bd, "bonus") ?? 0;
                    breakdownTotal = included + bonus > 0 ? included + bonus : null;
                }
            }

            double limit = breakdownTotal
                ?? GetNum(plan, "limit")
                ?? GetNum(plan, "userLimit")
                ?? GetNum(plan, "pooledLimit")
                ?? 0;

            double? rawRemaining = GetNum(plan, "remaining");
            double used = rawUsed ?? (limit > 0 && rawRemaining is double rem ? Math.Max(0, limit - rem) : 0);
            bool hasKnownSpend = rawUsed.HasValue || (limit > 0 && rawRemaining.HasValue);
            double? explicitPercent = GetNum(plan, "totalPercentUsed");

            double percent;
            if (preferSpendRatio && hasKnownSpend && limit > 0)
            {
                percent = used / limit * 100.0;
            }
            else if (explicitPercent is double ep && (ep > 0 || used <= 0 || limit <= 0))
            {
                percent = ep;
            }
            else
            {
                percent = limit > 0 ? used / limit * 100.0 : 0;
            }

            return (used, limit, percent);
        }

        private static double? GetNum(JsonElement e, string name)
        {
            if (!e.TryGetProperty(name, out var v)) return null;
            return v.ValueKind switch
            {
                JsonValueKind.Number => v.GetDouble(),
                JsonValueKind.String when double.TryParse(v.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var d) => d,
                _ => null,
            };
        }

        /// <summary>Reads a numeric field accepting camelCase or snake_case names.</summary>
        private static double? GetNumEither(JsonElement e, string primary, string alternate)
            => GetNum(e, primary) ?? GetNum(e, alternate);

        /// <summary>Reads a boolean field accepting camelCase or snake_case names.</summary>
        private static bool? GetBool(JsonElement e, string primary, string alternate)
        {
            if (!TryGetEitherProperty(e, primary, alternate, out var v))
                return null;
            return v.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null,
            };
        }

        /// <summary>Reads an ISO date string accepting camelCase or snake_case property names.</summary>
        private static DateTimeOffset? ParseDateEither(JsonElement e, string primary, string alternate)
        {
            if (TryGetEitherProperty(e, primary, alternate, out var v) && v.ValueKind == JsonValueKind.String)
                return ParseDate(v.GetString());
            return null;
        }

        /// <summary>Resolves a JSON property by primary or alternate name.</summary>
        private static bool TryGetEitherProperty(JsonElement e, string primary, string alternate, out JsonElement value)
        {
            if (e.TryGetProperty(primary, out value))
                return true;
            if (e.TryGetProperty(alternate, out value))
                return true;
            value = default;
            return false;
        }

        // Cursor displays any positive fractional usage as at least 1%.
        private static double DisplayPercent(double value) => value > 0 && value < 1 ? 1 : value;

        private static string? GetStr(JsonElement e, string name)
            => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString()
                : null;
        private static DateTimeOffset? ParseDate(string? s)
            => s != null && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;

        private static DateTimeOffset? ParseCursorMillis(string? s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms))
                return DateTimeOffset.FromUnixTimeMilliseconds(ms);
            return ParseDate(s);
        }

        private static string? PlanDisplay(string? plan)
        {
            if (string.IsNullOrWhiteSpace(plan)) return null;
            return plan.ToLowerInvariant() switch
            {
                "enterprise" => "Enterprise",
                "pro" => "Pro",
                "hobby" => "Hobby",
                "team" => "Team",
                "ultra" => "Ultra",
                "free" => "Free",
                _ => char.ToUpperInvariant(plan[0]) + plan[1..],
            };
        }

        private static bool TryGetObject(JsonElement element, string name, out JsonElement obj)
        {
            if (element.TryGetProperty(name, out obj) && obj.ValueKind == JsonValueKind.Object)
                return true;
            obj = default;
            return false;
        }

        private static bool TryGetPlanObject(JsonElement container, out JsonElement plan)
        {
            if (TryGetObject(container, "planUsage", out plan))
                return true;
            if (TryGetObject(container, "plan", out plan))
                return true;
            plan = default;
            return false;
        }

        private static bool TryGetPlanScope(JsonElement summary, out JsonElement scope, out JsonElement plan)
        {
            if (TryGetObject(summary, "individualUsage", out scope) && TryGetPlanObject(scope, out plan))
                return true;
            if (TryGetObject(summary, "teamUsage", out scope) && TryGetPlanObject(scope, out plan))
                return true;
            if (TryGetPlanObject(summary, out plan))
            {
                scope = summary;
                return true;
            }
            scope = default;
            plan = default;
            return false;
        }

        private static string? FindString(JsonElement element, params string[] names)
        {
            foreach (var name in names)
                if (GetStr(element, name) is { Length: > 0 } direct)
                    return direct;

            foreach (var child in EnumerateChildren(element))
                if (FindString(child, names) is { Length: > 0 } nested)
                    return nested;

            return null;
        }

        private static System.Collections.Generic.IEnumerable<JsonElement> EnumerateChildren(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in element.EnumerateObject())
                    yield return property.Value;
            }
            else if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in element.EnumerateArray())
                    yield return item;
            }
        }

        private sealed record CursorAppAuth(string? AccessToken, string? RefreshToken, string? Email, string? PlanType);
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using TaskbarQuota;
using TaskbarQuota.Services;

namespace TaskbarQuota.Usage.Providers
{
    /// <summary>
    /// Claude (Anthropic) usage via the OAuth token Claude Code stores in ~/.claude/.credentials.json,
    /// querying https://api.anthropic.com/api/oauth/usage, with a claude.ai cookie fallback when
    /// the OAuth usage endpoint is temporarily rate limited.
    /// Ported from Win-CodexBar rust/src/providers/claude/oauth.rs.
    /// </summary>
    public sealed class ClaudeProvider : IUsageProvider
    {
        private const string UsageUrl = "https://api.anthropic.com/api/oauth/usage?cedar_ember=1";
        // Not Claude Code's own "claude-cli/... (external, cli)": the usage endpoint rate-limits per User-Agent,
        // and that bucket is drained by every running Claude Code session on the token, so it answered 429
        // for hours (2026-12-10) while this value, the one Usage Monitor for Claude sends, got 200.
        private const string UsageUserAgent = "claude-code/2.1.341";
        private const string RefreshUrl = "https://platform.claude.com/v1/oauth/token";
        private const string ClientId = "9d1c250a-e61b-44d9-88ed-5944d1962f5e";
        private const string RefreshScope = "user:profile user:inference user:sessions:claude_code user:mcp_servers user:file_upload";
        private const string WebApiBaseUrl = "https://claude.ai/api";
        public const string PreferWebEnvironmentVariable = "TASKBARQUOTA_CLAUDE_PREFER_WEB";
        public const string ForceLoginEnvironmentVariable = "TASKBARQUOTA_CLAUDE_FORCE_LOGIN";

        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
        private static readonly object RateLimitLock = new();
        private static readonly DateTimeOffset ProcessStartedAt = DateTimeOffset.UtcNow;
        private static DateTimeOffset? _oauthRateLimitedUntil;
        // Hash of the access token the persisted limit belongs to; null for limits saved before tokens were tracked.
        private static string? _oauthRateLimitedTokenHash;
        private static bool _oauthRateLimitLoaded;
        private static int _oauthRateLimitStreak;
        private static DateTimeOffset _webFallbackBlockedUntil;
        private static (string AccessToken, DateTimeOffset Since)? _deferredCliRefresh;
        // One OAuth usage request at a time: the endpoint answers a burst with a 429 and Retry-After of an hour.
        private static readonly SemaphoreSlim OAuthRequestGate = new(1, 1);
        private static (DateTimeOffset At, string AccessToken, ProviderFetchResult Result)? _lastOAuthResult;
        // Minimum gap between usage requests for one token, forced refreshes included. The endpoint's
        // budget is shared with Claude Code's own /usage; polling every 60s ran it dry after ~5 requests
        // and froze the widget in 5-minute 429 cooldowns. CodexBar's fastest cadence is also 2 minutes.
        internal static readonly TimeSpan OAuthResultReuseWindow = TimeSpan.FromMinutes(2);
        private static readonly TimeSpan RateLimitBaseCooldown = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan RateLimitMaxCooldown = TimeSpan.FromMinutes(30);
        private static readonly TimeSpan WebFallbackRetryDelay = TimeSpan.FromMinutes(15);
        private const int MaxOrganizationFallbackAttempts = 4;
        private static readonly TimeSpan OrganizationFallbackBudget = TimeSpan.FromSeconds(5);
        // How long to leave an expired CLI token for a running Claude Code to refresh before refreshing it here.
        private static readonly TimeSpan CliRefreshDeferral = TimeSpan.FromMinutes(30);

        private static string RateLimitStatePath => Path.Combine(AppStorage.AppDataDirectory, "claude-oauth-rate-limit.txt");

        public ProviderId Id => ProviderId.Claude;
        public string DisplayName => "Claude Code";
        public string SessionLabel => "Session";
        public string WeeklyLabel => "Weekly";
        public BillingKind Billing => BillingKind.Subscription;

        public async Task<ProviderFetchResult> FetchUsageAsync(CancellationToken ct = default)
        {
            if (ShouldForceLoginFlow())
            {
                var freshLogin = await ClaudeOAuth.GetValidTokensAsync(ct).ConfigureAwait(false);
                if (freshLogin != null && ClaudeOAuth.WasStoreWrittenAfter(ProcessStartedAt))
                    return await FetchWithOAuthTokenAsync(freshLogin, ct).ConfigureAwait(false);

                throw new ProviderException(ProviderErrorKind.AuthRequired, "Login with Claude required.");
            }

            if (ShouldPreferWebUsage() && await TryFetchWebUsageAsync(ct).ConfigureAwait(false) is { } preferredWeb)
                return preferredWeb;

            // An explicit "Login with Claude" wins over CLI/cookies, so the widget shows the
            // account you logged into (cookie-free, survives Chrome App-Bound Encryption).
            var oauth = await ClaudeOAuth.GetValidTokensAsync(ct).ConfigureAwait(false);
            if (oauth != null)
                return await FetchWithOAuthTokenAsync(oauth, ct).ConfigureAwait(false);

            Credentials creds;
            try
            {
                creds = LoadCredentials();
            }
            catch (ProviderException pe) when (pe.Kind is ProviderErrorKind.NotInstalled or ProviderErrorKind.NotRunning or ProviderErrorKind.AuthRequired)
            {
                // No CLI and no explicit login — fall back to claude.ai cookies (Edge/Firefox/Brave).
                if (await TryFetchWebUsageAsync(ct).ConfigureAwait(false) is { } webOnlyResult)
                    return webOnlyResult;

                // Nothing readable — prompt the one-click login (works on any browser, no CLI).
                throw new ProviderException(ProviderErrorKind.AuthRequired, "Login with Claude required.");
            }

            await OAuthRequestGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (await TryReuseOrRateLimitedAsync(creds.AccessToken, ct).ConfigureAwait(false) is { } early)
                    return early;

                // An expired token can only answer 401, so skip the request and go straight to the refresh decision.
                if (IsExpired(creds, DateTimeOffset.Now))
                    return await FetchAfterCliTokenExpiredAsync(creds, ct).ConfigureAwait(false);

                using var response = await SendUsageRequestAsync(creds.AccessToken, ct).ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.Unauthorized)
                    return await FetchAfterCliTokenExpiredAsync(creds, ct).ConfigureAwait(false);

                return await HandleUsageResponseAsync(response, creds, ct).ConfigureAwait(false);
            }
            finally
            {
                OAuthRequestGate.Release();
            }
        }

        private static async Task<ProviderFetchResult> FetchWithOAuthTokenAsync(Services.ClaudeTokens oauth, CancellationToken ct)
        {
            var creds = new Credentials(oauth.AccessToken, oauth.SubscriptionType, oauth.RateLimitTier);
            await OAuthRequestGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (await TryReuseOrRateLimitedAsync(oauth.AccessToken, ct).ConfigureAwait(false) is { } early)
                    return early;

                using var resp = await SendUsageRequestAsync(oauth.AccessToken, ct).ConfigureAwait(false);
                if (resp.StatusCode == HttpStatusCode.Unauthorized)
                {
                    Services.ClaudeOAuth.Logout(); // token dead and refresh already failed upstream
                    throw new ProviderException(ProviderErrorKind.AuthRequired, "Login with Claude required.");
                }
                return await HandleUsageResponseAsync(resp, creds, ct).ConfigureAwait(false);
            }
            finally
            {
                OAuthRequestGate.Release();
            }
        }

        /// <summary>
        /// The CLI token expired or answered 401. Claude Code owns that grant: refreshing it here rotates
        /// the refresh token under a running Claude Code, which can sign it out. So while Claude Code runs,
        /// wait for it to refresh (the credentials file is re-read every fetch) and keep the last values;
        /// refresh here only when Claude Code isn't running or hasn't refreshed for a long while.
        /// </summary>
        private static async Task<ProviderFetchResult> FetchAfterCliTokenExpiredAsync(Credentials creds, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(creds.RefreshToken))
                throw new ProviderException(ProviderErrorKind.AuthRequired, "Claude OAuth token expired. Run `claude` to re-authenticate.");

            if (ShouldDeferCliRefresh(creds.AccessToken, IsClaudeCodeRunning(), DateTimeOffset.Now))
                throw new ProviderException(ProviderErrorKind.Other, "Waiting for Claude Code to refresh its sign-in.");

            var refreshed = await TryRefreshCredentialsAsync(creds, ct).ConfigureAwait(false);
            if (refreshed == null)
                throw new ProviderException(ProviderErrorKind.AuthRequired, "Claude OAuth token expired. Run `claude` to re-authenticate.");

            lock (RateLimitLock)
                _deferredCliRefresh = null;
            using var retry = await SendUsageRequestAsync(refreshed.AccessToken, ct).ConfigureAwait(false);
            return await HandleUsageResponseAsync(retry, refreshed, ct).ConfigureAwait(false);
        }

        internal static bool ShouldDeferCliRefresh(string accessToken, bool claudeCodeRunning, DateTimeOffset now)
        {
            lock (RateLimitLock)
            {
                if (!claudeCodeRunning)
                    return false;

                if (_deferredCliRefresh is not { } deferred || !string.Equals(deferred.AccessToken, accessToken, StringComparison.Ordinal))
                {
                    _deferredCliRefresh = (accessToken, now);
                    Diagnostics.Log.Information("[claude] CLI token expired; waiting for Claude Code to refresh it.");
                    return true;
                }

                return now - deferred.Since < CliRefreshDeferral;
            }
        }

        private static bool IsExpired(Credentials creds, DateTimeOffset now)
            => creds.CredentialsPath != null
               && creds.ExpiresAtMs is { } expiresAtMs
               && now.ToUnixTimeMilliseconds() >= expiresAtMs;

        private static bool IsClaudeCodeRunning()
        {
            System.Diagnostics.Process[] processes = Array.Empty<System.Diagnostics.Process>();
            try
            {
                processes = System.Diagnostics.Process.GetProcessesByName("claude");
                return processes.Length > 0;
            }
            catch
            {
                return false;
            }
            finally
            {
                foreach (var process in processes)
                    process.Dispose();
            }
        }

        private static async Task<ProviderFetchResult?> TryReuseOrRateLimitedAsync(string accessToken, CancellationToken ct)
        {
            if (RecentOAuthResult(accessToken, DateTimeOffset.Now) is { } recent)
                return recent;

            if (OAuthRateLimitedUntil(accessToken) is not { } until)
                return null;

            if (await TryFetchWebUsageAsync(ct, rateLimitFallback: true).ConfigureAwait(false) is { } webResult)
                return webResult;

            throw new ProviderException(ProviderErrorKind.RateLimited, $"Claude API rate limited. Retrying at {until.ToLocalTime():HH:mm}.");
        }

        internal static ProviderFetchResult? RecentOAuthResult(string accessToken, DateTimeOffset now)
        {
            lock (RateLimitLock)
            {
                return _lastOAuthResult is { } last
                    && string.Equals(last.AccessToken, accessToken, StringComparison.Ordinal)
                    && now - last.At < OAuthResultReuseWindow
                    ? last.Result
                    : null;
            }
        }

        internal static void RememberOAuthResult(string accessToken, ProviderFetchResult result, DateTimeOffset at)
        {
            lock (RateLimitLock)
                _lastOAuthResult = (at, accessToken, result);
        }

        private static async Task<HttpResponseMessage> SendUsageRequestAsync(string accessToken, CancellationToken ct)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, UsageUrl);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.TryAddWithoutValidation("anthropic-beta", "oauth-2025-04-20");
            request.Headers.TryAddWithoutValidation("User-Agent", UsageUserAgent);
            var response = await Http.SendAsync(request, ct).ConfigureAwait(false);
            Diagnostics.Log.Debug($"[claude] usage API HTTP {(int)response.StatusCode}");
            return response;
        }

        private static async Task<ProviderFetchResult> HandleUsageResponseAsync(HttpResponseMessage response, Credentials creds, CancellationToken ct)
        {
            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
            {
                var retryAfter = ParseRetryAfter(response);
                var until = RecordOAuthRateLimit(creds.AccessToken, retryAfter, DateTimeOffset.Now);
                Diagnostics.Log.Warning(
                    $"[claude] usage API HTTP {(int)response.StatusCode}; Retry-After={response.Headers.RetryAfter?.ToString() ?? "none"}; " +
                    $"cooling down until {until.ToLocalTime():HH:mm:ss}.");
                if (await TryFetchWebUsageAsync(ct, rateLimitFallback: true).ConfigureAwait(false) is { } webResult)
                    return webResult;

                throw new ProviderException(ProviderErrorKind.RateLimited,
                    $"Claude API rate limited ({(int)response.StatusCode}). Retrying at {until.ToLocalTime():HH:mm}.");
            }
            if (!response.IsSuccessStatusCode)
                throw new ProviderException(ProviderErrorKind.Other, $"Claude API returned {(int)response.StatusCode}");

            using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            ClearOAuthRateLimit();

            var result = BuildResult(doc.RootElement, creds);
            RememberOAuthResult(creds.AccessToken, result, DateTimeOffset.Now);
            return result;
        }

        private static ProviderFetchResult BuildResult(JsonElement json, Credentials creds, DateTimeOffset? now = null)
        {
            var effectiveNow = now ?? DateTimeOffset.UtcNow;
            var sessionWindow = ParseWindow(json, 300, "five_hour", "fiveHour");
            var secondary = ParseWindow(json, 10080, "seven_day", "sevenDay");
            var modelSpecific =
                ParseWindow(json, 10080, "seven_day_opus", "sevenDayOpus") is { } opus
                    ? WithLabel(opus, "Opus")
                    : ParseWindow(json, 10080, "seven_day_sonnet", "sevenDaySonnet") is { } sonnet
                        ? WithLabel(sonnet, "Sonnet")
                        : null;
            var fableWeekly = ParseScopedWeeklyLimit(json, "Fable");
            var duet = ParseDuetCredit(json, effectiveNow);

            bool hasExtra = TryParseExtraUsage(json, out var cost, out var additional);
            string plan = ResolvePlan(creds.SubscriptionType, creds.RateLimitTier);

            // Claude Enterprise (and other org-billed plans) expose no session/weekly rate windows —
            // only an `extra_usage` spend cap. Promote that cap to the primary bar so it's a first-class,
            // widget-toggleable meter ("Spend limit") instead of a plain text line with no add option.
            // Mirrors CodexBar's `oauthSpendLimitWindow` / `treatAsSpendLimit`. See github issue #12.
            bool treatAsSpendLimit = sessionWindow == null && secondary == null && hasExtra;
            bool isSpendLimit = treatAsSpendLimit || string.Equals(plan, "Enterprise", StringComparison.OrdinalIgnoreCase);

            bool hasSpendLimitWindow = treatAsSpendLimit && cost is { Limit: > 0 };
            RateWindow primary;
            if (hasSpendLimitWindow && cost is { } spend)
                primary = BuildSpendLimitWindow(spend);
            else
                primary = sessionWindow ?? new RateWindow(0);

            var usage = new UsageSnapshot(primary)
            {
                HasPrimaryWindow = sessionWindow != null || hasSpendLimitWindow,
            };
            usage.Secondary = secondary;
            usage.ModelSpecific = modelSpecific;
            usage.ResetCredits = ParseResetGrants(json);

            if (fableWeekly is { } fable)
                usage.ExtraRateWindows.Add(new NamedRateWindow("claude-fable", "Fable", fable));
            if (duet?.Window is { } duetWindow)
                usage.ExtraRateWindows.Add(new NamedRateWindow("claude-duet", "Duet", duetWindow));
            AddExtraWindow(usage, json, "claude-oauth-apps", "OAuth apps", "seven_day_oauth_apps", "seven_day_claude_oauth_apps", "oauth_apps", "oauth", "sevenDayOauthApps");
            AddExtraWindow(usage, json, "claude-design", "Claude Design", "seven_day_design", "seven_day_claude_design", "claude_design", "design", "seven_day_omelette", "omelette", "sevenDayDesign");
            AddExtraWindow(usage, json, "claude-routines", "Daily Routines", "seven_day_routines", "seven_day_claude_routines", "claude_routines", "routines", "routine", "seven_day_cowork", "cowork", "sevenDayRoutines");

            if (hasExtra && cost != null)
            {
                // CodexBar wording: spend-limit plans read "Spend limit", others "Monthly cap".
                usage.Cost = RelabelCostPeriod(cost, isSpendLimit ? "Spend limit" : "Monthly cap");
                usage.AdditionalUsage = additional;
            }
            else if (duet?.Cost is { } duetCost)
            {
                usage.Cost = duetCost;
            }

            usage.LoginMethod = plan;
            return new ProviderFetchResult(usage, "oauth");
        }

        private static ResetCreditsSnapshot? ParseResetGrants(JsonElement root)
        {
            if (!root.TryGetProperty("cedar_ember", out var block) || block.ValueKind != JsonValueKind.Object)
                return null;

            var grants = new List<ResetCreditGrant>();
            if (block.TryGetProperty("eligible", out var eligible) && eligible.ValueKind == JsonValueKind.True &&
                block.TryGetProperty("grants", out var grantArray) && grantArray.ValueKind == JsonValueKind.Array)
            {
                var now = DateTimeOffset.UtcNow;
                foreach (var grant in grantArray.EnumerateArray())
                {
                    if (grant.ValueKind != JsonValueKind.Object || Num(grant, "resets_left") is not double resetsLeft
                        || resetsLeft < 1 || resetsLeft > 100)
                        continue;
                    int count = (int)resetsLeft;

                    DateTimeOffset? expiresAt = ParseDateTimeOffset(grant, "ends_at");
                    if (expiresAt is { } expiry && expiry <= now) continue;
                    DateTimeOffset? grantedAt = ParseDateTimeOffset(grant, "starts_at");
                    // A grant can contain multiple resets. Keep one item per remaining reset for detail views.
                    for (int i = 0; i < count; i++)
                        grants.Add(new ResetCreditGrant("available", grantedAt, expiresAt));
                }
            }

            return new ResetCreditsSnapshot(grants.Count, grants);
        }

        private static DateTimeOffset? ParseDateTimeOffset(JsonElement parent, params string[] names)
        {
            foreach (var name in names)
            {
                if (parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
                    DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
                    return parsed;
            }

            return null;
        }

        private static CostSnapshot RelabelCostPeriod(CostSnapshot cost, string period)
        {
            var relabeled = new CostSnapshot(cost.Amount, cost.Currency, period);
            if (cost.Limit is { } limit) relabeled.WithLimit(limit);
            if (cost.ResetsAt is { } resetsAt) relabeled.WithResetsAt(resetsAt);
            return relabeled;
        }

        /// <summary>
        /// Builds the Enterprise "Spend limit" primary bar from the extra-usage cost: percent = used/limit.
        /// The dollar detail ($9.27 / $100.00) still renders below via <see cref="UsageSnapshot.Cost"/>.
        /// </summary>
        private static RateWindow BuildSpendLimitWindow(CostSnapshot spend)
        {
            double pct = spend.Limit is { } lim && lim > 0
                ? Math.Clamp(spend.Amount / lim * 100, 0, 100)
                : 0;
            return new RateWindow(pct, label: "Spend limit") { ShowCostValue = true };
        }

        private static RateWindow WithLabel(RateWindow window, string label)
            => new(window.UsedPercent, window.WindowMinutes, window.ResetAt, window.ResetDescription, label)
            {
                IsIncluded = window.IsIncluded,
            };

        internal static ProviderFetchResult BuildResultForTesting(JsonElement json, Credentials creds, DateTimeOffset? now = null)
            => BuildResult(json, creds, now);

        private static string ResolvePlan(string? subscriptionType, string? rateLimitTier)
        {
            var subWords = NormalizedWords(subscriptionType);
            if (subWords.Count > 0)
            {
                if (subWords.Contains("max")) return "Max";
                if (subWords.Contains("pro")) return "Pro";
                if (subWords.Contains("team")) return "Team";
                if (subWords.Contains("enterprise")) return "Enterprise";
                if (subWords.Contains("ultra")) return "Ultra";
            }

            var tier = Normalized(rateLimitTier);
            if (tier.Contains("max")) return "Max";
            if (tier.Contains("pro")) return "Pro";
            if (tier.Contains("team")) return "Team";
            if (tier.Contains("enterprise")) return "Enterprise";

            return string.Empty;
        }

        private static string Normalized(string? text) =>
            (text ?? string.Empty).Trim().ToLowerInvariant();

        private static HashSet<string> NormalizedWords(string? text)
        {
            var result = new HashSet<string>();
            if (string.IsNullOrWhiteSpace(text)) return result;
            foreach (var word in Normalized(text).Split(WordSeps, StringSplitOptions.RemoveEmptyEntries))
                result.Add(word);
            return result;
        }

        private static readonly char[] WordSeps = " -_.".ToCharArray();

        private static void AddExtraWindow(UsageSnapshot usage, JsonElement root, string id, string title, params string[] names)
        {
            if (ParseWindow(root, 10080, names) is { } window)
                usage.ExtraRateWindows.Add(new NamedRateWindow(id, title, window));
        }

        private static RateWindow? ParseWindow(JsonElement root, int windowMinutes, params string[] names)
        {
            if (!TryGetFirstProperty(root, out var w, names) || w.ValueKind != JsonValueKind.Object) return null;
            if (!w.TryGetProperty("utilization", out var ut) || ut.ValueKind != JsonValueKind.Number) return null;

            double util = ut.GetDouble();

            DateTimeOffset? resetAt = null;
            string? resetDesc = null;
            if (w.TryGetProperty("resets_at", out var ra) && ra.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(ra.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt))
            {
                resetAt = dt;
                resetDesc = CodexProvider.FormatResetCountdown(dt);
            }

            return new RateWindow(util, windowMinutes, resetAt, resetDesc);
        }

        /// <summary>
        /// A model-scoped weekly limit from the <c>limits</c> array — a <c>kind: "weekly_scoped"</c> row
        /// whose <c>scope.model.display_name</c> names the model (e.g. "Fable"). Anthropic moved the
        /// per-model weekly windows off the legacy top-level <c>seven_day_&lt;model&gt;</c> keys (which now
        /// return null) into this array, so the Fable bucket is read by display name. <c>percent</c> is
        /// 0–100. Ported from openusage ClaudeUsageMapper.appendScopedWeeklyLimit (#814).
        /// </summary>
        private static RateWindow? ParseScopedWeeklyLimit(JsonElement root, string modelDisplayName)
        {
            if (!TryGetFirstProperty(root, out var limits, "limits") || limits.ValueKind != JsonValueKind.Array)
                return null;

            foreach (var entry in limits.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object) continue;
                if (!string.Equals(Str(entry, "kind"), "weekly_scoped", StringComparison.Ordinal)) continue;
                if (!entry.TryGetProperty("scope", out var scope) || scope.ValueKind != JsonValueKind.Object) continue;
                if (!scope.TryGetProperty("model", out var model) || model.ValueKind != JsonValueKind.Object) continue;
                if (!string.Equals(Str(model, "display_name"), modelDisplayName, StringComparison.OrdinalIgnoreCase)) continue;
                if (Num(entry, "percent") is not { } percent) continue;

                DateTimeOffset? resetAt = null;
                string? resetDesc = null;
                if (entry.TryGetProperty("resets_at", out var ra) && ra.ValueKind == JsonValueKind.String &&
                    DateTimeOffset.TryParse(ra.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt))
                {
                    resetAt = dt;
                    resetDesc = CodexProvider.FormatResetCountdown(dt);
                }

                return new RateWindow(percent, 10080, resetAt, resetDesc);
            }

            return null;
        }

        private sealed record DuetCreditResult(RateWindow? Window, CostSnapshot? Cost);

        private static DuetCreditResult? ParseDuetCredit(JsonElement root, DateTimeOffset now)
        {
            if (!TryGetFirstProperty(root, out var block, "maple_sundial", "mapleSundial") || block.ValueKind != JsonValueKind.Object)
                return null;

            if (Bool(block, "is_enabled", "isEnabled", "eligible", "active") == false)
                return null;

            var resetsAt = ParseDateTimeOffset(block, "resets_at", "resetsAt", "reset_at", "resetAt");
            var expiresAt = ParseDateTimeOffset(block, "expires_at", "expiresAt", "ends_at", "endsAt", "promotion_ends_at", "promotionEndsAt");
            DateTimeOffset? effectiveDeadline = (resetsAt, expiresAt) switch
            {
                ({ } r, { } e) => r < e ? r : e,
                ({ } r, null) => r,
                (null, { } e) => e,
                _ => null,
            };

            if (effectiveDeadline is { } deadline && deadline <= now)
                return null;

            var currency = Str(block, "currency") ?? "USD";
            var utilization = Num(block, "utilization", "percent", "used_percent", "usedPercent");

            var used = ReadMoneyValue(block,
                centsKeys: new[] { "used_credits", "usedCredits", "spent_credits", "spentCredits", "used_cents", "usedCents" },
                unitKeys: new[] { "used_usd", "usedUsd", "spent_usd", "spentUsd", "used", "spent" });
            var remaining = ReadMoneyValue(block,
                centsKeys: new[] { "remaining_credits", "remainingCredits", "balance_credits", "balanceCredits", "remaining_cents", "remainingCents" },
                unitKeys: new[] { "remaining_usd", "remainingUsd", "balance_usd", "balanceUsd", "remaining", "balance" });
            var limit = ReadMoneyValue(block,
                centsKeys: new[] { "weekly_limit", "weeklyLimit", "monthly_limit", "monthlyLimit", "limit_credits", "limitCredits", "total_credits", "totalCredits", "limit_cents", "limitCents" },
                unitKeys: new[] { "limit_usd", "limitUsd", "allowance_usd", "allowanceUsd", "limit", "allowance", "total" });

            double? usedPercent = utilization;
            if (usedPercent is null && limit is > 0)
            {
                if (used is { } u)
                    usedPercent = u / limit.Value * 100.0;
                else if (remaining is { } r)
                    usedPercent = (limit.Value - r) / limit.Value * 100.0;
            }

            RateWindow? window = null;
            if (usedPercent is { } pct)
            {
                string? resetDesc = effectiveDeadline is { } target ? CodexProvider.FormatResetCountdown(target) : null;
                window = new RateWindow(pct, 10080, effectiveDeadline, resetDesc, "Duet");
            }

            CostSnapshot? cost = null;
            if (limit is > 0 && (used is not null || remaining is not null || usedPercent is not null))
            {
                double spentAmount = used ?? (remaining is { } rem ? Math.Max(0, limit.Value - rem) : Math.Clamp(usedPercent!.Value / 100.0, 0, 1) * limit.Value);
                cost = new CostSnapshot(spentAmount, currency, "Duet").WithLimit(limit.Value);
                if (effectiveDeadline is { } dl)
                    cost.WithResetsAt(dl);
            }
            else if (remaining is { } remOnly)
            {
                cost = new CostSnapshot(remOnly, currency, "Duet left");
                if (effectiveDeadline is { } dl)
                    cost.WithResetsAt(dl);
            }

            if (window is null && cost is null)
                return null;

            return new DuetCreditResult(window, cost);
        }

        private static double? ReadMoneyValue(JsonElement obj, string[] centsKeys, string[] unitKeys)
        {
            if (Num(obj, centsKeys) is { } cents)
                return cents / 100.0;
            return Num(obj, unitKeys);
        }

        private static bool TryGetFirstProperty(JsonElement root, out JsonElement value, params string[] names)
        {
            foreach (var name in names)
            {
                if (root.TryGetProperty(name, out value) && value.ValueKind != JsonValueKind.Null)
                    return true;
            }

            value = default;
            return false;
        }

        private static bool TryParseExtraUsage(JsonElement root, out CostSnapshot? cost, out AdditionalUsageSnapshot? additional)
        {
            cost = null;
            additional = null;
            if (!TryGetFirstProperty(root, out var extra, "extra_usage", "extraUsage") || extra.ValueKind != JsonValueKind.Object)
                return false;

            var enabled = Bool(extra, "is_enabled", "isEnabled") ?? false;
            var usedCredits = Num(extra, "used_credits", "usedCredits");
            var limitCredits = Num(extra, "monthly_limit", "monthlyLimit", "monthly_credit_limit", "monthlyCreditLimit");
            var currency = Str(extra, "currency") ?? "USD";

            if (!enabled && usedCredits is null && limitCredits is null)
                return false;

            var used = (usedCredits ?? 0) / 100.0;
            var limit = limitCredits is { } lim ? lim / 100.0 : (double?)null;
            cost = new CostSnapshot(used, currency, "Monthly");
            if (limit is { } limitValue) cost.WithLimit(limitValue);
            additional = new AdditionalUsageSnapshot
            {
                Enabled = enabled,
                SpentUsd = used,
                BudgetUsd = limit,
            };
            return true;
        }

        private static double? Num(JsonElement obj, params string[] keys)
        {
            foreach (var key in keys)
            {
                if (obj.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number))
                    return number;
            }

            return null;
        }

        private static string? Str(JsonElement obj, params string[] keys)
        {
            foreach (var key in keys)
            {
                if (obj.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String)
                    return value.GetString();
            }

            return null;
        }

        private static bool? Bool(JsonElement obj, params string[] keys)
        {
            foreach (var key in keys)
            {
                if (obj.TryGetProperty(key, out var value))
                {
                    if (value.ValueKind == JsonValueKind.True) return true;
                    if (value.ValueKind == JsonValueKind.False) return false;
                }
            }

            return null;
        }

        /// <summary>
        /// When the OAuth usage endpoint is cooling down for this token, returns the time it may be asked again.
        /// The limit is tracked per token (as CodexBar does): a token Claude Code just rotated gets a fresh budget.
        /// </summary>
        internal static DateTimeOffset? OAuthRateLimitedUntil(string accessToken)
        {
            lock (RateLimitLock)
            {
                LoadPersistedRateLimit();
                if (_oauthRateLimitedUntil is not { } until)
                    return null;
                if (DateTimeOffset.Now >= until)
                {
                    _oauthRateLimitedUntil = null;
                    _oauthRateLimitedTokenHash = null;
                    PersistRateLimit();
                    return null;
                }

                return _oauthRateLimitedTokenHash is null || _oauthRateLimitedTokenHash == TokenHash(accessToken)
                    ? until
                    : null;
            }
        }

        internal static bool IsOAuthRateLimited(string accessToken) => OAuthRateLimitedUntil(accessToken) is not null;

        /// <summary>
        /// Starts (or extends) the cooldown after a 429. Retry-After wins when present; otherwise the wait
        /// doubles with each consecutive 429 (5, 10, 20, 30 min) so a still-limited endpoint isn't re-hit
        /// every 5 minutes. An existing later deadline is never shortened.
        /// </summary>
        internal static DateTimeOffset RecordOAuthRateLimit(string accessToken, DateTimeOffset? retryAfter, DateTimeOffset now)
        {
            lock (RateLimitLock)
            {
                LoadPersistedRateLimit();
                _oauthRateLimitStreak++;
                var candidate = retryAfter is { } ra && ra > now ? ra : now + RateLimitCooldown(_oauthRateLimitStreak);
                var hash = TokenHash(accessToken);
                if (_oauthRateLimitedUntil is { } existing && existing > candidate
                    && (_oauthRateLimitedTokenHash is null || _oauthRateLimitedTokenHash == hash))
                {
                    candidate = existing;
                }

                _oauthRateLimitedUntil = candidate;
                _oauthRateLimitedTokenHash = hash;
                PersistRateLimit();
                return candidate;
            }
        }

        internal static TimeSpan RateLimitCooldown(int consecutiveRateLimits)
        {
            var factor = Math.Pow(2, Math.Clamp(consecutiveRateLimits - 1, 0, 10));
            var cooldown = TimeSpan.FromTicks((long)(RateLimitBaseCooldown.Ticks * factor));
            return cooldown < RateLimitMaxCooldown ? cooldown : RateLimitMaxCooldown;
        }

        internal static void RecordOAuthRateLimitUntil(DateTimeOffset until, string? accessToken = null)
        {
            lock (RateLimitLock)
            {
                _oauthRateLimitLoaded = true;
                _oauthRateLimitedUntil = until;
                _oauthRateLimitedTokenHash = accessToken is null ? null : TokenHash(accessToken);
                PersistRateLimit();
            }
        }

        private static void ClearOAuthRateLimit()
        {
            lock (RateLimitLock)
            {
                _oauthRateLimitLoaded = true;
                _oauthRateLimitStreak = 0;
                _webFallbackBlockedUntil = default;
                if (_oauthRateLimitedUntil is null)
                    return;
                _oauthRateLimitedUntil = null;
                _oauthRateLimitedTokenHash = null;
                PersistRateLimit();
            }
        }

        internal static void ForgetInMemoryRateLimitForTesting()
        {
            lock (RateLimitLock)
            {
                _oauthRateLimitedUntil = null;
                _oauthRateLimitedTokenHash = null;
                _oauthRateLimitLoaded = false;
                _oauthRateLimitStreak = 0;
                _webFallbackBlockedUntil = default;
                _deferredCliRefresh = null;
                _lastOAuthResult = null;
            }
        }

        // Keyed by User-Agent too: the endpoint limits each User-Agent separately (see UsageUserAgent), so a
        // cooldown saved under an older value must not block requests sent with the current one.
        private static string TokenHash(string accessToken)
            => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(UsageUserAgent + "\n" + accessToken)))[..16];

        // File format: "<until, round-trip>|<token hash>"; older builds wrote just the timestamp.
        private static void LoadPersistedRateLimit()
        {
            if (_oauthRateLimitLoaded)
                return;
            _oauthRateLimitLoaded = true;
            try
            {
                if (!File.Exists(RateLimitStatePath))
                    return;

                var parts = File.ReadAllText(RateLimitStatePath).Trim().Split('|', 2);
                if (DateTimeOffset.TryParse(parts[0], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var until))
                {
                    _oauthRateLimitedUntil = until;
                    _oauthRateLimitedTokenHash = parts.Length == 2 && parts[1].Length > 0 ? parts[1] : null;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static void PersistRateLimit()
        {
            try
            {
                if (_oauthRateLimitedUntil is { } until)
                {
                    Directory.CreateDirectory(AppStorage.AppDataDirectory);
                    File.WriteAllText(RateLimitStatePath, until.ToString("O", CultureInfo.InvariantCulture) + "|" + _oauthRateLimitedTokenHash);
                }
                else if (File.Exists(RateLimitStatePath))
                {
                    File.Delete(RateLimitStatePath);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        internal static DateTimeOffset? ParseRetryAfter(HttpResponseMessage response)
        {
            if (response.Headers.RetryAfter is { } retryAfter)
            {
                if (retryAfter.Date is { } date)
                    return date;
                if (retryAfter.Delta is { } delta)
                    return DateTimeOffset.Now.Add(delta);
            }

            return null;
        }

        private static async Task<ProviderFetchResult?> TryFetchWebUsageAsync(CancellationToken ct, bool rateLimitFallback = false)
        {
            // As a rate-limit fallback, a failed cookie read (expired cookies, locked browser DB) is not
            // retried on every cache expiry: each attempt scans every browser profile for several seconds.
            if (rateLimitFallback)
            {
                lock (RateLimitLock)
                {
                    if (DateTimeOffset.Now < _webFallbackBlockedUntil)
                        return null;
                }
            }

            try
            {
                var cookie = ResolveClaudeWebCookie();
                return await FetchWebUsageAsync(cookie, Http, () => DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (rateLimitFallback)
                {
                    DateTimeOffset retryAt;
                    lock (RateLimitLock)
                    {
                        retryAt = DateTimeOffset.Now + WebFallbackRetryDelay;
                        if (_oauthRateLimitedUntil is { } until && until > retryAt)
                            retryAt = until;
                        _webFallbackBlockedUntil = retryAt;
                    }
                    Diagnostics.Log.Warning($"Claude OAuth usage was rate limited and the web usage fallback was unavailable ({ex.Message}); not retrying it before {retryAt.ToLocalTime():HH:mm}.");
                }
                else
                {
                    Diagnostics.Log.Warning(ex, "Claude web usage was unavailable.");
                }
                return null;
            }
        }

        internal static Task<ProviderFetchResult?> FetchWebUsageForTestingAsync(
            string cookie,
            HttpClient httpClient,
            Func<DateTimeOffset>? utcNow = null,
            CancellationToken ct = default,
            TimeSpan? fallbackBudget = null)
            => FetchWebUsageAsync(cookie, httpClient, utcNow ?? (() => DateTimeOffset.UtcNow), ct, fallbackBudget ?? OrganizationFallbackBudget);

        private static async Task<ProviderFetchResult?> FetchWebUsageAsync(
            string cookie,
            HttpClient httpClient,
            Func<DateTimeOffset> getNow,
            CancellationToken ct,
            TimeSpan? fallbackBudgetOverride = null)
        {
            var headers = BuildWebHeaders(cookie);
            var lastActiveOrg = CookieValue(cookie, "lastActiveOrg");
            var fallbackBudget = fallbackBudgetOverride ?? OrganizationFallbackBudget;

            using var accountDoc = await TryGetWebJson(httpClient, $"{WebApiBaseUrl}/account", headers, ct, ct).ConfigureAwait(false);
            string? email = null;
            List<WebOrganizationCandidate> candidates;

            if (accountDoc != null)
            {
                var account = accountDoc.RootElement;
                email = Str(account, "email_address", "email");
                candidates = lastActiveOrg != null
                    ? new List<WebOrganizationCandidate> { ResolveCandidateForOrgId(account, lastActiveOrg) }
                    : FindOrganizationCandidates(account);
            }
            else
            {
                candidates = lastActiveOrg != null
                    ? new List<WebOrganizationCandidate> { new(lastActiveOrg, null) }
                    : new List<WebOrganizationCandidate>();
            }

            if (candidates.Count == 0)
            {
                using var orgsDoc = await GetWebJson(httpClient, $"{WebApiBaseUrl}/organizations", headers, "Claude web organizations", ct).ConfigureAwait(false);
                if (orgsDoc.RootElement.ValueKind == JsonValueKind.Array)
                    candidates = PickOrganizationCandidates(orgsDoc.RootElement.EnumerateArray());
            }

            if (candidates.Count == 0)
                throw new ProviderException(ProviderErrorKind.Parse, "Claude web API did not return an organization id.");

            ProviderFetchResult? firstResult = null;
            CancellationTokenSource? fallbackCts = null;
            int fallbackAttempts = 0;

            try
            {
                for (int i = 0; i < candidates.Count; i++)
                {
                    var candidate = candidates[i];
                    if (i > 0)
                    {
                        if (fallbackCts is null)
                        {
                            fallbackCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            if (fallbackBudget <= TimeSpan.Zero)
                                fallbackCts.Cancel();
                            else
                                fallbackCts.CancelAfter(fallbackBudget);
                        }

                        if (fallbackAttempts >= MaxOrganizationFallbackAttempts || fallbackCts.IsCancellationRequested)
                            break;
                        fallbackAttempts++;
                    }

                    var requestCt = fallbackCts?.Token ?? ct;
                    (ProviderFetchResult? Result, bool RateLimited) probe;
                    try
                    {
                        probe = await TryFetchOrganizationUsageAsync(
                            httpClient,
                            candidate,
                            headers,
                            email,
                            getNow,
                            requestCt,
                            ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (fallbackCts is not null && !ct.IsCancellationRequested)
                    {
                        break;
                    }

                    var (result, rateLimited) = probe;
                    if (rateLimited)
                    {
                        if (firstResult != null)
                            return firstResult;
                        throw new ProviderException(ProviderErrorKind.RateLimited, "Claude web usage rate limited (429).");
                    }

                    if (result == null)
                        continue;

                    if (HasAnyWebUsage(result.Usage))
                        return result;

                    firstResult ??= result;
                }
            }
            finally
            {
                fallbackCts?.Dispose();
            }

            return firstResult;
        }

        private static async Task<(ProviderFetchResult? Result, bool RateLimited)> TryFetchOrganizationUsageAsync(
            HttpClient httpClient,
            WebOrganizationCandidate candidate,
            Dictionary<string, string> headers,
            string? email,
            Func<DateTimeOffset> getNow,
            CancellationToken requestCt,
            CancellationToken outerCt)
        {
            var now = getNow();
            using var usageResponse = await SendWebGetResponseAsync(httpClient, $"{WebApiBaseUrl}/organizations/{candidate.Id}/usage", headers, requestCt).ConfigureAwait(false);
            if (usageResponse.StatusCode == HttpStatusCode.TooManyRequests)
                return (null, true);
            if (usageResponse.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new ProviderException(ProviderErrorKind.AuthRequired, "Claude web cookies expired.");
            if (!usageResponse.IsSuccessStatusCode)
                throw new ProviderException(ProviderErrorKind.Other, $"Claude web usage returned {(int)usageResponse.StatusCode}");

            var usageText = await usageResponse.Content.ReadAsStringAsync(requestCt).ConfigureAwait(false);
            using var usageDoc = JsonDocument.Parse(usageText);

            var result = BuildResult(usageDoc.RootElement, new Credentials(string.Empty, null, null), now);
            result.Usage.LoginMethod = !string.IsNullOrWhiteSpace(candidate.Plan) ? candidate.Plan : "Claude";
            result.Usage.Email = email;
            result.Usage.UsageDashboardUrl = "https://claude.ai/new#settings/usage";

            if (!requestCt.IsCancellationRequested)
            {
                using var extraDoc = await TryGetWebJson(
                    httpClient,
                    $"{WebApiBaseUrl}/organizations/{candidate.Id}/overage_spend_limit",
                    headers,
                    requestCt,
                    outerCt).ConfigureAwait(false);
                if (extraDoc != null && TryParseExtraUsage(extraDoc.RootElement, out var cost, out var additional))
                {
                    result.Usage.Cost = cost;
                    result.Usage.AdditionalUsage = additional;
                }
            }

            return (new ProviderFetchResult(result.Usage, "web", now), false);
        }

        internal static bool HasAnyWebUsage(UsageSnapshot usage)
            => usage.HasPrimaryWindow
               || usage.Secondary != null
               || usage.ModelSpecific != null
               || usage.Monthly != null
               || usage.ExtraRateWindows.Count > 0
               || usage.Cost != null
               || usage.AdditionalUsage != null
               || usage.ResetCredits is { AvailableCount: > 0 };

        private static string ResolveClaudeWebCookie()
        {
            var sessionKey = Environment.GetEnvironmentVariable("CLAUDE_AI_SESSION_KEY") ?? Environment.GetEnvironmentVariable("CLAUDE_WEB_SESSION_KEY");
            if (!string.IsNullOrWhiteSpace(sessionKey))
            {
                var value = sessionKey.Trim();
                if (!value.StartsWith("sessionKey=", StringComparison.OrdinalIgnoreCase))
                    value = "sessionKey=" + value;
                return value;
            }

            return CookieHelper.Resolve(ProviderId.Claude, "claude.ai", "claude.com", "console.anthropic.com", "anthropic.com");
        }

        private static bool ShouldPreferWebUsage()
        {
            var value = Environment.GetEnvironmentVariable(PreferWebEnvironmentVariable);
            return string.Equals(value, "1", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
        }

        private static bool ShouldForceLoginFlow()
        {
            var value = Environment.GetEnvironmentVariable(ForceLoginEnvironmentVariable);
            return string.Equals(value, "1", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
        }

        private static Dictionary<string, string> BuildWebHeaders(string cookie) => new()
        {
            ["Cookie"] = cookie,
            ["Accept"] = "application/json",
            ["Origin"] = "https://claude.ai",
            ["Referer"] = "https://claude.ai/settings/usage",
            ["User-Agent"] = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/144.0.0.0 Safari/537.36",
            ["anthropic-client-platform"] = "web_claude_ai",
        };

        internal sealed record WebOrganizationCandidate(string Id, string? Plan);

        internal static string? FindOrganizationId(JsonElement account)
            => FindOrganizationCandidates(account).FirstOrDefault()?.Id;

        internal static List<WebOrganizationCandidate> FindOrganizationCandidates(JsonElement account)
        {
            if (!account.TryGetProperty("memberships", out var memberships) || memberships.ValueKind != JsonValueKind.Array)
                return new List<WebOrganizationCandidate>();

            var pairs = new List<(JsonElement Org, JsonElement Membership)>();
            foreach (var membership in memberships.EnumerateArray())
            {
                if (membership.ValueKind != JsonValueKind.Object)
                    continue;
                var org = membership.TryGetProperty("organization", out var orgEl)
                    && orgEl.ValueKind == JsonValueKind.Object
                    && Str(orgEl, "uuid", "id") is not null
                        ? orgEl
                        : membership;
                pairs.Add((org, membership));
            }

            return PickOrganizationCandidates(pairs);
        }

        internal static WebOrganizationCandidate ResolveCandidateForOrgId(JsonElement account, string orgId)
        {
            if (account.TryGetProperty("memberships", out var memberships) && memberships.ValueKind == JsonValueKind.Array)
            {
                foreach (var membership in memberships.EnumerateArray())
                {
                    if (membership.ValueKind != JsonValueKind.Object)
                        continue;
                    var org = membership.TryGetProperty("organization", out var orgEl)
                        && orgEl.ValueKind == JsonValueKind.Object
                        && Str(orgEl, "uuid", "id") is not null
                            ? orgEl
                            : membership;
                    if (string.Equals(Str(org, "uuid", "id"), orgId, StringComparison.OrdinalIgnoreCase))
                        return new WebOrganizationCandidate(orgId, ResolveOrganizationPlan(org, membership));
                }
            }

            return new WebOrganizationCandidate(orgId, null);
        }

        /// <summary>
        /// The chat organization, else the first non-API-only one. An account with Console API access also
        /// belongs to an "api" organization, listed first, whose claude.ai /usage answers 403.
        /// </summary>
        internal static string? PickOrganizationId(IEnumerable<JsonElement> organizations)
            => PickOrganizationCandidates(organizations).FirstOrDefault()?.Id;

        internal static List<WebOrganizationCandidate> PickOrganizationCandidates(IEnumerable<JsonElement> organizations)
            => PickOrganizationCandidates(organizations.Select(org => (org, default(JsonElement))));

        private static List<WebOrganizationCandidate> PickOrganizationCandidates(IEnumerable<(JsonElement Org, JsonElement Membership)> entries)
        {
            var chatCandidates = new List<WebOrganizationCandidate>();
            var unknownCapCandidates = new List<WebOrganizationCandidate>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var (org, membership) in entries)
            {
                if (org.ValueKind != JsonValueKind.Object || Str(org, "uuid", "id") is not { } id)
                    continue;
                if (!seen.Add(id))
                    continue;

                var candidate = new WebOrganizationCandidate(id, ResolveOrganizationPlan(org, membership));
                if (TryGetCapabilities(org, membership, out var hasChat))
                {
                    if (hasChat)
                        chatCandidates.Add(candidate);
                }
                else
                {
                    unknownCapCandidates.Add(candidate);
                }
            }

            return chatCandidates.Count > 0 ? chatCandidates : unknownCapCandidates;
        }

        private static bool TryGetCapabilities(JsonElement org, JsonElement membership, out bool hasChat)
        {
            hasChat = false;
            JsonElement capabilities = default;
            bool found = (org.TryGetProperty("capabilities", out capabilities) && capabilities.ValueKind == JsonValueKind.Array)
                || (membership.ValueKind == JsonValueKind.Object
                    && membership.TryGetProperty("capabilities", out capabilities)
                    && capabilities.ValueKind == JsonValueKind.Array);

            if (!found)
                return false;

            foreach (var cap in capabilities.EnumerateArray())
            {
                if (cap.ValueKind == JsonValueKind.String && string.Equals(cap.GetString(), "chat", StringComparison.OrdinalIgnoreCase))
                {
                    hasChat = true;
                    break;
                }
            }

            return true;
        }

        private static string? ResolveOrganizationPlan(JsonElement org, JsonElement membership)
        {
            var sub = Str(org, "subscription_type", "subscriptionType", "plan_type", "planType", "billing_type", "billingType")
                ?? (membership.ValueKind == JsonValueKind.Object
                    ? Str(membership, "subscription_type", "subscriptionType", "plan_type", "planType", "billing_type", "billingType")
                    : null);
            var tier = Str(org, "rate_limit_tier", "rateLimitTier")
                ?? (membership.ValueKind == JsonValueKind.Object
                    ? Str(membership, "rate_limit_tier", "rateLimitTier")
                    : null);

            var plan = ResolvePlan(sub, tier);
            if (!string.IsNullOrWhiteSpace(plan))
                return plan;

            if (org.TryGetProperty("capabilities", out var caps) && caps.ValueKind == JsonValueKind.Array)
            {
                foreach (var cap in caps.EnumerateArray())
                {
                    if (cap.ValueKind != JsonValueKind.String)
                        continue;
                    var value = cap.GetString();
                    if (string.Equals(value, "raven", StringComparison.OrdinalIgnoreCase))
                        return "Team";
                    var capPlan = ResolvePlan(value, null);
                    if (!string.IsNullOrWhiteSpace(capPlan))
                        return capPlan;
                }
            }

            return null;
        }

        private static async Task<HttpResponseMessage> SendWebGetResponseAsync(HttpClient httpClient, string url, Dictionary<string, string> headers, CancellationToken ct)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            foreach (var header in headers)
                request.Headers.TryAddWithoutValidation(header.Key, header.Value);
            return await httpClient.SendAsync(request, ct).ConfigureAwait(false);
        }

        private static async Task<JsonDocument> GetWebJson(HttpClient httpClient, string url, Dictionary<string, string> headers, string label, CancellationToken ct)
        {
            using var response = await SendWebGetResponseAsync(httpClient, url, headers, ct).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new ProviderException(ProviderErrorKind.AuthRequired, "Claude web cookies expired.");
            if (!response.IsSuccessStatusCode)
                throw new ProviderException(ProviderErrorKind.Other, $"{label} returned {(int)response.StatusCode}");

            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return JsonDocument.Parse(text);
        }

        private static async Task<JsonDocument?> TryGetWebJson(HttpClient httpClient, string url, Dictionary<string, string> headers, CancellationToken ct, CancellationToken outerCt = default)
        {
            try { return await GetWebJson(httpClient, url, headers, "Claude web API", ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (outerCt.IsCancellationRequested) { throw; }
            catch { return null; }
        }

        private static string? CookieValue(string cookieHeader, string name)
        {
            foreach (var part in cookieHeader.Split(';'))
            {
                var pieces = part.Trim().Split('=', 2);
                if (pieces.Length == 2 && string.Equals(pieces[0].Trim(), name, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(pieces[1]))
                    return pieces[1].Trim();
            }

            return null;
        }

        private static async Task<Credentials?> TryRefreshCredentialsAsync(Credentials creds, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(creds.RefreshToken))
                return null;

            using var request = new HttpRequestMessage(HttpMethod.Post, RefreshUrl);
            var body = new
            {
                grant_type = "refresh_token",
                refresh_token = creds.RefreshToken,
                client_id = ClientId,
                scope = RefreshScope,
            };
            request.Content = new StringContent(JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json");

            using var response = await Http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                Diagnostics.Log.Warning($"Claude OAuth token refresh failed: HTTP {(int)response.StatusCode}");
                return null;
            }

            using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            var root = doc.RootElement;
            if (!root.TryGetProperty("access_token", out var accessEl) || accessEl.ValueKind != JsonValueKind.String)
                return null;

            var accessToken = accessEl.GetString();
            if (string.IsNullOrWhiteSpace(accessToken))
                return null;

            var refreshToken = root.TryGetProperty("refresh_token", out var refreshEl) && refreshEl.ValueKind == JsonValueKind.String
                ? refreshEl.GetString()
                : creds.RefreshToken;
            var expiresAtMs = root.TryGetProperty("expires_in", out var expiresEl) && expiresEl.ValueKind == JsonValueKind.Number
                ? DateTimeOffset.Now.AddSeconds(expiresEl.GetDouble()).ToUnixTimeMilliseconds()
                : (long?)null;

            var refreshed = creds with
            {
                AccessToken = accessToken!,
                RefreshToken = refreshToken,
                ExpiresAtMs = expiresAtMs,
            };
            PersistRefreshedCredentials(refreshed);
            Diagnostics.Log.Information("Claude OAuth token refreshed successfully.");
            return refreshed;
        }

        private static void PersistRefreshedCredentials(Credentials creds)
        {
            if (string.IsNullOrWhiteSpace(creds.CredentialsPath) || !File.Exists(creds.CredentialsPath))
                return;

            try
            {
                var node = JsonNode.Parse(File.ReadAllText(creds.CredentialsPath)) as JsonObject ?? new JsonObject();
                var oauth = node["claudeAiOauth"] as JsonObject ?? new JsonObject();
                node["claudeAiOauth"] = oauth;
                oauth["accessToken"] = creds.AccessToken;
                if (!string.IsNullOrWhiteSpace(creds.RefreshToken))
                    oauth["refreshToken"] = creds.RefreshToken;
                if (creds.ExpiresAtMs is { } expiresAt)
                    oauth["expiresAt"] = expiresAt;
                if (!string.IsNullOrWhiteSpace(creds.SubscriptionType))
                    oauth["subscriptionType"] = creds.SubscriptionType;
                if (!string.IsNullOrWhiteSpace(creds.RateLimitTier))
                    oauth["rateLimitTier"] = creds.RateLimitTier;

                File.WriteAllText(creds.CredentialsPath, node.ToJsonString(new JsonSerializerOptions { WriteIndented = false }));
            }
            catch (Exception ex)
            {
                Diagnostics.Log.Warning(ex, "Failed to persist refreshed Claude OAuth credentials.");
            }
        }

        internal sealed record Credentials(
            string AccessToken,
            string? SubscriptionType,
            string? RateLimitTier,
            string? RefreshToken = null,
            long? ExpiresAtMs = null,
            string? CredentialsPath = null);

        private static Credentials LoadCredentials()
        {
            // Environment override (matches Win-CodexBar's CODEXBAR_CLAUDE_OAUTH_TOKEN).
            var envToken = Environment.GetEnvironmentVariable("CODEXBAR_CLAUDE_OAUTH_TOKEN")?.Trim();
            if (!string.IsNullOrEmpty(envToken))
                return new Credentials(envToken!, null, null);

            // CLI store: ~/.claude/.credentials.json carries the token when the user ran `claude /login`.
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", ".credentials.json");
            if (TryReadCliCredentials(path) is { } cliCreds)
                return cliCreds with { CredentialsPath = path };

            // Desktop store: when the user signs in through the Claude desktop app instead, the CLI
            // file holds only metadata with an empty token — the live token lives in the desktop
            // app's encrypted config. Auto-detect it so local Claude works without an explicit login.
            // No refresh token passed on: the desktop app owns and rotates this grant, and refreshing
            // it here would invalidate the app's copy. A 401 just waits for the app's next refresh.
            if (ClaudeDesktopTokenReader.TryRead() is { } desktop)
                return new Credentials(desktop.AccessToken, desktop.SubscriptionType, desktop.RateLimitTier, null, desktop.ExpiresAtMs);

            // Nothing usable on disk — surface the right state so the caller can fall back to web /
            // prompt the one-click login.
            if (!File.Exists(path) && !ClaudeDesktopTokenReader.IsInstalled)
            {
                if (!ProviderInstallDetector.IsInstalled(ProviderId.Claude))
                    throw new ProviderException(ProviderErrorKind.NotInstalled, ProviderInstallDetector.NotInstalledMessage(ProviderId.Claude));

                throw new ProviderException(ProviderErrorKind.NotRunning, ProviderInstallDetector.WaitingMessage(ProviderId.Claude));
            }

            throw new ProviderException(ProviderErrorKind.AuthRequired, "Claude OAuth access token missing. Run `claude` to authenticate.");
        }

        /// <summary>Reads the CLI credentials file; returns null when it is absent or holds an empty token.</summary>
        private static Credentials? TryReadCliCredentials(string path)
        {
            if (!File.Exists(path))
                return null;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                return ReadCredentials(doc.RootElement);
            }
            catch (ProviderException)
            {
                return null; // empty/missing accessToken — let the desktop store take over
            }
        }

        internal static Credentials ReadCredentials(JsonElement root)
        {
            JsonElement oauth = root.TryGetProperty("claudeAiOauth", out var o) ? o : root;

            string? access = oauth.TryGetProperty("accessToken", out var at) ? at.GetString() : null;
            if (string.IsNullOrEmpty(access))
                throw new ProviderException(ProviderErrorKind.AuthRequired, "Claude OAuth access token missing. Run `claude` to authenticate.");

            string? tier = oauth.TryGetProperty("rateLimitTier", out var rt) ? rt.GetString() : null;
            string? subType = oauth.TryGetProperty("subscriptionType", out var st) ? st.GetString() : null;
            string? refresh = oauth.TryGetProperty("refreshToken", out var refreshEl) ? refreshEl.GetString() : null;
            long? expiresAt = null;
            if (oauth.TryGetProperty("expiresAt", out var expiresEl) && expiresEl.ValueKind == JsonValueKind.Number)
                expiresAt = expiresEl.TryGetInt64(out var raw) ? raw : (long?)expiresEl.GetDouble();
            return new Credentials(access!, subType, tier, refresh, expiresAt);
        }
    }
}

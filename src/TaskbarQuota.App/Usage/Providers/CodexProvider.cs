using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using TaskbarQuota;

namespace TaskbarQuota.Usage.Providers
{
    /// <summary>
    /// Codex (ChatGPT) usage via the OAuth token stored by the Codex CLI in ~/.codex/auth.json.
    /// Ported from Win-CodexBar rust/src/providers/codex/api.rs.
    /// </summary>
    public sealed class CodexProvider : IUsageProvider
    {
        private const string DefaultBaseUrl = "https://chatgpt.com/backend-api";
        private const string UsagePath = "/wham/usage";
        private const string AccountsPath = "/accounts";
        private const string ResetCreditsPath = "/wham/rate-limit-reset-credits";
        internal TimeSpan WorkspaceLookupTimeout { get; init; } = TimeSpan.FromSeconds(6);
        /// <summary>Prefix for extra windows that belong to another ChatGPT workspace of the same login.</summary>
        internal const string WorkspaceWindowIdPrefix = "workspace:";
        private static readonly TimeSpan ResetCreditsTimeout = TimeSpan.FromSeconds(3);
        private readonly object _resetCreditsLock = new();
        private ResetCreditsSnapshot? _lastResetCredits;
        private DateTimeOffset _lastResetCreditsAt;
        private string? _resetCreditsIdentity;
        private long _nextRequestSequence;
        private long _completedResetCreditsSequence;
        private readonly HttpClient _http;
        private static readonly Regex CodexModelPrefix = new(@"^GPT-[\d.]+-Codex-", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly HttpClient Http = ProviderHttp.Client30s;

        public ProviderId Id => ProviderId.Codex;
        public string DisplayName => "Codex";
        public string SessionLabel => "Session";
        public string WeeklyLabel => "Weekly";
        public BillingKind Billing => BillingKind.Subscription;

        public CodexProvider() : this(Http) { }

        internal CodexProvider(HttpClient http) => _http = http;

        public Task<ProviderFetchResult> FetchUsageAsync(CancellationToken ct = default)
            => FetchUsageAsync(LoadCredentials(), ResolveBaseUrl(), ct);

        internal async Task<ProviderFetchResult> FetchUsageAsync(Credentials creds, string baseUrl, CancellationToken ct = default)
        {
            var result = await FetchWorkspaceUsageAsync(creds, baseUrl, includeResetCredits: true, ct).ConfigureAwait(false);

            // The same ChatGPT login can hold several workspaces (for example Personal and Business).
            // auth.json names only the currently selected one; /accounts lists the rest of the logins'
            // workspaces, and /wham/usage scopes a read to one workspace through ChatGPT-Account-Id.
            // Extra workspaces are additive and best-effort: any failure leaves the primary card as-is.
            if (creds.IsOAuth && !string.IsNullOrWhiteSpace(creds.AccountId))
            {
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                budget.CancelAfter(WorkspaceLookupTimeout);
                var workspaces = await FetchWorkspacesAsync(creds, baseUrl, budget.Token, ct).ConfigureAwait(false);
                if (workspaces.Count > 1)
                    await AttachAdditionalWorkspacesAsync(result.Usage, creds, baseUrl, workspaces, budget.Token, ct)
                        .ConfigureAwait(false);
            }

            return result;
        }

        private async Task<ProviderFetchResult> FetchWorkspaceUsageAsync(
            Credentials creds, string baseUrl, bool includeResetCredits, CancellationToken ct)
        {
            long sequence = includeResetCredits ? Interlocked.Increment(ref _nextRequestSequence) : 0;
            using var request = CreateRequest(creds, UsagePath, baseUrl);
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new ProviderException(ProviderErrorKind.AuthRequired, "Codex token expired. Run `codex login`.");

            if (!response.IsSuccessStatusCode)
                throw new ProviderException(ProviderErrorKind.Other, $"Codex API returned {(int)response.StatusCode}");

            double? headerPrimary = TryHeaderF64(response, "x-codex-primary-used-percent");
            double? headerSecondary = TryHeaderF64(response, "x-codex-secondary-used-percent");
            double? headerCredits = TryHeaderF64(response, "x-codex-credits-balance");

            using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            using var resetCreditsDoc = includeResetCredits
                ? await FetchResetCreditsAsync(creds, baseUrl, ct).ConfigureAwait(false)
                : null;

            var result = BuildResult(doc.RootElement, headerPrimary, headerSecondary, headerCredits, resetCreditsDoc?.RootElement);
            if (includeResetCredits)
            {
                // Exact credential matching is deliberately conservative: a token rotation drops the fallback
                // rather than risk carrying another account's credits across an ambiguous identity change.
                string identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                    $"{baseUrl}\n{creds.AccountId}\n{creds.AccessToken}")));
                result.Usage.ResetCredits = ResolveResetCredits(
                    result.Usage.ResetCredits, resetCreditsDoc is not null, identity, DateTimeOffset.UtcNow, sequence);
            }
            return result;
        }

        internal sealed record Workspace(string AccountId, string Label);

        private async Task<List<Workspace>> FetchWorkspacesAsync(
            Credentials creds, string baseUrl, CancellationToken budget, CancellationToken ct)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, baseUrl + AccountsPath);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", creds.AccessToken);
                request.Headers.UserAgent.ParseAdd("codex-cli");
                request.Headers.Accept.ParseAdd("application/json");
                if (!string.IsNullOrWhiteSpace(creds.AccountId))
                    request.Headers.TryAddWithoutValidation("ChatGPT-Account-Id", creds.AccountId);

                using var response = await _http.SendAsync(request, budget).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    return new List<Workspace>();

                using var stream = await response.Content.ReadAsStreamAsync(budget).ConfigureAwait(false);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: budget).ConfigureAwait(false);
                return ParseWorkspaces(doc.RootElement);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Workspace discovery is optional; the selected workspace keeps working without it.
                return new List<Workspace>();
            }
        }

        internal static List<Workspace> ParseWorkspaces(JsonElement root)
        {
            var workspaces = new List<Workspace>();
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("items", out var items)
                || items.ValueKind != JsonValueKind.Array)
            {
                return workspaces;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;
                string? id = item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String
                    ? idEl.GetString()?.Trim()
                    : null;
                if (string.IsNullOrEmpty(id) || !seen.Add(id))
                    continue;
                string? name = item.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String
                    ? nameEl.GetString()?.Trim()
                    : null;
                workspaces.Add(new Workspace(id, string.IsNullOrEmpty(name) ? "Personal" : name));
            }
            return workspaces;
        }

        private async Task AttachAdditionalWorkspacesAsync(
            UsageSnapshot primaryUsage, Credentials creds, string baseUrl, List<Workspace> workspaces,
            CancellationToken budget, CancellationToken ct)
        {
            string currentId = creds.AccountId!.Trim();
            var current = workspaces.FirstOrDefault(w =>
                string.Equals(w.AccountId, currentId, StringComparison.OrdinalIgnoreCase));
            var candidates = workspaces
                .Where(w => !string.Equals(w.AccountId, currentId, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            var results = await Task.WhenAll(candidates.Select(FetchOptionalAsync)).ConfigureAwait(false);

            bool labeledSelected = false;
            for (int i = 0; i < candidates.Length; i++)
            {
                if (results[i] is not { } usage || (!HasQuotaWindow(usage) && usage.Cost is not { Label: "Credits" }))
                    continue;

                if (!labeledSelected)
                {
                    PrefixWorkspaceLabels(primaryUsage, current?.Label ?? "Current");
                    labeledSelected = true;
                }

                var workspace = candidates[i];
                AppendWorkspaceWindows(primaryUsage, workspace.Label, workspace.AccountId, usage);
                if (usage.Cost is { Label: "Credits" } credits)
                    primaryUsage.WorkspaceCredits.Add(new WorkspaceCreditBalance(workspace.Label, credits));
            }

            async Task<UsageSnapshot?> FetchOptionalAsync(Workspace workspace)
            {
                try
                {
                    budget.ThrowIfCancellationRequested();
                    var fetch = await FetchWorkspaceUsageAsync(
                        creds with { AccountId = workspace.AccountId }, baseUrl, includeResetCredits: false, budget)
                        .ConfigureAwait(false);
                    return fetch.Usage;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    // Keep the selected workspace and other successful reads when one request fails.
                    return null;
                }
            }
        }

        private static bool HasQuotaWindow(UsageSnapshot usage)
            => usage.HasPrimaryWindow
                || usage.Secondary is not null
                || usage.ModelSpecific is not null
                || usage.Monthly is not null
                || usage.ExtraRateWindows.Count > 0;

        private static void PrefixWorkspaceLabels(UsageSnapshot usage, string workspaceLabel)
        {
            usage.Primary = Relabel(usage.Primary, CombineWorkspaceLabel(workspaceLabel, usage.Primary.Label ?? "Session"));
            if (usage.Secondary != null)
                usage.Secondary = Relabel(usage.Secondary, CombineWorkspaceLabel(workspaceLabel, usage.Secondary.Label ?? "Weekly"));
            if (usage.ModelSpecific != null)
                usage.ModelSpecific = Relabel(usage.ModelSpecific, CombineWorkspaceLabel(workspaceLabel, usage.ModelSpecific.Label ?? "Model"));
            if (usage.Monthly != null)
                usage.Monthly = Relabel(usage.Monthly, CombineWorkspaceLabel(workspaceLabel, usage.Monthly.Label ?? "Monthly"));
        }

        private static void AppendWorkspaceWindows(
            UsageSnapshot target, string workspaceLabel, string workspaceAccountId, UsageSnapshot source)
        {
            string prefix = $"{WorkspaceWindowIdPrefix}{workspaceAccountId.Trim().ToLowerInvariant()}:";
            void Add(string slot, string windowLabel, RateWindow window)
                => target.ExtraRateWindows.Add(new NamedRateWindow(
                    prefix + slot,
                    CombineWorkspaceLabel(workspaceLabel, windowLabel),
                    window));

            if (source.HasPrimaryWindow)
                Add("primary", source.Primary.Label ?? "Session", source.Primary);
            if (source.Secondary != null)
                Add("secondary", source.Secondary.Label ?? "Weekly", source.Secondary);
            if (source.ModelSpecific != null)
                Add("model", source.ModelSpecific.Label ?? "Model", source.ModelSpecific);
            if (source.Monthly != null)
                Add("monthly", source.Monthly.Label ?? "Monthly", source.Monthly);
            for (int i = 0; i < source.ExtraRateWindows.Count; i++)
            {
                var extra = source.ExtraRateWindows[i];
                Add($"extra-{i}", extra.Title, extra.Window);
            }
        }

        private static string CombineWorkspaceLabel(string workspaceLabel, string windowLabel)
            => $"{workspaceLabel} · {windowLabel}";

        private static RateWindow Relabel(RateWindow window, string label)
            => new(window.UsedPercent, window.WindowMinutes, window.ResetAt, window.ResetDescription, label)
            {
                IsIncluded = window.IsIncluded,
                ShowCostValue = window.ShowCostValue,
            };

        internal ResetCreditsSnapshot? ResolveResetCredits(
            ResetCreditsSnapshot? fetched, bool requestSucceeded, string identity, DateTimeOffset now, long sequence = 0)
        {
            if (sequence == 0)
                sequence = Interlocked.Increment(ref _nextRequestSequence);
            lock (_resetCreditsLock)
            {
                // A delayed old response must never replace a newer explicit zero or account switch.
                if (sequence < _completedResetCreditsSequence)
                    return string.Equals(_resetCreditsIdentity, identity, StringComparison.Ordinal)
                        ? CachedResetCredits(now)
                        : null;
                _completedResetCreditsSequence = sequence;
                if (!string.Equals(_resetCreditsIdentity, identity, StringComparison.Ordinal))
                {
                    _lastResetCredits = null;
                    _resetCreditsIdentity = identity;
                }

                if (requestSucceeded)
                {
                    // A successful zero or missing credit block is authoritative; don't resurrect it.
                    _lastResetCredits = fetched;
                    _lastResetCreditsAt = now;
                    return fetched;
                }

                return CachedResetCredits(now);
            }
        }

        private ResetCreditsSnapshot? CachedResetCredits(DateTimeOffset now)
            => _lastResetCredits is { } previous
                ? new ResetCreditsSnapshot(previous.AvailableCount, previous.Credits, _lastResetCreditsAt).CurrentAt(now)
                : null;

        internal static ProviderFetchResult BuildResult(
            JsonElement json,
            double? headerPrimary = null,
            double? headerSecondary = null,
            double? headerCredits = null,
            JsonElement? resetCreditsJson = null)
        {
            var (primaryOpt, secondary, codeReview) = ExtractRateLimits(json);
            // Codex org/Business plans expose no rate windows — only credits. Mirror CodexBar's
            // credits-only snapshot (primary == nil) rather than fabricating a bogus "Session 0%".
            // A live header percent still counts as a real session signal. See github issue #12.
            bool hasPrimary = primaryOpt != null || headerPrimary != null;
            var primary = primaryOpt ?? new RateWindow(0);
            if (headerPrimary is double hp) primary = WithUsedPercent(primary, hp);
            if (headerSecondary is double hs)
            {
                secondary = secondary is null
                    ? new RateWindow(hs, 10080)
                    : WithUsedPercent(secondary, hs);
            }

            // OpenAI temporarily disabled the 5h session limit (issue #18), so the API may return a single
            // long window that would otherwise render under the "Session" label. Free plans use a ~30-day
            // window; Plus/Pro weekly-only plans use ~7 days. Relabel from duration so Free is not "Weekly".
            if (secondary == null && hasPrimary)
            {
                if (IsMonthlyWindow(primary))
                    primary = WithLabel(primary, "Monthly");
                else if (IsWeeklyWindow(primary))
                    primary = WithLabel(primary, "Weekly");
            }

            // Codex leaves used_percent at 0 until the agent is actually used, while still advertising a
            // far-future reset_at (often ~full period remaining, e.g. "29d 23h" on Free). That countdown is
            // a phantom until quota is consumed — including after a real reset, which also returns 0% until
            // the next use. Clear the subtitle for UI; keep ResetAt for replenishment math.
            primary = ClearUnusedReset(primary);
            if (secondary != null) secondary = ClearUnusedReset(secondary);
            if (codeReview != null) codeReview = ClearUnusedReset(codeReview);

            var usage = new UsageSnapshot(primary) { HasPrimaryWindow = hasPrimary };
            if (secondary != null) usage.Secondary = secondary;
            if (codeReview != null) usage.ModelSpecific = codeReview;

            string? planType = json.TryGetProperty("plan_type", out var planEl) && planEl.ValueKind == JsonValueKind.String
                ? planEl.GetString()
                : null;
            AddAdditionalRateLimits(json, usage, planType);

            if (!string.IsNullOrWhiteSpace(planType))
                usage.LoginMethod = PlanDisplay(planType!);

            if (json.TryGetProperty("email", out var emailEl) && emailEl.ValueKind == JsonValueKind.String)
                usage.Email = emailEl.GetString();

            usage.Cost = ExtractCredits(json, headerCredits);
            // Business accounts with only a spend cap report has_credits=true but balance=null, which
            // would render a misleading "0 credits" line next to the real monthly cap (issue #102).
            if (primaryOpt != null && IsSpendControlOnly(json) && headerCredits is null && !HasNumericCreditBalance(json))
                usage.Cost = null;
            usage.ResetCredits = ExtractResetCredits(resetCreditsJson);

            return new ProviderFetchResult(usage, "oauth");
        }

        private async Task<JsonDocument?> FetchResetCreditsAsync(Credentials creds, string baseUrl, CancellationToken ct)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(ResetCreditsTimeout);
                using var request = CreateRequest(creds, ResetCreditsPath, baseUrl);
                request.Headers.TryAddWithoutValidation("OpenAI-Beta", "codex-1");
                request.Headers.TryAddWithoutValidation("originator", "Codex Desktop");

                using var response = await _http.SendAsync(request, timeout.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    return null;

                using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                return await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return null;
            }
        }

        private static HttpRequestMessage CreateRequest(Credentials creds, string path, string baseUrl)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, baseUrl + path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", creds.AccessToken);
            request.Headers.UserAgent.ParseAdd("TaskbarQuota");
            request.Headers.Accept.ParseAdd("application/json");
            if (!string.IsNullOrEmpty(creds.AccountId))
                request.Headers.TryAddWithoutValidation("ChatGPT-Account-Id", creds.AccountId);
            return request;
        }

        private static (RateWindow? primary, RateWindow? secondary, RateWindow? codeReview) ExtractRateLimits(JsonElement json)
        {
            if (json.TryGetProperty("rate_limit", out var rl) && rl.ValueKind == JsonValueKind.Object)
            {
                RateWindow? p = rl.TryGetProperty("primary_window", out var pw) && pw.ValueKind == JsonValueKind.Object ? ParseWindow(pw) : null;
                RateWindow? s = rl.TryGetProperty("secondary_window", out var sw) && sw.ValueKind == JsonValueKind.Object ? ParseWindow(sw) : null;
                RateWindow? cr = rl.TryGetProperty("code_review_window", out var cw) && cw.ValueKind == JsonValueKind.Object ? ParseWindow(cw) : null;
                if (cr is null &&
                    json.TryGetProperty("code_review_rate_limit", out var codeReview) &&
                    codeReview.ValueKind == JsonValueKind.Object &&
                    codeReview.TryGetProperty("primary_window", out var rw) &&
                    rw.ValueKind == JsonValueKind.Object)
                {
                    cr = ParseWindow(rw);
                }

                // Promote secondary to primary for weekly-only plans
                if (p == null && s != null) { p = s; s = null; }
                return (p, s, cr);
            }

            // Business plans report rate_limit: null and expose the admin-set monthly per-user cap under
            // spend_control.individual_limit instead. See github issue #102.
            return (ParseSpendControlWindow(json), null, null);
        }

        private static bool IsSpendControlOnly(JsonElement json)
            => !(json.TryGetProperty("rate_limit", out var rl) && rl.ValueKind == JsonValueKind.Object);

        private static bool HasNumericCreditBalance(JsonElement json)
            => json.TryGetProperty("credits", out var credits) &&
               credits.ValueKind == JsonValueKind.Object &&
               TryF64(credits, "balance") is not null;

        private static RateWindow? ParseSpendControlWindow(JsonElement json)
        {
            if (!TryGetSpendControlIndividualLimit(json, out var limit))
                return null;

            double? used = TryF64(limit, "used_percent");
            if (used is null)
            {
                double? amountUsed = TryF64(limit, "used");
                double? amountLimit = TryF64(limit, "limit");
                if (amountUsed is double u && amountLimit is double l && l > 0)
                    used = u / l * 100;
            }
            if (used is null)
                return null;

            var resetAt = ParseResetAt(limit);

            // The cap is a monthly allowance; a ~30-day window makes BuildResult label it "Monthly".
            return new RateWindow(Math.Clamp(used.Value, 0, 100), 30 * 1440, resetAt, FormatResetCountdown(resetAt));
        }

        private static bool TryGetSpendControlIndividualLimit(JsonElement json, out JsonElement limit)
        {
            if (json.TryGetProperty("spend_control", out var spend) && spend.ValueKind == JsonValueKind.Object &&
                spend.TryGetProperty("individual_limit", out limit) && limit.ValueKind == JsonValueKind.Object)
            {
                return true;
            }

            limit = default;
            return false;
        }

        private static DateTimeOffset? ParseResetAt(JsonElement element)
        {
            if (element.TryGetProperty("reset_at", out var ra) && ra.ValueKind == JsonValueKind.Number && ra.TryGetInt64(out var ts))
                return DateTimeOffset.FromUnixTimeSeconds(ts);
            if (element.TryGetProperty("reset_at", out var raStr) && raStr.ValueKind == JsonValueKind.String && long.TryParse(raStr.GetString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var tsStr))
                return DateTimeOffset.FromUnixTimeSeconds(tsStr);
            if (TryF64(element, "reset_after_seconds") is double after && double.IsFinite(after))
                return DateTimeOffset.UtcNow.AddSeconds(after);
            return null;
        }

        private static void AddAdditionalRateLimits(JsonElement json, UsageSnapshot usage, string? planType)
        {
            if (!json.TryGetProperty("additional_rate_limits", out var limits) || limits.ValueKind != JsonValueKind.Array)
                return;

            foreach (var entry in limits.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object ||
                    !entry.TryGetProperty("rate_limit", out var rl) ||
                    rl.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                string rawName = entry.TryGetProperty("limit_name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String
                    ? nameEl.GetString() ?? string.Empty
                    : string.Empty;
                string shortName = CodexModelPrefix.Replace(rawName, string.Empty);
                if (string.IsNullOrWhiteSpace(shortName))
                    shortName = string.IsNullOrWhiteSpace(rawName) ? "Model" : rawName;
                if (IsSparkLimit(shortName) && !IsProPlan(planType))
                    continue;

                if (rl.TryGetProperty("primary_window", out var primary) && primary.ValueKind == JsonValueKind.Object)
                    usage.ExtraRateWindows.Add(new NamedRateWindow($"{shortName}-session", $"{shortName} Session", ClearUnusedReset(ParseWindow(primary))));
                if (rl.TryGetProperty("secondary_window", out var secondary) && secondary.ValueKind == JsonValueKind.Object)
                    usage.ExtraRateWindows.Add(new NamedRateWindow($"{shortName}-weekly", $"{shortName} Weekly", ClearUnusedReset(ParseWindow(secondary))));
            }
        }

        private static bool IsSparkLimit(string shortName)
            => string.Equals(shortName.Trim(), "Spark", StringComparison.OrdinalIgnoreCase);

        private static bool IsProPlan(string? planType)
        {
            var normalized = NormalizePlanType(planType);
            return normalized is "pro" or "prolite" or "pro_lite" or "pro-lite";
        }

        private static RateWindow ParseWindow(JsonElement window)
        {
            double used = TryF64(window, "used_percent") ?? TryF64(window, "usage_percent") ?? 0;
            int? minutes = null;
            if (window.TryGetProperty("limit_window_seconds", out var lw) && lw.ValueKind == JsonValueKind.Number && lw.TryGetInt64(out var secs))
                minutes = (int)(secs / 60);

            DateTimeOffset? resetAt = null;
            if (window.TryGetProperty("reset_at", out var ra) && ra.ValueKind == JsonValueKind.Number && ra.TryGetInt64(out var ts))
                resetAt = DateTimeOffset.FromUnixTimeSeconds(ts);
            else if (window.TryGetProperty("reset_at", out var raStr) && raStr.ValueKind == JsonValueKind.String && long.TryParse(raStr.GetString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var tsStr))
                resetAt = DateTimeOffset.FromUnixTimeSeconds(tsStr);

            return new RateWindow(used, minutes, resetAt, FormatResetCountdown(resetAt));
        }

        private static RateWindow WithUsedPercent(RateWindow window, double usedPercent)
            => new(usedPercent, window.WindowMinutes, window.ResetAt, window.ResetDescription, window.Label);

        private static RateWindow WithLabel(RateWindow window, string label)
            => new(window.UsedPercent, window.WindowMinutes, window.ResetAt, window.ResetDescription, label)
            {
                IsIncluded = window.IsIncluded,
            };

        // Hide the reset subtitle at 0%. Codex does not populate used_percent until the agent is used, so
        // 0% means "not started" (or "reset and idle"), not "N days remaining".
        private static RateWindow ClearUnusedReset(RateWindow window)
            => window.UsedPercent > 0
                ? window
                : new RateWindow(window.UsedPercent, window.WindowMinutes, window.ResetAt, resetDescription: null, window.Label)
                {
                    IsIncluded = window.IsIncluded,
                };

        // Free ChatGPT/Codex plans expose a ~30-day primary window (limit_window_seconds ≈ 2592000).
        // Threshold below true calendar-month length so a 20+ day lone window is still labeled Monthly.
        private const int MonthlyWindowMinutes = 20 * 1440;

        private static bool IsMonthlyWindow(RateWindow window)
            => window.WindowMinutes is int minutes && minutes >= MonthlyWindowMinutes;

        // A weekly window spans ~7 days (below the monthly threshold). Treat an unknown duration as weekly
        // too: when only one window is present the 5h session has been dropped, so the lone window is the
        // weekly one. A window shorter than a day is still a real session window and keeps its "Session" label.
        private static bool IsWeeklyWindow(RateWindow window)
            => !IsMonthlyWindow(window)
                && (window.WindowMinutes is not int minutes || minutes >= 1440);

        private static CostSnapshot? ExtractCredits(JsonElement json, double? headerCredits)
        {
            // Codex credits mirror CodexBar's model: the /wham/usage `credits` object carries a raw
            // `balance` plus `has_credits` / `unlimited` flags, but NO limit. Business/Enterprise plans
            // report a raw balance with no cap, so we must never fabricate one (the old code slapped
            // `.WithLimit(1000)` on every balance, which rendered a bogus "1,000 / 1,000"). A limit is
            // surfaced only when the API actually reports one; otherwise the balance shows on its own.
            double? balance = headerCredits;
            double? limit = null;

            if (json.TryGetProperty("credits", out var credits) && credits.ValueKind == JsonValueKind.Object)
            {
                if (credits.TryGetProperty("unlimited", out var un) && un.ValueKind == JsonValueKind.True)
                    return ExtractUncappedMonthlyCredits(json, credits);

                bool hasCredits = credits.TryGetProperty("has_credits", out var hc) && hc.ValueKind == JsonValueKind.True;
                balance ??= TryF64(credits, "balance") ?? (hasCredits ? 0 : null);
                limit = TryF64(credits, "limit") ?? TryF64(credits, "total_granted") ?? TryF64(credits, "granted") ?? TryF64(credits, "monthly_limit");

                if (!hasCredits && balance is null)
                    return null;
            }

            if (balance is null)
                return null;

            var snapshot = new CostSnapshot(balance.Value, "credits", "Credits");
            if (limit is { } lim && lim > 0)
                snapshot.WithLimit(lim);
            return snapshot;
        }

        private static CostSnapshot? ExtractUncappedMonthlyCredits(JsonElement json, JsonElement credits)
        {
            double? used = null;
            DateTimeOffset? resetAt = null;

            if (TryGetSpendControlIndividualLimit(json, out var individualLimit))
            {
                bool hasActiveCap = (TryF64(individualLimit, "limit") is double cap && double.IsFinite(cap) && cap > 0)
                    || (TryF64(individualLimit, "used_percent") is double pct && double.IsFinite(pct));
                if (hasActiveCap)
                    return null;

                used = TryNonNegativeFiniteF64(individualLimit, "used");
                resetAt = ParseResetAt(individualLimit);
            }

            used ??= TryNonNegativeFiniteF64(credits, "monthly_used")
                ?? TryNonNegativeFiniteF64(credits, "used")
                ?? TryNonNegativeFiniteF64(credits, "credits_used");

            if (used is not double monthlyUsed)
                return null;

            var snapshot = new CostSnapshot(monthlyUsed, "credits", "Credits") { IsUncapped = true };
            if (resetAt is { } dt)
                snapshot.WithResetsAt(dt);
            return snapshot;
        }

        private static double? TryNonNegativeFiniteF64(JsonElement parent, string name)
            => TryF64(parent, name) is double value && double.IsFinite(value) && value >= 0
                ? value
                : null;

        private static ResetCreditsSnapshot? ExtractResetCredits(JsonElement? maybeJson)
        {
            if (maybeJson is not JsonElement json || json.ValueKind != JsonValueKind.Object)
                return null;

            var credits = new List<ResetCreditGrant>();
            if (json.TryGetProperty("credits", out var creditsEl) && creditsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in creditsEl.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Object)
                        continue;

                    string status = entry.TryGetProperty("status", out var statusEl) && statusEl.ValueKind == JsonValueKind.String
                        ? statusEl.GetString() ?? string.Empty
                        : string.Empty;
                    if (!string.Equals(status, "available", StringComparison.OrdinalIgnoreCase))
                        continue;

                    credits.Add(new ResetCreditGrant(
                        status,
                        TryDateTimeOffset(entry, "granted_at"),
                        TryDateTimeOffset(entry, "expires_at")));
                }
            }

            int? availableCount = TryInt32(json, "available_count");
            if (availableCount is null && credits.Count == 0)
                return null;

            credits.Sort(static (left, right) => Nullable.Compare(left.ExpiresAt, right.ExpiresAt));
            return new ResetCreditsSnapshot(availableCount ?? credits.Count, credits);
        }

        private static double? TryHeaderF64(HttpResponseMessage response, string name)
        {
            if (!response.Headers.TryGetValues(name, out var values)) return null;
            foreach (var value in values)
            {
                if (double.TryParse(value, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
                    return parsed;
            }
            return null;
        }

        private static double? TryF64(JsonElement parent, string name) => ProviderJson.GetDouble(parent, name);

        private static int? TryInt32(JsonElement parent, string name) => ProviderJson.GetInt32(parent, name);

        private static DateTimeOffset? TryDateTimeOffset(JsonElement parent, string name)
            => ProviderJson.GetDateTimeOffset(parent, name);

        internal static string? FormatResetCountdown(DateTimeOffset? resetAt)
            => ResetTimeFormatter.FormatCountdown(resetAt);

        private static string PlanDisplay(string pt) => NormalizePlanType(pt) switch
        {
            "guest" => "Guest",
            "free" => "Free",
            "go" => "Go",
            "plus" => "Plus",
            "pro" => "Pro",
            "pro_lite" or "prolite" or "pro-lite" => "Pro Lite",
            "team" => "Team",
            "business" => "Business",
            "enterprise" => "Enterprise",
            "education" or "edu" => "Education",
            _ => Capitalize(pt.Trim()),
        };

        private static string NormalizePlanType(string? pt) => (pt ?? string.Empty).Trim().ToLowerInvariant();

        private static string Capitalize(string s) => string.IsNullOrEmpty(s) ? s : char.ToUpperInvariant(s[0]) + s[1..];

        internal sealed record Credentials(string AccessToken, string? AccountId, bool IsOAuth = true);

        private static Credentials LoadCredentials()
        {
            var authPath = GetAuthPath();
            if (!File.Exists(authPath))
            {
                if (!ProviderInstallDetector.IsInstalled(ProviderId.Codex))
                    throw new ProviderException(ProviderErrorKind.NotInstalled, ProviderInstallDetector.NotInstalledMessage(ProviderId.Codex));

                throw new ProviderException(ProviderErrorKind.AuthRequired, "Codex auth.json not found. Run `codex login`.");
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(authPath));
            var root = doc.RootElement;

            if (root.TryGetProperty("tokens", out var tokens) && tokens.ValueKind == JsonValueKind.Object)
            {
                string? access = tokens.TryGetProperty("access_token", out var at) ? at.GetString() : null;
                if (!string.IsNullOrEmpty(access))
                {
                    string? acct = tokens.TryGetProperty("account_id", out var ac) ? ac.GetString() : null;
                    return new Credentials(access!, acct, IsOAuth: true);
                }
            }

            if (root.TryGetProperty("OPENAI_API_KEY", out var key) && key.ValueKind == JsonValueKind.String)
            {
                var k = key.GetString()?.Trim();
                if (!string.IsNullOrEmpty(k)) return new Credentials(k!, null, IsOAuth: false);
            }

            throw new ProviderException(ProviderErrorKind.Parse, "Codex auth.json contains no usable token.");
        }

        private static string GetAuthPath()
        {
            var codexHome = Environment.GetEnvironmentVariable("CODEX_HOME")?.Trim();
            if (!string.IsNullOrEmpty(codexHome))
                return Path.Combine(codexHome, "auth.json");
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "auth.json");
        }

        private static string ResolveBaseUrl()
        {
            var codexHome = Environment.GetEnvironmentVariable("CODEX_HOME")?.Trim();
            var configPath = !string.IsNullOrEmpty(codexHome)
                ? Path.Combine(codexHome, "config.toml")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "config.toml");

            return ResolveBaseUrl(configPath);
        }

        internal static string ResolveBaseUrl(string configPath)
        {
            if (File.Exists(configPath))
            {
                foreach (var raw in File.ReadAllLines(configPath))
                {
                    if (!TryExtractTomlValue(raw, "chatgpt_base_url", out var val))
                        continue;
                    if (string.IsNullOrWhiteSpace(val))
                        return DefaultBaseUrl;
                    if (!EndpointUrlValidator.TryValidateProviderBaseUrl(val, EndpointUrlValidator.CodexAllowedHosts, out var validated))
                    {
                        Diagnostics.Log.Warning("Rejected untrusted Codex chatgpt_base_url; falling back to default.");
                        return DefaultBaseUrl;
                    }
                    return NormalizeBaseUrl(validated);
                }
            }
            return DefaultBaseUrl;
        }

        private static bool TryExtractTomlValue(string rawLine, string expectedKey, out string value)
        {
            value = string.Empty;
            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0 || trimmed[0] == '#')
                return false;

            var eq = trimmed.IndexOf('=');
            if (eq <= 0 || trimmed[..eq].Trim() != expectedKey)
                return false;

            var rhs = trimmed[(eq + 1)..].TrimStart();
            if (rhs.Length == 0 || rhs[0] == '#')
                return true;

            char quote = rhs[0];
            if (quote is '"' or '\'')
            {
                int end = -1;
                for (int i = 1; i < rhs.Length; i++)
                {
                    if (quote == '"' && rhs[i] == '\\' && i + 1 < rhs.Length)
                    {
                        i++;
                        continue;
                    }
                    if (rhs[i] == quote)
                    {
                        end = i;
                        break;
                    }
                }

                value = end > 0 ? rhs[1..end] : rhs[1..];
                return true;
            }

            int comment = rhs.IndexOf('#');
            value = (comment >= 0 ? rhs[..comment] : rhs).Trim();
            return true;
        }

        private static string NormalizeBaseUrl(string url)
        {
            var trimmed = url.Trim().TrimEnd('/');
            if (trimmed.Length == 0) return DefaultBaseUrl;
            if ((trimmed.StartsWith("https://chatgpt.com", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("https://chat.openai.com", StringComparison.OrdinalIgnoreCase))
                && !trimmed.Contains("/backend-api", StringComparison.OrdinalIgnoreCase))
                trimmed += "/backend-api";
            return trimmed;
        }
    }
}

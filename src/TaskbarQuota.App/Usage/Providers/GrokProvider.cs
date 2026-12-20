using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using TaskbarQuota;

namespace TaskbarQuota.Usage.Providers
{
    /// <summary>
    /// Grok (xAI) usage. Detected from the Grok CLI (`irm https://x.ai/cli/install.ps1 | iex`), which
    /// stores an OIDC token in ~/.grok/auth.json. Credits come from the CLI proxy's JSON billing
    /// endpoint and the plan name from its settings endpoint (both need the X-XAI-Token-Auth header).
    /// Ported from the openusage grok plugin (plugins/grok/plugin.js), which is more accurate than
    /// CodexBar here: xAI returns the formatted plan name directly, so SuperGrok / SuperGrok Heavy /
    /// X Premium+ need no client-side tier guessing.
    /// </summary>
    public sealed class GrokProvider : IUsageProvider
    {
        private const string OidcScopePrefix = "https://auth.x.ai::";
        private const string LegacySessionScope = "https://accounts.x.ai/sign-in";
        // The credits format is the response used by current Grok CLI versions.  The
        // unqualified endpoint still returns the legacy monthly shape for some accounts,
        // but free/OIDC accounts can otherwise return a different config (or no usable
        // monthlyLimit at all).
        private const string BillingUrl = "https://cli-chat-proxy.grok.com/v1/billing?format=credits";
        private const string SettingsUrl = "https://cli-chat-proxy.grok.com/v1/settings";
        private const string TokenAuthHeader = "xai-grok-cli";
        // The billing proxy frequently returns a transient "Timeout expired" on a cold call and
        // succeeds on the next try; the first call right after app launch can also hit a cold
        // TLS/DNS stall or HttpClient timeout. Retry several times with a short backoff so the
        // first automatic fetch recovers on its own instead of needing a manual refresh.
        private const int BillingRetries = 8;
        private static readonly TimeSpan BillingRetryDelay = TimeSpan.FromMilliseconds(600);
        private static readonly TimeSpan CliUsageTimeout = TimeSpan.FromSeconds(15);

        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

        public ProviderId Id => ProviderId.Grok;
        public string DisplayName => "Grok";
        public string SessionLabel => "Credits";
        public string WeeklyLabel => "Monthly";
        public BillingKind Billing => BillingKind.Subscription;

        public Task<ProviderFetchResult> FetchUsageAsync(CancellationToken ct = default)
            => FetchUsageWithFallbackAsync(
                async token =>
                {
                    var creds = LoadCredentials();
                    var billing = await FetchBillingAsync(creds.AccessToken, token).ConfigureAwait(false);
                    return (billing, creds);
                },
                TryFetchCliUsageAsync,
                TryFetchPlanAsync,
                ct);

        internal static async Task<ProviderFetchResult> FetchUsageWithFallbackAsync(
            Func<CancellationToken, Task<(BillingSnapshot Billing, Credentials Creds)>> fetchHttpAsync,
            Func<CancellationToken, Task<UsageSnapshot?>> tryFetchCliAsync,
            Func<Credentials, CancellationToken, Task<string?>> tryFetchPlanAsync,
            CancellationToken ct)
        {
            BillingSnapshot billing;
            Credentials creds;
            try
            {
                (billing, creds) = await fetchHttpAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is ProviderException or JsonException)
            {
                ct.ThrowIfCancellationRequested();
                var cliUsage = await tryFetchCliAsync(ct).ConfigureAwait(false);
                if (cliUsage is not null)
                    return new ProviderFetchResult(cliUsage, "grok-cli");

                ExceptionDispatchInfo.Capture(ex).Throw();
                throw;
            }

            var usage = BuildUsageSnapshot(billing, creds.Email);

            // Plan name is best-effort: xAI formats it for us, but a missing field must not fail the fetch.
            var plan = await tryFetchPlanAsync(creds, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(plan))
                usage.LoginMethod = plan;

            return new ProviderFetchResult(usage, "grok-cli");
        }

        internal static UsageSnapshot BuildUsageSnapshot(BillingSnapshot billing, string? email)
        {
            var primary = new RateWindow(
                billing.UsedPercent,
                windowMinutes: billing.IsWeekly ? QuotaWindowLength.Weekly : QuotaWindowLength.Monthly(billing.ResetAt),
                resetAt: billing.ResetAt,
                resetDescription: CodexProvider.FormatResetCountdown(billing.ResetAt),
                label: billing.IsWeekly ? "Weekly" : null);

            var usage = new UsageSnapshot(primary)
            {
                Email = email,
                UsageDashboardUrl = "https://grok.com/?_s=usage",
            };

            // Surface credits the same way GitHub Copilot does: a "Credits" cost meter
            // (remaining against the monthly limit) instead of a plain percent bar.
            if (billing.LimitUnits > 0)
            {
                double remainingCredits = Math.Max(0, billing.LimitUnits - billing.UsedUnits);
                var cost = new CostSnapshot(remainingCredits, "credits", "Credits")
                    .WithLimit(billing.LimitUnits);
                if (billing.ResetAt is { } resetsAt)
                    cost.WithResetsAt(resetsAt);
                usage.Cost = cost;

                // Pay-as-you-go (on-demand) credits beyond the included limit, mirroring Copilot's
                // additional-usage block. On-demand is only consumed once the included limit is spent.
                double onDemandUsed = Math.Max(0, billing.UsedUnits - billing.LimitUnits);
                usage.AdditionalUsage = new AdditionalUsageSnapshot
                {
                    Enabled = billing.OnDemandCapUnits > 0,
                    SpentUsd = onDemandUsed,
                    BudgetUsd = billing.OnDemandCapUnits,
                    IsCredits = true,
                };
            }
            else if (billing.PrepaidBalanceUnits is double prepaid && double.IsFinite(prepaid) && prepaid > 0)
            {
                usage.Cost = new CostSnapshot(prepaid, "credits", "Extra Usage");
            }

            return usage;
        }

        // --- CLI fallback (`grok usage --json`) ---------------------------------------------------

        internal static string? FindCli()
        {
            var directories = Environment.GetEnvironmentVariable("PATH")?.Split(Path.PathSeparator)
                ?? Array.Empty<string>();
            foreach (var entry in directories)
            {
                var directory = entry.Trim().Trim('"');
                if (!Path.IsPathFullyQualified(directory)) continue;
                var executable = Path.Combine(directory, "grok.exe");
                if (IsRealFile(executable)) return executable;
            }

            foreach (var candidate in StandardCliCandidates())
            {
                if (IsRealFile(candidate)) return candidate;
            }

            return null;
        }

        private static IEnumerable<string> StandardCliCandidates()
        {
            var grokHome = Environment.GetEnvironmentVariable("GROK_HOME")?.Trim();
            if (!string.IsNullOrEmpty(grokHome))
                yield return Path.Combine(grokHome, "bin", "grok.exe");

            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            yield return Path.Combine(userProfile, ".grok", "bin", "grok.exe");
            yield return Path.Combine(userProfile, ".local", "bin", "grok.exe");
            yield return Path.Combine(localAppData, "grok", "bin", "grok.exe");
            yield return Path.Combine(localAppData, "Programs", "grok", "grok.exe");
        }

        internal static bool IsRealFile(string path)
        {
            try
            {
                return File.Exists(path) && (File.GetAttributes(path) & FileAttributes.Directory) == 0;
            }
            catch
            {
                return false;
            }
        }

        private static async Task<UsageSnapshot?> TryFetchCliUsageAsync(CancellationToken ct)
        {
            var executable = FindCli();
            if (executable is null)
                return null;

            var json = await RunCliUsageAsync(executable, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json))
                return null;

            try
            {
                using var doc = JsonDocument.Parse(json);
                return ParseCliUsage(doc.RootElement);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static async Task<string?> RunCliUsageAsync(string executable, CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(CliUsageTimeout);
            timeout.Token.ThrowIfCancellationRequested();

            using var process = new Process
            {
                StartInfo = new ProcessStartInfo(executable, "usage --json")
                {
                    WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                },
            };

            try
            {
                process.Start();
            }
            catch (Win32Exception)
            {
                return null;
            }

            try
            {
                process.StandardInput.Close();
                var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
                var error = process.StandardError.ReadToEndAsync(timeout.Token);
                await Task.WhenAll(output, error, process.WaitForExitAsync(timeout.Token))
                    .WaitAsync(timeout.Token)
                    .ConfigureAwait(false);
                if (process.ExitCode != 0)
                    return null;
                return await output.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return null;
            }
            finally
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                catch (Win32Exception) { }
            }
        }

        internal static UsageSnapshot? ParseCliUsage(JsonElement root)
        {
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            var status = StringValue(root, "status");
            if (!string.Equals(status, "ok", StringComparison.OrdinalIgnoreCase))
                return null;

            if (root.TryGetProperty("partialFailure", out var partial)
                && partial.ValueKind is not (JsonValueKind.Null or JsonValueKind.False))
                return null;

            double? rawPercent = NumberValue(root, "usedPercent");
            if (rawPercent is not double percent || !double.IsFinite(percent))
                return null;

            double clamped = Math.Clamp(percent, 0, 100);
            string? period = StringValue(root, "period");
            bool isWeekly = string.Equals(period, "weekly", StringComparison.OrdinalIgnoreCase);

            DateTimeOffset? resetAt = null;
            if (TryDate(root, "resetsAt", out var parsedReset) || TryDate(root, "resetAt", out parsedReset))
                resetAt = parsedReset;

            var primary = new RateWindow(
                clamped,
                windowMinutes: isWeekly ? QuotaWindowLength.Weekly : null,
                resetAt: resetAt,
                resetDescription: CodexProvider.FormatResetCountdown(resetAt),
                label: isWeekly ? "Weekly" : null);

            return new UsageSnapshot(primary)
            {
                UsageDashboardUrl = "https://grok.com/?_s=usage",
            };
        }

        // --- Credits (/v1/billing JSON) ----------------------------------------------------------

        internal sealed record BillingSnapshot(
            double UsedPercent,
            double UsedUnits,
            double LimitUnits,
            double OnDemandCapUnits,
            DateTimeOffset? ResetAt,
            bool IsWeekly = false,
            double? PrepaidBalanceUnits = null);

        private static async Task<BillingSnapshot> FetchBillingAsync(string accessToken, CancellationToken ct)
        {
            Exception? last = null;
            for (int attempt = 0; attempt < BillingRetries; attempt++)
            {
                try
                {
                    return await FetchBillingOnceAsync(accessToken, ct).ConfigureAwait(false);
                }
                catch (ProviderException pe) when (pe.Kind == ProviderErrorKind.Timeout && attempt < BillingRetries - 1)
                {
                    last = pe;
                    await Task.Delay(BillingRetryDelay, ct).ConfigureAwait(false);
                }
            }

            throw last ?? new ProviderException(ProviderErrorKind.Timeout, "Grok billing request timed out.");
        }

        private static async Task<BillingSnapshot> FetchBillingOnceAsync(string accessToken, CancellationToken ct)
        {
            using var request = NewGrokRequest(BillingUrl, accessToken);
            HttpResponseMessage response;
            try
            {
                response = await Http.SendAsync(request, ct).ConfigureAwait(false);
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                // HttpClient.Timeout elapsed (cold start), not a caller cancellation — retry.
                throw new ProviderException(ProviderErrorKind.Timeout, "Grok billing request timed out.");
            }
            catch (HttpRequestException)
            {
                // Cold DNS/TLS/connection failure right after launch — transient, retry.
                throw new ProviderException(ProviderErrorKind.Timeout, "Grok billing connection not ready.");
            }

            using (response)
            {
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new ProviderException(ProviderErrorKind.AuthRequired, "Grok token expired. Run `grok login`.");

            var bodyText = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            // xAI intermittently returns 400 { code:"The operation was cancelled", error:"Timeout expired" }.
            if (!response.IsSuccessStatusCode)
            {
                if (IsTransientBody(bodyText))
                    throw new ProviderException(ProviderErrorKind.Timeout, "Grok billing transient timeout.");
                throw new ProviderException(ProviderErrorKind.Other, $"Grok billing API returned {(int)response.StatusCode}");
            }

            try
            {
                using var doc = JsonDocument.Parse(bodyText);
                return ParseBilling(doc.RootElement);
            }
            catch (JsonException)
            {
                throw new ProviderException(ProviderErrorKind.Parse, "Grok billing response changed.");
            }
            }
        }

        private static bool IsTransientBody(string body)
            => body.Contains("Timeout", StringComparison.OrdinalIgnoreCase)
            || body.Contains("cancelled", StringComparison.OrdinalIgnoreCase)
            || body.Contains("deadline", StringComparison.OrdinalIgnoreCase);

        internal static BillingSnapshot ParseBilling(JsonElement root)
        {
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("config", out var config)
                || config.ValueKind != JsonValueKind.Object)
                throw new ProviderException(ProviderErrorKind.Parse, "Grok billing response changed.");

            double? used = UnitsValue(config, "used");
            double? limit = UnitsValue(config, "monthlyLimit");
            if (used is null || limit is null || limit <= 0)
            {
                // New/free accounts expose the included subscription window instead of
                // monthly credit totals.  An unused window legitimately omits usage, so
                // missing usage means zero here; prepaidBalance is API credit balance and
                // must never be used as the subscription quota.
                if (!config.TryGetProperty("currentPeriod", out var period)
                    || (period.ValueKind != JsonValueKind.Object && period.ValueKind != JsonValueKind.String))
                    throw new ProviderException(ProviderErrorKind.Parse, "Grok billing response changed.");

                double periodPercent = CurrentPeriodPercent(period);
                DateTimeOffset? periodReset = CurrentPeriodDate(config, period,
                    "billingPeriodEnd", "periodEnd", "resetAt", "resetsAt", "end");
                return new BillingSnapshot(
                    periodPercent,
                    UsedUnits: periodPercent,
                    LimitUnits: 0,
                    OnDemandCapUnits: UnitsValue(config, "onDemandCap") ?? 0,
                    ResetAt: periodReset,
                    IsWeekly: IsWeeklyPeriod(period),
                    PrepaidBalanceUnits: PrepaidBalanceValue(config));
            }

            double percent = Math.Clamp(used.Value / limit.Value * 100.0, 0, 100);

            DateTimeOffset? reset = null;
            if (config.TryGetProperty("billingPeriodEnd", out var end) && end.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(end.GetString(), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt))
            {
                reset = dt;
            }

            double onDemandCap = UnitsValue(config, "onDemandCap") ?? 0;
            return new BillingSnapshot(
                percent,
                used.Value,
                limit.Value,
                onDemandCap,
                reset,
                IsWeekly: false,
                PrepaidBalanceUnits: PrepaidBalanceValue(config));
        }

        private static double? PrepaidBalanceValue(JsonElement config)
        {
            foreach (var name in new[] { "prepaidBalance", "prepaid_balance" })
            {
                var value = UnitsValue(config, name) ?? NumberValue(config, name);
                if (value is double balance && double.IsFinite(balance) && balance >= 0)
                    return balance;
            }
            return null;
        }

        private static double CurrentPeriodPercent(JsonElement period)
        {
            if (period.ValueKind != JsonValueKind.Object)
                return 0;

            foreach (var name in new[] { "usedPercent", "percentUsed", "usagePercent", "utilization", "percent" })
            {
                if (NumberValue(period, name) is double value)
                    return Math.Clamp(value <= 1 ? value * 100 : value, 0, 100);
            }

            double? used = UnitsValue(period, "used") ?? NumberValue(period, "used");
            double? limit = UnitsValue(period, "limit") ?? UnitsValue(period, "monthlyLimit")
                ?? NumberValue(period, "limit") ?? NumberValue(period, "monthlyLimit");
            if (used is double u && limit is > 0)
                return Math.Clamp(u / limit.Value * 100, 0, 100);

            // Grok's proto3 response omits the float for a valid, unused period.
            return 0;
        }

        private static bool IsWeeklyPeriod(JsonElement period)
            => period.ValueKind == JsonValueKind.String
                ? string.Equals(period.GetString(), "weekly", StringComparison.OrdinalIgnoreCase)
                : (StringValue(period, "type") ?? StringValue(period, "kind") ?? StringValue(period, "period"))
                    is string value && value.Contains("week", StringComparison.OrdinalIgnoreCase);

        private static DateTimeOffset? CurrentPeriodDate(JsonElement config, JsonElement period, params string[] names)
        {
            foreach (var name in names)
            {
                if (TryDate(period, name, out var periodDate)) return periodDate;
                if (TryDate(config, name, out var configDate)) return configDate;
            }
            return null;
        }

        private static bool TryDate(JsonElement parent, string name, out DateTimeOffset value)
        {
            value = default;
            return parent.ValueKind == JsonValueKind.Object
                && parent.TryGetProperty(name, out var raw) && raw.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(raw.GetString(), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out value);
        }

        private static string? StringValue(JsonElement parent, string name)
            => parent.ValueKind == JsonValueKind.Object
                && parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()?.Trim()
                : null;

        private static double? NumberValue(JsonElement parent, string name)
        {
            if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(name, out var value)) return null;
            return value.ValueKind switch
            {
                JsonValueKind.Number => value.GetDouble(),
                JsonValueKind.String when double.TryParse(value.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed) => parsed,
                _ => null,
            };
        }

        private static double? UnitsValue(JsonElement parent, string name)
        {
            if (parent.ValueKind != JsonValueKind.Object
                || !parent.TryGetProperty(name, out var obj)
                || obj.ValueKind != JsonValueKind.Object)
                return null;
            if (!obj.TryGetProperty("val", out var val))
                return null;
            return val.ValueKind switch
            {
                JsonValueKind.Number => val.GetDouble(),
                JsonValueKind.String when double.TryParse(val.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var v) => v,
                _ => null,
            };
        }

        // --- Plan (/v1/settings JSON) ------------------------------------------------------------

        private static async Task<string?> TryFetchPlanAsync(Credentials creds, CancellationToken ct)
        {
            try
            {
                using var request = NewGrokRequest(SettingsUrl, creds.AccessToken);
                using var response = await Http.SendAsync(request, ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    return PlanFromAuthMode(creds.AuthMode);

                using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
                return PlanFromSettings(doc.RootElement) ?? PlanFromAuthMode(creds.AuthMode);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Diagnostics.Log.Warning(ex, "Grok settings lookup failed");
                return PlanFromAuthMode(creds.AuthMode);
            }
        }

        /// <summary>xAI returns a ready-to-display plan name (e.g. "SuperGrok", "SuperGrok Heavy", "X Premium+").</summary>
        internal static string? PlanFromSettings(JsonElement root)
        {
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("subscription_tier_display", out var tier)
                && tier.ValueKind == JsonValueKind.String
                && tier.GetString()?.Trim() is { Length: > 0 } plan)
            {
                return plan;
            }
            return null;
        }

        private static string? PlanFromAuthMode(string? authMode) => authMode?.ToLowerInvariant() switch
        {
            "oidc" => "SuperGrok",
            "session" => "Session",
            _ => null,
        };

        private static HttpRequestMessage NewGrokRequest(string url, string accessToken)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            request.Headers.TryAddWithoutValidation("X-XAI-Token-Auth", TokenAuthHeader);
            request.Headers.TryAddWithoutValidation("x-grok-client-version", "0.2.93");
            request.Headers.TryAddWithoutValidation("x-grok-client-identifier", "grok-shell");
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.UserAgent.ParseAdd("TaskbarQuota");
            return request;
        }

        // --- Credentials (~/.grok/auth.json) -----------------------------------------------------

        internal sealed record Credentials(string AccessToken, string? Email, string? TeamId, string? AuthMode);

        private static Credentials LoadCredentials()
        {
            var path = GetAuthPath();
            if (!File.Exists(path))
            {
                if (!ProviderInstallDetector.IsInstalled(ProviderId.Grok))
                    throw new ProviderException(ProviderErrorKind.NotInstalled, ProviderInstallDetector.NotInstalledMessage(ProviderId.Grok));

                throw new ProviderException(ProviderErrorKind.AuthRequired, "Grok auth.json not found. Run `grok login`.");
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return ReadCredentials(doc.RootElement);
        }

        internal static Credentials ReadCredentials(JsonElement root)
        {
            if (root.ValueKind != JsonValueKind.Object)
                throw new ProviderException(ProviderErrorKind.Parse, "Grok auth.json is not an object.");

            JsonElement? oidc = null, legacy = null;
            foreach (var entry in root.EnumerateObject())
            {
                if (entry.Value.ValueKind != JsonValueKind.Object) continue;
                if (!entry.Value.TryGetProperty("key", out var key) || key.ValueKind != JsonValueKind.String
                    || string.IsNullOrEmpty(key.GetString()))
                    continue;

                if (entry.Name.StartsWith(OidcScopePrefix, StringComparison.Ordinal))
                    oidc = entry.Value;
                else if (entry.Name == LegacySessionScope || entry.Name.Contains("/sign-in", StringComparison.Ordinal))
                    legacy = entry.Value;
            }

            var chosen = oidc ?? legacy;
            if (chosen is not { } e)
                throw new ProviderException(ProviderErrorKind.AuthRequired, "Grok auth.json contains no usable token. Run `grok login`.");

            string access = e.GetProperty("key").GetString()!;
            string? email = Str(e, "email");
            string? team = Str(e, "team_id");
            string? authMode = Str(e, "auth_mode");
            return new Credentials(access, email, team, authMode);
        }

        private static string? Str(JsonElement obj, string name)
            => obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString()?.Trim() is { Length: > 0 } s ? s : null
                : null;

        private static string GetAuthPath()
        {
            var grokHome = Environment.GetEnvironmentVariable("GROK_HOME")?.Trim();
            if (!string.IsNullOrEmpty(grokHome))
                return Path.Combine(grokHome, "auth.json");
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".grok", "auth.json");
        }
    }
}

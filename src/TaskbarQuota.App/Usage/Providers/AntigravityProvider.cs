using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TaskbarQuota.Usage.Providers
{
    public sealed class AntigravityProvider : IUsageProvider
    {
        private readonly string _snapshotPath;

        public AntigravityProvider() : this(Path.Combine(
            AppStorage.AppDataDirectory, "antigravity-quota.json"))
        {
        }

        internal AntigravityProvider(string snapshotPath) => _snapshotPath = snapshotPath;

        public ProviderId Id => ProviderId.Antigravity;
        public string DisplayName => "Antigravity";
        public string SessionLabel => "Gemini";
        public string WeeklyLabel => "Non-Gemini";
        public BillingKind Billing => BillingKind.Subscription;

        public async Task<ProviderFetchResult> FetchUsageAsync(CancellationToken ct = default)
        {
            try
            {
                await using var stream = new FileStream(_snapshotPath, FileMode.Open, FileAccess.Read,
                    FileShare.Read | FileShare.Delete, bufferSize: 4096, useAsync: true);
                var observedAt = File.GetLastWriteTimeUtc(stream.SafeFileHandle);
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
                if (TryParseStatusLine(document.RootElement, DateTimeOffset.UtcNow, out var snapshot))
                    return new ProviderFetchResult(snapshot, "Antigravity CLI status line", observedAt);
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            catch (JsonException ex)
            {
                throw new ProviderException(ProviderErrorKind.Parse, "Antigravity CLI quota snapshot is invalid.", ex);
            }

            throw new ProviderException(ProviderErrorKind.NotRunning,
                "Waiting for quota from the Antigravity CLI status line. Open the configured CLI and run /usage.");
        }

        // Keep old per-model rows out of the UI when loading snapshots saved by earlier versions.
        internal static bool IsSummaryExtraWindow(NamedRateWindow window)
            => !window.Id.StartsWith("model-", StringComparison.Ordinal);

        internal static bool TryParseStatusLine(JsonElement root, DateTimeOffset now, out UsageSnapshot snapshot)
        {
            snapshot = null!;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("quota", out var quota) || quota.ValueKind != JsonValueKind.Object)
                return false;

            RateWindow? geminiWeekly = null, geminiFiveHour = null, otherWeekly = null, otherFiveHour = null;
            var extraWindows = new List<NamedRateWindow>();
            bool hasQuota = false;
            foreach (var bucket in quota.EnumerateObject())
            {
                string id = bucket.Name.ToLowerInvariant();
                bool weekly = id.EndsWith("-weekly", StringComparison.Ordinal);
                bool fiveHour = id.EndsWith("-5h", StringComparison.Ordinal);
                if ((!weekly && !fiveHour) || bucket.Value.ValueKind != JsonValueKind.Object)
                    continue;

                var data = bucket.Value;
                if (data.TryGetProperty("disabled", out var disabled) && disabled.ValueKind == JsonValueKind.True)
                    continue;
                if (!data.TryGetProperty("remaining_fraction", out var fraction) ||
                    fraction.ValueKind != JsonValueKind.Number || !fraction.TryGetDouble(out var remaining) ||
                    !double.IsFinite(remaining) || remaining is < 0 or > 1)
                    continue;

                DateTimeOffset? resetAt = null;
                if (data.TryGetProperty("reset_time", out var reset) && reset.ValueKind == JsonValueKind.String &&
                    DateTimeOffset.TryParse(reset.GetString(), CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal, out var parsedReset))
                {
                    if (parsedReset <= now) continue;
                    resetAt = parsedReset;
                }

                var window = new RateWindow((1 - remaining) * 100,
                    weekly ? QuotaWindowLength.Weekly : QuotaWindowLength.FiveHours, resetAt,
                    CodexProvider.FormatResetCountdown(resetAt));
                string group = id[..^(weekly ? "-weekly".Length : "-5h".Length)];
                switch (group)
                {
                    case "gemini" when weekly: geminiWeekly = window; break;
                    case "gemini": geminiFiveHour = window; break;
                    case "3p" when weekly: otherWeekly = window; break;
                    case "3p": otherFiveHour = window; break;
                    default:
                        var name = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(group.Replace('-', ' '));
                        extraWindows.Add(new NamedRateWindow(id, $"{name} {(weekly ? "Weekly" : "5h")}", window));
                        break;
                }
                hasQuota = true;
            }

            if (!hasQuota) return false;

            snapshot = new UsageSnapshot(geminiWeekly ?? new RateWindow(0) { IsIncluded = false })
            {
                Secondary = otherWeekly,
                ModelSpecific = geminiFiveHour,
                Monthly = otherFiveHour,
                LoginMethod = root.TryGetProperty("plan_tier", out var tier) && tier.ValueKind == JsonValueKind.String
                    ? tier.GetString() : null,
            };
            snapshot.ExtraRateWindows.AddRange(extraWindows);
            return true;
        }
    }
}

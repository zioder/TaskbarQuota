using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TaskbarQuota.Usage.Providers
{
    public sealed class AntigravityProvider : IUsageProvider
    {
        private static readonly Version UsageCommandVersion = new(1, 5, 22);
        internal const string InstallMessage = "Install Antigravity CLI and sign in to see your quota.";
        private const string CliError = "Could not read Antigravity quota. Check your sign-in by running agy usage.";

        public ProviderId Id => ProviderId.Antigravity;
        public string DisplayName => "Antigravity";
        public string SessionLabel => "Gemini";
        public string WeeklyLabel => "Non-Gemini";
        public BillingKind Billing => BillingKind.Subscription;

        public async Task<ProviderFetchResult> FetchUsageAsync(CancellationToken ct = default)
        {
            var cli = FindCli() ?? throw new ProviderException(ProviderErrorKind.NotInstalled, InstallMessage);

            // Older releases can interpret an unknown subcommand as a model prompt.
            var versionText = await RunCliAsync(cli, "--version", ct).ConfigureAwait(false);
            if (!Version.TryParse(versionText.Trim().Split('-')[0], out var version) || version < UsageCommandVersion)
                throw new ProviderException(ProviderErrorKind.Other, "Update Antigravity CLI to 1.5.22 or later.");

            var json = await RunCliAsync(cli, "usage --json", ct).ConfigureAwait(false);
            try
            {
                using var document = JsonDocument.Parse(json);
                var quota = ParseCliOutput(document.RootElement, DateTimeOffset.UtcNow)
                    ?? throw new ProviderException(ProviderErrorKind.Other, "Antigravity CLI returned no current quota.");
                return new ProviderFetchResult(quota, DisplayName + " CLI");
            }
            catch (JsonException ex)
            {
                throw new ProviderException(ProviderErrorKind.Parse, CliError, ex);
            }
        }

        internal static string? FindCli()
        {
            var directories = Environment.GetEnvironmentVariable("PATH")?.Split(Path.PathSeparator)
                ?? Array.Empty<string>();
            foreach (var entry in directories)
            {
                var directory = entry.Trim().Trim('"');
                if (!Path.IsPathFullyQualified(directory)) continue;
                var executable = Path.Combine(directory, "agy.exe");
                if (File.Exists(executable)) return executable;
            }

            var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "agy", "bin", "agy.exe");
            return File.Exists(installed) ? installed : null;
        }

        private static async Task<string> RunCliAsync(string executable, string arguments, CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            timeout.Token.ThrowIfCancellationRequested();
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo(executable, arguments)
                {
                    WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = System.Text.Encoding.UTF8,
                },
            };
            try
            {
                process.Start();
            }
            catch (Win32Exception ex)
            {
                throw new ProviderException(ProviderErrorKind.Other, CliError, ex);
            }

            try
            {
                process.StandardInput.Close();
                var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
                await Task.WhenAll(output, process.StandardError.ReadToEndAsync(timeout.Token),
                    process.WaitForExitAsync(timeout.Token)).WaitAsync(timeout.Token).ConfigureAwait(false);
                if (process.ExitCode != 0)
                    throw new ProviderException(ProviderErrorKind.Other, CliError);
                return await output.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new ProviderException(ProviderErrorKind.Timeout, "Antigravity CLI timed out while reading quota.");
            }
            finally
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                catch (Win32Exception) { }
            }
        }

        internal static bool HasExpiredQuota(UsageSnapshot usage, DateTimeOffset now)
            => (usage.HasPrimaryWindow && usage.Primary.ResetAt <= now) ||
                usage.Secondary?.ResetAt <= now ||
                usage.ModelSpecific?.ResetAt <= now ||
                usage.Monthly?.ResetAt <= now ||
                usage.ExtraRateWindows.Any(extra => extra.Window.ResetAt <= now);

        internal static UsageSnapshot? ParseCliOutput(JsonElement root, DateTimeOffset now)
        {
            if (ReadString(root, "status") != "SUCCESS" ||
                !root.TryGetProperty("command", out var command) || ReadString(command, "name") != "usage" ||
                !command.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object ||
                !data.TryGetProperty("groups", out var groups) || groups.ValueKind != JsonValueKind.Array)
                throw new JsonException("Invalid Antigravity quota response.");

            var buckets = groups.EnumerateArray().Where(group => group.ValueKind == JsonValueKind.Object &&
                group.TryGetProperty("buckets", out var items) && items.ValueKind == JsonValueKind.Array)
                .SelectMany(group => group.GetProperty("buckets").EnumerateArray());
            return ParseQuota(buckets, now);
        }

        private static string? ReadString(JsonElement element, string property)
            => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) &&
                value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        private static UsageSnapshot? ParseQuota(IEnumerable<JsonElement> buckets, DateTimeOffset now)
        {
            RateWindow? geminiWeekly = null, geminiFiveHour = null, otherWeekly = null, otherFiveHour = null;
            var extraWindows = new List<NamedRateWindow>();
            foreach (var data in buckets)
            {
                string? id = ReadString(data, "id")?.ToLowerInvariant();
                if (id is null) continue;
                bool weekly = id.EndsWith("-weekly", StringComparison.Ordinal);
                bool fiveHour = id.EndsWith("-5h", StringComparison.Ordinal);
                if (!weekly && !fiveHour) continue;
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
            }

            if (geminiWeekly is null && geminiFiveHour is null && otherWeekly is null &&
                otherFiveHour is null && extraWindows.Count == 0)
                return null;

            var snapshot = new UsageSnapshot(geminiWeekly ?? new RateWindow(0) { IsIncluded = false })
            {
                HasPrimaryWindow = geminiWeekly is not null,
                Secondary = otherWeekly,
                ModelSpecific = geminiFiveHour,
                Monthly = otherFiveHour,
            };
            snapshot.ExtraRateWindows.AddRange(extraWindows);
            return snapshot;
        }
    }
}

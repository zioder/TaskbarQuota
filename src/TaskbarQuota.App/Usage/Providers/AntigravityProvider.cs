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
        private readonly string _snapshotPath;
        private readonly bool _useCli;
        private static readonly Version UsageCommandVersion = new(1, 5, 22);
        private const string CliSource = "Antigravity CLI";
        private const string StatusLineSource = "Antigravity CLI status line";
        private const string CliError = "Could not read Antigravity quota. Check your sign-in by running agy usage.";

        public AntigravityProvider() : this(Path.Combine(
            AppStorage.AppDataDirectory, "antigravity-quota.json"), useCli: true)
        {
        }

        internal AntigravityProvider(string snapshotPath, bool useCli = false)
        {
            _snapshotPath = snapshotPath;
            _useCli = useCli;
        }

        internal const string RefreshMessage =
            "Waiting for quota from the Antigravity CLI status line. Open the configured CLI and run /usage.";

        public ProviderId Id => ProviderId.Antigravity;
        public string DisplayName => "Antigravity";
        public string SessionLabel => "Gemini";
        public string WeeklyLabel => "Non-Gemini";
        public BillingKind Billing => BillingKind.Subscription;

        public async Task<ProviderFetchResult> FetchUsageAsync(CancellationToken ct = default)
        {
            if (_useCli)
            {
                var cli = FindCli();
                if (cli is null)
                    throw new ProviderException(ProviderErrorKind.NotInstalled,
                        "Install Antigravity CLI and sign in to see your quota.");

                // Older releases can interpret an unknown subcommand as a model prompt.
                var versionText = await RunCliAsync(cli, "--version", ct).ConfigureAwait(false);
                if (!Version.TryParse(versionText.Trim().Split('-')[0], out var version))
                    throw new ProviderException(ProviderErrorKind.Other, CliError);
                if (version >= UsageCommandVersion)
                {
                    var json = await RunCliAsync(cli, "usage --json", ct).ConfigureAwait(false);
                    try
                    {
                        using var document = JsonDocument.Parse(json);
                        if (TryParseCliOutput(document.RootElement, out var quota))
                        {
                            var current = CurrentQuota(quota, DateTimeOffset.UtcNow);
                            if (current is null)
                                throw new ProviderException(ProviderErrorKind.QuotaAwaitingRefresh,
                                    "Antigravity CLI returned no current quota.");
                            return new ProviderFetchResult(current, CliSource);
                        }
                    }
                    catch (JsonException ex)
                    {
                        throw new ProviderException(ProviderErrorKind.Other, CliError, ex);
                    }
                    throw new ProviderException(ProviderErrorKind.Other, CliError);
                }
            }

            return await ReadStatusLineAsync(ct).ConfigureAwait(false);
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

        private async Task<ProviderFetchResult> ReadStatusLineAsync(CancellationToken ct)
        {
            try
            {
                await using var stream = new FileStream(_snapshotPath, FileMode.Open, FileAccess.Read,
                    FileShare.Read | FileShare.Delete, bufferSize: 4096, useAsync: true);
                var observedAt = File.GetLastWriteTimeUtc(stream.SafeFileHandle);
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
                if (TryParseStatusLine(document.RootElement, out var snapshot))
                {
                    var current = CurrentQuota(snapshot, DateTimeOffset.UtcNow);
                    if (current is null)
                        throw new ProviderException(ProviderErrorKind.QuotaAwaitingRefresh, RefreshMessage)
                        {
                            QuotaAccountId = snapshot.QuotaAccountId,
                        };
                    return new ProviderFetchResult(current, StatusLineSource, observedAt);
                }
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                throw new ProviderException(ProviderErrorKind.Parse, RefreshMessage, ex);
            }

            throw new ProviderException(ProviderErrorKind.NotRunning, RefreshMessage);
        }

        internal bool IsCurrentSnapshot(ProviderFetchResult fetch, DateTimeOffset now)
            => (fetch.SourceLabel == CliSource || IsUnchangedStatusLine(fetch)) &&
                ReferenceEquals(CurrentQuota(fetch.Usage, now), fetch.Usage);

        internal bool IsUnchangedStatusLine(ProviderFetchResult fetch)
        {
            if (fetch.SourceLabel != StatusLineSource) return false;
            try
            {
                return File.GetLastWriteTimeUtc(_snapshotPath) == fetch.FetchedAt.UtcDateTime;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        internal static UsageSnapshot? CurrentQuota(UsageSnapshot snapshot, DateTimeOffset now)
        {
            static bool IsCurrent(RateWindow? window, DateTimeOffset time) =>
                window is not null && (window.ResetAt is not { } reset || reset > time);

            var primary = snapshot.HasPrimaryWindow && snapshot.Primary.IsIncluded && IsCurrent(snapshot.Primary, now);
            var secondary = IsCurrent(snapshot.Secondary, now) ? snapshot.Secondary : null;
            var model = IsCurrent(snapshot.ModelSpecific, now) ? snapshot.ModelSpecific : null;
            var monthly = IsCurrent(snapshot.Monthly, now) ? snapshot.Monthly : null;
            if (!primary && secondary is null && model is null && monthly is null &&
                !snapshot.ExtraRateWindows.Any(extra => IsCurrent(extra.Window, now)))
                return null;
            if (primary == snapshot.HasPrimaryWindow && secondary == snapshot.Secondary &&
                model == snapshot.ModelSpecific && monthly == snapshot.Monthly &&
                snapshot.ExtraRateWindows.All(extra => IsCurrent(extra.Window, now)))
                return snapshot;

            var extras = snapshot.ExtraRateWindows.Where(extra => IsCurrent(extra.Window, now)).ToArray();
            var filtered = new UsageSnapshot(primary ? snapshot.Primary : new RateWindow(0) { IsIncluded = false })
            {
                HasPrimaryWindow = primary,
                Secondary = secondary,
                ModelSpecific = model,
                Monthly = monthly,
                LoginMethod = snapshot.LoginMethod,
                QuotaAccountId = snapshot.QuotaAccountId,
                UsageHistory = snapshot.UsageHistory,
            };
            filtered.ExtraRateWindows.AddRange(extras);
            return filtered;
        }

        // Keep old per-model rows out of the UI when loading snapshots saved by earlier versions.
        internal static bool IsSummaryExtraWindow(NamedRateWindow window)
            => !window.Id.StartsWith("model-", StringComparison.Ordinal);

        internal static bool TryParseStatusLine(JsonElement root, out UsageSnapshot snapshot)
        {
            snapshot = null!;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("quota", out var quota) || quota.ValueKind != JsonValueKind.Object)
                return false;

            snapshot = ParseQuota(quota.EnumerateObject().Select(bucket => (bucket.Name, bucket.Value)));
            snapshot.QuotaAccountId = ReadString(root, "account_id");
            snapshot.LoginMethod = ReadString(root, "plan_tier");
            return true;
        }

        internal static bool TryParseCliOutput(JsonElement root, out UsageSnapshot snapshot)
        {
            snapshot = null!;
            if (root.ValueKind != JsonValueKind.Object || ReadString(root, "status") != "SUCCESS" ||
                !root.TryGetProperty("command", out var command) || ReadString(command, "name") != "usage" ||
                !command.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object ||
                !data.TryGetProperty("groups", out var groups) || groups.ValueKind != JsonValueKind.Array)
                return false;

            var buckets = groups.EnumerateArray().Where(group => group.ValueKind == JsonValueKind.Object &&
                group.TryGetProperty("buckets", out var items) && items.ValueKind == JsonValueKind.Array)
                .SelectMany(group => group.GetProperty("buckets").EnumerateArray());
            snapshot = ParseQuota(buckets.Select(bucket => (ReadString(bucket, "id") ?? string.Empty, bucket)));
            return true;
        }

        private static string? ReadString(JsonElement element, string property)
            => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) &&
                value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        private static UsageSnapshot ParseQuota(IEnumerable<(string Id, JsonElement Data)> buckets)
        {
            RateWindow? geminiWeekly = null, geminiFiveHour = null, otherWeekly = null, otherFiveHour = null;
            var extraWindows = new List<NamedRateWindow>();
            foreach (var bucket in buckets)
            {
                string id = bucket.Id.ToLowerInvariant();
                bool weekly = id.EndsWith("-weekly", StringComparison.Ordinal);
                bool fiveHour = id.EndsWith("-5h", StringComparison.Ordinal);
                if ((!weekly && !fiveHour) || bucket.Data.ValueKind != JsonValueKind.Object)
                    continue;

                var data = bucket.Data;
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

using System;
using System.Collections.Concurrent;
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
        private static readonly TimeSpan DefaultLogMaxAge = TimeSpan.FromHours(24);
        private const int DefaultMaxRetainedLogs = 10;
        private static readonly ConcurrentDictionary<CliVersionCacheKey, bool> VerifiedVersionCache = new();
        private static readonly string[] MiseToolDirectoryNames = ["antigravity-cli", "antigravity", "agy"];

        internal const string InstallMessage = "Install Antigravity CLI and sign in to see your quota.";
        private const string CliError = "Could not read Antigravity quota. Check your sign-in by running agy usage.";

        private readonly record struct CliVersionCacheKey(string ExecutablePath, DateTime LastWriteTimeUtc, long FileLength);

        public ProviderId Id => ProviderId.Antigravity;
        public string DisplayName => "Antigravity";
        public string SessionLabel => "Gemini";
        public string WeeklyLabel => "Other";
        public BillingKind Billing => BillingKind.Subscription;

        public async Task<ProviderFetchResult> FetchUsageAsync(CancellationToken ct = default)
        {
            var cli = FindCli() ?? throw new ProviderException(ProviderErrorKind.NotInstalled, InstallMessage);

            // Older releases can interpret an unknown subcommand as a model prompt.
            await EnsureSupportedVersionAsync(cli, RunCliAsync, ct).ConfigureAwait(false);

            string json;
            try
            {
                json = await RunCliAsync(cli, "usage --json", ct).ConfigureAwait(false);
            }
            finally
            {
                CleanupOldLogs();
            }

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

        internal static void ResetVersionCacheForTesting() => VerifiedVersionCache.Clear();

        internal static async Task EnsureSupportedVersionAsync(
            string cli,
            Func<string, string, CancellationToken, Task<string>> runCliAsync,
            CancellationToken ct)
        {
            CliVersionCacheKey? cacheKey = TryCreateVersionCacheKey(cli);
            if (cacheKey is { } key && VerifiedVersionCache.TryGetValue(key, out bool verified) && verified)
                return;

            var versionText = await runCliAsync(cli, "--version", ct).ConfigureAwait(false);
            if (!Version.TryParse(versionText.Trim().Split('-')[0], out var version) || version < UsageCommandVersion)
                throw new ProviderException(ProviderErrorKind.Other, "Update Antigravity CLI to 1.5.22 or later.");

            if (cacheKey is { } validKey)
            {
                foreach (var existing in VerifiedVersionCache.Keys)
                {
                    if (string.Equals(existing.ExecutablePath, validKey.ExecutablePath, StringComparison.OrdinalIgnoreCase) &&
                        existing != validKey)
                    {
                        VerifiedVersionCache.TryRemove(existing, out _);
                    }
                }
                VerifiedVersionCache[validKey] = true;
            }
        }

        private static CliVersionCacheKey? TryCreateVersionCacheKey(string executablePath)
        {
            try
            {
                var fullPath = Path.GetFullPath(executablePath);
                if (IsShimPath(fullPath)) return null;
                var info = new FileInfo(fullPath);
                if (!info.Exists) return null;
                return new CliVersionCacheKey(fullPath, info.LastWriteTimeUtc, info.Length);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return null;
            }
        }

        private static bool IsShimPath(string fullPath)
        {
            var ext = Path.GetExtension(fullPath);
            if (ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".bat", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".ps1", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            foreach (var segment in fullPath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            {
                if (segment.Equals("shims", StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        internal static string? FindCli() => FindCli(
            Environment.GetEnvironmentVariable("PATH"),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetEnvironmentVariable("MISE_DATA_DIR"));

        internal static string? FindCli(
            string? pathEnv,
            string? localAppData,
            string? userProfile,
            string? miseDataDir = null)
        {
            var directories = pathEnv?.Split(Path.PathSeparator) ?? Array.Empty<string>();
            foreach (var entry in directories)
            {
                var directory = entry.Trim().Trim('"');
                if (!Path.IsPathFullyQualified(directory)) continue;
                var executable = Path.Combine(directory, "agy.exe");
                if (IsRegularFile(executable)) return executable;
            }

            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                var installed = Path.Combine(localAppData, "agy", "bin", "agy.exe");
                if (IsRegularFile(installed)) return installed;
            }

            return FindMiseCli(localAppData, userProfile, miseDataDir);
        }

        private static string? FindMiseCli(string? localAppData, string? userProfile, string? miseDataDir)
        {
            var dataRoots = new List<string>();
            if (!string.IsNullOrWhiteSpace(miseDataDir) && Path.IsPathFullyQualified(miseDataDir))
                dataRoots.Add(miseDataDir);
            if (!string.IsNullOrWhiteSpace(localAppData))
                dataRoots.Add(Path.Combine(localAppData, "mise"));
            if (!string.IsNullOrWhiteSpace(userProfile))
                dataRoots.Add(Path.Combine(userProfile, ".local", "share", "mise"));

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var uniqueRoots = dataRoots.Where(r => seen.Add(r)).ToList();

            // Prefer resolved install binaries over shims (shims may trigger trust prompts).
            foreach (var dataRoot in uniqueRoots)
            {
                var installsRoot = Path.Combine(dataRoot, "installs");
                if (!Directory.Exists(installsRoot)) continue;

                foreach (var toolName in MiseToolDirectoryNames)
                {
                    var candidate = FindCliInMiseToolDirectory(Path.Combine(installsRoot, toolName));
                    if (candidate is not null) return candidate;
                }
            }

            foreach (var dataRoot in uniqueRoots)
            {
                var shim = Path.Combine(dataRoot, "shims", "agy.exe");
                if (IsRegularFile(shim)) return shim;
            }

            return null;
        }

        private static string? FindCliInMiseToolDirectory(string toolDirectory)
        {
            if (!Directory.Exists(toolDirectory)) return null;

            foreach (var latestPath in new[]
            {
                Path.Combine(toolDirectory, "latest", "bin", "agy.exe"),
                Path.Combine(toolDirectory, "latest", "agy.exe"),
            })
            {
                if (IsRegularFile(latestPath)) return latestPath;
            }

            try
            {
                var versionDirs = new DirectoryInfo(toolDirectory)
                    .EnumerateDirectories()
                    .OrderByDescending(d => ParseMiseSemVer(d.Name))
                    .ThenByDescending(d => d.Name, StringComparer.OrdinalIgnoreCase);

                foreach (var dir in versionDirs)
                {
                    var binCandidate = Path.Combine(dir.FullName, "bin", "agy.exe");
                    if (IsRegularFile(binCandidate)) return binCandidate;
                    var rootCandidate = Path.Combine(dir.FullName, "agy.exe");
                    if (IsRegularFile(rootCandidate)) return rootCandidate;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            return null;
        }

        private readonly struct MiseSemVer(Version core, string? prerelease) : IComparable<MiseSemVer>
        {
            public Version Core { get; } = core;
            public string? Prerelease { get; } = prerelease;

            public int CompareTo(MiseSemVer other)
            {
                int coreCmp = Core.CompareTo(other.Core);
                if (coreCmp != 0) return coreCmp;

                bool thisRelease = string.IsNullOrEmpty(Prerelease);
                bool otherRelease = string.IsNullOrEmpty(other.Prerelease);
                if (thisRelease && otherRelease) return 0;
                if (thisRelease) return 1;
                if (otherRelease) return -1;

                var a = Prerelease!.Split('.');
                var b = other.Prerelease!.Split('.');
                int len = Math.Min(a.Length, b.Length);
                for (int i = 0; i < len; i++)
                {
                    bool aNum = long.TryParse(a[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out long av);
                    bool bNum = long.TryParse(b[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out long bv);
                    int cmp = (aNum, bNum) switch
                    {
                        (true, true) => av.CompareTo(bv),
                        (true, false) => -1,
                        (false, true) => 1,
                        _ => StringComparer.OrdinalIgnoreCase.Compare(a[i], b[i]),
                    };
                    if (cmp != 0) return cmp;
                }
                return a.Length.CompareTo(b.Length);
            }
        }

        private static MiseSemVer ParseMiseSemVer(string name)
        {
            var trimmed = name.TrimStart('v', 'V').Split('+', 2)[0];
            var dash = trimmed.IndexOf('-');
            var corePart = dash >= 0 ? trimmed[..dash] : trimmed;
            var prerelease = dash >= 0 ? trimmed[(dash + 1)..] : null;
            return Version.TryParse(corePart, out var version)
                ? new MiseSemVer(version, prerelease)
                : new MiseSemVer(new Version(0, 0), prerelease);
        }

        private static bool IsRegularFile(string path)
        {
            try
            {
                if (!File.Exists(path)) return false;
                return (File.GetAttributes(path) & FileAttributes.Directory) == 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return false;
            }
        }

        internal static string DefaultLogRootDirectory()
            => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity-cli");

        internal static int CleanupOldLogs(
            string? rootDirectory = null,
            Func<bool>? isProcessRunning = null,
            TimeSpan? maxAge = null,
            int? maxRetained = null,
            DateTimeOffset? now = null,
            Func<string, string, (bool Ok, string? Target)>? resolveActiveTarget = null)
        {
            if ((isProcessRunning ?? IsAnotherAgyProcessRunning)())
                return 0;

            var root = rootDirectory ?? DefaultLogRootDirectory();
            var logDirectory = Path.Combine(root, "log");
            if (!Directory.Exists(logDirectory))
                return 0;

            var activeLinkPath = Path.Combine(root, "cli.log");
            var (resolvedOk, activeTarget) = (resolveActiveTarget ?? TryResolveActiveLogTarget)(activeLinkPath, root);
            if (!resolvedOk)
                return 0;
            var cutoff = (now ?? DateTimeOffset.UtcNow) - (maxAge ?? DefaultLogMaxAge);
            var keepCount = Math.Max(0, maxRetained ?? DefaultMaxRetainedLogs);

            int deleted = 0;
            try
            {
                var files = new DirectoryInfo(logDirectory)
                    .EnumerateFiles("cli-*.log", SearchOption.TopDirectoryOnly)
                    .Where(f => (f.Attributes & FileAttributes.Directory) == 0)
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .ToList();

                int retainedNonActive = 0;
                foreach (var file in files)
                {
                    var fullPath = Path.GetFullPath(file.FullName);
                    if (activeTarget is not null &&
                        string.Equals(fullPath, activeTarget, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    bool expired = file.LastWriteTimeUtc < cutoff.UtcDateTime;
                    if (!expired && retainedNonActive < keepCount)
                    {
                        retainedNonActive++;
                        continue;
                    }

                    try
                    {
                        file.Delete();
                        deleted++;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            return deleted;
        }

        private static (bool Ok, string? Target) TryResolveActiveLogTarget(string linkPath, string rootDirectory)
        {
            try
            {
                var info = new FileInfo(linkPath);
                if (!info.Exists && info.LinkTarget is null)
                    return (true, null);
                if (info.LinkTarget is { Length: > 0 } target)
                    return (true, Path.GetFullPath(target, rootDirectory));
                return (true, null);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return (false, null);
            }
        }

        private static bool IsAnotherAgyProcessRunning()
        {
            try
            {
                var processes = Process.GetProcessesByName("agy");
                bool running = processes.Length > 0;
                foreach (var process in processes)
                    process.Dispose();
                return running;
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or PlatformNotSupportedException)
            {
                return true;
            }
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

        /// <summary>
        /// The part of an earlier reading that still holds: windows that have reset since are dropped and the
        /// remaining countdowns are recomputed. Null when nothing is left.
        /// </summary>
        internal static UsageSnapshot? CurrentQuota(UsageSnapshot usage, DateTimeOffset now)
        {
            RateWindow? Current(RateWindow? window)
                => window is null || window.ResetAt <= now ? null
                    : new RateWindow(window.UsedPercent, window.WindowMinutes, window.ResetAt,
                        ResetTimeFormatter.FormatCountdown(window.ResetAt, now), window.Label);

            var primary = usage.HasPrimaryWindow ? Current(usage.Primary) : null;
            var current = new UsageSnapshot(primary ?? new RateWindow(0) { IsIncluded = false })
            {
                HasPrimaryWindow = primary is not null,
                Secondary = Current(usage.Secondary),
                ModelSpecific = Current(usage.ModelSpecific),
                Monthly = Current(usage.Monthly),
                UsageHistory = usage.UsageHistory,
            };
            foreach (var extra in usage.ExtraRateWindows)
                if (Current(extra.Window) is { } window)
                    current.ExtraRateWindows.Add(new NamedRateWindow(extra.Id, extra.Title, window));

            return primary is null && current.Secondary is null && current.ModelSpecific is null &&
                current.Monthly is null && current.ExtraRateWindows.Count == 0 ? null : current;
        }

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
                    ResetTimeFormatter.FormatCountdown(resetAt));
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

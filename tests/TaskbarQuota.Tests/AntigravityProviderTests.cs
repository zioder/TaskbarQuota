using System.Text.Json;
using TaskbarQuota.Controls;
using TaskbarQuota.Usage;
using TaskbarQuota.Usage.Providers;
using TaskbarQuota.ViewModels;

namespace TaskbarQuota.Tests;

public class AntigravityProviderTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);

    private const string CliUsage = """
        {"status":"SUCCESS","command":{"name":"usage","data":{"groups":[
            {"buckets":[{"id":"gemini-weekly","remaining_fraction":0.6,"reset_time":"2026-12-06T10:00:00Z"},
                        {"id":"gemini-5h","remaining_fraction":0.25,"reset_time":"2026-12-02T14:00:00Z"}]},
            {"buckets":[{"id":"3p-weekly","remaining_fraction":0},
                        {"id":"3p-5h","remaining_fraction":1},
                        {"id":"argon-weekly","remaining_fraction":0.7}]}
        ]}}}
        """;

    [Fact]
    public void CliOutput_MapsWeeklyFiveHourAndStandaloneBuckets()
    {
        using var document = JsonDocument.Parse(CliUsage);
        var quota = Assert.IsType<UsageSnapshot>(AntigravityProvider.ParseCliOutput(document.RootElement, Now));

        Assert.Equal(40, quota.Primary.UsedPercent, 3);
        Assert.Equal(Now.AddDays(4), quota.Primary.ResetAt);
        Assert.Equal(75, quota.ModelSpecific!.UsedPercent, 3);
        Assert.Equal(100, quota.Secondary!.UsedPercent, 3);
        Assert.Equal(0, quota.Monthly!.UsedPercent, 3);
        var argon = Assert.Single(quota.ExtraRateWindows);
        Assert.Equal("Argon Weekly", argon.Title);
        Assert.Equal(30, argon.Window.UsedPercent, 3);
        Assert.False(AntigravityProvider.HasExpiredQuota(quota, Now));
        Assert.True(AntigravityProvider.HasExpiredQuota(quota, Now.AddHours(4)));
    }

    [Fact]
    public void CliOutput_SkipsExpiredDisabledAndAmountOnlyBuckets()
    {
        using var document = JsonDocument.Parse("""
            {"status":"SUCCESS","command":{"name":"usage","data":{"groups":[{"buckets":[
                {"id":"gemini-weekly","remaining_fraction":0.2,"reset_time":"2026-12-02T09:00:00Z"},
                {"id":"gemini-5h","remaining_fraction":0.5,"reset_time":"2026-12-02T14:00:00Z"},
                {"id":"3p-weekly","remaining_amount":25},
                {"id":"3p-5h","remaining_fraction":0.3,"disabled":true}
            ]}]}}}
            """);
        var quota = Assert.IsType<UsageSnapshot>(AntigravityProvider.ParseCliOutput(document.RootElement, Now));
        Assert.False(quota.HasPrimaryWindow);
        Assert.Null(quota.Secondary);
        Assert.Null(quota.Monthly);
        var result = UsageResult.Success(ProviderId.Antigravity, new AntigravityProvider(),
            new ProviderFetchResult(quota, "Antigravity CLI"));
        Assert.Equal(new[] { "5h" }, WidgetSummary.BuildRowLabelsForTesting(result, quota));
        Assert.Null(AntigravityProvider.ParseCliOutput(document.RootElement, Now.AddHours(4)));
    }

    [Fact]
    public void CliOutput_EmptyGroupsHaveNoQuotaWindows()
    {
        using var document = JsonDocument.Parse("""
            {"status":"SUCCESS","command":{"name":"usage","data":{"groups":[]}}}
            """);
        Assert.Null(AntigravityProvider.ParseCliOutput(document.RootElement, Now));
    }

    [Fact]
    public void QuotaTooltip_IncludesFiveHourPercentageAndResetWithoutAWeeklyWindow()
    {
        var usage = new UsageSnapshot(new RateWindow(25))
        {
            HasPrimaryWindow = false,
            ModelSpecific = new RateWindow(50, 300, Now.AddHours(2), "2h"),
        };

        Assert.Equal("Gemini 5h: 50% (resets 2h)", WidgetSummary.BuildAntigravityQuotaTooltip(usage, false));

        usage.HasPrimaryWindow = true;
        Assert.Equal(new[] { "Gemini 5h: 50% (resets 2h)", "Gemini Weekly: 25%" },
            WidgetSummary.BuildAntigravityQuotaTooltip(usage, false).Split('\n'));
    }

    [Fact]
    public void WidgetRows_ForAntigravity_ShowsArgonSummaryExtraByDefaultAndRespectsRowExtraToggle()
    {
        WidgetSettingsService.ResetRowVisibilityForTesting();
        try
        {
            using var document = JsonDocument.Parse(CliUsage);
            var usage = Assert.IsType<UsageSnapshot>(AntigravityProvider.ParseCliOutput(document.RootElement, Now));
            var result = UsageResult.Success(ProviderId.Antigravity, new AntigravityProvider(), new ProviderFetchResult(usage, "local"));

            var defaultLabels = WidgetSummary.BuildRowLabelsForTesting(result, usage);
            Assert.Equal(new[] { "5h", "Weekly", "5h", "Weekly", "Argon Weekly" }, defaultLabels);
            Assert.Equal(5, WidgetSummary.CountRenderedRows(result));

            WidgetSettingsService.SetRowVisibleForTesting(ProviderId.Antigravity, WidgetSettingsService.RowExtra, false);
            var hiddenExtraLabels = WidgetSummary.BuildRowLabelsForTesting(result, usage);
            Assert.Equal(new[] { "5h", "Weekly", "5h", "Weekly" }, hiddenExtraLabels);
            Assert.Equal(4, WidgetSummary.CountRenderedRows(result));
        }
        finally
        {
            WidgetSettingsService.ResetRowVisibilityForTesting();
        }
    }

    [Fact]
    public void FamilyLabels_UseOtherInsteadOfNonGemini()
    {
        var provider = new AntigravityProvider();
        Assert.Equal("Gemini", provider.SessionLabel);
        Assert.Equal("Other", provider.WeeklyLabel);

        var rowOptions = WidgetSettingsService.RowOptions(ProviderId.Antigravity);
        Assert.Equal(
            new[]
            {
                (WidgetSettingsService.RowModelSpecific, "Gemini 5h"),
                (WidgetSettingsService.RowPrimary, "Gemini Weekly"),
                (WidgetSettingsService.RowMonthly, "Other 5h"),
                (WidgetSettingsService.RowSecondary, "Other Weekly"),
                (WidgetSettingsService.RowExtra, "Argon / extra rows"),
            },
            rowOptions.Select(o => (o.Id, o.Label)).ToArray());
        Assert.DoesNotContain(rowOptions, o => o.Label.Contains("Non-Gemini", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void CardBarSpecs_OrdersFiveHourAboveWeeklyWhilePreservingRowIds()
    {
        using var document = JsonDocument.Parse(CliUsage);
        var usage = Assert.IsType<UsageSnapshot>(AntigravityProvider.ParseCliOutput(document.RootElement, Now));

        var specs = ProviderCardViewModel.BuildAntigravityBarSpecs(usage);

        Assert.Equal(
            new[]
            {
                (WidgetSettingsService.RowModelSpecific, "Gemini 5h", 75d),
                (WidgetSettingsService.RowPrimary, "Gemini Weekly", 40d),
                (WidgetSettingsService.RowMonthly, "Other 5h", 0d),
                (WidgetSettingsService.RowSecondary, "Other Weekly", 100d),
                (WidgetSettingsService.RowExtra, "Argon Weekly", 30d),
            },
            specs.Select(s => (s.WidgetRowId, s.Label, Math.Round(s.Window.UsedPercent, 3))).ToArray());
    }

    [Fact]
    public void CardBarSpecs_OmitsMissingWindowsWithoutDisturbingOrder()
    {
        var usage = new UsageSnapshot(new RateWindow(0) { IsIncluded = false })
        {
            HasPrimaryWindow = false,
            ModelSpecific = new RateWindow(20, QuotaWindowLength.FiveHours),
            Secondary = new RateWindow(60, QuotaWindowLength.Weekly),
            Monthly = null,
        };

        var specs = ProviderCardViewModel.BuildAntigravityBarSpecs(usage);

        Assert.Equal(
            new[]
            {
                (WidgetSettingsService.RowModelSpecific, "Gemini 5h"),
                (WidgetSettingsService.RowSecondary, "Other Weekly"),
            },
            specs.Select(s => (s.WidgetRowId, s.Label)).ToArray());
    }

    [Fact]
    public void CleanupOldLogs_PreservesActiveLinkTargetAndRemovesExpiredLogs()
    {
        var tempRoot = CreateTempDirectory();
        try
        {
            var logDir = Path.Combine(tempRoot, "log");
            Directory.CreateDirectory(logDir);

            var activeLog = Path.Combine(logDir, "cli-20261220_100000.log");
            var oldLog = Path.Combine(logDir, "cli-20261210_100000.log");
            var recentLog = Path.Combine(logDir, "cli-20261220_090000.log");
            var unrelatedFile = Path.Combine(logDir, "notes.txt");

            File.WriteAllText(activeLog, "active");
            File.WriteAllText(oldLog, "old");
            File.WriteAllText(recentLog, "recent");
            File.WriteAllText(unrelatedFile, "keep");

            // Even with an expired timestamp, the active cli.log target must survive.
            File.SetLastWriteTimeUtc(activeLog, Now.AddDays(-10).UtcDateTime);
            File.SetLastWriteTimeUtc(oldLog, Now.AddDays(-5).UtcDateTime);
            File.SetLastWriteTimeUtc(recentLog, Now.AddHours(-1).UtcDateTime);

            var activeLink = Path.Combine(tempRoot, "cli.log");
            bool symlinkCreated = false;
            try
            {
                File.CreateSymbolicLink(activeLink, Path.Combine("log", "cli-20261220_100000.log"));
                symlinkCreated = true;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
            }

            int deleted = AntigravityProvider.CleanupOldLogs(
                rootDirectory: tempRoot,
                isProcessRunning: () => false,
                maxAge: TimeSpan.FromHours(24),
                maxRetained: 10,
                now: Now,
                resolveActiveTarget: symlinkCreated ? null : (_, _) => (true, Path.GetFullPath(activeLog)));

            Assert.Equal(1, deleted);
            if (symlinkCreated)
                Assert.True(File.Exists(activeLink));
            Assert.True(File.Exists(activeLog));
            Assert.False(File.Exists(oldLog));
            Assert.True(File.Exists(recentLog));
            Assert.True(File.Exists(unrelatedFile));
        }
        finally
        {
            DeleteTempDirectory(tempRoot);
        }
    }

    [Fact]
    public void CleanupOldLogs_SkipsWhenActiveLinkTargetResolutionFails()
    {
        var tempRoot = CreateTempDirectory();
        try
        {
            var logDir = Path.Combine(tempRoot, "log");
            Directory.CreateDirectory(logDir);

            var oldLog = Path.Combine(logDir, "cli-20261210_100000.log");
            File.WriteAllText(oldLog, "old");
            File.SetLastWriteTimeUtc(oldLog, Now.AddDays(-5).UtcDateTime);

            int deleted = AntigravityProvider.CleanupOldLogs(
                rootDirectory: tempRoot,
                isProcessRunning: () => false,
                maxAge: TimeSpan.FromHours(24),
                maxRetained: 0,
                now: Now,
                resolveActiveTarget: (_, _) => (false, null));

            Assert.Equal(0, deleted);
            Assert.True(File.Exists(oldLog));
        }
        finally
        {
            DeleteTempDirectory(tempRoot);
        }
    }

    [Fact]
    public void CleanupOldLogs_SkipsWhenAgyProcessIsRunning()
    {
        var tempRoot = CreateTempDirectory();
        try
        {
            var logDir = Path.Combine(tempRoot, "log");
            Directory.CreateDirectory(logDir);

            var oldLog = Path.Combine(logDir, "cli-20261210_100000.log");
            File.WriteAllText(oldLog, "old");
            File.SetLastWriteTimeUtc(oldLog, Now.AddDays(-5).UtcDateTime);

            int deleted = AntigravityProvider.CleanupOldLogs(
                rootDirectory: tempRoot,
                isProcessRunning: () => true,
                maxAge: TimeSpan.FromHours(24),
                maxRetained: 1,
                now: Now);

            Assert.Equal(0, deleted);
            Assert.True(File.Exists(oldLog));
        }
        finally
        {
            DeleteTempDirectory(tempRoot);
        }
    }

    [Fact]
    public void FindCli_PrefersPathThenLocalAppDataThenMiseInstallOverShim_AndSkipsDirectories()
    {
        var tempRoot = CreateTempDirectory();
        try
        {
            var pathDir = Path.Combine(tempRoot, "path");
            var localAppData = Path.Combine(tempRoot, "local");
            var userProfile = Path.Combine(tempRoot, "home");

            // Directory named agy.exe on PATH must be ignored.
            Directory.CreateDirectory(Path.Combine(pathDir, "agy.exe"));

            var shimExe = Path.Combine(localAppData, "mise", "shims", "agy.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(shimExe)!);
            File.WriteAllText(shimExe, "shim");

            var miseV1Exe = Path.Combine(userProfile, ".local", "share", "mise", "installs", "antigravity-cli", "1.5.22", "bin", "agy.exe");
            var miseV2Exe = Path.Combine(userProfile, ".local", "share", "mise", "installs", "antigravity-cli", "1.5.30", "bin", "agy.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(miseV1Exe)!);
            Directory.CreateDirectory(Path.GetDirectoryName(miseV2Exe)!);
            File.WriteAllText(miseV1Exe, "v1");
            File.WriteAllText(miseV2Exe, "v2");

            // Falls back to highest mise install version over shim.
            Assert.Equal(miseV2Exe, AntigravityProvider.FindCli(pathDir, localAppData, userProfile));

            // latest symlink/folder wins over version directory.
            var miseLatestExe = Path.Combine(userProfile, ".local", "share", "mise", "installs", "antigravity-cli", "latest", "bin", "agy.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(miseLatestExe)!);
            File.WriteAllText(miseLatestExe, "latest");
            Assert.Equal(miseLatestExe, AntigravityProvider.FindCli(pathDir, localAppData, userProfile));

            // %LOCALAPPDATA%\agy\bin\agy.exe wins over mise.
            var localExe = Path.Combine(localAppData, "agy", "bin", "agy.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(localExe)!);
            File.WriteAllText(localExe, "local");
            Assert.Equal(localExe, AntigravityProvider.FindCli(pathDir, localAppData, userProfile));

            // Regular file on PATH wins over %LOCALAPPDATA%\agy\bin\agy.exe.
            var validPathDir = Path.Combine(tempRoot, "path2");
            var pathExe = Path.Combine(validPathDir, "agy.exe");
            Directory.CreateDirectory(validPathDir);
            File.WriteAllText(pathExe, "path");
            Assert.Equal(pathExe, AntigravityProvider.FindCli($"{pathDir};{validPathDir}", localAppData, userProfile));
        }
        finally
        {
            DeleteTempDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task EnsureSupportedVersionAsync_CachesPerFileMetadataAndInvalidatesOnChange()
    {
        AntigravityProvider.ResetVersionCacheForTesting();
        var tempRoot = CreateTempDirectory();
        try
        {
            var fakeCli = Path.Combine(tempRoot, "agy.exe");
            File.WriteAllText(fakeCli, "binary-v1");

            int calls = 0;
            Task<string> RunVersion(string exe, string args, CancellationToken ct)
            {
                calls++;
                Assert.Equal("--version", args);
                return Task.FromResult("1.5.30");
            }

            await AntigravityProvider.EnsureSupportedVersionAsync(fakeCli, RunVersion, CancellationToken.None);
            await AntigravityProvider.EnsureSupportedVersionAsync(fakeCli, RunVersion, CancellationToken.None);
            Assert.Equal(1, calls);

            // Mtime change invalidates cache.
            File.SetLastWriteTimeUtc(fakeCli, File.GetLastWriteTimeUtc(fakeCli).AddMinutes(1));
            await AntigravityProvider.EnsureSupportedVersionAsync(fakeCli, RunVersion, CancellationToken.None);
            Assert.Equal(2, calls);

            // Size change invalidates cache even if mtime is restored.
            var mtime = File.GetLastWriteTimeUtc(fakeCli);
            File.WriteAllText(fakeCli, "binary-v1-larger");
            File.SetLastWriteTimeUtc(fakeCli, mtime);
            await AntigravityProvider.EnsureSupportedVersionAsync(fakeCli, RunVersion, CancellationToken.None);
            Assert.Equal(3, calls);
        }
        finally
        {
            AntigravityProvider.ResetVersionCacheForTesting();
            DeleteTempDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task EnsureSupportedVersionAsync_DoesNotCacheMiseShimVersion()
    {
        AntigravityProvider.ResetVersionCacheForTesting();
        var tempRoot = CreateTempDirectory();
        try
        {
            var shimCli = Path.Combine(tempRoot, "mise", "shims", "agy.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(shimCli)!);
            File.WriteAllText(shimCli, "shim-launcher");

            string reportedVersion = "1.5.30";
            int calls = 0;
            Task<string> RunVersion(string exe, string args, CancellationToken ct)
            {
                calls++;
                return Task.FromResult(reportedVersion);
            }

            await AntigravityProvider.EnsureSupportedVersionAsync(shimCli, RunVersion, CancellationToken.None);
            reportedVersion = "1.5.21";

            await Assert.ThrowsAsync<ProviderException>(
                () => AntigravityProvider.EnsureSupportedVersionAsync(shimCli, RunVersion, CancellationToken.None));
            Assert.Equal(2, calls);
        }
        finally
        {
            AntigravityProvider.ResetVersionCacheForTesting();
            DeleteTempDirectory(tempRoot);
        }
    }

    [Fact]
    public void FindCli_PrefersReleaseVersionOverPrereleaseInMiseInstalls()
    {
        var tempRoot = CreateTempDirectory();
        try
        {
            var localAppData = Path.Combine(tempRoot, "local");
            var userProfile = Path.Combine(tempRoot, "home");
            var prereleaseExe = Path.Combine(userProfile, ".local", "share", "mise", "installs", "antigravity-cli", "1.5.30-beta.1", "bin", "agy.exe");
            var releaseExe = Path.Combine(userProfile, ".local", "share", "mise", "installs", "antigravity-cli", "1.5.30", "bin", "agy.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(prereleaseExe)!);
            Directory.CreateDirectory(Path.GetDirectoryName(releaseExe)!);
            File.WriteAllText(prereleaseExe, "beta");
            File.WriteAllText(releaseExe, "release");

            Assert.Equal(releaseExe, AntigravityProvider.FindCli(null, localAppData, userProfile));
        }
        finally
        {
            DeleteTempDirectory(tempRoot);
        }
    }

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"taskbarquota-agy-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteTempDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
        }
    }

}

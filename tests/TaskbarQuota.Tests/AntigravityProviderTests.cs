using System.Text.Json;
using TaskbarQuota.Controls;
using TaskbarQuota.Services;
using TaskbarQuota.Usage;
using TaskbarQuota.Usage.Providers;

namespace TaskbarQuota.Tests;

public class AntigravityProviderTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);

    private const string ProStatusLine = """
        {
          "plan_tier": "Pro",
          "quota": {
            "gemini-weekly": { "remaining_fraction": 0.6, "reset_time": "2026-12-06T10:00:00Z" },
            "gemini-5h": { "remaining_fraction": 0.25, "reset_time": "2026-12-02T14:00:00Z" },
            "3p-weekly": { "remaining_fraction": 0, "reset_time": "2026-12-06T10:00:00Z" },
            "3p-5h": { "remaining_fraction": 1, "reset_time": "2026-12-02T14:00:00Z" },
            "argon-weekly": { "remaining_fraction": 0.7, "reset_time": "2026-12-06T10:00:00Z" }
          }
        }
        """;

    [Fact]
    public void StatusLine_MapsWeeklyFiveHourAndStandaloneBuckets()
    {
        using var document = JsonDocument.Parse(ProStatusLine);
        Assert.True(AntigravityProvider.TryParseStatusLine(document.RootElement, out var snapshot));

        Assert.Equal("Pro", snapshot.LoginMethod);
        Assert.Equal(40, snapshot.Primary.UsedPercent, 3);
        Assert.Equal(75, snapshot.ModelSpecific!.UsedPercent, 3);
        Assert.Equal(100, snapshot.Secondary!.UsedPercent, 3);
        Assert.Equal(0, snapshot.Monthly!.UsedPercent, 3);
        Assert.Equal(new DateTimeOffset(2026, 12, 2, 14, 0, 0, TimeSpan.Zero), snapshot.ModelSpecific.ResetAt);
        var argon = Assert.Single(snapshot.ExtraRateWindows);
        Assert.Equal("Argon Weekly", argon.Title);
        Assert.Equal(30, argon.Window.UsedPercent, 3);
    }

    [Fact]
    public void CliOutput_UsesQuotaBucketsFromAllGroups()
    {
        using var document = JsonDocument.Parse("""
            {"status":"SUCCESS","usage":{"total_tokens":0},"command":{"name":"usage","data":{"groups":[
                {"buckets":[{"id":"gemini-weekly","remaining_fraction":0.4,"reset_time":"2026-12-06T10:00:00Z"},
                            {"id":"gemini-5h","remaining_fraction":0.25}]},
                {"buckets":[{"id":"3p-weekly","remaining_fraction":0.8},
                            {"id":"3p-5h","remaining_amount":50}]}
            ]}}}
            """);

        Assert.True(AntigravityProvider.TryParseCliOutput(document.RootElement, out var snapshot));
        Assert.Equal(60, snapshot.Primary.UsedPercent, 3);
        Assert.Equal(Now.AddDays(4), snapshot.Primary.ResetAt);
        Assert.Equal(75, snapshot.ModelSpecific!.UsedPercent, 3);
        Assert.Equal(20, snapshot.Secondary!.UsedPercent, 3);
        Assert.Null(snapshot.Monthly);
        Assert.Null(snapshot.QuotaAccountId);
    }

    [Fact]
    public void CliOutput_EmptyGroupsHaveNoQuotaWindows()
    {
        using var document = JsonDocument.Parse("""
            {"status":"SUCCESS","command":{"name":"usage","data":{"groups":[]}}}
            """);

        Assert.True(AntigravityProvider.TryParseCliOutput(document.RootElement, out var snapshot));
        Assert.Null(AntigravityProvider.CurrentQuota(snapshot, Now));
    }

    [Fact]
    public void StatusLine_SkipsExpiredDisabledAndAmountOnlyBuckets()
    {
        using var document = JsonDocument.Parse("""
            {"quota":{
                "gemini-weekly":{"remaining_fraction":0,"reset_time":"2026-12-02T09:00:00Z"},
                "gemini-5h":{"remaining_fraction":0.5,"disabled":true},
                "3p-weekly":{"remaining_amount":25},
                "3p-5h":{"remaining_fraction":-0.1}
            }}
            """);
        Assert.True(AntigravityProvider.TryParseStatusLine(document.RootElement, out var snapshot));
        Assert.Null(AntigravityProvider.CurrentQuota(snapshot, Now));
    }

    [Fact]
    public async Task FetchUsage_ReadsSnapshotAndPreservesItsObservationTime()
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, """{"quota":{"gemini-weekly":{"remaining_fraction":0.5}}}""");
            var result = await new AntigravityProvider(path).FetchUsageAsync();
            Assert.Equal(50, result.Usage.Primary.UsedPercent, 3);
            Assert.Equal(File.GetLastWriteTimeUtc(path), result.FetchedAt.UtcDateTime);
            Assert.Equal("Antigravity CLI status line", result.SourceLabel);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void StatusLine_OmitsExpiredWeeklyWhileFiveHourRemains()
    {
        using var document = JsonDocument.Parse("""
            {"quota":{
                "gemini-weekly":{"remaining_fraction":0.2,"reset_time":"2026-12-02T09:00:00Z"},
                "gemini-5h":{"remaining_fraction":0.5,"reset_time":"2026-12-02T14:00:00Z"}
            }}
            """);
        Assert.True(AntigravityProvider.TryParseStatusLine(document.RootElement, out var snapshot));
        var current = Assert.IsType<UsageSnapshot>(AntigravityProvider.CurrentQuota(snapshot, Now));
        Assert.False(current.HasPrimaryWindow);
        var result = UsageResult.Success(ProviderId.Antigravity, new AntigravityProvider(),
            new ProviderFetchResult(current, "Antigravity CLI status line"));
        Assert.Equal(new[] { "5h" }, WidgetSummary.BuildRowLabelsForTesting(result, current));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FetchUsage_ReplacingSnapshotInvalidatesCachedQuota(bool expired)
    {
        var path = Path.GetTempFileName();
        var service = new UsageService();
        service.Register(new AntigravityProvider(path));
        try
        {
            await File.WriteAllTextAsync(path, """{"account_id":"A","quota":{"gemini-weekly":{"remaining_fraction":0.2}}}""");
            Assert.True((await service.FetchAsync(ProviderId.Antigravity)).Ok);

            var replacement = expired
                ? """{"account_id":"A","quota":{"gemini-weekly":{"remaining_fraction":0.2,"reset_time":"2026-12-01T08:00:00Z"}}}"""
                : """{"account_id":"B","quota":{}}""";
            await File.WriteAllTextAsync(path, replacement);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(1));
            Assert.False(service.TryGetCached(ProviderId.Antigravity, out _));
            var current = await service.FetchAsync(ProviderId.Antigravity);
            Assert.False(current.Ok);
            Assert.Equal(ProviderErrorKind.QuotaAwaitingRefresh, current.ErrorKind);
            Assert.Equal(expired ? "A" : "B", current.QuotaAccountId);
            Assert.Contains("/usage", current.Error);
            Assert.False(service.TryGetLastSuccessfulLiveResult(ProviderId.Antigravity, out _));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FetchUsage_ReadFailureKeepsQuotaOnlyForAnUnchangedFile(bool replaced)
    {
        var path = Path.GetTempFileName();
        var service = new UsageService();
        service.Register(new AntigravityProvider(path));
        try
        {
            await File.WriteAllTextAsync(path, """{"account_id":"A","quota":{"gemini-weekly":{"remaining_fraction":0.2}}}""");
            var initial = await service.FetchAsync(ProviderId.Antigravity);
            Assert.True(initial.Ok);

            if (replaced)
            {
                await File.WriteAllTextAsync(path, """{"account_id":"B","quota":""");
                File.SetLastWriteTimeUtc(path, initial.Fetch!.FetchedAt.UtcDateTime.AddSeconds(1));
                var failure = await service.FetchAsync(ProviderId.Antigravity, force: true);
                Assert.False(failure.Ok);
                Assert.Contains("/usage", failure.Error);
                Assert.False(service.TryGetLastSuccessfulLiveResult(ProviderId.Antigravity, out _));
            }
            else
            {
                await using var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
                var fallback = await service.FetchAsync(ProviderId.Antigravity, force: true);
                Assert.True(fallback.IsStale);
                Assert.Equal(initial.Fetch!.FetchedAt, fallback.Fetch!.FetchedAt);
                Assert.Equal(80, fallback.Fetch.Usage.Primary.UsedPercent, 3);
            }
        }
        finally
        {
            File.Delete(path);
        }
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
        Assert.Equal(new[] { "Gemini Weekly: 25%", "Gemini 5h: 50% (resets 2h)" },
            WidgetSummary.BuildAntigravityQuotaTooltip(usage, false).Split('\n'));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Replenishment_AfterQuotaDisappearsFollowsOnlyTheSameAccount(bool switchAccount)
    {
        var tracker = new QuotaReplenishmentTracker();
        var provider = new AntigravityProvider();
        var reset = Now.AddMinutes(1);
        var next = Now.AddMinutes(2);

        UsageResult Observation(string accountId, long sequence, RateWindow? fiveHour)
        {
            var usage = new UsageSnapshot(new RateWindow(20, 10080, Now.AddDays(1)))
            {
                QuotaAccountId = accountId,
                ModelSpecific = fiveHour,
            };
            return UsageResult.Success(provider.Id, provider, new ProviderFetchResult(usage, "CLI"))
                .AsLiveObservation(sequence, sequence == 1 ? Now : next);
        }

        Assert.Empty(tracker.Observe(Observation("A", 1, new RateWindow(80, 300, reset)), Now));
        Assert.Empty(tracker.Observe(Observation("A", 2, null), next));
        Assert.Empty(tracker.Observe(UsageResult.QuotaUnavailable(provider, "Refresh quota",
            ProviderErrorKind.QuotaAwaitingRefresh, history: null, accountId: switchAccount ? "B" : "A"), next));
        var events = tracker.Observe(
            Observation("A", 3, new RateWindow(10, 300, reset.AddHours(5))), next);

        if (switchAccount)
            Assert.Empty(events);
        else
            Assert.Equal(QuotaReplenishmentKind.ConfirmedCycleRenewal, Assert.Single(events).Kind);
    }

    [Fact]
    public void WidgetRows_ForAntigravity_ShowsArgonSummaryExtraByDefaultAndRespectsRowExtraToggle()
    {
        WidgetSettingsService.ResetRowVisibilityForTesting();
        try
        {
            using var document = JsonDocument.Parse(ProStatusLine);
            Assert.True(AntigravityProvider.TryParseStatusLine(document.RootElement, out var usage));
            // Simulate a legacy per-model window alongside the summary extra window; the widget only renders summary extras.
            usage.ExtraRateWindows.Add(new NamedRateWindow("model-0", "Gemini 4 Hydrogen (High)", new RateWindow(10)));
            var result = UsageResult.Success(ProviderId.Antigravity, new AntigravityProvider(), new ProviderFetchResult(usage, "local"));

            var defaultLabels = WidgetSummary.BuildRowLabelsForTesting(result, usage);
            Assert.Equal(new[] { "Weekly", "5h", "Weekly", "5h", "Argon Weekly" }, defaultLabels);
            Assert.Equal(5, WidgetSummary.CountRenderedRows(result));

            WidgetSettingsService.SetRowVisibleForTesting(ProviderId.Antigravity, WidgetSettingsService.RowExtra, false);
            var hiddenExtraLabels = WidgetSummary.BuildRowLabelsForTesting(result, usage);
            Assert.Equal(new[] { "Weekly", "5h", "Weekly", "5h" }, hiddenExtraLabels);
            Assert.Equal(4, WidgetSummary.CountRenderedRows(result));
        }
        finally
        {
            WidgetSettingsService.ResetRowVisibilityForTesting();
        }
    }

}

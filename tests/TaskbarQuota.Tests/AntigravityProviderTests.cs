using System.Text.Json;
using TaskbarQuota.Controls;
using TaskbarQuota.Usage;
using TaskbarQuota.Usage.Providers;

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
        Assert.Equal(new[] { "Gemini Weekly: 25%", "Gemini 5h: 50% (resets 2h)" },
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

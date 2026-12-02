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
        Assert.True(AntigravityProvider.TryParseStatusLine(document.RootElement, Now, out var snapshot));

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
        Assert.False(AntigravityProvider.TryParseStatusLine(document.RootElement, Now, out _));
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
    public void WidgetRows_ForAntigravity_ShowsArgonSummaryExtraByDefaultAndRespectsRowExtraToggle()
    {
        WidgetSettingsService.ResetRowVisibilityForTesting();
        try
        {
            using var document = JsonDocument.Parse(ProStatusLine);
            Assert.True(AntigravityProvider.TryParseStatusLine(document.RootElement, Now, out var usage));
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

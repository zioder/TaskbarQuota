using System;
using TaskbarQuota.Controls;
using TaskbarQuota.Usage;
using TaskbarQuota.Usage.Providers;
using Xunit;

namespace TaskbarQuota.Tests;

[Collection(WidgetRowSettingsCollection.Name)]
public class CompactTaskbarLayoutTests : IDisposable
{
    private readonly WidgetDensityMode _originalDensity;

    public CompactTaskbarLayoutTests()
    {
        _originalDensity = WidgetSettingsService.CurrentDensity;
        WidgetSettingsService.ResetRowVisibilityForTesting();
    }

    public void Dispose()
    {
        WidgetSettingsService.SetDensityForTesting(_originalDensity);
        WidgetSettingsService.ResetRowVisibilityForTesting();
    }

    [Fact]
    public void AntigravityRows_OrderFiveHourAboveWeekly_AndOmitGeminiGlyphWithoutNonGeminiRows()
    {
        var provider = new AntigravityProvider();
        var usage = new UsageSnapshot(new RateWindow(26, 10080, null, "6d 4h"))
        {
            Secondary = new RateWindow(10, 10080, null, "6d 4h"),
            ModelSpecific = new RateWindow(36, 300, null, "3h 15m"),
            Monthly = new RateWindow(12, 300, null, "3h 15m"),
        };
        var result = UsageResult.Success(ProviderId.Antigravity, provider, new ProviderFetchResult(usage, "local"));

        WidgetSettingsService.SetRowVisibleForTesting(ProviderId.Antigravity, WidgetSettingsService.RowPrimary, true);
        WidgetSettingsService.SetRowVisibleForTesting(ProviderId.Antigravity, WidgetSettingsService.RowModelSpecific, true);
        WidgetSettingsService.SetRowVisibleForTesting(ProviderId.Antigravity, WidgetSettingsService.RowSecondary, false);
        WidgetSettingsService.SetRowVisibleForTesting(ProviderId.Antigravity, WidgetSettingsService.RowMonthly, false);

        var geminiOnly = WidgetSummary.BuildRowSummaryForTesting(result, usage);
        Assert.Equal(
            new (string, bool)[] { ("5h", false), ("Weekly", false) },
            geminiOnly);

        WidgetSettingsService.SetRowVisibleForTesting(ProviderId.Antigravity, WidgetSettingsService.RowSecondary, true);
        WidgetSettingsService.SetRowVisibleForTesting(ProviderId.Antigravity, WidgetSettingsService.RowMonthly, true);

        var withNonGemini = WidgetSummary.BuildRowSummaryForTesting(result, usage);
        Assert.Equal(
            new (string, bool)[] { ("5h", true), ("Weekly", true), ("5h", true), ("Weekly", true) },
            withNonGemini);
    }

    [Fact]
    public void AntigravityTooltip_IncludesFamilyQualifiedFiveHourAndWeeklyLabels()
    {
        var usage = new UsageSnapshot(new RateWindow(26, 10080, null, "6d 4h"))
        {
            Secondary = new RateWindow(10, 10080, null, "5d 2h"),
            ModelSpecific = new RateWindow(36, 300, null, "3h 15m"),
            Monthly = new RateWindow(12, 300, null, "2h 10m"),
        };

        var body = WidgetSummary.BuildAntigravityTooltipBody(usage);
        Assert.Contains("Gemini 5h:", body);
        Assert.Contains("Gemini Weekly:", body);
        Assert.Contains("Non-Gemini 5h:", body);
        Assert.Contains("Non-Gemini Weekly:", body);
        Assert.Contains("(resets 3h 15m)", body);
        Assert.Contains("(resets 6d 4h)", body);
        Assert.Contains("(resets 2h 10m)", body);
        Assert.Contains("(resets 5d 2h)", body);
    }

    [Theory]
    // Normal mode preserves upstream label formatting.
    [InlineData("Session", 300, WidgetDisplayMode.PercentagesOnly, WidgetDensityMode.Normal, "Session:")]
    [InlineData("5-hour", 300, WidgetDisplayMode.PercentagesOnly, WidgetDensityMode.Normal, "5-hour:")]
    [InlineData("Weekly", 10080, WidgetDisplayMode.PercentagesOnly, WidgetDensityMode.Normal, "Weekly:")]
    [InlineData("Session", 300, WidgetDisplayMode.BarsOnly, WidgetDensityMode.Normal, "Session")]
    [InlineData("Weekly", 10080, WidgetDisplayMode.BarsAndPercentages, WidgetDensityMode.Normal, "Weekly")]
    // Compact mode uses actual window duration for Session so weekly-only providers (e.g. Kimi) are not labeled "5h".
    [InlineData("Session", 300, WidgetDisplayMode.PercentagesOnly, WidgetDensityMode.Compact, "5h")]
    [InlineData("Session", 10080, WidgetDisplayMode.PercentagesOnly, WidgetDensityMode.Compact, "7d")]
    [InlineData("Session", 1440, WidgetDisplayMode.PercentagesOnly, WidgetDensityMode.Compact, "1d")]
    [InlineData("Session", null, WidgetDisplayMode.PercentagesOnly, WidgetDensityMode.Compact, "Session")]
    [InlineData("5-hour", 300, WidgetDisplayMode.PercentagesOnly, WidgetDensityMode.Compact, "5h")]
    [InlineData("5h", 300, WidgetDisplayMode.PercentagesOnly, WidgetDensityMode.Compact, "5h")]
    [InlineData("Weekly", 10080, WidgetDisplayMode.PercentagesOnly, WidgetDensityMode.Compact, "7d")]
    [InlineData("Weekly", 10080, WidgetDisplayMode.BarsOnly, WidgetDensityMode.Compact, "7d")]
    [InlineData("Credits", null, WidgetDisplayMode.PercentagesOnly, WidgetDensityMode.Compact, "Credits")]
    // Ultra compact mode omits standard short/weekly window labels while preserving non-standard rows.
    [InlineData("Session", 300, WidgetDisplayMode.PercentagesOnly, WidgetDensityMode.UltraCompact, "")]
    [InlineData("5-hour", 300, WidgetDisplayMode.PercentagesOnly, WidgetDensityMode.UltraCompact, "")]
    [InlineData("5h", 300, WidgetDisplayMode.PercentagesOnly, WidgetDensityMode.UltraCompact, "")]
    [InlineData("Weekly", 10080, WidgetDisplayMode.PercentagesOnly, WidgetDensityMode.UltraCompact, "")]
    [InlineData("Weekly", 10080, WidgetDisplayMode.BarsOnly, WidgetDensityMode.UltraCompact, "")]
    [InlineData("Credits", null, WidgetDisplayMode.PercentagesOnly, WidgetDensityMode.UltraCompact, "Credits")]
    [InlineData("Balance", null, WidgetDisplayMode.PercentagesOnly, WidgetDensityMode.UltraCompact, "Balance")]
    public void BaseLabelText_MatchesDensityModeAndWindowDuration(
        string rawLabel,
        int? windowMinutes,
        WidgetDisplayMode mode,
        WidgetDensityMode density,
        string expected)
    {
        Assert.Equal(expected, WidgetSummary.BaseLabelText(rawLabel, mode, density, windowMinutes));
    }

    [Theory]
    [InlineData("2h 20m", WidgetDensityMode.Normal, "(2h20m)")]
    [InlineData("now", WidgetDensityMode.Normal, "(now)")]
    [InlineData("2h 20m", WidgetDensityMode.Compact, "2h20m")]
    [InlineData("now", WidgetDensityMode.Compact, "now")]
    [InlineData("2h 20m", WidgetDensityMode.UltraCompact, "2h20m")]
    [InlineData("now", WidgetDensityMode.UltraCompact, "now")]
    [InlineData(null, WidgetDensityMode.Compact, "")]
    public void FormatResetText_MatchesDensityMode(
        string? resetDescription,
        WidgetDensityMode density,
        string expected)
    {
        Assert.Equal(expected, WidgetSummary.FormatResetText(resetDescription, density));
    }

    [Fact]
    public void WidgetSettingsService_DensityEnumValuesStayStable()
    {
        Assert.Equal(0, (int)WidgetDensityMode.Normal);
        Assert.Equal(1, (int)WidgetDensityMode.Compact);
        Assert.Equal(2, (int)WidgetDensityMode.UltraCompact);

        WidgetSettingsService.SetDensityForTesting(WidgetDensityMode.Compact);
        Assert.Equal(WidgetDensityMode.Compact, WidgetSettingsService.CurrentDensity);

        WidgetSettingsService.SetDensityForTesting(WidgetDensityMode.UltraCompact);
        Assert.Equal(WidgetDensityMode.UltraCompact, WidgetSettingsService.CurrentDensity);
    }

    [Fact]
    public void BuildRenderSignature_ChangesWhenWindowDurationChanges()
    {
        var provider = new KimiProvider();
        var weekly = UsageResult.Success(
            ProviderId.Kimi,
            provider,
            new ProviderFetchResult(new UsageSnapshot(new RateWindow(40, 10080, null, "2h")), "live"));
        var fiveHour = UsageResult.Success(
            ProviderId.Kimi,
            provider,
            new ProviderFetchResult(new UsageSnapshot(new RateWindow(40, 300, null, "2h")), "live"));

        Assert.NotEqual(
            WidgetSummary.BuildRenderSignature(weekly),
            WidgetSummary.BuildRenderSignature(fiveHour));
    }
}

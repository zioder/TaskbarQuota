using System;
using TaskbarQuota.Controls;
using TaskbarQuota.Usage;
using TaskbarQuota.Usage.Providers;
using Xunit;

namespace TaskbarQuota.Tests;

[Collection("WidgetSettings")]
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

    [Theory]
    // Normal mode preserves upstream label formatting.
    [InlineData("Session", WidgetDisplayMode.PercentagesOnly, WidgetDensityMode.Normal, "Session:")]
    [InlineData("5-hour", WidgetDisplayMode.PercentagesOnly, WidgetDensityMode.Normal, "5-hour:")]
    [InlineData("Weekly", WidgetDisplayMode.PercentagesOnly, WidgetDensityMode.Normal, "Weekly:")]
    [InlineData("Session", WidgetDisplayMode.BarsOnly, WidgetDensityMode.Normal, "Session")]
    [InlineData("Weekly", WidgetDisplayMode.BarsAndPercentages, WidgetDensityMode.Normal, "Weekly")]
    // Compact mode (Plan 1) shortens standard window labels and drops colons.
    [InlineData("Session", WidgetDisplayMode.PercentagesOnly, WidgetDensityMode.Compact, "5h")]
    [InlineData("5-hour", WidgetDisplayMode.PercentagesOnly, WidgetDensityMode.Compact, "5h")]
    [InlineData("5h", WidgetDisplayMode.PercentagesOnly, WidgetDensityMode.Compact, "5h")]
    [InlineData("Weekly", WidgetDisplayMode.PercentagesOnly, WidgetDensityMode.Compact, "7d")]
    [InlineData("Weekly", WidgetDisplayMode.BarsOnly, WidgetDensityMode.Compact, "7d")]
    [InlineData("Credits", WidgetDisplayMode.PercentagesOnly, WidgetDensityMode.Compact, "Credits")]
    // Ultra compact mode (Plan 2) omits standard short/weekly window labels while preserving non-standard rows.
    [InlineData("Session", WidgetDisplayMode.PercentagesOnly, WidgetDensityMode.UltraCompact, "")]
    [InlineData("5-hour", WidgetDisplayMode.PercentagesOnly, WidgetDensityMode.UltraCompact, "")]
    [InlineData("5h", WidgetDisplayMode.PercentagesOnly, WidgetDensityMode.UltraCompact, "")]
    [InlineData("Weekly", WidgetDisplayMode.PercentagesOnly, WidgetDensityMode.UltraCompact, "")]
    [InlineData("Weekly", WidgetDisplayMode.BarsOnly, WidgetDensityMode.UltraCompact, "")]
    [InlineData("Credits", WidgetDisplayMode.PercentagesOnly, WidgetDensityMode.UltraCompact, "Credits")]
    [InlineData("Balance", WidgetDisplayMode.PercentagesOnly, WidgetDensityMode.UltraCompact, "Balance")]
    public void BaseLabelText_MatchesDensityMode(
        string rawLabel,
        WidgetDisplayMode mode,
        WidgetDensityMode density,
        string expected)
    {
        Assert.Equal(expected, WidgetSummary.BaseLabelText(rawLabel, mode, density));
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
}

using System;
using System.Linq;
using TaskbarQuota.Usage;
using TaskbarQuota.ViewModels;
using Xunit;

namespace TaskbarQuota.Tests
{
    [Collection(WidgetRowSettingsCollection.Name)]
    public sealed class ProviderUsageHistoryViewModelTests
    {
        [Theory]
        [InlineData("en-US", "$1.25 · 1.5M tokens", "$349.92 · 2B tokens", "Peak 1.5M tokens")]
        [InlineData("ru-RU", "$1,25 · 1,5M tokens", "$349,92 · 2B tokens", "Peak 1,5M tokens")]
        public void BuildsCompactPeriodReadingsAndFillsThirtyDayTrend(string culture, string expectedToday, string expectedMonth, string expectedPeak)
        {
            using var scope = new CultureScope(culture);
            var history = new UsageHistory
            {
                Today = new UsagePeriod(1_500_000, 1.25, costEstimated: true),
                Yesterday = new UsagePeriod(0, null),
                Last30Days = new UsagePeriod(2_000_000_000, 349.92),
                Daily = new[]
                {
                    new DailyUsage("2026-08-09", 1_500_000, 1.25),
                    new DailyUsage("2026-08-10", 500_000, null),
                },
            };

            var viewModel = ProviderUsageHistoryViewModel.CreateForTesting(
                history,
                new DateTime(2026, 8, 10));

            Assert.True(viewModel.HasData);
            Assert.True(viewModel.HasTrend);
            Assert.Equal(30, viewModel.TrendPoints.Count);
            Assert.Equal(new DateTime(2026, 7, 12), viewModel.TrendPoints[0].Date);
            Assert.Equal(1_500_000UL, viewModel.TrendPoints[^2].Tokens);
            Assert.Equal(expectedToday, viewModel.Periods[0].Reading);
            Assert.Equal("0 tokens", viewModel.Periods[1].Reading);
            Assert.Equal(expectedMonth, viewModel.Periods[2].Reading);
            Assert.Contains(expectedPeak, viewModel.TrendAutomationName, StringComparison.Ordinal);
        }

        [Fact]
        public void MissingHistoryProducesNoProviderDetails()
        {
            var viewModel = ProviderUsageHistoryViewModel.CreateForTesting(null, new DateTime(2026, 8, 10));

            Assert.False(viewModel.HasData);
            Assert.False(viewModel.HasTrend);
            Assert.Empty(viewModel.Periods);
            Assert.Empty(viewModel.TrendPoints);
        }

        [Theory]
        [InlineData("en-US", "35.4M tokens")]
        [InlineData("ru-RU", "35,4M tokens")]
        public void TokenOnlyPeriodsNeverInventCost(string culture, string expectedReading)
        {
            using var scope = new CultureScope(culture);
            var row = new ProviderUsagePeriodRowViewModel("Today", new UsagePeriod(35_400_000, null, estimateComplete: false));

            Assert.Equal(expectedReading, row.Reading);
            Assert.DoesNotContain('$', row.Reading);
            Assert.Contains("cost unavailable", row.TooltipText, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void ModelCostBreakdownIsHiddenForCodexOnly()
        {
            Assert.False(ProviderCardViewModel.ShouldShowModelBreakdown(ProviderId.Codex, 2));
            Assert.True(ProviderCardViewModel.ShouldShowModelBreakdown(ProviderId.Claude, 2));
            Assert.False(ProviderCardViewModel.ShouldShowModelBreakdown(ProviderId.Claude, 0));
        }

        [Fact]
        public void From_NullHistoryReturnsSharedEmptyInstance()
        {
            Assert.Same(ProviderUsageHistoryViewModel.Empty, ProviderUsageHistoryViewModel.From(null));
        }

        [Fact]
        public void From_SameHistoryInstanceAndDayReusesCachedProjection()
        {
            var history = new UsageHistory
            {
                Today = new UsagePeriod(1_000, 0.25),
                Daily = new[] { new DailyUsage("2026-08-10", 1_000, 0.25) },
            };
            var day = new DateTime(2026, 8, 10);

            var first = ProviderUsageHistoryViewModel.From(history, day);
            var second = ProviderUsageHistoryViewModel.From(history, day);
            var nextDay = ProviderUsageHistoryViewModel.From(history, day.AddDays(1));
            var replaced = ProviderUsageHistoryViewModel.From(
                new UsageHistory
                {
                    Today = new UsagePeriod(2_000, 0.50),
                    Daily = new[] { new DailyUsage("2026-08-10", 2_000, 0.50) },
                },
                day);

            Assert.Same(first, second);
            Assert.NotSame(first, nextDay);
            Assert.NotSame(first, replaced);
        }
    }
}

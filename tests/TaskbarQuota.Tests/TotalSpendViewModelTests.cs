using System;
using System.Collections.Generic;
using TaskbarQuota.Controls;
using TaskbarQuota.Usage;
using TaskbarQuota.ViewModels;
using Xunit;

namespace TaskbarQuota.Tests
{
    [Collection(WidgetRowSettingsCollection.Name)]
    public sealed class TotalSpendViewModelTests
    {
        [Fact]
        public void LiveHistoryChanges_DoNotRefreshPopulatedSnapshot()
        {
            Assert.False(TotalSpendViewModel.ShouldRefreshSnapshot(1, 2, true, false));
        }

        [Fact]
        public void SurfaceState_ShowsLoadingUntilDataArrives()
        {
            var vm = new TotalSpendViewModel();
            Assert.Equal(Microsoft.UI.Xaml.Visibility.Collapsed, vm.IsLoadingVisibility);

            vm.IsLoading = true;
            Assert.Equal(Microsoft.UI.Xaml.Visibility.Visible, vm.IsLoadingVisibility);
            Assert.Equal(Microsoft.UI.Xaml.Visibility.Collapsed, vm.EmptyVisibility);

            vm.IsLoading = false;
            Assert.Equal(Microsoft.UI.Xaml.Visibility.Collapsed, vm.IsLoadingVisibility);
            Assert.Equal(Microsoft.UI.Xaml.Visibility.Visible, vm.EmptyVisibility);
        }

        [Fact]
        public void CompletedRefresh_ForcesLatestSnapshotImmediately()
        {
            Assert.True(TotalSpendViewModel.ShouldRefreshSnapshot(1, 2, true, true));
        }

        [Fact]
        public void IdenticalHistory_DoesNotRefreshAfterInterval()
        {
            Assert.False(TotalSpendViewModel.ShouldRefreshSnapshot(7, 7, true, false));
        }

        [Fact]
        public void IdenticalHistory_SkipsForcedRefreshWhenUnchanged()
        {
            Assert.False(TotalSpendViewModel.ShouldRefreshSnapshot(7, 7, true, true));
            Assert.False(TotalSpendViewModel.ShouldRefreshSnapshot(7, 7, false, true));
        }

        [Fact]
        public void UpdateResults_SkipsRebuildAndNotificationsForIdenticalHistory()
        {
            var vm = new TotalSpendViewModel();
            var todayStr = DateTime.Today.ToString("yyyy-MM-dd");
            var history = new UsageHistory
            {
                Today = new UsagePeriod(1_000, 1.50),
                Last30Days = new UsagePeriod(1_000, 1.50),
                Daily = new[] { new DailyUsage(todayStr, 1_000, 1.50) },
            };
            var results = new[] { MakeHistoryResult(ProviderId.Codex, "Codex", history) };

            vm.UpdateResults(results, force: true);
            Assert.True(vm.HasSpendData);
            var initialChart = vm.ChartDays;
            var changedProps = new List<string?>();
            var sliceChanges = 0;
            vm.PropertyChanged += (_, e) => changedProps.Add(e.PropertyName);
            vm.ProviderSlices.CollectionChanged += (_, _) => sliceChanges++;

            vm.UpdateResults(results, force: true);
            Assert.Empty(changedProps);
            Assert.Equal(0, sliceChanges);
            Assert.Same(initialChart, vm.ChartDays);

            // Different instance with identical content also skips rebuild.
            var clone = new UsageHistory
            {
                Today = new UsagePeriod(1_000, 1.50),
                Last30Days = new UsagePeriod(1_000, 1.50),
                Daily = new[] { new DailyUsage(todayStr, 1_000, 1.50) },
            };
            vm.UpdateResults(new[] { MakeHistoryResult(ProviderId.Codex, "Codex", clone) }, force: true);
            Assert.Empty(changedProps);
            Assert.Equal(0, sliceChanges);
            Assert.Same(initialChart, vm.ChartDays);
        }

        [Fact]
        public void UpdateResults_UpdatesImmediatelyWhenHistoryOrMetadataChanges()
        {
            var vm = new TotalSpendViewModel();
            var todayStr = DateTime.Today.ToString("yyyy-MM-dd");
            var initial = new UsageHistory
            {
                Today = new UsagePeriod(1_000, 1.50),
                Last30Days = new UsagePeriod(1_000, 1.50),
                Daily = new[] { new DailyUsage(todayStr, 1_000, 1.50) },
            };
            vm.UpdateResults(new[] { MakeHistoryResult(ProviderId.Codex, "Codex", initial) }, force: true);
            Assert.Equal("$1.50", vm.FormattedCenterValue);

            var changedProps = new List<string?>();
            vm.PropertyChanged += (_, e) => changedProps.Add(e.PropertyName);

            var updated = new UsageHistory
            {
                Today = new UsagePeriod(2_500, 3.75),
                Last30Days = new UsagePeriod(2_500, 3.75),
                Daily = new[] { new DailyUsage(todayStr, 2_500, 3.75) },
            };
            vm.UpdateResults(new[] { MakeHistoryResult(ProviderId.Codex, "Codex", updated) }, force: true);
            Assert.Equal("$3.75", vm.FormattedCenterValue);
            Assert.Contains(nameof(TotalSpendViewModel.FormattedCenterValue), changedProps);

            changedProps.Clear();
            vm.UpdateResults(new[] { MakeHistoryResult(ProviderId.Codex, "Codex CLI", updated) }, force: true);
            Assert.Equal("Codex CLI", vm.ProviderSlices[0].ProviderName);
            Assert.NotEmpty(changedProps);
        }

        [Fact]
        public void UpdateResults_UpdatesWhenPeriodChangesWithUnchangedResults()
        {
            var vm = new TotalSpendViewModel();
            var todayStr = DateTime.Today.ToString("yyyy-MM-dd");
            var history = new UsageHistory
            {
                Today = new UsagePeriod(1_000, 1.00),
                Last30Days = new UsagePeriod(5_000, 5.00),
                Daily = new[] { new DailyUsage(todayStr, 1_000, 1.00) },
            };
            vm.UpdateResults(new[] { MakeHistoryResult(ProviderId.Codex, "Codex", history) }, force: true);
            Assert.Equal("$1.00", vm.FormattedCenterValue);

            vm.SelectedPeriod = "30";
            Assert.Equal("$5.00", vm.FormattedCenterValue);
        }

        private static UsageResult MakeHistoryResult(ProviderId id, string displayName, UsageHistory history)
        {
            var usage = new UsageSnapshot(new RateWindow(0)) { UsageHistory = history };
            return UsageResult.Success(id, new StubProvider(id, displayName), new ProviderFetchResult(usage, "test"));
        }

        private sealed class StubProvider : IUsageProvider
        {
            public ProviderId Id { get; }
            public string DisplayName { get; }
            public string SessionLabel => "Session";
            public string WeeklyLabel => "Weekly";
            public BillingKind Billing => BillingKind.Subscription;

            public StubProvider(ProviderId id, string displayName)
            {
                Id = id;
                DisplayName = displayName;
            }

            public System.Threading.Tasks.Task<ProviderFetchResult> FetchUsageAsync(System.Threading.CancellationToken ct = default)
                => throw new NotSupportedException();
        }

        [Fact]
        public void InitialHistory_IsShownWithoutWaiting()
        {
            Assert.True(TotalSpendViewModel.ShouldRefreshSnapshot(null, 1, false, false));
        }

        [Fact]
        public void OneDayPeriod_UsesTodayInsteadOfRollingHistory()
        {
            var today = new UsagePeriod(100, 1.25);
            var history = new UsageHistory
            {
                Today = today,
                Last7Days = new UsagePeriod(700, 8.75),
                Last30Days = new UsagePeriod(3_000, 37.50),
                Last90Days = new UsagePeriod(9_000, 112.50),
            };

            Assert.Equal(1, TotalSpendViewModel.DaysInPeriod("1"));
            Assert.Same(today, TotalSpendViewModel.SelectPeriod(history, "1"));
        }

        [Fact]
        public void SpendRingNormalizesTinyProvidersWithoutChangingTheTotalCircle()
        {
            var arcs = SpendRingLayout.BuildArcs(new[] { 99d, 1d });

            Assert.Equal(2, arcs.Count);
            Assert.Equal(0, arcs[0].Start, 8);
            Assert.Equal(1, arcs[^1].End, 8);
            Assert.True(arcs[1].End - arcs[1].Start >= 0.02);
        }

        [Theory]
        [InlineData("en-US", 1_250, "1.3K")]
        [InlineData("en-US", 35_400_000, "35.4M")]
        [InlineData("en-US", 1_300_000_000, "1.3B")]
        [InlineData("ru-RU", 1_250, "1,3K")]
        [InlineData("ru-RU", 35_400_000, "35,4M")]
        [InlineData("ru-RU", 1_300_000_000, "1,3B")]
        public void RingCenterUsesCompactReadableTotals(string culture, double value, string expected)
        {
            using var scope = new CultureScope(culture);
            Assert.Equal(expected, TotalSpendViewModel.FormatCompactValue(value));
        }
    }
}

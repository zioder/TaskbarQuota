using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using TaskbarQuota.Localization;
using TaskbarQuota.Usage;

namespace TaskbarQuota.ViewModels
{
    public sealed class ProviderUsageHistoryViewModel
    {
        public static ProviderUsageHistoryViewModel Empty { get; } = Create(null, DateTime.Today);

        public bool HasData { get; }
        public bool HasTrend { get; }
        public string SourceNote { get; }
        public string TrendAutomationName { get; }
        public IReadOnlyList<ProviderUsagePeriodRowViewModel> Periods { get; }
        public IReadOnlyList<ProviderUsageTrendPointViewModel> TrendPoints { get; }

        private ProviderUsageHistoryViewModel(
            bool hasData,
            string sourceNote,
            IReadOnlyList<ProviderUsagePeriodRowViewModel> periods,
            IReadOnlyList<ProviderUsageTrendPointViewModel> trendPoints)
        {
            HasData = hasData;
            SourceNote = sourceNote;
            Periods = periods;
            TrendPoints = trendPoints;
            HasTrend = trendPoints.Any(point => point.Tokens > 0);

            var peak = trendPoints.OrderByDescending(point => point.Tokens).FirstOrDefault();
            TrendAutomationName = peak is null || peak.Tokens == 0
                ? Loc.Get("History_TrendNoData")
                : Loc.Format("History_TrendPeak", FormatTokens(peak.Tokens), $"{peak.Date:MMM d}");
        }

        public static ProviderUsageHistoryViewModel From(UsageHistory? history)
            => Create(history, DateTime.Today);

        internal static ProviderUsageHistoryViewModel CreateForTesting(UsageHistory? history, DateTime today)
            => Create(history, today.Date);

        private static ProviderUsageHistoryViewModel Create(UsageHistory? history, DateTime today)
        {
            if (history is null)
                return new ProviderUsageHistoryViewModel(false, string.Empty, Array.Empty<ProviderUsagePeriodRowViewModel>(), Array.Empty<ProviderUsageTrendPointViewModel>());

            var periods = new[]
            {
                new ProviderUsagePeriodRowViewModel(Loc.Get("History_Today"), history.Today),
                new ProviderUsagePeriodRowViewModel(Loc.Get("History_Yesterday"), history.Yesterday),
                new ProviderUsagePeriodRowViewModel(Loc.Get("History_Last30Days"), history.Last30Days),
            };
            var byDate = history.Daily
                .Select(usage => (Usage: usage, Parsed: ParseDate(usage.Date)))
                .Where(item => item.Parsed.HasValue)
                .GroupBy(item => item.Parsed!.Value.Date)
                .ToDictionary(group => group.Key, group => group.Last().Usage);
            var trend = new List<ProviderUsageTrendPointViewModel>(30);
            for (int offset = 29; offset >= 0; offset--)
            {
                var day = today.AddDays(-offset);
                byDate.TryGetValue(day, out var usage);
                trend.Add(new ProviderUsageTrendPointViewModel(day, usage));
            }

            var sourceNote = history.Today?.ModelBreakdown?.SourceNote
                ?? history.Last30Days?.ModelBreakdown?.SourceNote
                ?? history.Yesterday?.ModelBreakdown?.SourceNote
                ?? string.Empty;
            bool hasData = periods.Any(period => period.HasData) || trend.Any(point => point.Tokens > 0);
            return new ProviderUsageHistoryViewModel(hasData, sourceNote, periods, trend);
        }

        private static DateTime? ParseDate(string value)
            => DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
                ? parsed.Date
                : null;

        internal static string FormatTokens(ulong tokens)
        {
            if (tokens >= 1_000_000_000)
                return Loc.Format("History_TokensFormatted", $"{tokens / 1_000_000_000d:0.##}B");
            if (tokens >= 1_000_000)
                return Loc.Format("History_TokensFormatted", $"{tokens / 1_000_000d:0.##}M");
            if (tokens >= 1_000)
                return Loc.Format("History_TokensFormatted", $"{tokens / 1_000d:0.##}K");
            return Loc.Format("History_TokensFormatted", $"{tokens:N0}");
        }
    }

    public sealed class ProviderUsagePeriodRowViewModel
    {
        public string Label { get; }
        public bool HasData { get; }
        public string Reading { get; }
        public string TooltipText { get; }

        public ProviderUsagePeriodRowViewModel(string label, UsagePeriod? period)
        {
            Label = label;
            HasData = period is not null;
            if (period is null)
            {
                Reading = Loc.Get("History_NoData");
                TooltipText = Loc.Format("History_NoLocalDataTooltip", label);
                return;
            }

            var tokens = ProviderUsageHistoryViewModel.FormatTokens(period.Tokens);
            Reading = period.EstimatedCostUsd is { } cost
                ? $"${cost:N2} · {tokens}"
                : tokens;
            var exactTokens = Loc.Format("History_TokensFormatted", $"{period.Tokens:N0}");
            var figures = period.EstimatedCostUsd is { } exactCost
                ? $"${exactCost:N2} · {exactTokens}"
                : $"{exactTokens} · {Loc.Get("Cost_Unavailable")}";
            TooltipText = period.CostEstimated && period.EstimatedCostUsd.HasValue
                ? $"{figures}\n{Loc.Get("Cost_ApiEquivalentDetail")}"
                : figures;
        }
    }

    public sealed class ProviderUsageTrendPointViewModel
    {
        public DateTime Date { get; }
        public ulong Tokens { get; }
        public double? CostUsd { get; }
        public string TooltipText { get; }

        public ProviderUsageTrendPointViewModel(DateTime date, DailyUsage? usage)
        {
            Date = date.Date;
            Tokens = usage?.Tokens ?? 0;
            CostUsd = usage?.EstimatedCostUsd;
            var exactTokens = Loc.Format("History_TokensFormatted", $"{Tokens:N0}");
            TooltipText = CostUsd is { } cost
                ? $"{Date:dddd, MMM d}: {exactTokens} · ${cost:N2}"
                : $"{Date:dddd, MMM d}: {exactTokens}";
        }
    }
}

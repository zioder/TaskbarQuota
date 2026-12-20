using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using TaskbarQuota.Usage;

namespace TaskbarQuota.ViewModels
{
    public sealed class ProviderUsageHistoryViewModel
    {
        private sealed record CachedProjection(DateTime Today, ProviderUsageHistoryViewModel ViewModel);

        private static readonly ConditionalWeakTable<UsageHistory, CachedProjection> ProjectionCache = new();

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
            HasTrend = trendPoints.Any(point => point.Tokens > 0 || (point.GrokBot?.Requests ?? 0) > 0);

            var peak = trendPoints.OrderByDescending(point => point.Tokens).FirstOrDefault();
            var peakGrokBot = trendPoints.OrderByDescending(point => point.GrokBot?.Requests ?? 0).FirstOrDefault();
            TrendAutomationName = peak is not null && peak.Tokens > 0
                ? $"30-day usage trend. Peak {FormatTokens(peak.Tokens)} on {peak.Date:MMM d}."
                : peakGrokBot?.GrokBot is { Requests: > 0 } peakBot
                    ? $"30-day usage trend. Peak {GrokBotUsageSummary.FormatRequests(peakBot.Requests)} on {peakGrokBot.Date:MMM d}."
                    : "30-day usage trend. No daily token data.";
        }

        public static ProviderUsageHistoryViewModel From(UsageHistory? history)
            => From(history, DateTime.Today);

        internal static ProviderUsageHistoryViewModel From(UsageHistory? history, DateTime today)
        {
            if (history is null)
                return Empty;

            var day = today.Date;
            if (ProjectionCache.TryGetValue(history, out var cached) && cached.Today == day)
                return cached.ViewModel;

            var viewModel = Create(history, day);
            ProjectionCache.AddOrUpdate(history, new CachedProjection(day, viewModel));
            return viewModel;
        }

        internal static ProviderUsageHistoryViewModel CreateForTesting(UsageHistory? history, DateTime today)
            => Create(history, today.Date);

        private static ProviderUsageHistoryViewModel Create(UsageHistory? history, DateTime today)
        {
            if (history is null)
                return new ProviderUsageHistoryViewModel(false, string.Empty, Array.Empty<ProviderUsagePeriodRowViewModel>(), Array.Empty<ProviderUsageTrendPointViewModel>());

            var periods = new[]
            {
                new ProviderUsagePeriodRowViewModel("Today", history.Today),
                new ProviderUsagePeriodRowViewModel("Yesterday", history.Yesterday),
                new ProviderUsagePeriodRowViewModel("Last 30 Days", history.Last30Days),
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
            bool hasData = periods.Any(period => period.HasData)
                || trend.Any(point => point.Tokens > 0 || (point.GrokBot?.Requests ?? 0) > 0);
            return new ProviderUsageHistoryViewModel(hasData, sourceNote, periods, trend);
        }

        private static DateTime? ParseDate(string value)
            => DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
                ? parsed.Date
                : null;

        internal static string FormatTokens(ulong tokens)
        {
            if (tokens >= 1_000_000_000)
                return $"{tokens / 1_000_000_000d:0.##}B tokens";
            if (tokens >= 1_000_000)
                return $"{tokens / 1_000_000d:0.##}M tokens";
            if (tokens >= 1_000)
                return $"{tokens / 1_000d:0.##}K tokens";
            return $"{tokens:N0} tokens";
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
                Reading = "No data";
                TooltipText = $"{label}: no local usage data";
                return;
            }

            if (period.GrokBot is { Requests: > 0 } grokBot)
            {
                var compactReqs = GrokBotUsageSummary.FormatCompactRequests(grokBot.Requests);
                var grokBotDetail = grokBot.FormatSummary();
                if (period.Tokens == 0)
                {
                    Reading = grokBot.ChargedUsd is { } charged
                        ? $"${charged:N2} · Grok Bot ({compactReqs})"
                        : $"Grok Bot ({compactReqs}) · cost unavailable";
                    TooltipText = grokBotDetail;
                    return;
                }

                var mixedTokens = ProviderUsageHistoryViewModel.FormatTokens(period.Tokens);
                Reading = period.EstimatedCostUsd is { } mixedCost
                    ? $"${mixedCost:N2} · {mixedTokens} · Grok Bot ({compactReqs})"
                    : $"{mixedTokens} · Grok Bot ({compactReqs})";
                var mixedFigures = period.EstimatedCostUsd is { } mixedExactCost
                    ? $"${mixedExactCost:N2} · {period.Tokens:N0} tokens"
                    : $"{period.Tokens:N0} tokens · cost unavailable";
                TooltipText = period.CostEstimated && period.EstimatedCostUsd.HasValue
                    ? $"{mixedFigures}\nAPI-equivalent estimate; subscription billing may differ\n{grokBotDetail}"
                    : $"{mixedFigures}\n{grokBotDetail}";
                return;
            }

            var tokens = ProviderUsageHistoryViewModel.FormatTokens(period.Tokens);
            Reading = period.EstimatedCostUsd is { } cost
                ? $"${cost:N2} · {tokens}"
                : tokens;
            var figures = period.EstimatedCostUsd is { } exactCost
                ? $"${exactCost:N2} · {period.Tokens:N0} tokens"
                : $"{period.Tokens:N0} tokens · cost unavailable";
            TooltipText = period.CostEstimated && period.EstimatedCostUsd.HasValue
                ? $"{figures}\nAPI-equivalent estimate; subscription billing may differ"
                : figures;
        }
    }

    public sealed class ProviderUsageTrendPointViewModel
    {
        public DateTime Date { get; }
        public ulong Tokens { get; }
        public double? CostUsd { get; }
        public GrokBotUsageSummary? GrokBot { get; }
        public string TooltipText { get; }

        public ProviderUsageTrendPointViewModel(DateTime date, DailyUsage? usage)
        {
            Date = date.Date;
            Tokens = usage?.Tokens ?? 0;
            CostUsd = usage?.EstimatedCostUsd;
            GrokBot = usage?.GrokBot;
            var baseText = CostUsd is { } cost
                ? $"{Date:dddd, MMM d}: {Tokens:N0} tokens · ${cost:N2}"
                : $"{Date:dddd, MMM d}: {Tokens:N0} tokens";
            TooltipText = GrokBot is { Requests: > 0 } grokBot
                ? $"{baseText}\n{grokBot.FormatSummary()}"
                : baseText;
        }
    }
}

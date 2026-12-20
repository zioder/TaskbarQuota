using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using TaskbarQuota.Localization;
using TaskbarQuota.Usage;

namespace TaskbarQuota.ViewModels
{
    public sealed class ProviderUsageHistoryViewModel
    {
        private sealed record CachedProjection(DateTime Today, string LanguageCode, ProviderUsageHistoryViewModel ViewModel);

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
                ? Loc.Format("History_TrendPeak", FormatTokens(peak.Tokens), $"{peak.Date:MMM d}")
                : peakGrokBot?.GrokBot is { Requests: > 0 } peakBot
                    ? Loc.Format("History_TrendPeak", GrokBotUsageSummary.FormatRequests(peakBot.Requests), $"{peakGrokBot.Date:MMM d}")
                    : Loc.Get("History_TrendNoData");
        }

        public static ProviderUsageHistoryViewModel From(UsageHistory? history)
            => From(history, DateTime.Today);

        internal static ProviderUsageHistoryViewModel From(UsageHistory? history, DateTime today)
        {
            if (history is null)
                return Empty;

            var day = today.Date;
            var languageCode = LocalizationService.CurrentLanguage.Code;
            if (ProjectionCache.TryGetValue(history, out var cached)
                && cached.Today == day
                && string.Equals(cached.LanguageCode, languageCode, StringComparison.OrdinalIgnoreCase))
                return cached.ViewModel;

            var viewModel = Create(history, day);
            ProjectionCache.AddOrUpdate(history, new CachedProjection(day, languageCode, viewModel));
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
        public GrokBotUsageSummary? GrokBot { get; }
        public string TooltipText { get; }

        public ProviderUsageTrendPointViewModel(DateTime date, DailyUsage? usage)
        {
            Date = date.Date;
            Tokens = usage?.Tokens ?? 0;
            CostUsd = usage?.EstimatedCostUsd;
            GrokBot = usage?.GrokBot;
            var exactTokens = Loc.Format("History_TokensFormatted", $"{Tokens:N0}");
            var baseText = CostUsd is { } cost
                ? $"{Date:dddd, MMM d}: {exactTokens} · ${cost:N2}"
                : $"{Date:dddd, MMM d}: {exactTokens}";
            TooltipText = GrokBot is { Requests: > 0 } grokBot
                ? $"{baseText}\n{grokBot.FormatSummary()}"
                : baseText;
        }
    }
}

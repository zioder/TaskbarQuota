using System;
using System.Linq;
using System.Text.Json;
using TaskbarQuota.Usage;
using TaskbarQuota.Usage.Providers;
using TaskbarQuota.ViewModels;
using Xunit;

namespace TaskbarQuota.Tests;

public sealed class CursorGrokBotUsageTests
{
    [Fact]
    public void ParseGrokBotWindow_BuildsWeeklyMeter()
    {
        using var doc = JsonDocument.Parse(
            """
            {
              "usagePercent": 37,
              "nextResetTimestampUtc": "2026-11-17T12:00:00Z",
              "hasNonZeroIncludedLimit": true
            }
            """);

        var window = CursorProvider.ParseGrokBotWindow(doc.RootElement);

        Assert.NotNull(window);
        Assert.Equal(CursorProvider.GrokBotWindowId, window.Id);
        Assert.Equal("Grok Bot", window.Title);
        Assert.Equal(37, window.Window.UsedPercent);
        Assert.Equal(QuotaWindowLength.Weekly, window.Window.WindowMinutes);
        Assert.NotNull(window.Window.ResetAt);
    }

    [Theory]
    [InlineData("""{"usagePercent":10,"includedLimitZero":true}""")]
    [InlineData("""{"usagePercent":10,"hasNonZeroIncludedLimit":false}""")]
    [InlineData("""{"usage_percent":5,"uses_pooled_enterprise_allowance":true}""")]
  public void ParseGrokBotWindow_IsNullWithoutGrant(string json)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.Null(CursorProvider.ParseGrokBotWindow(doc.RootElement));
    }

    [Fact]
    public void ParseGrokBotWindow_AcceptsSnakeCaseFields()
    {
        using var doc = JsonDocument.Parse(
            """{"usage_percent":12,"next_reset_timestamp_utc":"2026-11-20T00:00:00Z"}""");

        var window = CursorProvider.ParseGrokBotWindow(doc.RootElement);

        Assert.NotNull(window);
        Assert.Equal(12, window!.Window.UsedPercent);
    }

    [Theory]
    [InlineData("grok-bot", true)]
    [InlineData("grok-bot-default", true)]
    [InlineData("grok-bot-automation", true)]
    [InlineData("GROK-BOT-CUSTOM", true)]
    [InlineData("Grok-Bot", true)]
    [InlineData("grok-bot2", false)]
    [InlineData("composer-2", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsGrokBotModel_MatchesExpectedPrefixesCaseInsensitively(string? model, bool expected)
    {
        Assert.Equal(expected, UsageHistoryService.IsGrokBotModel(model));
    }

    [Fact]
    public void CursorDashboardEvents_TracksPaidGrokBotSpendAndRequestCounts()
    {
        var now = new DateTimeOffset(2026, 8, 5, 12, 0, 0, TimeSpan.Zero);
        var timestamp = now.AddHours(-2).ToUnixTimeMilliseconds();
        var json = $$"""
            {"totalUsageEventsCount":"2","usageEventsDisplay":[{
              "timestamp":"{{timestamp}}","model":"grok-bot-default","isTokenBasedCall":false,
              "chargedCents":"40"
            },{
              "timestamp":"{{timestamp}}","model":"grok-bot-automation","isTokenBasedCall":false,
              "chargedCents":126
            }]}
            """;

        var events = CursorUsageEventsClient.ParsePageForTesting(json, out var total);
        var history = UsageHistoryService.BuildFromCursorDashboardEvents(events, now);

        Assert.Equal(2, total);
        Assert.NotNull(history.Today);
        Assert.Equal(0UL, history.Today!.Tokens);
        Assert.Equal(1.66, history.Today.EstimatedCostUsd!.Value, 6);
        Assert.False(history.Today.CostEstimated);
        Assert.True(history.Today.EstimateComplete);
        Assert.Equal(2, history.Today.Records);
        Assert.NotNull(history.Today.GrokBot);
        Assert.Equal(1.66, history.Today.GrokBot!.ChargedUsd!.Value, 6);
        Assert.Equal(2, history.Today.GrokBot.Requests);
        Assert.Equal(0, history.Today.GrokBot.UnpricedRequests);
        Assert.True(history.Today.GrokBot.HasCompleteCost);
        Assert.Equal(history.Today.GrokBot.ChargedUsd, history.GrokBot!.ChargedUsd);
        Assert.Equal(2, history.Daily.Single().GrokBot!.Requests);
        Assert.Equal(2, history.Today.ModelBreakdown!.Models.Count);
        Assert.Contains("Grok Bot", history.Today.ModelBreakdown.SourceNote, StringComparison.Ordinal);

        var vm = ProviderUsageHistoryViewModel.CreateForTesting(history, now.LocalDateTime.Date);
        Assert.True(vm.HasData);
        Assert.Equal("$1.66 · Grok Bot (2 reqs)", vm.Periods[0].Reading);
        Assert.Equal("Grok Bot: $1.66 · 2 requests", vm.Periods[0].TooltipText);
        Assert.Contains("Grok Bot: $1.66 · 2 requests", vm.TrendPoints[^1].TooltipText, StringComparison.Ordinal);
    }

    [Fact]
    public void CursorDashboardEvents_PreservesIncludedZeroDollarGrokBotEvents()
    {
        var now = new DateTimeOffset(2026, 8, 5, 12, 0, 0, TimeSpan.Zero);
        var timestamp = now.AddHours(-1).ToUnixTimeMilliseconds();
        var json = $$"""
            {"totalUsageEventsCount":"1","usageEventsDisplay":[{
              "timestamp":"{{timestamp}}","model":"grok-bot","isTokenBasedCall":false,
              "chargedCents":0
            }]}
            """;

        var events = CursorUsageEventsClient.ParsePageForTesting(json, out _);
        var history = UsageHistoryService.BuildFromCursorDashboardEvents(events, now);

        Assert.NotNull(history.Today);
        Assert.Equal(0UL, history.Today!.Tokens);
        Assert.Equal(0d, history.Today.EstimatedCostUsd!.Value, 6);
        Assert.False(history.Today.CostEstimated);
        Assert.True(history.Today.EstimateComplete);
        Assert.Equal(1, history.Today.Records);
        Assert.NotNull(history.Today.GrokBot);
        Assert.Equal(0d, history.Today.GrokBot!.ChargedUsd!.Value, 6);
        Assert.Equal(1, history.Today.GrokBot.Requests);
        Assert.Equal(0, history.Today.GrokBot.UnpricedRequests);

        var vm = ProviderUsageHistoryViewModel.CreateForTesting(history, now.LocalDateTime.Date);
        Assert.True(vm.HasData);
        Assert.Equal("$0.00 · Grok Bot (1 req)", vm.Periods[0].Reading);
        Assert.Equal("Grok Bot: $0.00 · 1 request (included)", vm.Periods[0].TooltipText);
    }

    [Fact]
    public void CursorDashboardEvents_MixedWindowCombinesTokenAndGrokBotWithoutFakeTokens()
    {
        var now = new DateTimeOffset(2026, 8, 5, 12, 0, 0, TimeSpan.Zero);
        var timestamp = now.AddHours(-1).ToUnixTimeMilliseconds();
        var json = $$"""
            {"totalUsageEventsCount":"3","usageEventsDisplay":[{
              "timestamp":"{{timestamp}}","model":"composer-2","composerId":"session-1",
              "chargedCents":"0.40",
              "tokenUsage":{"inputTokens":"100","outputTokens":20,"cacheWriteTokens":30,"cacheReadTokens":40,"totalCents":"0.25"}
            },{
              "timestamp":"{{timestamp}}","model":"grok-bot-default","isTokenBasedCall":false,
              "chargedCents":"50"
            },{
              "timestamp":"{{timestamp}}","model":"composer-2","chargedCents":"0.10"
            }]}
            """;

        var events = CursorUsageEventsClient.ParsePageForTesting(json, out _);
        var history = UsageHistoryService.BuildFromCursorDashboardEvents(events, now);

        Assert.NotNull(history.Today);
        Assert.Equal(190UL, history.Today!.Tokens);
        Assert.Equal(0.5025, history.Today.EstimatedCostUsd!.Value, 6);
        Assert.False(history.Today.CostEstimated);
        Assert.True(history.Today.EstimateComplete);
        Assert.Equal(2, history.Today.Records);
        Assert.Equal(0.50, history.Today.GrokBot!.ChargedUsd!.Value, 6);
        Assert.Equal(1, history.Today.GrokBot.Requests);
        Assert.Equal(new[] { "composer-2", "grok-bot-default" },
            history.Today.ModelBreakdown!.Models.Select(m => m.Model).ToArray());

        var vm = ProviderUsageHistoryViewModel.CreateForTesting(history, now.LocalDateTime.Date);
        Assert.True(vm.HasData);
        Assert.True(vm.HasTrend);
        Assert.Equal("$0.50 · 190 tokens · Grok Bot (1 req)", vm.Periods[0].Reading);
        Assert.Contains("Grok Bot: $0.50 · 1 request", vm.Periods[0].TooltipText, StringComparison.Ordinal);
    }

    [Fact]
    public void CursorDashboardEvents_OmittedChargedCentsFailsClosedWithoutInventingCost()
    {
        var now = new DateTimeOffset(2026, 8, 5, 12, 0, 0, TimeSpan.Zero);
        var timestamp = now.AddHours(-1).ToUnixTimeMilliseconds();
        var json = $$"""
            {"totalUsageEventsCount":"1","usageEventsDisplay":[{
              "timestamp":"{{timestamp}}","model":"grok-bot-default","isTokenBasedCall":false
            }]}
            """;

        var events = CursorUsageEventsClient.ParsePageForTesting(json, out _);
        var history = UsageHistoryService.BuildFromCursorDashboardEvents(events, now);

        Assert.NotNull(history.Today);
        Assert.Equal(0UL, history.Today!.Tokens);
        Assert.Null(history.Today.EstimatedCostUsd);
        Assert.False(history.Today.CostEstimated);
        Assert.False(history.Today.EstimateComplete);
        Assert.NotNull(history.Today.GrokBot);
        Assert.Null(history.Today.GrokBot!.ChargedUsd);
        Assert.Equal(1, history.Today.GrokBot.Requests);
        Assert.Equal(1, history.Today.GrokBot.UnpricedRequests);
        Assert.False(history.Today.GrokBot.HasCompleteCost);

        var vm = ProviderUsageHistoryViewModel.CreateForTesting(history, now.LocalDateTime.Date);
        Assert.True(vm.HasData);
        Assert.Equal("Grok Bot (1 req) · cost unavailable", vm.Periods[0].Reading);
        Assert.Equal("Grok Bot: 1 request · cost unavailable", vm.Periods[0].TooltipText);
    }

    [Fact]
    public void CursorDashboardEvents_PartialOmittedChargedCentsFailsClosedForGrokBotSummary()
    {
        var now = new DateTimeOffset(2026, 8, 5, 12, 0, 0, TimeSpan.Zero);
        var timestamp = now.AddHours(-1).ToUnixTimeMilliseconds();
        var json = $$"""
            {"totalUsageEventsCount":"2","usageEventsDisplay":[{
              "timestamp":"{{timestamp}}","model":"grok-bot-default","isTokenBasedCall":false,"chargedCents":"25"
            },{
              "timestamp":"{{timestamp}}","model":"grok-bot-default","isTokenBasedCall":false
            }]}
            """;

        var events = CursorUsageEventsClient.ParsePageForTesting(json, out _);
        var history = UsageHistoryService.BuildFromCursorDashboardEvents(events, now);

        Assert.NotNull(history.Today);
        Assert.Null(history.Today!.EstimatedCostUsd);
        Assert.False(history.Today.EstimateComplete);
        Assert.NotNull(history.Today.GrokBot);
        Assert.Null(history.Today.GrokBot!.ChargedUsd);
        Assert.Equal(2, history.Today.GrokBot.Requests);
        Assert.Equal(1, history.Today.GrokBot.UnpricedRequests);
        Assert.False(history.Today.GrokBot.HasCompleteCost);
    }

    [Fact]
    public void TotalSpendItems_SurfaceGrokBotSummaryAndRequestCounts()
    {
        var summary = TotalSpendViewModel.SumGrokBot(new[]
        {
            new GrokBotUsageSummary(0.75, 1),
            new GrokBotUsageSummary(0.25, 2),
        });
        Assert.NotNull(summary);
        Assert.Equal(1.00, summary!.ChargedUsd!.Value, 6);
        Assert.Equal(3, summary.Requests);
        Assert.Equal("Grok Bot: $1.00 · 3 requests", summary.FormatSummary());

        var unpriced = TotalSpendViewModel.SumGrokBot(new[]
        {
            new GrokBotUsageSummary(0.75, 1),
            new GrokBotUsageSummary(null, 1, unpricedRequests: 1),
        });
        Assert.NotNull(unpriced);
        Assert.Null(unpriced!.ChargedUsd);
        Assert.Equal(2, unpriced.Requests);
        Assert.Equal(1, unpriced.UnpricedRequests);
        Assert.Equal("Grok Bot: 2 requests · cost unavailable", unpriced.FormatSummary());

        var modelItem = new CombinedModelUsageItemViewModel("Cursor", "grok-bot-default", 0, 0.75, 1.00, records: 1);
        Assert.Equal("1 req", modelItem.TokensText);
        Assert.Equal("$0.75", modelItem.CostText);

        var dayItem = new CombinedDayUsageItemViewModel(new DateTime(2026, 8, 5), 0, 1.00, grokBotRequests: 2);
        Assert.Equal("2 reqs", dayItem.TokensText);
        Assert.Equal("$1.00", dayItem.CostText);

        var unpricedDayItem = new CombinedDayUsageItemViewModel(new DateTime(2026, 8, 5), 0, null, grokBotRequests: 1);
        Assert.Equal("1 req", unpricedDayItem.TokensText);
        Assert.Equal("Unavailable", unpricedDayItem.CostText);

        var partialDayItem = new CombinedDayUsageItemViewModel(new DateTime(2026, 8, 5), 0, 0.25, grokBotRequests: 2, isPartialCost: true);
        Assert.Equal("$0.25+", partialDayItem.CostText);
    }

    [Fact]
    public void GrokBotOnlyHistory_EnablesDailyTrendAndTokenOnlyCostSeparatesFromCacheSavingsDenominator()
    {
        var now = new DateTimeOffset(2026, 8, 5, 12, 0, 0, TimeSpan.Zero);
        var timestamp = now.AddHours(-1).ToUnixTimeMilliseconds();
        var grokBotOnlyJson = $$"""
            {"totalUsageEventsCount":"2","usageEventsDisplay":[{
              "timestamp":"{{timestamp}}","model":"grok-bot-default","isTokenBasedCall":false,"chargedCents":"50"
            },{
              "timestamp":"{{timestamp}}","model":"grok-bot-default","isTokenBasedCall":false,"chargedCents":"25"
            }]}
            """;

        var grokOnlyHistory = UsageHistoryService.BuildFromCursorDashboardEvents(
            CursorUsageEventsClient.ParsePageForTesting(grokBotOnlyJson, out _), now);
        var historyVm = ProviderUsageHistoryViewModel.CreateForTesting(grokOnlyHistory, now.LocalDateTime.Date);
        Assert.True(historyVm.HasTrend);
        Assert.Contains("2 requests", historyVm.TrendAutomationName);
        Assert.Null(grokOnlyHistory.Today!.TokenCostUsd);

        var mixedJson = $$"""
            {"totalUsageEventsCount":"2","usageEventsDisplay":[{
              "timestamp":"{{timestamp}}","model":"claude-4-sonnet","isTokenBasedCall":true,
              "chargedCents":"100",
              "tokenUsage":{"inputTokens":1000,"outputTokens":500,"cacheReadTokens":10000,"totalCents":100}
            },{
              "timestamp":"{{timestamp}}","model":"grok-bot-default","isTokenBasedCall":false,"chargedCents":"300"
            }]}
            """;
        var mixedHistory = UsageHistoryService.BuildFromCursorDashboardEvents(
            CursorUsageEventsClient.ParsePageForTesting(mixedJson, out _), now);
        Assert.Equal(4.00, mixedHistory.Today!.EstimatedCostUsd!.Value, 6);
        Assert.Equal(1.00, mixedHistory.Today.TokenCostUsd!.Value, 6);
    }

    [Fact]
    public void ParseGrokBotWindow_NonBooleanPrimaryFlag_DoesNotFallBackToAlternateFlag()
    {
        using var doc = JsonDocument.Parse(
            """
            {
              "usagePercent": 37,
              "includedLimitZero": null,
              "included_limit_zero": true
            }
            """);

        var window = CursorProvider.ParseGrokBotWindow(doc.RootElement);
        Assert.NotNull(window);
        Assert.Equal(37, window!.Window.UsedPercent, 3);
    }
}

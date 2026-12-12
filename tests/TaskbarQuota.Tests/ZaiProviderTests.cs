using System;
using System.Text.Json;
using TaskbarQuota;
using TaskbarQuota.Controls;
using TaskbarQuota.Usage;
using TaskbarQuota.Usage.Providers;

namespace TaskbarQuota.Tests;

[Collection(WidgetRowSettingsCollection.Name)]
public class ZaiProviderTests
{
    [Fact]
    public void BuildResult_ParsesTokenLimitWithPlanName()
    {
        const string json = """
        {
          "code": 200,
          "success": true,
          "msg": "ok",
          "data": {
            "planName": "GLM Coding Pro",
            "limits": [
              {
                "type": "TOKENS_LIMIT",
                "unit": 3,
                "number": 30,
                "usage": 500000,
                "currentValue": 120000,
                "remaining": 380000,
                "percentage": 24
              }
            ]
          }
        }
        """;
        using var doc = JsonDocument.Parse(json);
        var result = ZaiProvider.BuildResult(doc.RootElement);
        Assert.Equal("api", result.SourceLabel);
        Assert.Equal("GLM Coding Pro", result.Usage.LoginMethod);
        Assert.InRange(result.Usage.Primary.UsedPercent, 23, 25);
        Assert.Equal(30 * 60, result.Usage.Primary.WindowMinutes);
    }

    [Fact]
    public void BuildResult_ParsesDualTokenLimits_ShortAndLong()
    {
        const string json = """
        {
          "code": 200,
          "success": true,
          "data": {
            "planName": "GLM Coding Max",
            "limits": [
              {
                "type": "TOKENS_LIMIT",
                "unit": 3,
                "number": 5,
                "usage": 100000,
                "currentValue": 40000,
                "remaining": 60000,
                "percentage": 40
              },
              {
                "type": "TOKENS_LIMIT",
                "unit": 1,
                "number": 30,
                "usage": 1000000,
                "currentValue": 200000,
                "remaining": 800000,
                "percentage": 20
              }
            ]
          }
        }
        """;
        using var doc = JsonDocument.Parse(json);
        var result = ZaiProvider.BuildResult(doc.RootElement);
        Assert.Equal(5 * 60, result.Usage.Primary.WindowMinutes);
        Assert.InRange(result.Usage.Primary.UsedPercent, 39, 41);
        Assert.NotNull(result.Usage.Secondary);
        Assert.Equal(30 * 24 * 60, result.Usage.Secondary!.WindowMinutes);
        Assert.InRange(result.Usage.Secondary.UsedPercent, 19, 21);
    }


    [Fact]
    public void BuildResult_FallsBackToTimeLimitWhenNoTokens()
    {
        const string json = """
        {
          "code": 200,
          "success": true,
          "data": {
            "planName": "Custom Plan",
            "limits": [
              {
                "type": "TIME_LIMIT",
                "unit": 3,
                "number": 5,
                "usage": 600,
                "currentValue": 100,
                "remaining": 500,
                "percentage": 17
              }
            ]
          }
        }
        """;
        using var doc = JsonDocument.Parse(json);
        var result = ZaiProvider.BuildResult(doc.RootElement);
        Assert.Equal(5 * 60, result.Usage.Primary.WindowMinutes);
        Assert.InRange(result.Usage.Primary.UsedPercent, 16, 18);
        Assert.Null(result.Usage.Secondary);
    }

    [Fact]
    public void BuildResult_UsesPercentageWhenNoUsageField()
    {
        const string json = """
        {
          "code": 200,
          "success": true,
          "data": {
            "planName": "GLM Coding Pro",
            "limits": [
              {
                "type": "TOKENS_LIMIT",
                "unit": 3,
                "number": 5,
                "percentage": 55
              }
            ]
          }
        }
        """;
        using var doc = JsonDocument.Parse(json);
        var result = ZaiProvider.BuildResult(doc.RootElement);
        Assert.Equal(55, result.Usage.Primary.UsedPercent, 0);
    }

    [Fact]
    public void BuildResult_ThrowsOnApiError()
    {
        const string json = """{ "code": 401, "success": false, "msg": "Invalid API key" }""";
        using var doc = JsonDocument.Parse(json);
        var ex = Assert.Throws<ProviderException>(() => ZaiProvider.BuildResult(doc.RootElement));
        Assert.Equal(ProviderErrorKind.Other, ex.Kind);
        Assert.Contains("Invalid API key", ex.Message);
    }

    [Fact]
    public void BuildResult_HandlesNoLimits()
    {
        const string json = """
        { "code": 200, "success": true, "data": { "planName": "Free" } }
        """;
        using var doc = JsonDocument.Parse(json);
        var result = ZaiProvider.BuildResult(doc.RootElement);
        Assert.Equal(0, result.Usage.Primary.UsedPercent);
        Assert.Null(result.Usage.Secondary);
        Assert.Equal("Free", result.Usage.LoginMethod);
    }

    [Fact]
    public void BuildResult_SetsDashboardUrl()
    {
        const string json = """
        { "code": 200, "success": true, "data": { "planName": "GLM Coding Lite", "limits": [] } }
        """;
        using var doc = JsonDocument.Parse(json);
        var result = ZaiProvider.BuildResult(doc.RootElement);
        Assert.Equal("https://z.ai/manage-apikey/coding-plan/personal/my-plan", result.Usage.UsageDashboardUrl);
    }

    [Fact]
    public void BuildResult_ParsesPlanFromAlternateFieldNames()
    {
        const string json = """
        { "code": 200, "success": true, "data": { "plan": "GLM Coding Max", "limits": [] } }
        """;
        using var doc = JsonDocument.Parse(json);
        var result = ZaiProvider.BuildResult(doc.RootElement);
        Assert.Equal("GLM Coding Max", result.Usage.LoginMethod);
    }

    [Fact]
    public void BuildResult_PairsCurrentSubscriptionWithCreditWindows()
    {
        const string quotaJson = """
        {
          "code": 200,
          "success": true,
          "data": {
            "level": "pro",
            "limits": [
              {
                "type": "TOKENS_LIMIT",
                "unit": 3,
                "number": 5,
                "usage": 12000,
                "currentValue": 2400,
                "remaining": 9600,
                "percentage": 20
              },
              {
                "type": "TOKENS_LIMIT",
                "unit": 6,
                "number": 1,
                "usage": 60000,
                "currentValue": 15000,
                "remaining": 45000,
                "percentage": 25
              }
            ]
          }
        }
        """;
        const string subscriptionJson = """
        {
          "code": 200,
          "success": true,
          "data": [
            {
              "productId": "expired-product",
              "productName": "GLM Coding Lite",
              "inCurrentPeriod": false,
              "status": "EXPIRED"
            },
            {
              "productId": "product-448ee2",
              "productName": "GLM Coding Pro",
              "inCurrentPeriod": true,
              "status": "VALID"
            }
          ]
        }
        """;

        using var quota = JsonDocument.Parse(quotaJson);
        using var subscription = JsonDocument.Parse(subscriptionJson);
        var result = ZaiProvider.BuildResult(quota.RootElement, subscription.RootElement);

        Assert.Equal("GLM Coding Pro", result.Usage.LoginMethod);
        Assert.Equal(20d, result.Usage.Primary.UsedPercent, 0);
        Assert.Equal(25d, result.Usage.Secondary!.UsedPercent, 0);
        Assert.False(result.Usage.HasPrimaryWindow);
        Assert.NotNull(result.Usage.Cost);
        Assert.Equal("Credits", result.Usage.Cost!.Label);
        Assert.Equal("credits", result.Usage.Cost.Currency);
        Assert.Equal(9_600d, result.Usage.Cost.Amount, 0);
        Assert.Equal(12_000d, result.Usage.Cost.Limit!.Value, 0);
    }

    [Fact]
    public void BuildResult_ShowsCurrentCreditWindowsWithoutSubscriptionMetadata()
    {
        const string json = """
        {
          "success": true,
          "data": {
            "level": "lite",
            "limits": [
              { "type": "TOKENS_LIMIT", "unit": 3, "number": 5, "usage": 1000, "remaining": 1000 },
              { "type": "CREDIT_LIMIT", "unit": 6, "number": 1, "usage": 10000, "currentValue": 240, "remaining": 9760, "percentage": 2 },
              { "type": "CREDIT_LIMIT", "unit": 3, "number": 5, "usage": 2000, "currentValue": 240, "remaining": 1760, "percentage": 12 }
            ]
          }
        }
        """;
        using var doc = JsonDocument.Parse(json);
        var usage = ZaiProvider.BuildResult(doc.RootElement).Usage;

        Assert.Equal("GLM Coding Lite", usage.LoginMethod);
        Assert.Equal(300, usage.Primary.WindowMinutes);
        Assert.Equal(12d, usage.Primary.UsedPercent, 1);
        Assert.False(usage.HasPrimaryWindow);
        Assert.Equal(1760d, usage.Cost!.Amount);
        Assert.Equal(2000d, usage.Cost.Limit);
        Assert.Equal(10080, usage.Secondary!.WindowMinutes);
        Assert.Equal(2.4d, usage.Secondary.UsedPercent, 1);

        var result = UsageResult.Success(ProviderId.Zai, new ZaiProvider(), new ProviderFetchResult(usage, "api"));
        Assert.Equal(new[] { "Session", "Weekly" }, WidgetSummary.BuildRowLabelsForTesting(result, usage));
        Assert.Equal(2, WidgetSummary.CountRenderedRows(result));
    }

    [Fact]
    public void BuildResult_ShowsWeeklyOnlyCreditQuotaInWeeklyRow()
    {
        const string json = """
        { "success": true, "data": { "limits": [
          { "type": "CREDIT_LIMIT", "unit": 6, "number": 1, "usage": 10000, "remaining": 7500 }
        ] } }
        """;
        using var doc = JsonDocument.Parse(json);
        var usage = ZaiProvider.BuildResult(doc.RootElement).Usage;

        Assert.False(usage.HasPrimaryWindow);
        Assert.Null(usage.Cost);
        Assert.Equal(25d, usage.Secondary!.UsedPercent);
        var result = UsageResult.Success(ProviderId.Zai, new ZaiProvider(), new ProviderFetchResult(usage, "api"));
        Assert.Equal(new[] { "Weekly" }, WidgetSummary.BuildRowLabelsForTesting(result, usage));
    }

    [Fact]
    public void BuildResult_KeepsWeeklyTokenQuotaAlongsideSessionCredits()
    {
        const string json = """
        { "success": true, "data": { "limits": [
          { "type": "CREDIT_LIMIT", "unit": 3, "number": 5, "usage": 2000, "remaining": 1500 },
          { "type": "TOKENS_LIMIT", "unit": 6, "number": 1, "usage": 10000, "remaining": 9000 }
        ] } }
        """;
        using var doc = JsonDocument.Parse(json);
        var usage = ZaiProvider.BuildResult(doc.RootElement).Usage;

        Assert.Equal(1500d, usage.Cost!.Amount);
        Assert.Equal(10080, usage.Secondary!.WindowMinutes);
        Assert.Equal(10d, usage.Secondary.UsedPercent);
    }

    [Fact]
    public void WidgetSessionPrefersAnExplicitSettingOverTheLegacyCreditsSetting()
    {
        WidgetSettingsService.ResetRowVisibilityForTesting();
        try
        {
            WidgetSettingsService.SetRowVisibleForTesting(ProviderId.Zai, WidgetSettingsService.RowCredits, false);
            Assert.False(WidgetSettingsService.IsRowVisible(ProviderId.Zai, WidgetSettingsService.RowPrimary));

            WidgetSettingsService.SetRowVisibleForTesting(ProviderId.Zai, WidgetSettingsService.RowPrimary, true);
            Assert.True(WidgetSettingsService.IsRowVisible(ProviderId.Zai, WidgetSettingsService.RowPrimary));
        }
        finally
        {
            WidgetSettingsService.ResetRowVisibilityForTesting();
        }
    }

    [Theory]
    [InlineData("TOKENS_LIMIT")]
    [InlineData("CREDIT_LIMIT")]
    public void BuildResult_LegacySubscriptionKeepsPercentageDisplay(string limitType)
    {
        const string quotaJson = """
        {
          "code": 200,
          "success": true,
          "data": {
            "limits": [
              {
                "type": "TOKENS_LIMIT",
                "unit": 3,
                "number": 5,
                "usage": 1000,
                "currentValue": 250,
                "remaining": 750,
                "percentage": 25
              }
            ]
          }
        }
        """;
        const string subscriptionJson = """
        {
          "code": 200,
          "success": true,
          "data": [
            {
              "productId": "legacy-v2",
              "productName": "Legacy Plan V2",
              "inCurrentPeriod": true,
              "status": "VALID"
            }
          ]
        }
        """;

        using var quota = JsonDocument.Parse(quotaJson.Replace("TOKENS_LIMIT", limitType, StringComparison.Ordinal));
        using var subscription = JsonDocument.Parse(subscriptionJson);
        var result = ZaiProvider.BuildResult(quota.RootElement, subscription.RootElement);

        Assert.Equal("Legacy Plan V2", result.Usage.LoginMethod);
        Assert.Null(result.Usage.Cost);
        Assert.True(result.Usage.HasPrimaryWindow);
    }

    [Fact]
    public void BuildResult_GenericLegacyTierNameDoesNotImplyCredits()
    {
        const string quotaJson = """
        {
          "code": 200,
          "success": true,
          "data": {
            "limits": [
              { "type": "TOKENS_LIMIT", "unit": 3, "number": 5, "usage": 1000, "remaining": 750, "percentage": 25 }
            ]
          }
        }
        """;
        const string subscriptionJson = """
        {
          "code": 200,
          "success": true,
          "data": [
            {
              "productId": "older-product-id",
              "productName": "GLM Coding Pro",
              "inCurrentPeriod": true,
              "status": "VALID"
            }
          ]
        }
        """;

        using var quota = JsonDocument.Parse(quotaJson);
        using var subscription = JsonDocument.Parse(subscriptionJson);
        var result = ZaiProvider.BuildResult(quota.RootElement, subscription.RootElement);

        Assert.Equal("GLM Coding Pro", result.Usage.LoginMethod);
        Assert.Null(result.Usage.Cost);
    }

    [Fact]
    public void BuildResult_FallsBackToQuotaLevelWithoutSubscription()
    {
        const string json = """
        {
          "code": 200,
          "success": true,
          "data": { "level": "MAX", "limits": [] }
        }
        """;

        using var doc = JsonDocument.Parse(json);
        var result = ZaiProvider.BuildResult(doc.RootElement);

        Assert.Equal("GLM Coding Max", result.Usage.LoginMethod);
        Assert.Null(result.Usage.Cost);
    }

    [Fact]
    public void BuildSubscriptionUrl_ReplacesQuotaPathAndQuery()
    {
        Assert.Equal(
            "https://api.z.ai/api/biz/subscription/list",
            ZaiProvider.BuildSubscriptionUrl("https://api.z.ai/api/monitor/usage/quota/limit?ignored=1"));
    }

    [Fact]
    public void ResolvePricing_CreditPlansUseOneXPeakAndHalfXOffPeak()
    {
        var peak = ZaiProvider.ResolvePricing(
            isCreditPlan: true,
            productName: "GLM Coding Pro",
            new DateTimeOffset(2026, 8, 14, 6, 0, 0, TimeSpan.Zero)); // 14:00 Singapore
        var offPeak = ZaiProvider.ResolvePricing(
            isCreditPlan: true,
            productName: "GLM Coding Pro",
            new DateTimeOffset(2026, 8, 14, 10, 0, 0, TimeSpan.Zero)); // 18:00 Singapore

        Assert.Equal("PEAK", peak!.Period);
        Assert.Equal(1d, peak.Multiplier);
        Assert.Equal("OFF-PEAK", offPeak!.Period);
        Assert.Equal(0.5d, offPeak.Multiplier);
    }

    [Fact]
    public void ResolvePricing_LegacyV2UsesThreeXPeakAndOneXOffPeak()
    {
        var peak = ZaiProvider.ResolvePricing(
            isCreditPlan: false,
            productName: "Legacy Plan V2",
            new DateTimeOffset(2026, 8, 14, 6, 0, 0, TimeSpan.Zero));
        var offPeak = ZaiProvider.ResolvePricing(
            isCreditPlan: false,
            productName: "Legacy Plan V2",
            new DateTimeOffset(2026, 8, 14, 10, 0, 0, TimeSpan.Zero));

        Assert.Equal("PEAK", peak!.Period);
        Assert.Equal(3d, peak.Multiplier);
        Assert.Equal("OFF-PEAK", offPeak!.Period);
        Assert.Equal(1d, offPeak.Multiplier);
    }

    [Fact]
    public void BuildResult_ComputesUsedPercentFromRemaining()
    {
        const string json = """
        {
          "code": 200,
          "success": true,
          "data": {
            "limits": [
              {
                "type": "TOKENS_LIMIT",
                "unit": 3,
                "number": 5,
                "usage": 1000,
                "remaining": 750,
                "percentage": 0
              }
            ]
          }
        }
        """;
        using var doc = JsonDocument.Parse(json);
        var result = ZaiProvider.BuildResult(doc.RootElement);
        Assert.Equal(25d, result.Usage.Primary.UsedPercent, 0);
    }

    [Fact]
    public void BuildResult_ThrowsOnNoCodingPlan()
    {
        // Real Z.ai API response when user has no active coding plan
        const string json = """
        { "code": 500, "msg": "no active coding plan", "success": false }
        """;
        using var doc = JsonDocument.Parse(json);
        var ex = Assert.Throws<ProviderException>(() => ZaiProvider.BuildResult(doc.RootElement));
        Assert.Equal(ProviderErrorKind.Other, ex.Kind);
        Assert.Contains("no active coding plan", ex.Message);
    }

    [Fact]
    public void WidgetRows_ForZai_ToggleSessionAndMcpRows()
    {
        WidgetSettingsService.ResetRowVisibilityForTesting();
        try
        {
            var usage = new UsageSnapshot(new RateWindow(10));
            usage.ExtraRateWindows.Add(new NamedRateWindow("zai-mcp", "MCP", new RateWindow(0, label: "MCP")));
            var result = UsageResult.Success(ProviderId.Zai, new ZaiProvider(), new ProviderFetchResult(usage, "api"));

            var defaultLabels = WidgetSummary.BuildRowLabelsForTesting(result, usage);
            Assert.Equal(new[] { "Session", "MCP" }, defaultLabels);

            WidgetSettingsService.SetRowVisibleForTesting(ProviderId.Zai, WidgetSettingsService.RowExtra, false);
            Assert.Equal(new[] { "Session" }, WidgetSummary.BuildRowLabelsForTesting(result, usage));

            WidgetSettingsService.SetRowVisibleForTesting(ProviderId.Zai, WidgetSettingsService.RowExtra, true);
            WidgetSettingsService.SetRowVisibleForTesting(ProviderId.Zai, WidgetSettingsService.RowPrimary, false);
            Assert.Equal(new[] { "MCP" }, WidgetSummary.BuildRowLabelsForTesting(result, usage));
        }
        finally
        {
            WidgetSettingsService.ResetRowVisibilityForTesting();
        }
    }

    [Fact]
    public void ReadApiKeyFromZCodeConfig_FindsKeyInConfig()
    {
        // This test verifies the method can parse the ZCode config format
        var tempDir = Path.Combine(Path.GetTempPath(), $"zcode-test-{Guid.NewGuid():N}");
        var configDir = Path.Combine(tempDir, ".zcode", "v2");
        Directory.CreateDirectory(configDir);

        try
        {
            var configJson = """
            {
              "provider": {
                "builtin:zai-coding-plan": {
                  "options": {
                    "apiKey": "test-key-12345",
                    "baseURL": "https://api.z.ai/api/anthropic"
                  }
                }
              }
            }
            """;
            File.WriteAllText(Path.Combine(configDir, "config.json"), configJson);

            var configPath = Path.Combine(configDir, "config.json");
            Assert.True(File.Exists(configPath));
            Assert.Equal("test-key-12345", ZaiProvider.TryLoadApiKeyFromZCodeConfig(tempDir));
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }
}

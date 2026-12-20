using System;
using System.Text.Json;
using TaskbarQuota.Usage;
using TaskbarQuota.Usage.Providers;

namespace TaskbarQuota.Tests;

public class KimiProviderTests
{
    [Fact]
    public void TryLoadCliAccessToken_ReadsFreshOfficialCliCredential()
    {
        var home = Path.Combine(Path.GetTempPath(), $"kimi-code-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(home, "credentials"));
        try
        {
            File.WriteAllText(Path.Combine(home, "credentials", "kimi-code.json"),
                "{\"access_token\":\"oauth-token\",\"refresh_token\":\"refresh\",\"expires_at\":2000000000}");
            Assert.Equal("oauth-token", KimiProvider.TryLoadCliAccessToken(home, DateTimeOffset.FromUnixTimeSeconds(1900000000)));
            Assert.Null(KimiProvider.TryLoadCliAccessToken(home, DateTimeOffset.FromUnixTimeSeconds(2000000000)));
        }
        finally
        {
            Directory.Delete(home, recursive: true);
        }
    }

    [Fact]
    public void TryLoadCliAccessToken_ReadsEnvNamedCredentialAndPicksLatestExpiry()
    {
        var home = Path.Combine(Path.GetTempPath(), $"kimi-code-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(home, "credentials"));
        try
        {
            File.WriteAllText(Path.Combine(home, "credentials", "kimi-code-env-aaaa.json"),
                "{\"access_token\":\"older\",\"expires_at\":1950000000}");
            File.WriteAllText(Path.Combine(home, "credentials", "kimi-code-env-bbbb.json"),
                "{\"access_token\":\"newer\",\"expires_at\":2000000000}");
            File.WriteAllText(Path.Combine(home, "credentials", "kimi-code-env-cccc.json"), "not json");
            Assert.Equal("newer", KimiProvider.TryLoadCliAccessToken(home, DateTimeOffset.FromUnixTimeSeconds(1900000000)));
        }
        finally
        {
            Directory.Delete(home, recursive: true);
        }
    }

    [Fact]
    public void TryLoadCliAccessToken_SkipsExpiredAndMalformedCredentials()
    {
        var home = Path.Combine(Path.GetTempPath(), $"kimi-code-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(home, "credentials"));
        try
        {
            File.WriteAllText(Path.Combine(home, "credentials", "kimi-code-env-expired.json"),
                "{\"access_token\":\"expired\",\"expires_at\":1900000030}");
            File.WriteAllText(Path.Combine(home, "credentials", "kimi-code-env-numeric-token.json"),
                "{\"access_token\":123,\"expires_at\":2000000000}");
            Assert.Null(KimiProvider.TryLoadCliAccessToken(home, DateTimeOffset.FromUnixTimeSeconds(1900000000)));

            File.WriteAllText(Path.Combine(home, "credentials", "kimi-code-env-string-expiry.json"),
                "{\"access_token\":\"string-expiry\",\"expires_at\":\"2000000000\"}");
            Assert.Equal("string-expiry", KimiProvider.TryLoadCliAccessToken(home, DateTimeOffset.FromUnixTimeSeconds(1900000000)));
        }
        finally
        {
            Directory.Delete(home, recursive: true);
        }
    }

    [Fact]
    public void BuildCodeAPIResult_ToleratesNonIntegerMonthlyResetTime()
    {
        const string json = """
        {
          "limits": [ { "window": { "duration": 300 }, "detail": { "limit": "100", "used": "20" } } ],
          "usages": { "limit_month_total": { "used_ratio": 0.2, "reset_time": 1.5 } }
        }
        """;
        using var doc = JsonDocument.Parse(json);
        var result = KimiProvider.BuildCodeAPIResult(doc.RootElement);
        Assert.InRange(result.Usage.Primary.UsedPercent, 19.9, 20.1);
        Assert.NotNull(result.Usage.Monthly);
        Assert.Null(result.Usage.Monthly!.ResetAt);
    }

    [Fact]
    public void HasUsageWindow_FalseForEmptyResponse()
    {
        using var empty = JsonDocument.Parse("""{ "limits": [], "usages": null }""");
        Assert.False(KimiProvider.HasUsageWindow(KimiProvider.BuildCodeAPIResult(empty.RootElement)));

        using var rate = JsonDocument.Parse("""{ "limits": [ { "window": { "duration": 300 }, "detail": { "limit": "100", "used": "1" } } ] }""");
        Assert.True(KimiProvider.HasUsageWindow(KimiProvider.BuildCodeAPIResult(rate.RootElement)));
    }

    [Fact]
    public void TryLoadCliAccessToken_ReturnsNullWithoutCredentialsDirectory()
    {
        var home = Path.Combine(Path.GetTempPath(), $"kimi-code-test-{Guid.NewGuid():N}");
        Assert.Null(KimiProvider.TryLoadCliAccessToken(home));
    }

    [Fact]
    public void BuildCodeAPIResult_ParsesRateLimitAndMonthlyRatio()
    {
        const string json = """
        {
          "limits": [
            {
              "window": { "duration": 300, "timeUnit": "TIME_UNIT_MINUTE" },
              "detail": { "limit": "100", "used": "36", "remaining": "64", "resetTime": "2026-12-14T15:31:49.184150Z" }
            }
          ],
          "usages": {
            "limit_5h": { "used_ratio": 0.3556, "reset_time": "2026-12-14T15:31:49Z" },
            "limit_month_total": { "used_ratio": 0.0611, "reset_time": "2027-01-15T00:00:00Z" },
            "limit_month_code": { "used_ratio": 0.0438, "reset_time": "2027-01-15T00:00:00Z" }
          }
        }
        """;
        using var doc = JsonDocument.Parse(json);
        var result = KimiProvider.BuildCodeAPIResult(doc.RootElement);
        Assert.InRange(result.Usage.Primary.UsedPercent, 35.9, 36.1);
        Assert.Equal(300, result.Usage.Primary.WindowMinutes);
        Assert.Null(result.Usage.Secondary);
        Assert.NotNull(result.Usage.Monthly);
        Assert.InRange(result.Usage.Monthly!.UsedPercent, 6.0, 6.2);
        Assert.Equal(DateTimeOffset.Parse("2027-01-15T00:00:00Z"), result.Usage.Monthly.ResetAt);
        Assert.False(string.IsNullOrEmpty(result.Usage.Monthly.ResetDescription));
    }

    [Fact]
    public void BuildCodeAPIResult_ApiKeyShapeHasOnlySessionRow()
    {
        const string json = """
        {
          "limits": [
            {
              "window": { "duration": 300, "timeUnit": "TIME_UNIT_MINUTE" },
              "detail": { "limit": "100", "used": "43", "remaining": "57" }
            }
          ],
          "usages": { "limit_5h": { "used_ratio": 0 } }
        }
        """;
        using var doc = JsonDocument.Parse(json);
        var result = KimiProvider.BuildCodeAPIResult(doc.RootElement);
        Assert.InRange(result.Usage.Primary.UsedPercent, 42.9, 43.1);
        Assert.Null(result.Usage.Secondary);
        Assert.Null(result.Usage.Monthly);
    }

    [Fact]
    public void BuildCodeAPIResult_ParsesWeeklyAndRateLimit()
    {
        const string json = """
        {
          "usage": {
            "limit": "200",
            "used": "50",
            "remaining": "150",
            "resetTime": "2026-07-12T00:00:00Z"
          },
          "limits": [
            {
              "window": { "duration": 300, "timeUnit": "MINUTES" },
              "detail": { "limit": "60", "used": "20", "remaining": "40", "resetTime": "2026-07-05T18:00:00Z" }
            }
          ]
        }
        """;
        using var doc = JsonDocument.Parse(json);
        var result = KimiProvider.BuildCodeAPIResult(doc.RootElement);
        Assert.Equal("api", result.SourceLabel);
        Assert.InRange(result.Usage.Primary.UsedPercent, 32, 34);
        Assert.Equal(300, result.Usage.Primary.WindowMinutes);
        Assert.NotNull(result.Usage.Secondary);
        Assert.InRange(result.Usage.Secondary!.UsedPercent, 24, 26);
        Assert.Equal(10080, result.Usage.Secondary.WindowMinutes);
    }

    [Fact]
    public void BuildCodeAPIResult_ParsesWeeklyOnly()
    {
        const string json = """
        {
          "usage": { "limit": "100", "used": "10", "remaining": "90" }
        }
        """;
        using var doc = JsonDocument.Parse(json);
        var result = KimiProvider.BuildCodeAPIResult(doc.RootElement);
        Assert.InRange(result.Usage.Primary.UsedPercent, 9, 11);
        Assert.Null(result.Usage.Secondary);
    }

    [Fact]
    public void ParseWebUsageResponse_FindsWeeklyAndRateLimit()
    {
        const string json = """
        {
          "usages": [
            {
              "scope": "WEEKLY",
              "detail": { "limit": "200", "used": "80", "remaining": "120" },
              "limits": [
                {
                  "window": { "duration": 300, "timeUnit": "MINUTES" },
                  "detail": { "limit": "60", "used": "45", "remaining": "15" }
                }
              ]
            }
          ]
        }
        """;
        using var doc = JsonDocument.Parse(json);
        var (weekly, rateLimit) = KimiProvider.ParseWebUsageResponse(doc.RootElement);
        Assert.NotNull(weekly);
        Assert.Equal("200", weekly!.Limit);
        Assert.NotNull(rateLimit);
        Assert.Equal("60", rateLimit!.Limit);
    }

    [Fact]
    public void ParseUsageDetail_HandlesStringAndNumericValues()
    {
        const string json = """
        { "limit": "500", "used": 123, "remaining": "377", "reset_time": "2026-07-12T00:00:00Z" }
        """;
        using var doc = JsonDocument.Parse(json);
        var detail = KimiProvider.ParseUsageDetail(doc.RootElement);
        Assert.NotNull(detail);
        Assert.Equal("500", detail!.Limit);
        Assert.Equal("123", detail.Used);
        Assert.Equal("377", detail.Remaining);
        Assert.Equal("2026-07-12T00:00:00Z", detail.ResetTime);
    }

    [Fact]
    public void ParseUsageDetail_HandlesSnakeCaseFields()
    {
        const string json = """
        { "limit": 100, "used": 30, "remaining": 70, "reset_at": "2026-07-10T12:00:00Z" }
        """;
        using var doc = JsonDocument.Parse(json);
        var detail = KimiProvider.ParseUsageDetail(doc.RootElement);
        Assert.NotNull(detail);
        Assert.Equal("2026-07-10T12:00:00Z", detail!.ResetTime);
    }

    [Fact]
    public void ParseSubscriptionBalance_ExtractsRatio()
    {
        const string json = """
        {
          "subscriptionBalance": {
            "feature": "FEATURE_OMNI",
            "type": "SUBSCRIPTION",
            "amountUsedRatio": 0.35,
            "expireTime": "2026-08-01T00:00:00Z"
          }
        }
        """;
        using var doc = JsonDocument.Parse(json);
        var balance = KimiProvider.ParseSubscriptionBalance(doc.RootElement);
        Assert.NotNull(balance);
        Assert.Equal(0.35, balance!.AmountUsedRatio);
        Assert.Equal("FEATURE_OMNI", balance.Feature);
    }

    [Fact]
    public void ParseSubscriptionBalance_ReturnsNullWhenMissing()
    {
        const string json = """{ "other": "data" }""";
        using var doc = JsonDocument.Parse(json);
        Assert.Null(KimiProvider.ParseSubscriptionBalance(doc.RootElement));
    }

    [Fact]
    public void BuildCodeAPIResult_HandlesMissingUsage()
    {
        const string json = """{ "usage": {} }""";
        using var doc = JsonDocument.Parse(json);
        // Missing limit field should result in no weekly detail
        var result = KimiProvider.BuildCodeAPIResult(doc.RootElement);
        Assert.Equal(0, result.Usage.Primary.UsedPercent);
    }

    [Fact]
    public void BuildCodeAPIResult_SetsDashboardUrl()
    {
        const string json = """
        { "usage": { "limit": "100", "used": "10" } }
        """;
        using var doc = JsonDocument.Parse(json);
        var result = KimiProvider.BuildCodeAPIResult(doc.RootElement);
        Assert.Equal("https://www.kimi.com/code/console", result.Usage.UsageDashboardUrl);
    }

    [Fact]
    public void Provider_HasCorrectLabels()
    {
        var provider = new KimiProvider();
        Assert.Equal(ProviderId.Kimi, provider.Id);
        Assert.Equal("Kimi", provider.DisplayName);
        Assert.Equal("Session", provider.SessionLabel);
        Assert.Equal("Weekly", provider.WeeklyLabel);
    }
}

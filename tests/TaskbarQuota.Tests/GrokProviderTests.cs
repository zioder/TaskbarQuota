using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TaskbarQuota.Usage;
using TaskbarQuota.Usage.Providers;

namespace TaskbarQuota.Tests;

public class GrokProviderTests
{
    [Fact]
    public void ReadCredentials_PrefersOidcEntryOverLegacySession()
    {
        const string json = """
        {
          "https://accounts.x.ai/sign-in::old": { "key": "legacy-token", "email": "legacy@example.com" },
          "https://auth.x.ai::client-id": { "key": "oidc-token", "email": "user@example.com", "team_id": "team-1", "auth_mode": "oidc" }
        }
        """;
        using var doc = JsonDocument.Parse(json);

        var creds = GrokProvider.ReadCredentials(doc.RootElement);

        Assert.Equal("oidc-token", creds.AccessToken);
        Assert.Equal("user@example.com", creds.Email);
        Assert.Equal("team-1", creds.TeamId);
        Assert.Equal("oidc", creds.AuthMode);
    }

    [Fact]
    public void ReadCredentials_SkipsEntriesWithoutAKey()
    {
        const string json = """
        {
          "https://auth.x.ai::stale": { "email": "no-token@example.com" },
          "https://accounts.x.ai/sign-in": { "key": "session-token", "email": "session@example.com", "auth_mode": "session" }
        }
        """;
        using var doc = JsonDocument.Parse(json);

        var creds = GrokProvider.ReadCredentials(doc.RootElement);

        Assert.Equal("session-token", creds.AccessToken);
        Assert.Equal("session@example.com", creds.Email);
    }

    [Fact]
    public void ParseBilling_ComputesPercentResetAndCap()
    {
        const string json = """
        {
          "config": {
            "monthlyLimit": { "val": 15000 },
            "used": { "val": 15 },
            "onDemandCap": { "val": 5000 },
            "billingPeriodEnd": "2026-07-01T00:00:00+00:00"
          }
        }
        """;
        using var doc = JsonDocument.Parse(json);

        var snapshot = GrokProvider.ParseBilling(doc.RootElement);

        Assert.Equal(0.1, snapshot.UsedPercent, 3);
        Assert.Equal(15, snapshot.UsedUnits);
        Assert.Equal(15000, snapshot.LimitUnits);
        Assert.Equal(5000, snapshot.OnDemandCapUnits);
        Assert.Equal(DateTimeOffset.Parse("2026-07-01T00:00:00+00:00"), snapshot.ResetAt);
    }

    [Theory]
    [InlineData("en-US", "$1.50 / $5.00 budget")]
    [InlineData("ru-RU", "$1,50 / $5,00 budget")]
    public void AdditionalUsage_InCreditsMode_FormatsAsCredits(string culture, string expectedUsdSpend)
    {
        using var scope = new CultureScope(culture);
        var enabled = new AdditionalUsageSnapshot { Enabled = true, SpentUsd = 200, BudgetUsd = 5000, IsCredits = true };
        Assert.Equal("Enabled", enabled.StatusText);
        Assert.Equal("200 / 5000 credits", enabled.SpendText);

        var disabled = new AdditionalUsageSnapshot { Enabled = false, SpentUsd = 0, BudgetUsd = 0, IsCredits = true };
        Assert.Equal("Not enabled", disabled.StatusText);
        Assert.Equal("0 / 0 credits", disabled.SpendText);

        // USD (Copilot) formatting is unchanged.
        var usd = new AdditionalUsageSnapshot { Enabled = true, SpentUsd = 1.5, BudgetUsd = 5 };
        Assert.Equal(expectedUsdSpend, usd.SpendText);
    }

    [Fact]
    public void ParseBilling_ClampsOverLimitUsage()
    {
        const string json = """
        { "config": { "monthlyLimit": { "val": 100 }, "used": { "val": 250 }, "billingPeriodEnd": "2026-07-01T00:00:00Z" } }
        """;
        using var doc = JsonDocument.Parse(json);

        Assert.Equal(100, GrokProvider.ParseBilling(doc.RootElement).UsedPercent);
    }

    [Fact]
    public void ParseBilling_AcceptsNewWeeklyFreeTierShapeWithOmittedUsage()
    {
        const string json = """
        {
          "config": {
            "currentPeriod": { "type": "weekly", "billingPeriodEnd": "2026-07-15T00:00:00Z" },
            "onDemandCap": { "val": 0 },
            "onDemandUsed": { "val": 0 },
            "prepaidBalance": { "val": 0 },
            "isUnifiedBillingUser": true
          }
        }
        """;
        using var doc = JsonDocument.Parse(json);

        var snapshot = GrokProvider.ParseBilling(doc.RootElement);

        Assert.Equal(0, snapshot.UsedPercent);
        Assert.Equal(0, snapshot.LimitUnits);
        Assert.True(snapshot.IsWeekly);
        Assert.Equal(DateTimeOffset.Parse("2026-07-15T00:00:00Z"), snapshot.ResetAt);
    }

    [Fact]
    public void ParseBilling_UsesExplicitNewTierPercentage()
    {
        const string json = """
        { "config": { "currentPeriod": { "kind": "weekly", "percentUsed": 37.5 }, "onDemandCap": { "val": 100 } } }
        """;
        using var doc = JsonDocument.Parse(json);

        var snapshot = GrokProvider.ParseBilling(doc.RootElement);

        Assert.Equal(37.5, snapshot.UsedPercent);
        Assert.Equal(100, snapshot.OnDemandCapUnits);
        Assert.True(snapshot.IsWeekly);
    }

    [Fact]
    public void ParseBilling_ThrowsWhenShapeChanged()
    {
        using var doc = JsonDocument.Parse("""{ "config": { "used": { "val": 1 } } }""");

        var ex = Assert.Throws<ProviderException>(() => GrokProvider.ParseBilling(doc.RootElement));
        Assert.Equal(ProviderErrorKind.Parse, ex.Kind);
    }

    [Theory]
    [InlineData("SuperGrok")]
    [InlineData("SuperGrok Heavy")]
    [InlineData("X Premium+")]
    public void PlanFromSettings_ReturnsDisplayNameVerbatim(string display)
    {
        string json = $$"""{ "subscription_tier_display": "{{display}}", "release_channel": "stable" }""";
        using var doc = JsonDocument.Parse(json);

        Assert.Equal(display, GrokProvider.PlanFromSettings(doc.RootElement));
    }

    [Fact]
    public void PlanFromSettings_ReturnsNullWhenAbsent()
    {
        using var doc = JsonDocument.Parse("""{ "release_channel": "stable" }""");

        Assert.Null(GrokProvider.PlanFromSettings(doc.RootElement));
    }

    [Fact]
    public void ParseCliUsage_ParsesValidWeeklyPayloadAndClampsPercent()
    {
        var reset = DateTimeOffset.UtcNow.AddDays(3);
        string json = $$"""
        {
          "status": "OK",
          "period": "weekly",
          "usedPercent": 124.5,
          "partialFailure": false,
          "resetsAt": "{{reset:O}}"
        }
        """;
        using var doc = JsonDocument.Parse(json);

        var usage = GrokProvider.ParseCliUsage(doc.RootElement);

        Assert.NotNull(usage);
        Assert.Equal(100, usage!.Primary.UsedPercent);
        Assert.Equal(QuotaWindowLength.Weekly, usage.Primary.WindowMinutes);
        Assert.Equal("Weekly", usage.Primary.Label);
        Assert.Equal(reset.UtcDateTime, usage.Primary.ResetAt?.UtcDateTime);
        Assert.False(string.IsNullOrEmpty(usage.Primary.ResetDescription));
    }

    [Fact]
    public void ParseCliUsage_ParsesNonWeeklyPayloadWithoutInventingWindowDuration()
    {
        var reset = DateTimeOffset.UtcNow.AddHours(6);
        string json = $$"""
        {
          "status": "ok",
          "period": "billing_cycle",
          "usedPercent": 32.5,
          "partialFailure": null,
          "resetAt": "{{reset:O}}"
        }
        """;
        using var doc = JsonDocument.Parse(json);

        var usage = GrokProvider.ParseCliUsage(doc.RootElement);

        Assert.NotNull(usage);
        Assert.Equal(32.5, usage!.Primary.UsedPercent);
        Assert.Null(usage.Primary.WindowMinutes);
        Assert.Null(usage.Primary.Label);
        Assert.Equal(reset.UtcDateTime, usage.Primary.ResetAt?.UtcDateTime);
        Assert.False(string.IsNullOrEmpty(usage.Primary.ResetDescription));
    }

    [Theory]
    [InlineData("""{ "status": "error", "usedPercent": 10 }""")]
    [InlineData("""{ "status": "ok", "usedPercent": 10, "partialFailure": true }""")]
    [InlineData("""{ "status": "ok", "usedPercent": 10, "partialFailure": "timeout" }""")]
    [InlineData("""{ "status": "ok", "usedPercent": 10, "partialFailure": {} }""")]
    [InlineData("""{ "status": "ok" }""")]
    [InlineData("""{ "status": "ok", "usedPercent": "NaN" }""")]
    [InlineData("""{ "status": "ok", "usedPercent": "Infinity" }""")]
    [InlineData("""[]""")]
    public void ParseCliUsage_RejectsInvalidOrPartialPayloads(string json)
    {
        using var doc = JsonDocument.Parse(json);

        Assert.Null(GrokProvider.ParseCliUsage(doc.RootElement));
    }

    [Fact]
    public async Task FetchUsageWithFallbackAsync_UsesCliFallbackWhenHttpReturns401()
    {
        var cliUsage = new UsageSnapshot(new RateWindow(42, QuotaWindowLength.Weekly, label: "Weekly"));
        bool cliCalled = false;

        var result = await GrokProvider.FetchUsageWithFallbackAsync(
            _ => Task.FromException<(GrokProvider.BillingSnapshot, GrokProvider.Credentials)>(
                new ProviderException(ProviderErrorKind.AuthRequired, "Grok token expired. Run `grok login`.")),
            _ =>
            {
                cliCalled = true;
                return Task.FromResult<UsageSnapshot?>(cliUsage);
            },
            (_, _) => Task.FromResult<string?>(null),
            CancellationToken.None);

        Assert.True(cliCalled);
        Assert.Same(cliUsage, result.Usage);
        Assert.Equal("grok-cli", result.SourceLabel);
    }

    [Fact]
    public async Task FetchUsageWithFallbackAsync_PreservesOriginalErrorWhenCliFails()
    {
        var original = new ProviderException(ProviderErrorKind.AuthRequired, "Grok token expired. Run `grok login`.");

        var thrown = await Assert.ThrowsAsync<ProviderException>(() =>
            GrokProvider.FetchUsageWithFallbackAsync(
                _ => Task.FromException<(GrokProvider.BillingSnapshot, GrokProvider.Credentials)>(original),
                _ => Task.FromResult<UsageSnapshot?>(null),
                (_, _) => Task.FromResult<string?>(null),
                CancellationToken.None));

        Assert.Equal(ProviderErrorKind.AuthRequired, thrown.Kind);
        Assert.Equal(original.Message, thrown.Message);
    }

    [Fact]
    public void ParseBilling_ParsesPrepaidBalanceWithoutAffectingSubscriptionPercent()
    {
        const string json = """
        {
          "config": {
            "currentPeriod": { "type": "weekly", "percentUsed": 25, "billingPeriodEnd": "2026-07-15T00:00:00Z" },
            "prepaidBalance": { "val": 250 }
          }
        }
        """;
        using var doc = JsonDocument.Parse(json);

        var billing = GrokProvider.ParseBilling(doc.RootElement);
        var usage = GrokProvider.BuildUsageSnapshot(billing, "user@example.com");

        Assert.Equal(25, billing.UsedPercent);
        Assert.Equal(250, billing.PrepaidBalanceUnits);
        Assert.Equal(25, usage.Primary.UsedPercent);
        Assert.NotNull(usage.Cost);
        Assert.Equal("Extra Usage", usage.Cost!.Label);
        Assert.Equal("credits", usage.Cost.Currency);
        Assert.Equal(250, usage.Cost.Amount);
    }

    [Theory]
    [InlineData("""{ "config": { "currentPeriod": { "type": "weekly", "percentUsed": 10 }, "prepaid_balance": 42.5 } }""", 42.5)]
    [InlineData("""{ "config": { "currentPeriod": { "type": "weekly", "percentUsed": 10 }, "prepaid_balance": "100" } }""", 100.0)]
    [InlineData("""{ "config": { "currentPeriod": { "type": "weekly", "percentUsed": 10 }, "prepaidBalance": { "val": 0 } } }""", 0.0)]
    [InlineData("""{ "config": { "currentPeriod": { "type": "weekly", "percentUsed": 10 } } }""", null)]
    [InlineData("""{ "config": { "currentPeriod": { "type": "weekly", "percentUsed": 10 }, "prepaidBalance": { "val": -5 } } }""", null)]
    public void ParseBilling_HandlesPrepaidBalanceVariants(string json, double? expected)
    {
        using var doc = JsonDocument.Parse(json);

        var billing = GrokProvider.ParseBilling(doc.RootElement);
        var usage = GrokProvider.BuildUsageSnapshot(billing, null);

        Assert.Equal(expected, billing.PrepaidBalanceUnits);
        Assert.Equal(10, usage.Primary.UsedPercent);
        if (expected is > 0)
            Assert.Equal(expected, usage.Cost?.Amount);
        else
            Assert.Null(usage.Cost);
    }

    [Fact]
    public void BuildUsageSnapshot_DoesNotOverwriteIncludedCreditsWithPrepaidBalance()
    {
        const string json = """
        {
          "config": {
            "monthlyLimit": { "val": 1000 },
            "used": { "val": 250 },
            "prepaidBalance": { "val": 500 },
            "billingPeriodEnd": "2026-07-01T00:00:00Z"
          }
        }
        """;
        using var doc = JsonDocument.Parse(json);

        var billing = GrokProvider.ParseBilling(doc.RootElement);
        var usage = GrokProvider.BuildUsageSnapshot(billing, null);

        Assert.Equal(25, billing.UsedPercent);
        Assert.Equal(500, billing.PrepaidBalanceUnits);
        Assert.Equal("Credits", usage.Cost?.Label);
        Assert.Equal(750, usage.Cost?.Amount);
        Assert.Equal(1000, usage.Cost?.Limit);
    }

    [Fact]
    public void IsRealFile_RejectsDirectories()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "taskbarquota-grok-dir-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            Assert.False(GrokProvider.IsRealFile(tempDir));
            Assert.False(GrokProvider.IsRealFile(Path.Combine(tempDir, "missing.exe")));
        }
        finally
        {
            Directory.Delete(tempDir);
        }
    }

    [Fact]
    public void ParseBilling_StringCurrentPeriod_HandlesWithoutThrowingAndUsesConfigDate()
    {
        const string json = """
        {
          "config": {
            "currentPeriod": "weekly",
            "billingPeriodEnd": "2026-07-15T00:00:00Z"
          }
        }
        """;
        using var doc = JsonDocument.Parse(json);

        var billing = GrokProvider.ParseBilling(doc.RootElement);

        Assert.Equal(0, billing.UsedPercent);
        Assert.True(billing.IsWeekly);
        Assert.Equal(new DateTimeOffset(2026, 7, 15, 0, 0, 0, TimeSpan.Zero), billing.ResetAt);
    }

    [Fact]
    public async Task FetchUsageWithFallbackAsync_NonObjectBillingRoot_ThrowsParseAndTriggersCliFallback()
    {
        var cliUsage = new UsageSnapshot(new RateWindow(33, QuotaWindowLength.Weekly, null, null));
        bool cliCalled = false;

        var result = await GrokProvider.FetchUsageWithFallbackAsync(
            _ =>
            {
                using var doc = JsonDocument.Parse("[]");
                return Task.FromResult((GrokProvider.ParseBilling(doc.RootElement), new GrokProvider.Credentials("tok", null, null, null)));
            },
            _ =>
            {
                cliCalled = true;
                return Task.FromResult<UsageSnapshot?>(cliUsage);
            },
            (_, _) => Task.FromResult<string?>(null),
            CancellationToken.None);

        Assert.True(cliCalled);
        Assert.Same(cliUsage, result.Usage);
        Assert.Equal("grok-cli", result.SourceLabel);
    }
}

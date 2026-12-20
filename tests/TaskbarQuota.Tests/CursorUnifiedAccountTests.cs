using System.Text.Json;
using TaskbarQuota;
using TaskbarQuota.Usage;
using TaskbarQuota.Usage.Providers;

namespace TaskbarQuota.Tests;

public sealed class CursorUnifiedAccountTests
{
    [Fact]
    public void CursorProvider_UsesGrokBuildBrandingWithLegacyId()
    {
        var provider = new CursorProvider();

        Assert.Equal(ProviderId.Cursor, provider.Id);
        Assert.Equal("Grok Build", provider.DisplayName);
        Assert.Equal("Build Models", provider.WeeklyLabel);
        Assert.Equal("Total usage", provider.SessionLabel);
        Assert.Equal("https://cursor.com", ProviderSetupInfo.SetupUrl(ProviderId.Cursor));
        Assert.Contains("Grok Build", ProviderInstallDetector.WaitingMessage(ProviderId.Cursor));
        Assert.Contains("Grok Build", ProviderInstallDetector.NotInstalledMessage(ProviderId.Cursor));
        Assert.Contains(
            WidgetSettingsService.RowOptions(ProviderId.Cursor),
            o => o.Id == WidgetSettingsService.RowSecondary && o.Label == "Build Models");
    }

    [Fact]
    public void Build_LegacyIndividualPlan_CalculatesPercentAndGrokBuildPlanLabel()
    {
        using var summary = JsonDocument.Parse(
            """
            {
              "billingCycleEnd": "2026-12-31T00:00:00Z",
              "membershipType": "pro",
              "individualUsage": {
                "plan": {
                  "used": 500,
                  "breakdown": { "total": 2000 },
                  "autoPercentUsed": 0.4,
                  "apiPercentUsed": 25
                },
                "onDemand": {
                  "enabled": true,
                  "used": 300,
                  "limit": 1000
                }
              }
            }
            """);
        using var me = JsonDocument.Parse("""{"email":"dev@example.com"}""");

        var result = CursorProvider.Build(summary.RootElement, me.RootElement);

        Assert.Equal(25, result.Usage.Primary.UsedPercent, 3);
        Assert.Equal(1, result.Usage.Secondary!.UsedPercent);
        Assert.Equal(25, result.Usage.ModelSpecific!.UsedPercent);
        Assert.NotNull(result.Usage.Cost);
        Assert.Equal(3.0, result.Usage.Cost!.Amount, 3);
        Assert.Equal(10.0, result.Usage.Cost.Limit!.Value, 3);
        Assert.Equal("Grok Build Pro", result.Usage.LoginMethod);
        Assert.Equal("dev@example.com", result.Usage.Email);
    }

    [Fact]
    public void Build_UnifiedPlanWithoutUsed_UsesTotalPercentUsedInsteadOfZero()
    {
        using var summary = JsonDocument.Parse(
            """
            {
              "billingCycleEnd": "2026-12-31T00:00:00Z",
              "membershipType": "ultra",
              "individualUsage": {
                "plan": {
                  "limit": 2000,
                  "totalPercentUsed": 42.5
                }
              }
            }
            """);

        var result = CursorProvider.Build(summary.RootElement, null);

        Assert.Equal(42.5, result.Usage.Primary.UsedPercent, 3);
        Assert.Equal("Grok Build Ultra", result.Usage.LoginMethod);
    }

    [Fact]
    public void Build_UnifiedTeamPlanAndBreakdownWithoutTotal_FallsBackToTeamOnDemand()
    {
        using var summary = JsonDocument.Parse(
            """
            {
              "billingCycleEnd": "2026-12-31T00:00:00Z",
              "membershipType": "team",
              "individualUsage": {
                "onDemand": { "enabled": false, "used": 999, "limit": 9999 }
              },
              "teamUsage": {
                "planUsage": {
                  "used": 1000,
                  "breakdown": { "included": 1500, "bonus": 500 }
                },
                "onDemand": {
                  "enabled": true,
                  "used": 750,
                  "remaining": 1250
                }
              }
            }
            """);

        var result = CursorProvider.Build(summary.RootElement, null);

        Assert.Equal(50, result.Usage.Primary.UsedPercent, 3);
        Assert.NotNull(result.Usage.Cost);
        Assert.Equal(7.5, result.Usage.Cost!.Amount, 3);
        Assert.Equal(20.0, result.Usage.Cost.Limit!.Value, 3);
        Assert.Equal("Grok Build Team", result.Usage.LoginMethod);
    }

    [Fact]
    public void Build_UnifiedOnDemandOnly_ComputesCostAndPercentWithoutPlanObject()
    {
        using var summary = JsonDocument.Parse(
            """
            {
              "billingCycleEnd": "2026-12-31T00:00:00Z",
              "individualUsage": {
                "spendLimitUsage": {
                  "used": 1200,
                  "limit": 6000
                }
              }
            }
            """);

        var result = CursorProvider.Build(summary.RootElement, null);

        Assert.Equal(20, result.Usage.Primary.UsedPercent, 3);
        Assert.NotNull(result.Usage.Cost);
        Assert.Equal(12.0, result.Usage.Cost!.Amount, 3);
        Assert.Equal(60.0, result.Usage.Cost.Limit!.Value, 3);
    }

    [Fact]
    public void BuildFromAppUsage_NestedIndividualPlanUsageAndSpendLimit_ParsesCleanly()
    {
        using var doc = JsonDocument.Parse(
            """
            {
              "billingCycleEnd": "1767139200000",
              "individualUsage": {
                "planUsage": {
                  "totalPercentUsed": 0,
                  "totalSpend": 500,
                  "limit": 2000,
                  "autoPercentUsed": 18,
                  "apiPercentUsed": 12
                }
              },
              "teamUsage": {
                "spendLimitUsage": {
                  "spend": 400,
                  "pooledLimit": 4000
                }
              }
            }
            """);

        var result = CursorProvider.BuildFromAppUsage(doc.RootElement, "me@example.com", "pro");

        Assert.Equal(25, result.Usage.Primary.UsedPercent, 3);
        Assert.Equal(18, result.Usage.Secondary!.UsedPercent);
        Assert.Equal(12, result.Usage.ModelSpecific!.UsedPercent);
        Assert.NotNull(result.Usage.Cost);
        Assert.Equal(4.0, result.Usage.Cost!.Amount, 3);
        Assert.Equal(40.0, result.Usage.Cost.Limit!.Value, 3);
        Assert.Equal("On-demand", result.Usage.Cost.Label);
        Assert.Equal("Pro", result.Usage.LoginMethod);
        Assert.Equal("me@example.com", result.Usage.Email);
    }

    [Fact]
    public void BuildFromAppUsage_SpendLimitOnly_DoesNotThrowParseError()
    {
        using var doc = JsonDocument.Parse(
            """
            {
              "billingCycleEnd": "1767139200000",
              "spendLimitUsage": {
                "current": 1500,
                "userLimit": 5000
              }
            }
            """);

        var result = CursorProvider.BuildFromAppUsage(doc.RootElement);

        Assert.Equal(30, result.Usage.Primary.UsedPercent, 3);
        Assert.NotNull(result.Usage.Cost);
        Assert.Equal(15.0, result.Usage.Cost!.Amount, 3);
        Assert.Equal(50.0, result.Usage.Cost.Limit!.Value, 3);
    }

    [Fact]
    public void BuildFromAppUsage_WithoutPlanOrSpendLimit_ThrowsParseException()
    {
        using var doc = JsonDocument.Parse("""{"billingCycleEnd":"1767139200000"}""");

        var ex = Assert.Throws<ProviderException>(() => CursorProvider.BuildFromAppUsage(doc.RootElement));
        Assert.Equal(ProviderErrorKind.Parse, ex.Kind);
    }

    [Fact]
    public void Build_LegacyPlanWithSpendAndConflictingExplicitPercent_PrefersSpendRatio()
    {
        using var summary = JsonDocument.Parse(
            """
            {
              "billingCycleEnd": "2026-12-31T00:00:00Z",
              "individualUsage": {
                "plan": {
                  "used": 500,
                  "breakdown": { "total": 2000 },
                  "totalPercentUsed": 50
                }
              }
            }
            """);

        var result = CursorProvider.Build(summary.RootElement, null);
        Assert.Equal(25, result.Usage.Primary.UsedPercent, 3);
    }

    [Fact]
    public void BuildFromAppUsage_RemainingDerivedUsageWithZeroExplicitPercentAndZeroBreakdownTotal_UsesDerivedRatio()
    {
        using var doc = JsonDocument.Parse(
            """
            {
              "billingCycleEnd": "1767139200000",
              "individualUsage": {
                "planUsage": {
                  "totalPercentUsed": 0,
                  "remaining": 1500,
                  "limit": 2000,
                  "breakdown": { "total": 0 }
                }
              }
            }
            """);

        var result = CursorProvider.BuildFromAppUsage(doc.RootElement);
        Assert.Equal(25, result.Usage.Primary.UsedPercent, 3);
    }
}

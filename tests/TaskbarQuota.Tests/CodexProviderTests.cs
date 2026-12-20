using System.Text.Json;
using TaskbarQuota.Usage.Providers;
using TaskbarQuota.Controls;
using TaskbarQuota.Usage;

namespace TaskbarQuota.Tests;

[Collection(WidgetRowSettingsCollection.Name)]
public class CodexProviderTests
{
    [Theory]
    [InlineData("pro", "Pro")]
    [InlineData("prolite", "Pro Lite")]
    [InlineData("pro_lite", "Pro Lite")]
    [InlineData("pro-lite", "Pro Lite")]
    [InlineData("Pro 100", "Pro 100")]
    [InlineData("Pro 200", "Pro 200")]
    [InlineData("Pro 10x", "Pro 10x")]
    public void BuildResult_ProPlans_UseBareNamesAndPreserveExplicitLabels(string planType, string expected)
    {
        using var doc = JsonDocument.Parse(CodexUsageJson(planType));

        var result = CodexProvider.BuildResult(doc.RootElement);

        Assert.Equal(expected, result.Usage.LoginMethod);
    }

    [Fact]
    public void BuildResult_ProPlan_SurfacesSparkSessionAndWeeklyWindows()
    {
        using var doc = JsonDocument.Parse(CodexUsageJson("pro", includeSpark: true));

        var result = CodexProvider.BuildResult(doc.RootElement);

        Assert.Contains(result.Usage.ExtraRateWindows, w => w.Title == "Spark Session" && w.Window.UsedPercent == 25);
        Assert.Contains(result.Usage.ExtraRateWindows, w => w.Title == "Spark Weekly" && w.Window.UsedPercent == 40);
    }

    [Fact]
    public void BuildResult_SessionAndWeekly_LeavesPrimaryUnlabeled()
    {
        using var doc = JsonDocument.Parse(CodexUsageJson("plus"));

        var result = CodexProvider.BuildResult(doc.RootElement);

        // Both windows present: primary keeps its default "Session" label (Label override stays null).
        Assert.Null(result.Usage.Primary.Label);
        Assert.NotNull(result.Usage.Secondary);
    }

    [Fact]
    public void BuildResult_WeeklyOnlyWindow_RelabelsPrimaryAsWeekly()
    {
        // OpenAI dropped the 5h session, so the API returns only the weekly window (issue #18).
        var json = """
            {
              "plan_type": "plus",
              "rate_limit": {
                "primary_window": {
                  "used_percent": 12,
                  "limit_window_seconds": 604800,
                  "reset_at": 1893542400
                }
              }
            }
            """;
        using var doc = JsonDocument.Parse(json);

        var result = CodexProvider.BuildResult(doc.RootElement);

        Assert.Equal("Weekly", result.Usage.Primary.Label);
        Assert.Equal(12, result.Usage.Primary.UsedPercent);
        Assert.True(result.Usage.HasPrimaryWindow);
        Assert.Null(result.Usage.Secondary);
        Assert.NotNull(result.Usage.Primary.ResetDescription);
    }

    [Fact]
    public void BuildResult_FreeMonthlyOnlyWindow_RelabelsPrimaryAsMonthly()
    {
        // Free ChatGPT/Codex plans use a ~30-day window instead of weekly.
        var resetAt = DateTimeOffset.UtcNow.AddDays(29).AddHours(23).ToUnixTimeSeconds();
        var json = $$"""
            {
              "plan_type": "free",
              "rate_limit": {
                "primary_window": {
                  "used_percent": 5,
                  "limit_window_seconds": 2592000,
                  "reset_at": {{resetAt}}
                }
              }
            }
            """;
        using var doc = JsonDocument.Parse(json);

        var result = CodexProvider.BuildResult(doc.RootElement);

        Assert.Equal("Free", result.Usage.LoginMethod);
        Assert.Equal("Monthly", result.Usage.Primary.Label);
        Assert.Equal(5, result.Usage.Primary.UsedPercent);
        Assert.True(result.Usage.HasPrimaryWindow);
        Assert.Null(result.Usage.Secondary);
        Assert.StartsWith("29d", result.Usage.Primary.ResetDescription);
    }

    [Fact]
    public void BuildResult_BusinessSpendControl_MapsIndividualLimitToMonthlyPrimary()
    {
        // Issue #102: Business accounts return rate_limit: null and report the per-user cap here.
        var resetAt = DateTimeOffset.UtcNow.AddHours(3).ToUnixTimeSeconds();
        var json = $$"""
            {
              "plan_type": "business",
              "rate_limit": null,
              "credits": { "has_credits": true, "unlimited": false, "balance": null },
              "spend_control": {
                "reached": false,
                "individual_limit": {
                  "source": "account_user_spend_controls",
                  "unit": "credit",
                  "limit": "2400",
                  "used": "1434.58",
                  "remaining": "965.42",
                  "used_percent": 60,
                  "remaining_percent": 40,
                  "reset_after_seconds": 11831,
                  "reset_at": {{resetAt}}
                }
              }
            }
            """;
        using var doc = JsonDocument.Parse(json);

        var result = CodexProvider.BuildResult(doc.RootElement);

        Assert.Equal("Business", result.Usage.LoginMethod);
        Assert.True(result.Usage.HasPrimaryWindow);
        Assert.Equal(60, result.Usage.Primary.UsedPercent);
        Assert.Equal("Monthly", result.Usage.Primary.Label);
        Assert.Equal(resetAt, result.Usage.Primary.ResetAt?.ToUnixTimeSeconds());
        Assert.NotNull(result.Usage.Primary.ResetDescription);
        Assert.Null(result.Usage.Secondary);
        Assert.Null(result.Usage.Cost);
    }

    [Fact]
    public void BuildResult_BusinessSpendControl_ComputesPercentFromAmountsWhenMissing()
    {
        var json = """
            {
              "plan_type": "business",
              "rate_limit": null,
              "spend_control": {
                "individual_limit": { "limit": "2400", "used": "600", "reset_after_seconds": 3600 }
              }
            }
            """;
        using var doc = JsonDocument.Parse(json);

        var result = CodexProvider.BuildResult(doc.RootElement);

        Assert.True(result.Usage.HasPrimaryWindow);
        Assert.Equal(25, result.Usage.Primary.UsedPercent, 3);
        Assert.NotNull(result.Usage.Primary.ResetAt);
    }

    [Fact]
    public void BuildResult_BusinessSpendControl_NullResetAt_FallsBackToResetAfterSeconds()
    {
        // When reset_at is explicitly null, ensure it doesn't throw and falls back to reset_after_seconds.
        var json = """
            {
              "plan_type": "business",
              "rate_limit": null,
              "spend_control": {
                "individual_limit": {
                  "limit": "2400",
                  "used": "600",
                  "reset_at": null,
                  "reset_after_seconds": 3600
                }
              }
            }
            """;
        using var doc = JsonDocument.Parse(json);

        var before = DateTimeOffset.UtcNow;
        var result = CodexProvider.BuildResult(doc.RootElement);
        var after = DateTimeOffset.UtcNow;

        Assert.True(result.Usage.HasPrimaryWindow);
        Assert.Equal(25, result.Usage.Primary.UsedPercent, 3);
        Assert.NotNull(result.Usage.Primary.ResetAt);
        Assert.InRange(result.Usage.Primary.ResetAt.Value, before.AddSeconds(3600), after.AddSeconds(3600));
        Assert.NotNull(result.Usage.Primary.ResetDescription);
    }

    [Fact]
    public void BuildResult_RateLimitPresent_IgnoresSpendControl()
    {
        var json = """
            {
              "plan_type": "plus",
              "rate_limit": { "primary_window": { "used_percent": 10, "limit_window_seconds": 18000 } },
              "spend_control": { "individual_limit": { "used_percent": 90 } }
            }
            """;
        using var doc = JsonDocument.Parse(json);

        var result = CodexProvider.BuildResult(doc.RootElement);

        Assert.Equal(10, result.Usage.Primary.UsedPercent);
    }

    [Fact]
    public void BuildResult_UnusedWindow_ClearsResetCountdown()
    {
        // Unused Free windows still report a full-period reset_at (~29d 23h). Hide it until used.
        var resetAt = DateTimeOffset.UtcNow.AddDays(29).AddHours(23).ToUnixTimeSeconds();
        var json = $$"""
            {
              "plan_type": "free",
              "rate_limit": {
                "primary_window": {
                  "used_percent": 0,
                  "limit_window_seconds": 2592000,
                  "reset_at": {{resetAt}}
                }
              }
            }
            """;
        using var doc = JsonDocument.Parse(json);

        var result = CodexProvider.BuildResult(doc.RootElement);

        Assert.Equal("Monthly", result.Usage.Primary.Label);
        Assert.Equal(0, result.Usage.Primary.UsedPercent);
        Assert.Null(result.Usage.Primary.ResetDescription);
        Assert.NotNull(result.Usage.Primary.ResetAt);
    }

    [Fact]
    public void BuildResult_FractionalUse_KeepsResetCountdown()
    {
        // used_percent can be 0.1 while the widget still paints "0%". The countdown must stay once use started.
        var resetAt = DateTimeOffset.UtcNow.AddDays(29).AddHours(23).ToUnixTimeSeconds();
        var json = $$"""
            {
              "plan_type": "free",
              "rate_limit": {
                "primary_window": {
                  "used_percent": 0.1,
                  "limit_window_seconds": 2592000,
                  "reset_at": {{resetAt}}
                }
              }
            }
            """;
        using var doc = JsonDocument.Parse(json);

        var result = CodexProvider.BuildResult(doc.RootElement);

        Assert.Equal("Monthly", result.Usage.Primary.Label);
        Assert.Equal(0.1, result.Usage.Primary.UsedPercent);
        Assert.NotNull(result.Usage.Primary.ResetDescription);
    }

    [Fact]
    public void BuildResult_UnusedExtraWindow_ClearsResetCountdown()
    {
        var resetAt = DateTimeOffset.UtcNow.AddDays(6).ToUnixTimeSeconds();
        var json = $$"""
            {
              "plan_type": "pro",
              "rate_limit": {
                "primary_window": {
                  "used_percent": 10,
                  "limit_window_seconds": 18000,
                  "reset_at": {{resetAt}}
                },
                "secondary_window": {
                  "used_percent": 5,
                  "limit_window_seconds": 604800,
                  "reset_at": {{resetAt}}
                }
              },
              "additional_rate_limits": [
                {
                  "limit_name": "GPT-5.3-Codex-Spark",
                  "rate_limit": {
                    "primary_window": {
                      "used_percent": 0,
                      "limit_window_seconds": 18000,
                      "reset_at": {{resetAt}}
                    },
                    "secondary_window": {
                      "used_percent": 0,
                      "limit_window_seconds": 604800,
                      "reset_at": {{resetAt}}
                    }
                  }
                }
              ]
            }
            """;
        using var doc = JsonDocument.Parse(json);

        var result = CodexProvider.BuildResult(doc.RootElement);

        var session = Assert.Single(result.Usage.ExtraRateWindows, w => w.Title == "Spark Session");
        var weekly = Assert.Single(result.Usage.ExtraRateWindows, w => w.Title == "Spark Weekly");
        Assert.Null(session.Window.ResetDescription);
        Assert.Null(weekly.Window.ResetDescription);
        Assert.NotNull(session.Window.ResetAt);
        Assert.NotNull(weekly.Window.ResetAt);
    }

    [Fact]
    public void BuildResult_SessionOnlyShortWindow_KeepsSessionLabel()
    {
        // A lone sub-day window is still a real 5h session — must not be relabeled Weekly.
        var json = """
            {
              "plan_type": "plus",
              "rate_limit": {
                "primary_window": {
                  "used_percent": 30,
                  "limit_window_seconds": 18000,
                  "reset_at": 1893456000
                }
              }
            }
            """;
        using var doc = JsonDocument.Parse(json);

        var result = CodexProvider.BuildResult(doc.RootElement);

        Assert.Null(result.Usage.Primary.Label);
    }

    [Fact]
    public void BuildResult_NonProPlan_HidesSparkWindows()
    {
        using var doc = JsonDocument.Parse(CodexUsageJson("plus", includeSpark: true));

        var result = CodexProvider.BuildResult(doc.RootElement);

        Assert.Equal("Plus", result.Usage.LoginMethod);
        Assert.DoesNotContain(result.Usage.ExtraRateWindows, w => w.Title.Contains("Spark"));
    }

    [Fact]
    public void BuildResult_WithResetCredits_SurfacesAvailableCountAndTimes()
    {
        using var usage = JsonDocument.Parse(CodexUsageJson("pro"));
        using var resetCredits = JsonDocument.Parse("""
            {
              "credits": [
                {
                  "status": "available",
                  "granted_at": "2026-06-12T03:43:26.144717Z",
                  "expires_at": "2026-07-12T03:43:26.144717Z"
                },
                {
                  "status": "redeemed",
                  "granted_at": "2026-06-10T03:43:26.144717Z",
                  "expires_at": "2026-07-10T03:43:26.144717Z"
                },
                {
                  "status": "available",
                  "granted_at": "2026-06-18T00:14:18.923019Z",
                  "expires_at": "2026-07-18T00:14:18.923019Z"
                }
              ],
              "available_count": 2
            }
            """);

        var result = CodexProvider.BuildResult(usage.RootElement, resetCreditsJson: resetCredits.RootElement);

        Assert.NotNull(result.Usage.ResetCredits);
        Assert.Equal(2, result.Usage.ResetCredits!.AvailableCount);
        Assert.Equal(2, result.Usage.ResetCredits.Credits.Count);
        Assert.Equal(DateTimeOffset.Parse("2026-06-12T03:43:26.144717Z"), result.Usage.ResetCredits.Credits[0].GrantedAt);
        Assert.Equal(DateTimeOffset.Parse("2026-07-18T00:14:18.923019Z"), result.Usage.ResetCredits.Credits[1].ExpiresAt);
    }

    [Fact]
    public void WidgetRows_ForCodex_HidesExtraRowsByDefault()
    {
        WidgetSettingsService.ResetRowVisibilityForTesting();
        try
        {
            var result = CodexWidgetResultWithExtraRows();

            var labels = WidgetSummary.BuildRowLabelsForTesting(result, result.Fetch!.Usage);

            Assert.Equal(new[] { "Session", "Weekly" }, labels);
        }
        finally
        {
            WidgetSettingsService.ResetRowVisibilityForTesting();
        }
    }

    [Fact]
    public void WidgetRows_ForCodex_ShowsResetCreditsByDefault()
    {
        WidgetSettingsService.ResetRowVisibilityForTesting();
        try
        {
            var result = CodexWidgetResultWithResetCredits();

            var labels = WidgetSummary.BuildRowLabelsForTesting(result, result.Fetch!.Usage);

            Assert.Equal(new[] { "Session", "Weekly", "Resets" }, labels);
            Assert.Equal(new[] { "Session", "Weekly" },
                WidgetSummary.BuildRowLabelsForTesting(result, result.Fetch.Usage, hideCodexResetCredits: true));
            Assert.Equal(labels, WidgetSummary.BuildRowLabelsForTesting(result, result.Fetch.Usage));
        }
        finally
        {
            WidgetSettingsService.ResetRowVisibilityForTesting();
        }
    }

    [Fact]
    public void WidgetRows_ForCodex_HidesResetCreditsWhenNoneAvailable()
    {
        WidgetSettingsService.ResetRowVisibilityForTesting();
        try
        {
            var result = CodexWidgetResultWithResetCredits(0);

            var labels = WidgetSummary.BuildRowLabelsForTesting(result, result.Fetch!.Usage);

            Assert.Equal(new[] { "Session", "Weekly" }, labels);
        }
        finally
        {
            WidgetSettingsService.ResetRowVisibilityForTesting();
        }
    }

    [Theory]
    [InlineData("Free")]
    [InlineData("Plus")]
    [InlineData("Pro")]
    [InlineData("Pro Lite")]
    [InlineData("Pro 100")]
    public void WidgetRows_ForCodex_NormalPlansHideZeroCreditsByDefault(string plan)
    {
        WidgetSettingsService.ResetRowVisibilityForTesting();
        try
        {
            var result = CodexWidgetResultWithCredits(plan, amount: 0);

            var labels = WidgetSummary.BuildRowLabelsForTesting(result, result.Fetch!.Usage);

            Assert.DoesNotContain("Credits", labels);
        }
        finally
        {
            WidgetSettingsService.ResetRowVisibilityForTesting();
        }
    }

    [Fact]
    public void WidgetRows_ForCodex_NormalPlanShowsPositiveCreditsByDefault()
    {
        WidgetSettingsService.ResetRowVisibilityForTesting();
        try
        {
            var result = CodexWidgetResultWithCredits("Plus", amount: 250);

            var labels = WidgetSummary.BuildRowLabelsForTesting(result, result.Fetch!.Usage);

            Assert.Contains("Credits", labels);
        }
        finally
        {
            WidgetSettingsService.ResetRowVisibilityForTesting();
        }
    }

    [Fact]
    public void WidgetRows_ForCodex_NormalPlanShowsCreditsWhenEnabled()
    {
        WidgetSettingsService.ResetRowVisibilityForTesting();
        try
        {
            WidgetSettingsService.SetRowVisibleForTesting(ProviderId.Codex, WidgetSettingsService.RowCredits, true);
            var result = CodexWidgetResultWithCredits("Plus", amount: 0);

            var labels = WidgetSummary.BuildRowLabelsForTesting(result, result.Fetch!.Usage);

            Assert.Contains("Credits", labels);
        }
        finally
        {
            WidgetSettingsService.ResetRowVisibilityForTesting();
        }
    }

    [Fact]
    public void WidgetRows_ForCodex_NormalPlanHidesPositiveCreditsWhenDisabled()
    {
        WidgetSettingsService.ResetRowVisibilityForTesting();
        try
        {
            WidgetSettingsService.SetRowVisibleForTesting(ProviderId.Codex, WidgetSettingsService.RowCredits, false);
            var result = CodexWidgetResultWithCredits("Plus", amount: 250);

            var labels = WidgetSummary.BuildRowLabelsForTesting(result, result.Fetch!.Usage);

            Assert.DoesNotContain("Credits", labels);
        }
        finally
        {
            WidgetSettingsService.ResetRowVisibilityForTesting();
        }
    }

    [Fact]
    public void WidgetRows_ForCodex_CreditPlansShowCreditsByDefault()
    {
        WidgetSettingsService.ResetRowVisibilityForTesting();
        try
        {
            var result = CodexWidgetResultWithCredits("Business", amount: 250);

            var labels = WidgetSummary.BuildRowLabelsForTesting(result, result.Fetch!.Usage);

            Assert.Contains("Credits", labels);
        }
        finally
        {
            WidgetSettingsService.ResetRowVisibilityForTesting();
        }
    }

    [Fact]
    public void WidgetRows_ForCodex_CreditPlansHideCreditsWhenDisabled()
    {
        WidgetSettingsService.ResetRowVisibilityForTesting();
        try
        {
            WidgetSettingsService.SetRowVisibleForTesting(ProviderId.Codex, WidgetSettingsService.RowCredits, false);
            var result = CodexWidgetResultWithCredits("Business");

            var labels = WidgetSummary.BuildRowLabelsForTesting(result, result.Fetch!.Usage);

            Assert.DoesNotContain("Credits", labels);
        }
        finally
        {
            WidgetSettingsService.ResetRowVisibilityForTesting();
        }
    }

    [Fact]
    public void WidgetRows_ForClaude_UsesModelSpecificLabelOverride()
    {
        WidgetSettingsService.ResetRowVisibilityForTesting();
        try
        {
            var result = UsageResult.Success(ProviderId.Claude, new TestProvider(ProviderId.Claude), new ProviderFetchResult(
                new UsageSnapshot(new RateWindow(10))
                {
                    Secondary = new RateWindow(20),
                    ModelSpecific = new RateWindow(30, label: "Sonnet"),
                },
                "oauth"));

            var labels = WidgetSummary.BuildRowLabelsForTesting(result, result.Fetch!.Usage);

            Assert.Contains("Sonnet", labels);
            Assert.DoesNotContain("Fable", labels);
            Assert.DoesNotContain("Model", labels);
        }
        finally
        {
            WidgetSettingsService.ResetRowVisibilityForTesting();
        }
    }

    [Fact]
    public void WidgetRows_ForCodex_ShowsExtraRowsWhenEnabled()
    {
        WidgetSettingsService.ResetRowVisibilityForTesting();
        try
        {
            WidgetSettingsService.SetRowVisibleForTesting(ProviderId.Codex, WidgetSettingsService.RowExtra, true);
            var result = CodexWidgetResultWithExtraRows();

            var labels = WidgetSummary.BuildRowLabelsForTesting(result, result.Fetch!.Usage);

            Assert.Equal(new[] { "Session", "Weekly", "Spark Session", "Spark Weekly" }, labels);
        }
        finally
        {
            WidgetSettingsService.ResetRowVisibilityForTesting();
        }
    }

    private static string CodexUsageJson(string planType, bool includeSpark = false)
    {
        var additional = includeSpark
            ? """
              ,
                "additional_rate_limits": [
                  {
                    "limit_name": "GPT-5.3-Codex-Spark",
                    "rate_limit": {
                      "primary_window": {
                        "used_percent": 25,
                        "limit_window_seconds": 18000,
                        "reset_at": 1893456000
                      },
                      "secondary_window": {
                        "used_percent": 40,
                        "limit_window_seconds": 604800,
                        "reset_at": 1893542400
                      }
                    }
                  }
                ]
              """
            : string.Empty;

        return $$"""
               {
                 "plan_type": "{{planType}}",
                 "rate_limit": {
                   "primary_window": {
                     "used_percent": 10,
                     "limit_window_seconds": 18000,
                     "reset_at": 1893456000
                   },
                   "secondary_window": {
                     "used_percent": 20,
                     "limit_window_seconds": 604800,
                     "reset_at": 1893542400
                   }
                 }
                 {{additional}}
               }
               """;
    }

    [Fact]
    public void BuildResult_UnlimitedEnterprise_WithSpendControlUsed_PreservesUncappedCredits()
    {
        var resetAt = DateTimeOffset.UtcNow.AddDays(10).ToUnixTimeSeconds();
        var json = $$"""
            {
              "plan_type": "enterprise",
              "rate_limit": null,
              "credits": { "has_credits": true, "unlimited": true, "balance": null },
              "spend_control": {
                "reached": false,
                "individual_limit": {
                  "unit": "credit",
                  "limit": null,
                  "used": "1434.58",
                  "remaining": null,
                  "used_percent": null,
                  "reset_at": {{resetAt}}
                }
              }
            }
            """;
        using var doc = JsonDocument.Parse(json);

        var result = CodexProvider.BuildResult(doc.RootElement);

        Assert.Equal("Enterprise", result.Usage.LoginMethod);
        Assert.False(result.Usage.HasPrimaryWindow);
        Assert.NotNull(result.Usage.Cost);
        Assert.True(result.Usage.Cost!.IsUncapped);
        Assert.Null(result.Usage.Cost.Limit);
        Assert.Equal(1434.58, result.Usage.Cost.Amount, 2);
        Assert.Equal("Credits", result.Usage.Cost.Label);
        Assert.Equal(resetAt, result.Usage.Cost.ResetsAt?.ToUnixTimeSeconds());
        Assert.Contains("No cap", result.Usage.Cost.Display);
    }

    [Fact]
    public void BuildResult_UnlimitedEnterprise_WithZeroUsed_PreservesUncappedZero()
    {
        var json = """
            {
              "plan_type": "enterprise",
              "rate_limit": null,
              "credits": { "has_credits": true, "unlimited": true, "balance": null },
              "spend_control": {
                "individual_limit": {
                  "limit": null,
                  "used": "0"
                }
              }
            }
            """;
        using var doc = JsonDocument.Parse(json);

        var result = CodexProvider.BuildResult(doc.RootElement);

        Assert.NotNull(result.Usage.Cost);
        Assert.True(result.Usage.Cost!.IsUncapped);
        Assert.Null(result.Usage.Cost.Limit);
        Assert.Equal(0, result.Usage.Cost.Amount);
    }

    [Fact]
    public void BuildResult_UnlimitedEnterprise_WithCreditsMonthlyUsed_PreservesUncappedCredits()
    {
        var json = """
            {
              "plan_type": "enterprise",
              "rate_limit": null,
              "credits": { "has_credits": true, "unlimited": true, "balance": null, "monthly_used": 412.5 }
            }
            """;
        using var doc = JsonDocument.Parse(json);

        var result = CodexProvider.BuildResult(doc.RootElement);

        Assert.NotNull(result.Usage.Cost);
        Assert.True(result.Usage.Cost!.IsUncapped);
        Assert.Null(result.Usage.Cost.Limit);
        Assert.Equal(412.5, result.Usage.Cost.Amount, 2);
    }

    [Theory]
    [InlineData("-5")]
    [InlineData("null")]
    public void BuildResult_UnlimitedEnterprise_WithoutValidMonthlyUsed_ReturnsNullCost(string usedValue)
    {
        var json = $$"""
            {
              "plan_type": "enterprise",
              "rate_limit": null,
              "credits": { "has_credits": true, "unlimited": true, "balance": null },
              "spend_control": {
                "individual_limit": { "limit": null, "used": {{usedValue}} }
              }
            }
            """;
        using var doc = JsonDocument.Parse(json);

        var result = CodexProvider.BuildResult(doc.RootElement);

        Assert.Null(result.Usage.Cost);
    }

    [Fact]
    public void BuildResult_UnlimitedEnterprise_WithActiveCap_ReturnsMonthlyWindowWithoutUncappedCost()
    {
        var json = """
            {
              "plan_type": "enterprise",
              "rate_limit": null,
              "credits": { "has_credits": true, "unlimited": true, "balance": null },
              "spend_control": {
                "individual_limit": { "limit": "1000", "used": "250", "used_percent": 25 }
              }
            }
            """;
        using var doc = JsonDocument.Parse(json);

        var result = CodexProvider.BuildResult(doc.RootElement);

        Assert.True(result.Usage.HasPrimaryWindow);
        Assert.Equal("Monthly", result.Usage.Primary.Label);
        Assert.Equal(25, result.Usage.Primary.UsedPercent);
        Assert.Null(result.Usage.Cost);
    }

    [Fact]
    public void WidgetRows_ForCodex_UncappedCredits_ShowsRowByDefault()
    {
        WidgetSettingsService.ResetRowVisibilityForTesting();
        try
        {
            var result = UsageResult.Success(ProviderId.Codex, new TestProvider(), new ProviderFetchResult(
                new UsageSnapshot(new RateWindow(0))
                {
                    HasPrimaryWindow = false,
                    LoginMethod = "Enterprise",
                    Cost = new CostSnapshot(125, "credits", "Credits") { IsUncapped = true },
                },
                "oauth"));

            var labels = WidgetSummary.BuildRowLabelsForTesting(result, result.Fetch!.Usage);

            Assert.Equal(new[] { "Credits" }, labels);
        }
        finally
        {
            WidgetSettingsService.ResetRowVisibilityForTesting();
        }
    }

    private static UsageResult CodexWidgetResultWithExtraRows()
    {
        var result = UsageResult.Success(ProviderId.Codex, new TestProvider(), new ProviderFetchResult(
            new UsageSnapshot(new RateWindow(10))
            {
                Secondary = new RateWindow(20),
                LoginMethod = "Pro",
            },
            "oauth"));
        result.Fetch!.Usage.ExtraRateWindows.Add(new NamedRateWindow("Spark-session", "Spark Session", new RateWindow(25)));
        result.Fetch!.Usage.ExtraRateWindows.Add(new NamedRateWindow("Spark-weekly", "Spark Weekly", new RateWindow(40)));
        return result;
    }

    private static UsageResult CodexWidgetResultWithResetCredits()
        => CodexWidgetResultWithResetCredits(2);

    private static UsageResult CodexWidgetResultWithResetCredits(int availableCount)
    {
        return UsageResult.Success(ProviderId.Codex, new TestProvider(), new ProviderFetchResult(
            new UsageSnapshot(new RateWindow(10))
            {
                Secondary = new RateWindow(20),
                ResetCredits = new ResetCreditsSnapshot(availableCount,
                [
                    new ResetCreditGrant("available", DateTimeOffset.Parse("2026-06-12T03:43:26Z"), DateTimeOffset.Parse("2026-07-12T03:43:26Z")),
                    new ResetCreditGrant("available", DateTimeOffset.Parse("2026-06-18T00:14:18Z"), DateTimeOffset.Parse("2026-07-18T00:14:18Z")),
                ]),
            },
            "oauth"));
    }

    private static UsageResult CodexWidgetResultWithCredits(string plan, double amount = 250)
    {
        var cost = new CostSnapshot(amount, "credits", "Credits").WithLimit(1000);
        return UsageResult.Success(ProviderId.Codex, new TestProvider(), new ProviderFetchResult(
            new UsageSnapshot(new RateWindow(10))
            {
                Secondary = new RateWindow(20),
                LoginMethod = plan,
                Cost = cost,
            },
            "oauth"));
    }

    private sealed class TestProvider(ProviderId id = ProviderId.Codex) : IUsageProvider
    {
        public ProviderId Id => id;
        public string DisplayName => id.ToString();
        public string SessionLabel => "Session";
        public string WeeklyLabel => "Weekly";
        public BillingKind Billing => BillingKind.Subscription;

        public Task<ProviderFetchResult> FetchUsageAsync(CancellationToken ct = default)
            => throw new NotSupportedException();
    }
}

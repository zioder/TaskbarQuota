using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using TaskbarQuota.Usage;
using TaskbarQuota.Usage.Providers;

namespace TaskbarQuota.Tests;

public class ClaudeWebOrganizationTests
{
    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement;

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static readonly DateTimeOffset FixedNow = DateTimeOffset.Parse("2026-06-01T12:00:00Z");

    [Fact]
    public void AccountPrefersChatOrganizationOverEarlierApiOrganization()
    {
        var account = Parse("""
            {"memberships":[
              {"organization":{"uuid":"api-org","capabilities":["api","api_individual"]}},
              {"organization":{"uuid":"chat-org","capabilities":["claude_pro","chat"]}}
            ]}
            """);

        Assert.Equal("chat-org", ClaudeProvider.FindOrganizationId(account));
    }

    [Fact]
    public void AccountWithoutCapabilitiesKeepsFirstOrganization()
    {
        var account = Parse("""{"memberships":[{"organization":{"uuid":"first"}},{"organization":{"uuid":"second"}}]}""");

        Assert.Equal("first", ClaudeProvider.FindOrganizationId(account));
    }

    [Fact]
    public void MembershipWithoutOrganizationObjectUsesItsOwnId()
    {
        var account = Parse("""{"memberships":[{"uuid":"membership-org"}]}""");

        Assert.Equal("membership-org", ClaudeProvider.FindOrganizationId(account));
    }

    [Fact]
    public void OrganizationObjectWithoutIdFallsBackToMembershipId()
    {
        var account = Parse("""{"memberships":[{"uuid":"membership-org","organization":{"name":"Personal"}}]}""");

        Assert.Equal("membership-org", ClaudeProvider.FindOrganizationId(account));
    }

    [Fact]
    public void OrganizationListPrefersChatAndSkipsEntriesWithoutId()
    {
        var organizations = Parse("""
            [{"capabilities":["chat"]},
             {"uuid":"api-org","capabilities":["api"]},
             {"uuid":"chat-org","capabilities":["chat"]}]
            """);

        Assert.Equal("chat-org", ClaudeProvider.PickOrganizationId(organizations.EnumerateArray()));
    }

    [Fact]
    public void EmptyAccountHasNoOrganization()
        => Assert.Null(ClaudeProvider.FindOrganizationId(Parse("""{"memberships":[]}""")));

    [Fact]
    public async Task WebFallback_EmptyFreeOrgBeforeTeamOrg_RecoversTeamQuotasAndTeamPlan()
    {
        var requests = new List<string>();
        using var client = new HttpClient(new StubHandler(req =>
        {
            var path = req.RequestUri!.PathAndQuery;
            requests.Add(path);
            return path switch
            {
                "/api/account" => JsonResponse("""
                    {
                      "email_address": "user@example.com",
                      "rate_limit_tier": "default_claude_max_5x",
                      "memberships": [
                        { "organization": { "uuid": "free-org", "capabilities": ["chat"] } },
                        { "organization": { "uuid": "team-org", "capabilities": ["chat", "raven"], "rate_limit_tier": "team_tier" } }
                      ]
                    }
                    """),
                "/api/organizations/free-org/usage" => JsonResponse("{}"),
                "/api/organizations/free-org/overage_spend_limit" => JsonResponse("{}"),
                "/api/organizations/team-org/usage" => JsonResponse("""
                    {
                      "five_hour": { "utilization": 18, "resets_at": "2026-06-01T17:00:00Z" },
                      "seven_day": { "utilization": 44, "resets_at": "2026-06-07T00:00:00Z" }
                    }
                    """),
                "/api/organizations/team-org/overage_spend_limit" => JsonResponse("{}"),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
        }));

        var result = await ClaudeProvider.FetchWebUsageForTestingAsync("sessionKey=test", client, () => FixedNow);

        Assert.NotNull(result);
        Assert.Equal("web", result.SourceLabel);
        Assert.Equal("Team", result.Usage.LoginMethod);
        Assert.Equal("user@example.com", result.Usage.Email);
        Assert.Equal(18, result.Usage.Primary.UsedPercent);
        Assert.Equal(44, result.Usage.Secondary?.UsedPercent);
        Assert.Equal(1, requests.Count(p => p == "/api/account"));
        Assert.DoesNotContain("/api/organizations", requests);
    }

    [Fact]
    public async Task WebFallback_SkipsApiOnlySecondaryOrganizations()
    {
        var requests = new List<string>();
        using var client = new HttpClient(new StubHandler(req =>
        {
            var path = req.RequestUri!.PathAndQuery;
            requests.Add(path);
            return path switch
            {
                "/api/account" => JsonResponse("""
                    {
                      "memberships": [
                        { "organization": { "uuid": "free-org", "capabilities": ["chat"] } },
                        { "organization": { "uuid": "api-org", "capabilities": ["api", "api_individual"] } },
                        { "organization": { "uuid": "team-org", "capabilities": ["chat", "claude_team"] } }
                      ]
                    }
                    """),
                "/api/organizations/free-org/usage" => JsonResponse("{}"),
                "/api/organizations/free-org/overage_spend_limit" => JsonResponse("{}"),
                "/api/organizations/team-org/usage" => JsonResponse("""
                    { "five_hour": { "utilization": 25 } }
                    """),
                "/api/organizations/team-org/overage_spend_limit" => JsonResponse("{}"),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
        }));

        var result = await ClaudeProvider.FetchWebUsageForTestingAsync("sessionKey=test", client, () => FixedNow);

        Assert.NotNull(result);
        Assert.Equal("Team", result.Usage.LoginMethod);
        Assert.Equal(25, result.Usage.Primary.UsedPercent);
        Assert.DoesNotContain(requests, p => p.Contains("api-org", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WebFallback_CapsAdditionalProbesAtFourAndKeepsFirstEmptyResult()
    {
        var usageProbes = new List<string>();
        using var client = new HttpClient(new StubHandler(req =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (path.EndsWith("/usage", StringComparison.Ordinal))
            {
                usageProbes.Add(path);
                return JsonResponse("{}");
            }

            return path switch
            {
                "/api/account" => JsonResponse("""
                    {
                      "memberships": [
                        { "organization": { "uuid": "org-0", "capabilities": ["chat"], "rate_limit_tier": "default_claude_pro" } },
                        { "organization": { "uuid": "org-1", "capabilities": ["chat"], "rate_limit_tier": "team" } },
                        { "organization": { "uuid": "org-2", "capabilities": ["chat"] } },
                        { "organization": { "uuid": "org-3", "capabilities": ["chat"] } },
                        { "organization": { "uuid": "org-4", "capabilities": ["chat"] } },
                        { "organization": { "uuid": "org-5", "capabilities": ["chat"] } }
                      ]
                    }
                    """),
                _ => JsonResponse("{}"),
            };
        }));

        var result = await ClaudeProvider.FetchWebUsageForTestingAsync("sessionKey=test", client, () => FixedNow);

        Assert.NotNull(result);
        Assert.Equal("Pro", result.Usage.LoginMethod);
        Assert.Equal(new[]
        {
            "/api/organizations/org-0/usage",
            "/api/organizations/org-1/usage",
            "/api/organizations/org-2/usage",
            "/api/organizations/org-3/usage",
            "/api/organizations/org-4/usage",
        }, usageProbes);
    }

    [Fact]
    public async Task WebFallback_Primary429_StopsProbingImmediately()
    {
        var usageProbes = new List<string>();
        using var client = new HttpClient(new StubHandler(req =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (path.EndsWith("/usage", StringComparison.Ordinal))
                usageProbes.Add(path);

            return path switch
            {
                "/api/account" => JsonResponse("""
                    {
                      "memberships": [
                        { "organization": { "uuid": "org-0", "capabilities": ["chat"] } },
                        { "organization": { "uuid": "org-1", "capabilities": ["chat", "claude_team"] } },
                        { "organization": { "uuid": "org-2", "capabilities": ["chat", "claude_max"] } }
                      ]
                    }
                    """),
                "/api/organizations/org-0/usage" => JsonResponse("{}"),
                "/api/organizations/org-0/overage_spend_limit" => JsonResponse("{}"),
                "/api/organizations/org-1/usage" => JsonResponse("{}", HttpStatusCode.TooManyRequests),
                "/api/organizations/org-2/usage" => JsonResponse("""{ "five_hour": { "utilization": 99 } }"""),
                _ => JsonResponse("{}"),
            };
        }));

        var result = await ClaudeProvider.FetchWebUsageForTestingAsync("sessionKey=test", client, () => FixedNow);

        Assert.NotNull(result);
        Assert.Equal("Claude", result.Usage.LoginMethod);
        Assert.Equal(new[]
        {
            "/api/organizations/org-0/usage",
            "/api/organizations/org-1/usage",
        }, usageProbes);
    }

    [Fact]
    public async Task WebFallback_OptionalBilling429_DoesNotDiscardRecoveredQuotas()
    {
        using var client = new HttpClient(new StubHandler(req => req.RequestUri!.PathAndQuery switch
        {
            "/api/account" => JsonResponse("""
                {
                  "memberships": [
                    { "organization": { "uuid": "free-org", "capabilities": ["chat"] } },
                    { "organization": { "uuid": "team-org", "capabilities": ["chat", "claude_team"] } }
                  ]
                }
                """),
            "/api/organizations/free-org/usage" => JsonResponse("{}"),
            "/api/organizations/free-org/overage_spend_limit" => JsonResponse("{}"),
            "/api/organizations/team-org/usage" => JsonResponse("""{ "seven_day": { "utilization": 33 } }"""),
            "/api/organizations/team-org/overage_spend_limit" => JsonResponse("{}", HttpStatusCode.TooManyRequests),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        }));

        var result = await ClaudeProvider.FetchWebUsageForTestingAsync("sessionKey=test", client, () => FixedNow);

        Assert.NotNull(result);
        Assert.Equal("Team", result.Usage.LoginMethod);
        Assert.Equal(33, result.Usage.Secondary?.UsedPercent);
    }

    [Fact]
    public async Task WebFallback_ExplicitLastActiveOrg_RemainsAuthoritativeAndKeepsItsOwnPlan()
    {
        var requests = new List<string>();
        using var client = new HttpClient(new StubHandler(req =>
        {
            var path = req.RequestUri!.PathAndQuery;
            requests.Add(path);
            return path switch
            {
                "/api/account" => JsonResponse("""
                    {
                      "email_address": "user@example.com",
                      "rate_limit_tier": "default_claude_max_5x",
                      "memberships": [
                        { "organization": { "uuid": "explicit-org", "capabilities": ["chat"] } },
                        { "organization": { "uuid": "other-team", "capabilities": ["chat", "claude_team"] } }
                      ]
                    }
                    """),
                "/api/organizations/explicit-org/usage" => JsonResponse("{}"),
                "/api/organizations/explicit-org/overage_spend_limit" => JsonResponse("{}"),
                "/api/organizations/other-team/usage" => JsonResponse("""{ "five_hour": { "utilization": 50 } }"""),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
        }));

        var result = await ClaudeProvider.FetchWebUsageForTestingAsync(
            "sessionKey=test; lastActiveOrg=explicit-org",
            client,
            () => FixedNow);

        Assert.NotNull(result);
        Assert.False(result.Usage.HasPrimaryWindow);
        Assert.Equal("Claude", result.Usage.LoginMethod);
        Assert.DoesNotContain(requests, p => p.Contains("other-team", StringComparison.Ordinal));
        Assert.DoesNotContain("/api/organizations", requests);
    }

    [Fact]
    public void BuildResult_ActiveMapleSundial_ParsesDuetWindowAndCost()
    {
        using var doc = JsonDocument.Parse("""
            {
              "maple_sundial": {
                "used_credits": 250,
                "limit_credits": 1000,
                "currency": "USD",
                "resets_at": "2026-06-05T12:00:00Z",
                "expires_at": "2026-06-10T12:00:00Z"
              }
            }
            """);

        var result = ClaudeProvider.BuildResultForTesting(
            doc.RootElement,
            new ClaudeProvider.Credentials(string.Empty, null, null),
            FixedNow);

        var duet = Assert.Single(result.Usage.ExtraRateWindows, w => w.Id == "claude-duet");
        Assert.Equal("Duet", duet.Title);
        Assert.Equal(25, duet.Window.UsedPercent);
        Assert.Equal(DateTimeOffset.Parse("2026-06-05T12:00:00Z"), duet.Window.ResetAt);
        Assert.Equal("Duet", result.Usage.Cost?.Label);
        Assert.Equal(2.5, result.Usage.Cost?.Amount);
        Assert.Equal(10.0, result.Usage.Cost?.Limit);
    }

    [Fact]
    public void BuildResult_ExpiredMapleSundial_IsHiddenUsingEarlierDeadline()
    {
        using var expiredByPromo = JsonDocument.Parse("""
            {
              "maple_sundial": {
                "remaining_credits": 750,
                "limit_credits": 1000,
                "resets_at": "2026-06-10T12:00:00Z",
                "ends_at": "2026-06-01T11:59:59Z"
              }
            }
            """);
        using var expiredByReset = JsonDocument.Parse("""
            {
              "maple_sundial": {
                "utilization": 40,
                "resets_at": "2026-06-01T12:00:00Z",
                "expires_at": "2026-06-10T12:00:00Z"
              }
            }
            """);

        var creds = new ClaudeProvider.Credentials(string.Empty, null, null);
        Assert.Empty(ClaudeProvider.BuildResultForTesting(expiredByPromo.RootElement, creds, FixedNow).Usage.ExtraRateWindows);
        Assert.Empty(ClaudeProvider.BuildResultForTesting(expiredByReset.RootElement, creds, FixedNow).Usage.ExtraRateWindows);
    }

    [Fact]
    public async Task WebFallback_ActiveDuetOnlyOrgIsPreserved_ExpiredDuetFallsBack()
    {
        var activeRequests = new List<string>();
        using var activeClient = new HttpClient(new StubHandler(req =>
        {
            var path = req.RequestUri!.PathAndQuery;
            activeRequests.Add(path);
            return path switch
            {
                "/api/account" => JsonResponse("""
                    {
                      "memberships": [
                        { "organization": { "uuid": "duet-org", "capabilities": ["chat"], "rate_limit_tier": "pro" } },
                        { "organization": { "uuid": "team-org", "capabilities": ["chat", "claude_team"] } }
                      ]
                    }
                    """),
                "/api/organizations/duet-org/usage" => JsonResponse("""
                    {
                      "maple_sundial": {
                        "remainingCredits": 600,
                        "weeklyLimit": 1000,
                        "resetsAt": "2026-06-06T12:00:00Z"
                      }
                    }
                    """),
                "/api/organizations/duet-org/overage_spend_limit" => JsonResponse("{}"),
                "/api/organizations/team-org/usage" => JsonResponse("""{ "five_hour": { "utilization": 70 } }"""),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
        }));

        var activeResult = await ClaudeProvider.FetchWebUsageForTestingAsync("sessionKey=test", activeClient, () => FixedNow);
        Assert.NotNull(activeResult);
        Assert.Equal("Pro", activeResult.Usage.LoginMethod);
        Assert.Contains(activeResult.Usage.ExtraRateWindows, w => w.Id == "claude-duet" && w.Window.UsedPercent == 40);
        Assert.DoesNotContain(activeRequests, p => p.Contains("team-org", StringComparison.Ordinal));

        using var expiredClient = new HttpClient(new StubHandler(req => req.RequestUri!.PathAndQuery switch
        {
            "/api/account" => JsonResponse("""
                {
                  "memberships": [
                    { "organization": { "uuid": "duet-org", "capabilities": ["chat"], "rate_limit_tier": "pro" } },
                    { "organization": { "uuid": "team-org", "capabilities": ["chat", "claude_team"] } }
                  ]
                }
                """),
            "/api/organizations/duet-org/usage" => JsonResponse("""
                {
                  "maple_sundial": {
                    "remaining_credits": 600,
                    "weekly_limit": 1000,
                    "expires_at": "2026-05-30T12:00:00Z"
                  }
                }
                """),
            "/api/organizations/duet-org/overage_spend_limit" => JsonResponse("{}"),
            "/api/organizations/team-org/usage" => JsonResponse("""{ "five_hour": { "utilization": 70 } }"""),
            "/api/organizations/team-org/overage_spend_limit" => JsonResponse("{}"),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        }));

        var fallbackResult = await ClaudeProvider.FetchWebUsageForTestingAsync("sessionKey=test", expiredClient, () => FixedNow);
        Assert.NotNull(fallbackResult);
        Assert.Equal("Team", fallbackResult.Usage.LoginMethod);
        Assert.Equal(70, fallbackResult.Usage.Primary.UsedPercent);
        Assert.DoesNotContain(fallbackResult.Usage.ExtraRateWindows, w => w.Id == "claude-duet");
    }

    [Fact]
    public void BuildResult_BalanceOnlyDuet_PreservesCostWithoutFakeZeroPercentWindow()
    {
        using var doc = JsonDocument.Parse("""
            {
              "maple_sundial": {
                "remaining_usd": 1.0,
                "currency": "USD",
                "resets_at": "2026-06-05T12:00:00Z"
              }
            }
            """);

        var result = ClaudeProvider.BuildResultForTesting(
            doc.RootElement,
            new ClaudeProvider.Credentials(string.Empty, null, null),
            FixedNow);

        Assert.DoesNotContain(result.Usage.ExtraRateWindows, w => w.Id == "claude-duet");
        Assert.Equal("Duet left", result.Usage.Cost?.Label);
        Assert.Equal(1.0, result.Usage.Cost?.Amount);
        Assert.True(ClaudeProvider.HasAnyWebUsage(result.Usage));
    }

    [Fact]
    public async Task WebFallback_BudgetExpiry_CancelsSlowFallbackAndPreservesFirstResultOrRecoveredQuotas()
    {
        using var slowUsageClient = new HttpClient(new AsyncStubHandler(async (req, ct) =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (path == "/api/organizations/team-org/usage")
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                return JsonResponse("""{ "five_hour": { "utilization": 99 } }""");
            }

            return path switch
            {
                "/api/account" => JsonResponse("""
                    {
                      "memberships": [
                        { "organization": { "uuid": "free-org", "capabilities": ["chat"], "rate_limit_tier": "pro" } },
                        { "organization": { "uuid": "team-org", "capabilities": ["chat", "claude_team"] } }
                      ]
                    }
                    """),
                _ => JsonResponse("{}"),
            };
        }));

        var timedOutFallback = await ClaudeProvider.FetchWebUsageForTestingAsync(
            "sessionKey=test",
            slowUsageClient,
            () => FixedNow,
            fallbackBudget: TimeSpan.FromMilliseconds(50));

        Assert.NotNull(timedOutFallback);
        Assert.Equal("Pro", timedOutFallback.Usage.LoginMethod);
        Assert.False(timedOutFallback.Usage.HasPrimaryWindow);

        using var slowBillingClient = new HttpClient(new AsyncStubHandler(async (req, ct) =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (path == "/api/organizations/team-org/overage_spend_limit")
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                return JsonResponse("{}");
            }

            return path switch
            {
                "/api/account" => JsonResponse("""
                    {
                      "memberships": [
                        { "organization": { "uuid": "free-org", "capabilities": ["chat"] } },
                        { "organization": { "uuid": "team-org", "capabilities": ["chat", "claude_team"] } }
                      ]
                    }
                    """),
                "/api/organizations/team-org/usage" => JsonResponse("""{ "five_hour": { "utilization": 42 } }"""),
                _ => JsonResponse("{}"),
            };
        }));

        var preservedQuotas = await ClaudeProvider.FetchWebUsageForTestingAsync(
            "sessionKey=test",
            slowBillingClient,
            () => FixedNow,
            fallbackBudget: TimeSpan.FromMilliseconds(50));

        Assert.NotNull(preservedQuotas);
        Assert.Equal("Team", preservedQuotas.Usage.LoginMethod);
        Assert.Equal(42, preservedQuotas.Usage.Primary.UsedPercent);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) => _handler = handler;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_handler(request));
    }

    private sealed class AsyncStubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

        public AsyncStubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) => _handler = handler;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _handler(request, cancellationToken);
    }
}

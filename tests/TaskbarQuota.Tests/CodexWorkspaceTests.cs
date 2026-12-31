using System.Net;
using System.Text;
using System.Text.Json;
using TaskbarQuota.Controls;
using TaskbarQuota.Usage;
using TaskbarQuota.Usage.Providers;

namespace TaskbarQuota.Tests;

[Collection(WidgetRowSettingsCollection.Name)]
public class CodexWorkspaceTests
{
    private const string Token = "test-token";
    private const string PersonalId = "acct-personal";
    private const string BusinessId = "acct-business";
    private const string TeamId = "acct-team";
    private const string BaseUrl = "https://example.test/backend-api";

    private const string PersonalUsage = """
        {
          "plan_type": "plus",
          "email": "user@example.com",
          "rate_limit": {
            "primary_window": { "used_percent": 20, "limit_window_seconds": 18000, "reset_after_seconds": 3600 },
            "secondary_window": { "used_percent": 30, "limit_window_seconds": 604800, "reset_after_seconds": 7200 }
          }
        }
        """;

    private const string BusinessUsage = """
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
              "reset_at": 1790812800
            }
          }
        }
        """;

    [Fact]
    public async Task FetchUsage_SameLoginPersonalAndBusiness_ShowsBothLabeledWindows()
    {
        using var handler = new WorkspaceHandler();
        using var http = new HttpClient(handler);
        var provider = new CodexProvider(http);

        var result = await provider.FetchUsageAsync(new CodexProvider.Credentials(Token, PersonalId), BaseUrl);
        var usage = result.Usage;

        Assert.Equal(20, usage.Primary.UsedPercent);
        Assert.Equal("Personal · Session", usage.Primary.Label);
        Assert.Equal("Personal · Weekly", usage.Secondary!.Label);
        Assert.Equal(30, usage.Secondary.UsedPercent);

        var business = Assert.Single(usage.ExtraRateWindows);
        Assert.Equal(CodexProvider.WorkspaceWindowIdPrefix + BusinessId + ":primary", business.Id);
        Assert.Equal("Business · Monthly", business.Title);
        Assert.Equal(60, business.Window.UsedPercent);
        Assert.True(business.Window.WindowMinutes >= 20 * 1440);
        Assert.NotNull(business.Window.ResetAt);

        Assert.Equal(1, usage.ResetCredits!.AvailableCount);
        Assert.Single(handler.ResetRequests);
        var accountsRequest = Assert.Single(handler.AccountsRequests);
        Assert.Equal("Bearer " + Token, accountsRequest.Authorization);
        Assert.Equal(PersonalId, accountsRequest.AccountId);
        Assert.Equal("codex-cli", accountsRequest.UserAgent);
        Assert.Equal(2, handler.UsageRequests.Count);
        Assert.Equal(PersonalId, handler.UsageRequests[0].AccountId);
        Assert.Equal(BusinessId, handler.UsageRequests[1].AccountId);
        Assert.Equal("Bearer " + Token, handler.UsageRequests[1].Authorization);
        Assert.DoesNotContain(handler.UsageRequests, r => r.AccountId == BusinessId && r.IsResetCredits);
    }

    [Fact]
    public async Task FetchUsage_CreditsOnlyBusinessWorkspace_KeepsBalanceSeparate()
    {
        using var handler = new WorkspaceHandler
        {
            BusinessResponse = """{"plan_type":"business","rate_limit":null,"credits":{"has_credits":true,"balance":"275.5"}}""",
        };
        using var http = new HttpClient(handler);
        var provider = new CodexProvider(http);

        var fetch = await provider.FetchUsageAsync(new CodexProvider.Credentials(Token, PersonalId), BaseUrl);
        var usage = fetch.Usage;
        var balance = Assert.Single(usage.WorkspaceCredits);
        Assert.Equal("Business · Credits", balance.Title);
        Assert.Equal(275.5, balance.Credits.Amount);
        Assert.Null(usage.Cost);
        Assert.Empty(usage.ExtraRateWindows);
        var result = UsageResult.Success(ProviderId.Codex, provider, fetch);
        Assert.Contains(balance.Title, WidgetSummary.BuildRowLabelsForTesting(result, usage));
    }

    [Fact]
    public async Task FetchUsage_OptionalRequestTimeout_KeepsSelectedAndSuccessfulWorkspaces()
    {
        using var handler = new WorkspaceHandler { StallBusiness = true, IncludeTeam = true };
        using var http = new HttpClient(handler);
        var provider = new CodexProvider(http) { WorkspaceLookupTimeout = TimeSpan.FromSeconds(1) };

        using var testDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var result = await provider.FetchUsageAsync(new CodexProvider.Credentials(Token, PersonalId), BaseUrl, testDeadline.Token);
        Assert.Equal(20, result.Usage.Primary.UsedPercent);
        Assert.Equal("Personal · Session", result.Usage.Primary.Label);
        Assert.Contains(handler.UsageRequests, request => request.AccountId == BusinessId);
        Assert.Equal("Team · Monthly", Assert.Single(result.Usage.ExtraRateWindows).Title);
    }

    [Fact]
    public async Task FetchUsage_OnlySelectedWorkspace_KeepsExistingLabelsAndNoExtraWindows()
    {
        using var handler = new WorkspaceHandler { IncludeBusiness = false };
        using var http = new HttpClient(handler);
        var provider = new CodexProvider(http);

        var result = await provider.FetchUsageAsync(new CodexProvider.Credentials(Token, PersonalId), BaseUrl);

        Assert.Null(result.Usage.Primary.Label);
        Assert.Null(result.Usage.Secondary!.Label);
        Assert.Empty(result.Usage.ExtraRateWindows);
        Assert.Single(handler.AccountsRequests);
        Assert.Single(handler.UsageRequests);
    }

    [Fact]
    public async Task FetchUsage_WorkspaceListUnavailable_KeepsSelectedWorkspaceUnchanged()
    {
        using var handler = new WorkspaceHandler { AccountsStatus = HttpStatusCode.InternalServerError };
        using var http = new HttpClient(handler);
        var provider = new CodexProvider(http);

        var result = await provider.FetchUsageAsync(new CodexProvider.Credentials(Token, PersonalId), BaseUrl);

        Assert.Equal(20, result.Usage.Primary.UsedPercent);
        Assert.Null(result.Usage.Primary.Label);
        Assert.Empty(result.Usage.ExtraRateWindows);
        Assert.Single(handler.UsageRequests);
    }

    [Fact]
    public async Task FetchUsage_OtherWorkspaceForbidden_KeepsSelectedWorkspaceWithoutWorkspaceLabels()
    {
        using var handler = new WorkspaceHandler { FailingWorkspace = BusinessId };
        using var http = new HttpClient(handler);
        var provider = new CodexProvider(http);

        var result = await provider.FetchUsageAsync(new CodexProvider.Credentials(Token, PersonalId), BaseUrl);

        Assert.Equal(20, result.Usage.Primary.UsedPercent);
        Assert.Null(result.Usage.Primary.Label);
        Assert.Empty(result.Usage.ExtraRateWindows);
    }

    [Fact]
    public async Task FetchUsage_ApiKeyCredential_DoesNotQueryWorkspaceList()
    {
        using var handler = new WorkspaceHandler();
        using var http = new HttpClient(handler);
        var provider = new CodexProvider(http);

        var result = await provider.FetchUsageAsync(new CodexProvider.Credentials(Token, null, IsOAuth: false), BaseUrl);

        Assert.Equal(20, result.Usage.Primary.UsedPercent);
        Assert.Empty(handler.AccountsRequests);
        Assert.Null(Assert.Single(handler.UsageRequests).AccountId);
    }

    [Fact]
    public void ParseWorkspaces_TrimsDeduplicatesAndNamesBlankWorkspacePersonal()
    {
        using var doc = JsonDocument.Parse("""
            {
              "items": [
                { "id": " acct-1 ", "name": "   " },
                { "id": "ACCT-1", "name": "Duplicate" },
                { "id": "acct-2", "name": " Business " },
                { "id": "" },
                { "name": "Missing id" }
              ]
            }
            """);

        var workspaces = CodexProvider.ParseWorkspaces(doc.RootElement);

        Assert.Collection(workspaces,
            w => { Assert.Equal("acct-1", w.AccountId); Assert.Equal("Personal", w.Label); },
            w => { Assert.Equal("acct-2", w.AccountId); Assert.Equal("Business", w.Label); });
    }

    [Fact]
    public void WidgetRows_CodexWorkspaceWindows_VisibleByDefaultWithReadableLabels()
    {
        var usage = CreateTwoWorkspaceUsage();
        var result = UsageResult.Success(ProviderId.Codex, new CodexProvider(), new ProviderFetchResult(usage, "oauth"));

        var labels = WidgetSummary.BuildRowLabelsForTesting(result, usage);

        Assert.Equal(new[] { "Personal · Session", "Personal · Weekly", "Business · Monthly" }, labels);
    }

    [Fact]
    public void WidgetRows_CodexWorkspaceToggle_HidesOnlyWorkspaceRows()
    {
        var usage = CreateTwoWorkspaceUsage();
        var result = UsageResult.Success(ProviderId.Codex, new CodexProvider(), new ProviderFetchResult(usage, "oauth"));
        WidgetSettingsService.SetRowVisibleForTesting(ProviderId.Codex, WidgetSettingsService.RowWorkspace, false);
        WidgetSettingsService.SetRowVisibleForTesting(ProviderId.Codex, WidgetSettingsService.RowExtra, true);
        try
        {
            var labels = WidgetSummary.BuildRowLabelsForTesting(result, usage);

            Assert.Equal(new[] { "Personal · Session", "Personal · Weekly" }, labels);
        }
        finally
        {
            WidgetSettingsService.SetRowVisibleForTesting(ProviderId.Codex, WidgetSettingsService.RowWorkspace, true);
            WidgetSettingsService.SetRowVisibleForTesting(ProviderId.Codex, WidgetSettingsService.RowExtra, false);
        }
    }

    [Fact]
    public void WidgetRows_LongWorkspaceName_KeepsWindowWordReadable()
    {
        var usage = new UsageSnapshot(new RateWindow(10, label: "Acme Corporation · Session")) { HasPrimaryWindow = true };
        var result = UsageResult.Success(ProviderId.Codex, new CodexProvider(), new ProviderFetchResult(usage, "oauth"));

        var labels = WidgetSummary.BuildRowLabelsForTesting(result, usage);

        Assert.Equal(new[] { "Acme Cor · Session" }, labels);
    }

    private static UsageSnapshot CreateTwoWorkspaceUsage()
    {
        var usage = new UsageSnapshot(new RateWindow(20, 300, label: "Personal · Session"))
        {
            Secondary = new RateWindow(30, 10080, label: "Personal · Weekly"),
        };
        usage.ExtraRateWindows.Add(new NamedRateWindow(
            CodexProvider.WorkspaceWindowIdPrefix + BusinessId + ":primary",
            "Business · Monthly",
            new RateWindow(60, 30 * 1440)));
        return usage;
    }

    private sealed record CapturedRequest(string Path, string? AccountId, string? Authorization, string? UserAgent, bool IsResetCredits);

    private sealed class WorkspaceHandler : HttpMessageHandler
    {
        public bool IncludeBusiness { get; init; } = true;
        public HttpStatusCode AccountsStatus { get; init; } = HttpStatusCode.OK;
        public string? FailingWorkspace { get; init; }
        public string BusinessResponse { get; init; } = BusinessUsage;
        public bool StallBusiness { get; init; }
        public bool IncludeTeam { get; init; }
        public List<CapturedRequest> AccountsRequests { get; } = new();
        public List<CapturedRequest> UsageRequests { get; } = new();
        public List<CapturedRequest> ResetRequests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string path = request.RequestUri!.AbsolutePath;
            string? accountId = request.Headers.TryGetValues("ChatGPT-Account-Id", out var accounts)
                ? accounts.FirstOrDefault()
                : null;
            string? authorization = request.Headers.Authorization?.ToString();
            string? userAgent = request.Headers.UserAgent.ToString();
            var captured = new CapturedRequest(path, accountId, authorization, userAgent, path.EndsWith("/rate-limit-reset-credits", StringComparison.Ordinal));

            if (path.EndsWith("/accounts", StringComparison.Ordinal))
            {
                AccountsRequests.Add(captured);
                if (AccountsStatus != HttpStatusCode.OK)
                    return Task.FromResult(new HttpResponseMessage(AccountsStatus));
                if (IncludeTeam)
                    return Task.FromResult(Json("""{"items":[{"id":"acct-personal","name":"Personal"},{"id":"acct-business","name":"Business"},{"id":"acct-team","name":"Team"}]}"""));
                return Task.FromResult(Json(IncludeBusiness
                    ? """{"items":[{"id":"acct-personal","name":""},{"id":"acct-business","name":"Business"}]}"""
                    : """{"items":[{"id":"acct-personal","name":""}]}"""));
            }

            if (path.EndsWith("/wham/usage", StringComparison.Ordinal))
            {
                UsageRequests.Add(captured);
                if (FailingWorkspace is not null && accountId == FailingWorkspace)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
                if (accountId == BusinessId && StallBusiness)
                    return WaitForCancellationAsync(ct);
                return Task.FromResult(Json(accountId is BusinessId or TeamId ? BusinessResponse : PersonalUsage));
            }

            if (path.EndsWith("/wham/rate-limit-reset-credits", StringComparison.Ordinal))
            {
                ResetRequests.Add(captured);
                return Task.FromResult(Json("""{"available_count":1,"credits":[]}"""));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private static async Task<HttpResponseMessage> WaitForCancellationAsync(CancellationToken ct)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("The request should be canceled.");
        }

        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
    }
}

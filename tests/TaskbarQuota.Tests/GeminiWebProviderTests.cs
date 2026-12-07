using System.Net;
using System.Text;
using Microsoft.Data.Sqlite;
using TaskbarQuota.ActiveApp;
using TaskbarQuota.Browser;
using TaskbarQuota.Services;
using TaskbarQuota.Usage;
using TaskbarQuota.Usage.Providers;

namespace TaskbarQuota.Tests;

[Collection(WidgetRowSettingsCollection.Name)]
public sealed class GeminiWebProviderTests : IDisposable
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 7, 4, 0, 0, TimeSpan.Zero);
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "tbq-gemini-" + Guid.NewGuid().ToString("N"));
    private readonly IDisposable _storageOverride;

    public GeminiWebProviderTests()
    {
        Directory.CreateDirectory(_tempDir);
        _storageOverride = AppStorage.OverrideAppDataDirectoryForTesting(_tempDir);
        GeminiWebSettingsService.ResetForTesting();
    }

    public void Dispose()
    {
        GeminiWebSettingsService.ResetForTesting();
        _storageOverride.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private static string LoadFixture(string name)
        => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "gemini-web", name));

    [Fact]
    public void ParseUsageResponse_XssiTier1Fixture_MapsBothWindowsAndPlan()
    {
        var snapshot = GeminiWebProvider.ParseUsageResponse(LoadFixture("usage-tier1-xssi.json"), FixedNow);

        Assert.True(snapshot.HasPrimaryWindow);
        Assert.Equal(24d, snapshot.Primary.UsedPercent, 6);
        Assert.Equal(300, snapshot.Primary.WindowMinutes);
        Assert.Equal(new DateTimeOffset(2026, 12, 7, 8, 30, 0, 558, 200, TimeSpan.Zero), snapshot.Primary.ResetAt);
        Assert.Equal("4h 30m", snapshot.Primary.ResetDescription);

        Assert.NotNull(snapshot.Secondary);
        Assert.Equal(1.786011d, snapshot.Secondary!.UsedPercent, 6);
        Assert.Equal(10080, snapshot.Secondary.WindowMinutes);
        Assert.Equal(new DateTimeOffset(2026, 12, 13, 4, 43, 53, 558, 273, TimeSpan.Zero), snapshot.Secondary.ResetAt);

        Assert.Equal("Pro", snapshot.LoginMethod);
        Assert.Null(snapshot.Email);
    }

    [Fact]
    public void ParseUsageResponse_MissingFiveHour_DoesNotFabricateZeroAndPreservesRealZeroWeekly()
    {
        var snapshot = GeminiWebProvider.ParseUsageResponse(
            LoadFixture("usage-partial-zero-and-unknown-tier.json"), FixedNow);

        Assert.False(snapshot.HasPrimaryWindow);
        Assert.NotNull(snapshot.Secondary);
        Assert.Equal(0d, snapshot.Secondary!.UsedPercent, 6);
        Assert.Null(snapshot.Secondary.ResetAt);
        Assert.Null(snapshot.Secondary.ResetDescription);
        Assert.Null(snapshot.LoginMethod);
    }

    [Fact]
    public void ParseUsageResponse_OnlyFiveHourPresent_LeavesWeeklyNull()
    {
        const string json = """
            [{"data":{"viewer":{"rpcs":{"getUsageInfo":{"subscriptionTier":"UNKNOWN_FUTURE_TIER","pools":[
              {"poolType":"GXU_FIVE_HOURLY","percentageUsed":1.25,"gxu":{"windowRefreshesAt":"2026-12-07T06:00:00Z"}}
            ]}}}}}]
            """;

        var snapshot = GeminiWebProvider.ParseUsageResponse(json, FixedNow);

        Assert.True(snapshot.HasPrimaryWindow);
        Assert.Equal(100d, snapshot.Primary.UsedPercent, 6);
        Assert.Null(snapshot.Secondary);
        Assert.Null(snapshot.LoginMethod);
    }

    [Theory]
    [InlineData("""[{"data":{"viewer":{"rpcs":{"getUsageInfo":{"pools":[]}}}}}]""")]
    [InlineData("""[{"data":{"viewer":{"rpcs":{"getUsageInfo":{"pools":[{"poolType":"GXU_FIVE_HOURLY","percentageUsed":-0.1}]}}}}}]""")]
    [InlineData("""[{"data":{"viewer":{"rpcs":{"getUsageInfo":{"pools":[{"poolType":"GXU_WEEKLY","percentageUsed":"0.5"}]}}}}}]""")]
    public void ParseUsageResponse_NoValidQuotaWindows_ThrowsOtherWithoutFabricatingZero(string body)
    {
        var ex = Assert.Throws<ProviderException>(() => GeminiWebProvider.ParseUsageResponse(body, FixedNow));
        Assert.Equal(ProviderErrorKind.Other, ex.Kind);
    }

    [Fact]
    public void ParseUsageResponse_PermissionGrpc7_ThrowsAuthRequired()
    {
        var ex = Assert.Throws<ProviderException>(() =>
            GeminiWebProvider.ParseUsageResponse(LoadFixture("usage-permission-grpc7.json"), FixedNow));

        Assert.Equal(ProviderErrorKind.AuthRequired, ex.Kind);
    }

    [Fact]
    public void ParseUsageResponse_NonAuthUsageErrorGrpc13_ThrowsParseWithoutEchoingPrivateError()
    {
        var ex = Assert.Throws<ProviderException>(() =>
            GeminiWebProvider.ParseUsageResponse(LoadFixture("usage-backend-error-grpc13.json"), FixedNow));

        Assert.Equal(ProviderErrorKind.Parse, ex.Kind);
        Assert.DoesNotContain("private-internal-error", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("{}")]
    [InlineData("""[{"data":{},"errors":[{"message":"private-response"}]}]""")]
    [InlineData("""[{"data":{"viewer":{"rpcs":{}}}}]""")]
    [InlineData("""[{"data":{"viewer":{"rpcs":{"getUsageInfo":null}}}}]""")]
    [InlineData("""[{"data":{"viewer":{"rpcs":{"getUsageInfo":{"pools":null}}}}}]""")]
    [InlineData("""[{"data":{"viewer":{"rpcs":{"getUsageInfo":null}}},"errors":[{"path":["viewer","rpcs","getUsageInfo"],"extensions":{"status":{"code":13}}}]},{"errors":[{"path":["viewer","rpcs","getUsageInfo"],"extensions":{"status":{"code":16}}}]}]""")]
    public void ParseUsageResponse_MalformedOrDriftedPayloads_ThrowParseWithoutEchoingBody(string body)
    {
        var ex = Assert.Throws<ProviderException>(() => GeminiWebProvider.ParseUsageResponse(body, FixedNow));
        Assert.Equal(ProviderErrorKind.Parse, ex.Kind);
        Assert.DoesNotContain("private-response", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("<html><body>Sign in</body></html>")]
    [InlineData("""[{"data":{"viewer":null}}]""")]
    public void ParseUsageResponse_SignedOutPayloads_ThrowAuthRequired(string body)
    {
        var ex = Assert.Throws<ProviderException>(() => GeminiWebProvider.ParseUsageResponse(body, FixedNow));
        Assert.Equal(ProviderErrorKind.AuthRequired, ex.Kind);
    }

    [Fact]
    public async Task FetchUsageAsync_Unauthorized_NeverReadsCookiesOrSendsHttp()
    {
        bool cookieRead = false;
        int httpCalls = 0;
        var provider = CreateProvider(
            new FakeHttpHandler(_ => { httpCalls++; return new HttpResponseMessage(HttpStatusCode.OK); }),
            () => new GeminiWebAccountContext(Authorized: false, ProfileId: "profile-a", AccountIndex: 0, Generation: 1),
            _ => true,
            (_, _) => { cookieRead = true; return new[] { ("SID", "synthetic") }; });

        var ex = await Assert.ThrowsAsync<ProviderException>(() => provider.FetchUsageAsync());

        Assert.Equal(ProviderErrorKind.AuthRequired, ex.Kind);
        Assert.False(cookieRead);
        Assert.Equal(0, httpCalls);
    }

    [Theory]
    [InlineData(0, "/_/BardChatUi/graphql/schemas/GEMINI_WEB_GRAPHQL/executeQuery")]
    [InlineData(1, "/u/1/_/BardChatUi/graphql/schemas/GEMINI_WEB_GRAPHQL/executeQuery")]
    [InlineData(2, "/u/2/_/BardChatUi/graphql/schemas/GEMINI_WEB_GRAPHQL/executeQuery")]
    [InlineData(3, "/u/3/_/BardChatUi/graphql/schemas/GEMINI_WEB_GRAPHQL/executeQuery")]
    public async Task FetchUsageAsync_UsesExplicitAccountSlotAndNeverSilentlySwitchesSlots(int slot, string expectedPath)
    {
        var seenPaths = new List<string>();
        var handler = new FakeHttpHandler(req =>
        {
            seenPaths.Add(req.RequestUri!.AbsolutePath);
            Assert.Equal("gemini.google.com", req.RequestUri.Host);
            Assert.Equal("https://gemini.google.com/usage", req.Headers.Referrer?.OriginalString);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(LoadFixture("usage-permission-grpc7.json"), Encoding.UTF8, "application/json"),
            };
        });

        var provider = CreateProvider(
            handler,
            () => new GeminiWebAccountContext(Authorized: true, ProfileId: "profile-a", AccountIndex: slot, Generation: 1),
            _ => true);

        var ex = await Assert.ThrowsAsync<ProviderException>(() => provider.FetchUsageAsync());

        Assert.Equal(ProviderErrorKind.AuthRequired, ex.Kind);
        var actualPath = Assert.Single(seenPaths);
        Assert.Equal(expectedPath, actualPath);
    }

    [Fact]
    public async Task FetchUsageAsync_GoogleSorryRedirect_ThrowsOtherWithoutEchoingQueryParams()
    {
        var handler = new FakeHttpHandler(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.Found);
            resp.Headers.Location = new Uri("https://www.google.com/sorry/index?continue=secret-token");
            return resp;
        });

        var provider = CreateProvider(handler);
        var ex = await Assert.ThrowsAsync<ProviderException>(() => provider.FetchUsageAsync());

        Assert.Equal(ProviderErrorKind.Other, ex.Kind);
        Assert.Contains("verification", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret-token", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FetchUsageAsync_AccountsGoogleRedirect_ThrowsAuthRequired()
    {
        var handler = new FakeHttpHandler(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.Found);
            resp.Headers.Location = new Uri("https://accounts.google.com/ServiceLogin?continue=foo");
            return resp;
        });

        var provider = CreateProvider(handler);
        var ex = await Assert.ThrowsAsync<ProviderException>(() => provider.FetchUsageAsync());

        Assert.Equal(ProviderErrorKind.AuthRequired, ex.Kind);
    }

    [Fact]
    public async Task FetchUsageAsync_UnexpectedRedirect_StopsWithoutFollowingOrLeakingLocation()
    {
        int calls = 0;
        var handler = new FakeHttpHandler(_ =>
        {
            calls++;
            var resp = new HttpResponseMessage(HttpStatusCode.Redirect);
            resp.Headers.Location = new Uri("https://unrelated.example/bounce?secret=abc");
            return resp;
        });

        var provider = CreateProvider(handler);
        var ex = await Assert.ThrowsAsync<ProviderException>(() => provider.FetchUsageAsync());

        Assert.Equal(ProviderErrorKind.Other, ex.Kind);
        Assert.Equal(1, calls);
        Assert.DoesNotContain("secret=abc", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, ProviderErrorKind.AuthRequired, 1)]
    [InlineData(HttpStatusCode.Forbidden, ProviderErrorKind.AuthRequired, 1)]
    [InlineData(HttpStatusCode.TooManyRequests, ProviderErrorKind.RateLimited, 1)]
    [InlineData(HttpStatusCode.ServiceUnavailable, ProviderErrorKind.Other, 2)]
    public async Task FetchUsageAsync_HttpErrors_ClassifyAndRetryOnlyTransient5xx(
        HttpStatusCode code,
        ProviderErrorKind expectedKind,
        int expectedCalls)
    {
        int calls = 0;
        var handler = new FakeHttpHandler(_ =>
        {
            calls++;
            return new HttpResponseMessage(code)
            {
                Content = new StringContent("<html>Error</html>", Encoding.UTF8, "text/html"),
            };
        });

        var provider = CreateProvider(handler);
        var ex = await Assert.ThrowsAsync<ProviderException>(() => provider.FetchUsageAsync());

        Assert.Equal(expectedKind, ex.Kind);
        Assert.Equal(expectedCalls, calls);
    }

    [Fact]
    public async Task FetchUsageAsync_TimeoutAndNetworkErrors_ClassifyProperly()
    {
        var timeoutProvider = CreateProvider(new FakeHttpHandler(_ => throw new TaskCanceledException("Simulated timeout")));
        var timeoutEx = await Assert.ThrowsAsync<ProviderException>(() => timeoutProvider.FetchUsageAsync());
        Assert.Equal(ProviderErrorKind.Timeout, timeoutEx.Kind);

        var networkProvider = CreateProvider(new FakeHttpHandler(_ => throw new HttpRequestException("Simulated DNS failure")));
        var networkEx = await Assert.ThrowsAsync<ProviderException>(() => networkProvider.FetchUsageAsync());
        Assert.Equal(ProviderErrorKind.Other, networkEx.Kind);
    }

    [Fact]
    public void EnumerateFirefoxProfileInfos_SupportsRelativeAbsoluteLocalizedAndExcludesBackgroundTasks()
    {
        var ffRoot = Path.Combine(_tempDir, "Firefox");
        var profilesDir = Path.Combine(ffRoot, "Profiles");
        var relProfile = Path.Combine(profilesDir, "abc123.default-release");
        var chineseModernProfile = Path.Combine(profilesDir, "zz99abcd.配置文件 1");
        var bgProfile = Path.Combine(profilesDir, "bg000001.MozillaBackgroundTask-update");
        var absProfile = Path.Combine(_tempDir, "CustomAbsoluteProfile");

        Directory.CreateDirectory(relProfile);
        Directory.CreateDirectory(chineseModernProfile);
        Directory.CreateDirectory(bgProfile);
        Directory.CreateDirectory(absProfile);
        File.WriteAllText(Path.Combine(relProfile, "cookies.sqlite"), string.Empty);
        File.WriteAllText(Path.Combine(chineseModernProfile, "cookies.sqlite"), string.Empty);
        File.WriteAllText(Path.Combine(absProfile, "cookies.sqlite"), string.Empty);

        File.WriteAllText(Path.Combine(ffRoot, "profiles.ini"),
            $"""
            [General]
            StartWithLastProfile=1

            [Profile0]
            Name=default-release
            IsRelative=1
            Path=Profiles/abc123.default-release

            [Profile1]
            Name=Custom Work
            IsRelative=0
            Path={absProfile}

            [BackgroundTasksProfiles]
            MozillaBackgroundTask-update=bg000001.MozillaBackgroundTask-update
            """);

        var profiles = CookieExtractor.EnumerateFirefoxProfileInfos(ffRoot);

        Assert.Equal(3, profiles.Count);
        Assert.Contains(profiles, p => p.Id == "abc123.default-release" && p.HasCookiesDb);
        Assert.Contains(profiles, p => p.Id == "zz99abcd.配置文件 1" && p.DisplayName.Contains("配置文件 1"));
        Assert.Contains(profiles, p => string.Equals(p.ProfilePath, Path.GetFullPath(absProfile), StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(profiles, p => p.Id.Contains("MozillaBackgroundTask", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ReadFirefoxCookiesForRequestUrl_EnforcesHostPathContainerExpiryAndPrecedence()
    {
        var profileDir = Path.Combine(_tempDir, "ff-cookie-test");
        Directory.CreateDirectory(profileDir);
        var dbPath = Path.Combine(profileDir, "cookies.sqlite");

        using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE moz_cookies (
                    id INTEGER PRIMARY KEY,
                    originAttributes TEXT NOT NULL DEFAULT '',
                    name TEXT,
                    value TEXT,
                    host TEXT,
                    path TEXT,
                    expiry INTEGER,
                    isSecure INTEGER
                );
                INSERT INTO moz_cookies (originAttributes, name, value, host, path, expiry, isSecure) VALUES
                    ('', 'SID', 'root-google', '.google.com', '/', 2000000000, 1),
                    ('', 'DUP', 'from-google', '.google.com', '/', 2000000000, 1),
                    ('', 'DUP', 'from-gemini', 'gemini.google.com', '/', 2000000000, 1),
                    ('', 'PATH_MATCH', 'ok', 'gemini.google.com', '/_/BardChatUi', 2000000000, 1),
                    ('', 'PATH_MISS', 'wrong', 'gemini.google.com', '/mail', 2000000000, 1),
                    ('', 'MAIL_SUBDOMAIN', 'leak', 'mail.google.com', '/', 2000000000, 1),
                    ('', 'ACCOUNTS_SUBDOMAIN', 'leak', 'accounts.google.com', '/', 2000000000, 1),
                    ('', 'HOST_ONLY_PARENT', 'leak', 'google.com', '/', 2000000000, 1),
                    ('', 'EXPIRED', 'old', '.google.com', '/', 1000, 1),
                    ('^userContextId=1', 'CONTAINER_SID', 'other-account', '.google.com', '/', 2000000000, 1);
                """;
            cmd.ExecuteNonQuery();
        }

        var uri = GeminiWebProvider.BuildRequestUri(0);
        var cookies = CookieExtractor.ReadFirefoxCookiesForRequestUrl(profileDir, uri, FixedNow);
        var map = cookies.ToDictionary(c => c.Name, c => c.Value, StringComparer.Ordinal);

        Assert.Equal("root-google", map["SID"]);
        Assert.Equal("from-gemini", map["DUP"]);
        Assert.Equal("ok", map["PATH_MATCH"]);
        Assert.DoesNotContain("PATH_MISS", map.Keys);
        Assert.DoesNotContain("MAIL_SUBDOMAIN", map.Keys);
        Assert.DoesNotContain("ACCOUNTS_SUBDOMAIN", map.Keys);
        Assert.DoesNotContain("HOST_ONLY_PARENT", map.Keys);
        Assert.DoesNotContain("EXPIRED", map.Keys);
        Assert.DoesNotContain("CONTAINER_SID", map.Keys);
    }

    [Fact]
    public async Task UsageService_AccountSwitch_SupersedesLateInFlightFetchAndNeverReusesOldCache()
    {
        var snapshotDir = Path.Combine(_tempDir, "snapshots");
        var slot0Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSlot0 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        GeminiWebSettingsService.Configure(authorized: true, profileId: "prof-1", accountIndex: 0);

        var service = new UsageService(snapshotDir);
        service.Register(new ControlledGeminiProvider(async (ctx, _) =>
        {
            if (ctx.AccountIndex == 0)
            {
                slot0Started.TrySetResult();
                await releaseSlot0.Task.ConfigureAwait(false);
                return MakeSnapshot(used5h: 82, usedWeekly: 40, accountKey: ctx.AccountKey!);
            }

            return MakeSnapshot(used5h: 12, usedWeekly: 5, accountKey: ctx.AccountKey!);
        }));

        // Start slow request for slot 0.
        var slowSlot0Task = service.FetchAsync(ProviderId.Gemini, force: true);
        try
        {
            var startOutcome = await Task.WhenAny(slot0Started.Task, slowSlot0Task, Task.Delay(TimeSpan.FromSeconds(5)));
            if (!ReferenceEquals(startOutcome, slot0Started.Task))
            {
                if (ReferenceEquals(startOutcome, slowSlot0Task))
                {
                    var early = await slowSlot0Task;
                    Assert.Fail($"Expected controlled slot 0 fetch to block, but it finished early (Ok={early.Ok}, Error={early.Error}).");
                }

                Assert.Fail("Timed out waiting for controlled slot 0 fetch to start.");
            }

            // Switch to slot 1 and invalidate before slot 0 finishes.
            GeminiWebSettingsService.SetAccountIndex(1);
            service.InvalidateProvider(ProviderId.Gemini);

            // Fetch slot 1 — completes cleanly.
            var slot1Result = await service.FetchAsync(ProviderId.Gemini, force: true);
            Assert.True(slot1Result.Ok);
            Assert.Equal(12d, slot1Result.Fetch!.Usage.Primary.UsedPercent);
            Assert.Equal("firefox:prof-1:u1", slot1Result.Fetch.Usage.AccountKey);

            // Release late slot 0 response — must be superseded and NOT pollute slot 1 cache.
            releaseSlot0.TrySetResult();
            var lateSlot0Result = await slowSlot0Task;
            Assert.True(lateSlot0Result.IsSuperseded);

            Assert.True(service.TryGetCached(ProviderId.Gemini, out var cached));
            Assert.Equal(12d, cached.Fetch!.Usage.Primary.UsedPercent);
            Assert.Equal("firefox:prof-1:u1", cached.Fetch.Usage.AccountKey);
        }
        finally
        {
            releaseSlot0.TrySetResult();
        }
    }

    [Fact]
    public async Task UsageService_RevokedAuthorization_DoesNotReusePreviousAccountSnapshotOnBootOrFailure()
    {
        var snapshotDir = Path.Combine(_tempDir, "boot-snapshots");
        GeminiWebSettingsService.Configure(authorized: true, profileId: "prof-a", accountIndex: 0);

        var firstService = new UsageService(snapshotDir);
        var stubProvider = new ControlledGeminiProvider((ctx, _) =>
            Task.FromResult(MakeSnapshot(55, 25, ctx.AccountKey!)));
        firstService.Register(stubProvider);

        var live = await firstService.FetchAsync(ProviderId.Gemini, force: true);
        Assert.True(live.Ok);

        // Persist directly so disk restore test does not race background save queue.
        UsageSnapshotStore.Save(snapshotDir, new Dictionary<ProviderId, UsageResult>
        {
            [ProviderId.Gemini] = live,
        });

        // Switch to another profile before next startup — restored snapshot for prof-a must be discarded.
        GeminiWebSettingsService.SetProfileId("prof-b");
        var secondService = new UsageService(snapshotDir);
        Assert.False(secondService.TryGetLastSuccessfulLiveResult(ProviderId.Gemini, out _));

        // Revoke authorization — restored snapshot must also be discarded.
        GeminiWebSettingsService.Configure(authorized: false, profileId: "prof-a", accountIndex: 0);
        var thirdService = new UsageService(snapshotDir);
        Assert.False(thirdService.TryGetLastSuccessfulLiveResult(ProviderId.Gemini, out _));
    }

    [Fact]
    public void QuotaAlertsAndReplenishment_IsolateDifferentGeminiAccountSlots()
    {
        var statePath = Path.Combine(_tempDir, QuotaReplenishmentStateStore.FileName);
        var notifier = new RecordingNotifier();
        var settings = new QuotaAlertSettings
        {
            Enabled = true,
            WarningThreshold = 75,
            CriticalThreshold = 90,
            CooldownMinutes = 30,
            ReplenishmentEnabled = true,
            CrossSessionReplenishmentEnabled = true,
        };

        var alertStatePath = Path.Combine(_tempDir, "quota-alert-state.json");
        var alertService = new QuotaAlertService(
            notifier,
            clock: () => FixedNow,
            settingsProvider: () => settings,
            crossSessionTracker: new QuotaReplenishmentCrossSessionTracker(new QuotaReplenishmentStateStore(statePath)),
            state: new QuotaAlertState(alertStatePath));

        var provider = new GeminiWebProvider();
        var resetAt = FixedNow.AddHours(3);

        // Slot 0 at 92% used triggers critical threshold alert.
        var slot0High = UsageResult.Success(
                ProviderId.Gemini,
                provider,
                new ProviderFetchResult(MakeSnapshot(92, 40, "firefox:prof-1:u0", resetAt), "firefox"))
            .AsLiveObservation(1, FixedNow);
        alertService.OnStateChanged(slot0High);
        Assert.Single(notifier.Notifications);

        // Switching to Slot 1 at 10% used must NOT emit a false replenishment notification.
        var slot1Low = UsageResult.Success(
                ProviderId.Gemini,
                provider,
                new ProviderFetchResult(MakeSnapshot(10, 5, "firefox:prof-1:u1", resetAt), "firefox"))
            .AsLiveObservation(2, FixedNow.AddSeconds(10));
        alertService.OnStateChanged(slot1Low);
        Assert.Single(notifier.Notifications);

        // Slot 1 reaching 92% used MUST alert independently (not suppressed by Slot 0 cooldown).
        var slot1High = UsageResult.Success(
                ProviderId.Gemini,
                provider,
                new ProviderFetchResult(MakeSnapshot(92, 40, "firefox:prof-1:u1", resetAt), "firefox"))
            .AsLiveObservation(3, FixedNow.AddSeconds(20));
        alertService.OnStateChanged(slot1High);
        Assert.Equal(2, notifier.Notifications.Count);

        // Cross-session tracker must NOT emit catch-up replenishment for Gemini (Email is null).
        var nextSessionNotifier = new RecordingNotifier();
        var nextSessionService = new QuotaAlertService(
            nextSessionNotifier,
            clock: () => FixedNow.AddHours(1),
            settingsProvider: () => settings,
            crossSessionTracker: new QuotaReplenishmentCrossSessionTracker(new QuotaReplenishmentStateStore(statePath)),
            state: new QuotaAlertState(alertStatePath));
        var nextSessionLow = UsageResult.Success(
                ProviderId.Gemini,
                provider,
                new ProviderFetchResult(MakeSnapshot(0, 0, "firefox:prof-1:u1", resetAt.AddHours(5)), "firefox"))
            .AsLiveObservation(1, FixedNow.AddHours(1));
        nextSessionService.OnStateChanged(nextSessionLow);
        Assert.Empty(nextSessionNotifier.Notifications);
    }

    [Fact]
    public void SettingsPersistence_StoresOnlyNonSecretFieldsAndRestoresAfterRestart()
    {
        GeminiWebSettingsService.Configure(authorized: true, profileId: "zz99abcd.配置文件 1", accountIndex: 2);

        var path = Path.Combine(_tempDir, "gemini-web-settings.json");
        Assert.True(File.Exists(path));
        var rawJson = File.ReadAllText(path);
        Assert.DoesNotContain("Cookie", rawJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SID", rawJson, StringComparison.Ordinal);

        // Simulate restart by resetting in-memory cache and re-reading from disk.
        GeminiWebSettingsService.ResetForTesting();
        var restored = GeminiWebSettingsService.GetContext();
        Assert.True(restored.Authorized);
        Assert.Equal("zz99abcd.配置文件 1", restored.ProfileId);
        Assert.Equal(2, restored.AccountIndex);
        Assert.Equal("firefox:zz99abcd.配置文件 1:u2", restored.AccountKey);
    }

    [Fact]
    public void FirefoxAndGeminiUrls_AreNotMistakenForAntigravityOrActiveGeminiApp()
    {
        Assert.Null(BrowserActiveTabDetector.TryResolveProviderFromUrl("https://gemini.google.com/usage"));
        Assert.Null(BrowserActiveTabDetector.TryResolveProviderFromTitle("Gemini - Mozilla Firefox"));
    }

    [Fact]
    public void AllowedCookieHostsForUri_ExcludesHostOnlyParentDomain()
    {
        var hosts = CookieExtractor.AllowedCookieHostsForUri(GeminiWebProvider.BuildRequestUri(0));
        Assert.Contains("gemini.google.com", hosts);
        Assert.Contains(".gemini.google.com", hosts);
        Assert.Contains(".google.com", hosts);
        Assert.DoesNotContain("google.com", hosts);
        Assert.DoesNotContain(".com", hosts);
    }

    [Fact]
    public void FindFirefoxProfile_DoesNotResolveShortIdToUnrelatedProfileFolderElsewhere()
    {
        var firefoxRoot = Path.Combine(_tempDir, "ff-strict-id");
        var externalProfile = Path.Combine(_tempDir, "elsewhere", "abcd.work");
        Directory.CreateDirectory(Path.Combine(firefoxRoot, "Profiles"));
        Directory.CreateDirectory(externalProfile);
        File.WriteAllText(Path.Combine(externalProfile, "cookies.sqlite"), string.Empty);
        File.WriteAllText(
            Path.Combine(firefoxRoot, "profiles.ini"),
            $"[Profile0]\nName=WorkExternal\nIsRelative=0\nPath={externalProfile}\n");

        // Saved short ID from a deleted default-root profile must NOT silently match an external folder with the same name.
        Assert.Null(CookieExtractor.FindFirefoxProfile("abcd.work", firefoxRoot));

        // Exact canonical full path still resolves cleanly.
        var matched = CookieExtractor.FindFirefoxProfile(externalProfile, firefoxRoot);
        Assert.NotNull(matched);
        Assert.Equal(externalProfile, matched!.ProfilePath);
    }

    [Fact]
    public async Task FetchUsage_StalledResponseBody_TimesOutAsTimeoutAndRetries()
    {
        int attempts = 0;
        var handler = new FakeHttpHandler(_ =>
        {
            attempts++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new StallingStream()),
            };
        });

        var provider = CreateProvider(handler, requestTimeout: TimeSpan.FromMilliseconds(120));
        var ex = await Assert.ThrowsAsync<ProviderException>(() => provider.FetchUsageAsync());
        Assert.Equal(ProviderErrorKind.Timeout, ex.Kind);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task FetchUsage_BodyReadIoException_IsClassifiedAndRetried()
    {
        int attempts = 0;
        var validBody = LoadFixture("usage-tier1-xssi.json");
        var handler = new FakeHttpHandler(_ =>
        {
            attempts++;
            if (attempts == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new FailingReadStream()),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(validBody, Encoding.UTF8, "application/json"),
            };
        });

        var provider = CreateProvider(handler);
        var result = await provider.FetchUsageAsync();
        Assert.Equal(2, attempts);
        Assert.Equal(24.0, result.Usage.Primary.UsedPercent, precision: 2);
    }

    [Fact]
    public void SettingsPersistence_FailedRevocationSave_RetriesOnSecondRevocationCall()
    {
        GeminiWebSettingsService.Configure(authorized: true, profileId: "prof-retry", accountIndex: 0);
        Assert.False(GeminiWebSettingsService.LastSaveFailed);

        bool shouldFail = true;
        GeminiWebSettingsService.SaveWriterOverrideForTesting = (path, json) =>
        {
            if (shouldFail)
                throw new IOException("Simulated disk write failure.");
            File.WriteAllText(path, json);
        };

        // First revocation fails to write to disk.
        GeminiWebSettingsService.SetAuthorized(false);
        Assert.False(GeminiWebSettingsService.IsAuthorized);
        Assert.True(GeminiWebSettingsService.LastSaveFailed);

        // Disk recovers; calling SetAuthorized(false) again must retry writing Authorized=false.
        shouldFail = false;
        GeminiWebSettingsService.SetAuthorized(false);
        Assert.False(GeminiWebSettingsService.LastSaveFailed);

        // Simulate restart: revocation persisted cleanly.
        GeminiWebSettingsService.ResetForTesting();
        Assert.False(GeminiWebSettingsService.IsAuthorized);
    }

    [Fact]
    public async Task UsageService_StaleSnapshotRevision_DoesNotOverwriteInvalidation()
    {
        var snapshotDir = Path.Combine(_tempDir, "rev-snapshots");
        GeminiWebSettingsService.Configure(authorized: true, profileId: "prof-rev", accountIndex: 0);

        var service = new UsageService(snapshotDir);
        service.Register(new ControlledGeminiProvider((ctx, _) =>
            Task.FromResult(MakeSnapshot(66, 33, ctx.AccountKey!))));

        var live = await service.FetchAsync(ProviderId.Gemini, force: true);
        Assert.True(live.Ok);
        long oldRevision = service.CurrentSnapshotRevisionForTesting;

        // Account reset invalidates and bumps the snapshot revision.
        service.InvalidateProvider(ProviderId.Gemini);
        Assert.True(service.CurrentSnapshotRevisionForTesting > oldRevision);

        // Wait for the invalidation write to finish, then try to flush the stale pre-reset revision.
        await service.SaveSnapshotRevisionAsync(snapshotDir, new Dictionary<ProviderId, UsageResult>(), service.CurrentSnapshotRevisionForTesting);
        await service.SaveSnapshotRevisionAsync(
            snapshotDir,
            new Dictionary<ProviderId, UsageResult> { [ProviderId.Gemini] = live },
            oldRevision);

        // Reloading from disk must NOT resurrect the pre-reset Gemini snapshot.
        var restarted = new UsageService(snapshotDir);
        Assert.False(restarted.TryGetLastSuccessfulLiveResult(ProviderId.Gemini, out _));
    }

    [Fact]
    public async Task UsageService_IsResultCurrent_RejectsCompletedResultAfterInvalidation()
    {
        GeminiWebSettingsService.Configure(authorized: true, profileId: "prof-gen", accountIndex: 0);

        var service = new UsageService();
        service.Register(new ControlledGeminiProvider((ctx, _) =>
            Task.FromResult(MakeSnapshot(42, 18, ctx.AccountKey!))));

        var completedBeforeReset = await service.FetchAsync(ProviderId.Gemini, force: true);
        Assert.False(completedBeforeReset.IsSuperseded);
        Assert.True(service.IsResultCurrent(completedBeforeReset));

        // Account reset happens after FetchAsync returned but before caller publishes the result.
        service.InvalidateProvider(ProviderId.Gemini);
        Assert.False(service.IsResultCurrent(completedBeforeReset));
    }

    private static GeminiWebProvider CreateProvider(
        HttpMessageHandler handler,
        Func<GeminiWebAccountContext>? contextReader = null,
        Func<GeminiWebAccountContext, bool>? isCurrent = null,
        Func<string, Uri, IReadOnlyList<(string Name, string Value)>>? cookieReader = null,
        TimeSpan? requestTimeout = null)
    {
        var http = new HttpClient(handler);
        var defaultCtx = new GeminiWebAccountContext(Authorized: true, ProfileId: "prof-1", AccountIndex: 0, Generation: 1);
        return new GeminiWebProvider(
            http,
            contextReader ?? (() => defaultCtx),
            isCurrent ?? (_ => true),
            id => new CookieExtractor.FirefoxProfileInfo(id, id, Path.Combine(Path.GetTempPath(), id), HasCookiesDb: true),
            cookieReader ?? ((_, _) => new[] { ("SID", "synthetic-test-cookie") }),
            () => FixedNow,
            retryDelay: TimeSpan.Zero,
            requestTimeout: requestTimeout);
    }

    private static UsageSnapshot MakeSnapshot(double used5h, double usedWeekly, string accountKey, DateTimeOffset? resetAt = null)
        => new(new RateWindow(used5h, 300, resetAt ?? FixedNow.AddHours(4), "4h"))
        {
            Secondary = new RateWindow(usedWeekly, 10080, (resetAt ?? FixedNow.AddHours(4)).AddDays(5), "5d"),
            LoginMethod = "Pro",
            AccountKey = accountKey,
            UsageDashboardUrl = GeminiWebProvider.UsagePageUrl,
        };

    private sealed class FakeHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    private sealed class ControlledGeminiProvider(Func<GeminiWebAccountContext, CancellationToken, Task<UsageSnapshot>> fetch)
        : IUsageProvider
    {
        public ProviderId Id => ProviderId.Gemini;
        public string DisplayName => "Gemini";
        public string SessionLabel => "5-hour";
        public string WeeklyLabel => "Weekly";
        public BillingKind Billing => BillingKind.Subscription;

        public async Task<ProviderFetchResult> FetchUsageAsync(CancellationToken ct = default)
        {
            var ctx = GeminiWebSettingsService.GetContext();
            var snapshot = await fetch(ctx, ct).ConfigureAwait(false);
            return new ProviderFetchResult(snapshot, "firefox");
        }
    }

    private sealed class RecordingNotifier : IQuotaAlertNotifier
    {
        public List<QuotaAlertNotification> Notifications { get; } = new();
        public void Register() { }
        public bool Show(QuotaAlertNotification notification)
        {
            Notifications.Add(notification);
            return true;
        }
    }

    private sealed class StallingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return 0;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class FailingReadStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("Premature EOF");
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromException<int>(new IOException("Premature EOF"));
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

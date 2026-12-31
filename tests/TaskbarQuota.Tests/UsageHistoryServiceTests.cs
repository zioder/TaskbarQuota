using System;
using System.IO;
using System.Text;
using Microsoft.Data.Sqlite;
using TaskbarQuota.Usage;
using Xunit;
using ZstdSharp;

namespace TaskbarQuota.Tests
{
    [Collection(WidgetRowSettingsCollection.Name)]
    public sealed class UsageHistoryServiceTests
    {
        [Fact]
        public async Task AntigravityHistory_RemainsAvailableWhenQuotaIsMissing()
        {
            var directory = CreateTemporaryDirectory();
            var originalDiscovery = UsageHistoryService.DiscoverFilesOverrideForTesting;
            try
            {
                var path = Path.Combine(directory, "session.db");
                CreateAntigravityDatabase(path, AntigravityGenerationBlob(
                    "gemini-3.8-flash", 1319, DateTimeOffset.Now.AddMinutes(-5),
                    AntigravityUsageBlob(100, 80, 20, 30, 25, 55, "response")));
                UsageHistoryService.DiscoverFilesOverrideForTesting = id => id == ProviderId.Antigravity
                    ? new[] { path } : Array.Empty<string>();
                var service = new UsageService();
                service.Register(new TestAntigravityProvider());

                var result = await service.FetchAsync(ProviderId.Antigravity);

                Assert.False(result.Ok);
                Assert.Null(result.Fetch);
                Assert.Equal(230UL, result.History!.Last30Days!.Tokens);
                Assert.False(service.TryGetLastSuccessfulLiveResult(ProviderId.Antigravity, out _));
            }
            finally
            {
                UsageHistoryService.DiscoverFilesOverrideForTesting = originalDiscovery;
                Directory.Delete(directory, recursive: true);
            }
        }

        [Fact]
        public async Task Antigravity_RetainsQuotaDuringRefreshAndRecoversAfterTimeout()
        {
            var now = DateTimeOffset.UtcNow;
            var service = new UsageService { AntigravityNow = () => now };
            var provider = new TestAntigravityProvider { Failure = null };
            service.Register(provider);
            var live = await service.FetchAsync(provider.Id);
            Assert.True(service.TryGetCached(provider.Id, out _));
            now = now.AddSeconds(61);
            Assert.False(service.TryGetCached(provider.Id, out _));
            Assert.True(service.TryGetLastSuccessfulLiveResult(provider.Id, out var snapshot));
            Assert.False(snapshot.IsStale);
            Assert.Equal(live.LastConfirmedAt, snapshot.LastConfirmedAt);
            Assert.Equal(live.Fetch!.FetchedAt, snapshot.Fetch!.FetchedAt);

            provider.Failure = ProviderErrorKind.Timeout;
            var fallback = await service.FetchAsync(provider.Id, force: true);
            Assert.True(fallback.IsStale);
            Assert.Equal("CLI unavailable", fallback.StaleReason);
            Assert.Equal(live.LastConfirmedAt, fallback.LastConfirmedAt);
            Assert.Equal(live.Fetch.FetchedAt, fallback.Fetch!.FetchedAt);
            Assert.Equal(UsageObservationOrigin.FailureFallback, fallback.ObservationOrigin);
            provider.Failure = null;
            Assert.True((await service.FetchAsync(provider.Id)).IsStale);
            var recovered = await service.FetchAsync(provider.Id, force: true);
            Assert.True(recovered.Ok);
            Assert.False(recovered.IsStale);
            Assert.Null(recovered.StaleReason);
            Assert.NotSame(live.Fetch, recovered.Fetch);
        }

        [Theory]
        [InlineData(ProviderErrorKind.Other)]
        [InlineData(ProviderErrorKind.Parse)]
        [InlineData(ProviderErrorKind.NotInstalled)]
        [InlineData(ProviderErrorKind.AuthRequired)]
        [InlineData(null)]
        public async Task Antigravity_DropsQuotaOnNonTimeoutFailure(ProviderErrorKind? failure)
        {
            var service = new UsageService();
            var provider = new TestAntigravityProvider { Failure = null };
            service.Register(provider);
            Assert.True((await service.FetchAsync(provider.Id)).Ok);
            provider.Failure = failure;
            provider.ThrowUnexpected = failure is null;
            Assert.False((await service.FetchAsync(provider.Id, force: true)).Ok);
            Assert.False(service.TryGetLastSuccessfulLiveResult(provider.Id, out _));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Antigravity_CachedTimeoutExpiresAtResetOrConfirmationAge(bool hasReset)
        {
            var now = DateTimeOffset.UtcNow;
            var service = new UsageService { AntigravityNow = () => now };
            var provider = new TestAntigravityProvider
            {
                Failure = null,
                ResetAt = hasReset ? now.AddMinutes(1) : null
            };
            service.Register(provider);
            var live = await service.FetchAsync(provider.Id);
            var deadline = provider.ResetAt ?? live.LastConfirmedAt!.Value + UsageSnapshotStore.MaxRestoreAge;
            now = deadline.AddTicks(-1);
            provider.Failure = ProviderErrorKind.Timeout;
            Assert.True((await service.FetchAsync(provider.Id, force: true)).IsStale);
            Assert.True(service.TryGetLastSuccessfulLiveResult(provider.Id, out _));
            now = deadline;
            Assert.False(service.TryGetLastSuccessfulLiveResult(provider.Id, out _));
            Assert.False((await service.FetchAsync(provider.Id)).Ok);
        }

        [Fact]
        public async Task Antigravity_KeepsDimmedQuotaAfterALongBreak()
        {
            var start = DateTimeOffset.UtcNow;
            var now = start;
            var service = new UsageService { AntigravityNow = () => now };
            var provider = new TestAntigravityProvider
            {
                Failure = null,
                ResetAt = start.AddDays(3),
                FiveHourResetAt = start.AddHours(4),
            };
            service.Register(provider);
            Assert.True((await service.FetchAsync(provider.Id)).Ok);

            now = start.AddMinutes(30);
            Assert.True(service.TryGetLastSuccessfulLiveResult(provider.Id, out var later));
            Assert.True(later.IsStale);
            Assert.Equal("3h 30m", later.Fetch!.Usage.ModelSpecific!.ResetDescription);

            // The 5h window resets first; the weekly one is still true.
            now = start.AddHours(5);
            Assert.True(service.TryGetLastSuccessfulLiveResult(provider.Id, out later));
            Assert.Null(later.Fetch!.Usage.ModelSpecific);
            Assert.True(later.Fetch.Usage.HasPrimaryWindow);
            Assert.Equal(25, later.Fetch.Usage.Primary.UsedPercent);
        }

        [Fact]
        public async Task Antigravity_RestoresDimmedQuotaAfterRestartUntilAFailureClearsIt()
        {
            var directory = Path.Combine(Path.GetTempPath(), "tbq-agy-" + Guid.NewGuid().ToString("N"));
            try
            {
                var provider = new TestAntigravityProvider { Failure = null, ResetAt = DateTimeOffset.UtcNow.AddDays(3) };
                var service = new UsageService(directory);
                service.Register(provider);
                Assert.True((await service.FetchAsync(provider.Id)).Ok);
                await WaitForStoredAntigravityAsync(directory, expected: true);

                Assert.True(new UsageService(directory).TryGetLastSuccessfulLiveResult(provider.Id, out var restored));
                Assert.True(restored.IsStale);
                Assert.Equal(25, restored.Fetch!.Usage.Primary.UsedPercent);

                provider.Failure = ProviderErrorKind.Other;
                Assert.False((await service.FetchAsync(provider.Id, force: true)).Ok);
                await WaitForStoredAntigravityAsync(directory, expected: false);
                Assert.False(new UsageService(directory).TryGetLastSuccessfulLiveResult(provider.Id, out _));
            }
            finally
            {
                try { Directory.Delete(directory, recursive: true); } catch (IOException) { }
            }
        }

        // Snapshots are written on a background thread.
        private static async Task WaitForStoredAntigravityAsync(string directory, bool expected)
        {
            for (int i = 0; i < 100; i++)
            {
                if (File.Exists(Path.Combine(directory, "usage-snapshots.json")) &&
                    UsageSnapshotStore.Load(directory, id => new UsageService().Get(id)).ContainsKey(ProviderId.Antigravity) == expected)
                    return;
                await Task.Delay(50);
            }
            Assert.Fail($"Antigravity snapshot stored != {expected}");
        }

        private sealed class TestAntigravityProvider : IUsageProvider
        {
            public ProviderId Id => ProviderId.Antigravity;
            public string DisplayName => "Antigravity";
            public string SessionLabel => "Gemini";
            public string WeeklyLabel => "Other";
            public BillingKind Billing => BillingKind.Subscription;

            public ProviderErrorKind? Failure { get; set; } = ProviderErrorKind.NotInstalled;
            public bool ThrowUnexpected { get; set; }
            public DateTimeOffset? ResetAt { get; init; }
            public DateTimeOffset? FiveHourResetAt { get; init; }
            public Task<ProviderFetchResult> FetchUsageAsync(CancellationToken ct = default)
                => ThrowUnexpected ? throw new InvalidOperationException()
                    : Failure is { } kind ? throw new ProviderException(kind, "CLI unavailable")
                    : Task.FromResult(new ProviderFetchResult(new UsageSnapshot(new RateWindow(25, resetAt: ResetAt))
                    {
                        ModelSpecific = FiveHourResetAt is { } reset ? new RateWindow(40, resetAt: reset) : null,
                    }, "CLI"));
        }

        [Fact]
        public void CodexTokenEvents_AggregateIntoTodayAndModelBreakdown()
        {
            var now = new DateTimeOffset(2026, 8, 5, 12, 0, 0, TimeSpan.Zero);
            var lines = new[]
            {
                "{\"timestamp\":\"2026-08-05T10:00:00Z\",\"type\":\"turn_context\",\"payload\":{\"model\":\"gpt-4o\"}}",
                "{\"timestamp\":\"2026-08-05T10:01:00Z\",\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\",\"info\":{\"last_token_usage\":{\"input_tokens\":100,\"cached_input_tokens\":20,\"output_tokens\":30,\"total_tokens\":130}}}}",
            };

            var history = UsageHistoryService.BuildFromLines(ProviderId.Codex, lines, now);

            Assert.NotNull(history.Today);
            Assert.Equal(130UL, history.Today!.Tokens);
            var model = Assert.Single(history.Today.ModelBreakdown!.Models);
            Assert.Equal("gpt-4o", model.Model);
            Assert.True(history.Today.EstimatedCostUsd > 0);
        }

        [Fact]
        public void CodexPriorityServiceTier_BillsAtFastRates()
        {
            var now = new DateTimeOffset(2026, 8, 5, 12, 0, 0, TimeSpan.Zero);
            string[] Lines(string tier) => new[]
            {
                "{\"timestamp\":\"2026-08-05T10:00:00Z\",\"type\":\"turn_context\",\"payload\":{\"model\":\"gpt-5.6-sol\"}}",
                "{\"timestamp\":\"2026-08-05T10:00:01Z\",\"type\":\"event_msg\",\"payload\":{\"type\":\"thread_settings_applied\",\"thread_settings\":{\"service_tier\":\"" + tier + "\"}}}",
                "{\"timestamp\":\"2026-08-05T10:01:00Z\",\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\",\"info\":{\"last_token_usage\":{\"input_tokens\":100000,\"output_tokens\":0,\"total_tokens\":100000}}}}",
            };

            var standard = UsageHistoryService.BuildFromLines(ProviderId.Codex, Lines("default"), now);
            var priority = UsageHistoryService.BuildFromLines(ProviderId.Codex, Lines("priority"), now);

            Assert.Equal(0.4, standard.Today!.EstimatedCostUsd!.Value, 6);
            Assert.Equal(0.8, priority.Today!.EstimatedCostUsd!.Value, 6);
        }

        [Fact]
        public void GrokBuildSessionUpdates_UseReportedCostAndSupersedeLegacyShellLog()
        {
            var directory = CreateTemporaryDirectory();
            try
            {
                var session = Path.Combine(directory, "sessions", "C%3A%5Cwork", "s-1");
                Directory.CreateDirectory(session);
                var updates = Path.Combine(session, "updates.jsonl");
                File.WriteAllLines(updates, new[]
                {
                    "{\"timestamp\":1785664800,\"params\":{\"sessionId\":\"s-1\",\"update\":{\"sessionUpdate\":\"agent_message_chunk\"}}}",
                    // Two models in one turn: grok-4.5 reports its own ticks, grok-code shares the rest.
                    "{\"timestamp\":1785664800,\"params\":{\"sessionId\":\"s-1\",\"update\":{\"sessionUpdate\":\"turn_completed\",\"prompt_id\":\"p-1\","
                        + "\"usage\":{\"inputTokens\":1500,\"outputTokens\":300,\"cachedReadTokens\":500,\"cacheCreationTokens\":0,\"reasoningTokens\":100,\"costUsdTicks\":30000000000,"
                        + "\"modelUsage\":{\"grok-4.5\":{\"inputTokens\":1000,\"outputTokens\":200,\"cachedReadTokens\":500,\"reasoningTokens\":100,\"costUsdTicks\":10000000000},"
                        + "\"grok-code\":{\"inputTokens\":500,\"outputTokens\":100,\"cachedReadTokens\":0}}}},"
                        + "\"_meta\":{\"agentTimestampMs\":1785664800500}}}",
                    // The same turn written again is counted once.
                    "{\"timestamp\":1785664801,\"params\":{\"sessionId\":\"s-1\",\"update\":{\"sessionUpdate\":\"turn_completed\",\"prompt_id\":\"p-1\","
                        + "\"usage\":{\"inputTokens\":1500,\"outputTokens\":300,\"cachedReadTokens\":500,\"costUsdTicks\":30000000000,"
                        + "\"modelUsage\":{\"grok-4.5\":{\"inputTokens\":1000,\"outputTokens\":200,\"cachedReadTokens\":500,\"reasoningTokens\":100,\"costUsdTicks\":10000000000},"
                        + "\"grok-code\":{\"inputTokens\":500,\"outputTokens\":100,\"cachedReadTokens\":0}}}}}}",
                });
                // The legacy shell log saw the same session (sid s-1) plus an older one (s-0).
                var unified = Path.Combine(directory, "unified.jsonl");
                File.WriteAllLines(unified, new[]
                {
                    "{\"ts\":\"2026-08-02T10:00:00Z\",\"pid\":7,\"sid\":\"s-1\",\"msg\":\"shell.turn.inference_done\",\"ctx\":{\"prompt_tokens\":900,\"cached_prompt_tokens\":0,\"completion_tokens\":90}}",
                    "{\"ts\":\"2026-08-02T09:00:00Z\",\"pid\":6,\"sid\":\"s-0\",\"msg\":\"shell.turn.inference_done\",\"ctx\":{\"prompt_tokens\":40,\"cached_prompt_tokens\":0,\"completion_tokens\":10}}",
                });

                var now = new DateTimeOffset(2026, 8, 2, 12, 0, 0, TimeSpan.Zero);
                var history = UsageHistoryService.BuildFromFilesForTesting(ProviderId.Grok, new[] { updates, unified }, now);

                var today = history.Today!;
                Assert.Equal(1800UL + 50UL, today.Tokens);
                Assert.Equal(500UL, today.CachedInputTokens);
                var models = today.ModelBreakdown!.Models;
                Assert.Equal(1.0, models.Single(item => item.Model == "grok-4.5").CostUsd!.Value, 6);
                Assert.Equal(2.0, models.Single(item => item.Model == "grok-code").CostUsd!.Value, 6);
                Assert.Equal(2, today.Sessions);
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Fact]
        public void ClaudeUsageEvents_UseReportedCostWhenAvailable()
        {
            var now = new DateTimeOffset(2026, 8, 5, 12, 0, 0, TimeSpan.Zero);
            var lines = new[]
            {
                "{\"timestamp\":\"2026-08-05T10:00:00Z\",\"message\":{\"model\":\"claude-3-7-sonnet\",\"usage\":{\"input_tokens\":100,\"output_tokens\":50}},\"costUSD\":0.42}",
            };

            var history = UsageHistoryService.BuildFromLines(ProviderId.Claude, lines, now);

            Assert.Equal(150UL, history.Today!.Tokens);
            Assert.Equal(0.42, history.Today.EstimatedCostUsd);
            Assert.Equal(0.42, history.Today.ModelBreakdown!.Models[0].CostUsd);
        }

        [Fact]
        public void CodexReasoning_IsReportedSeparatelyWithoutDoubleCountingOutput()
        {
            var now = new DateTimeOffset(2026, 8, 5, 12, 0, 0, TimeSpan.Zero);
            var lines = new[]
            {
                "{\"timestamp\":\"2026-08-05T10:00:00Z\",\"type\":\"turn_context\",\"payload\":{\"model\":\"gpt-5\"}}",
                "{\"timestamp\":\"2026-08-05T10:01:00Z\",\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\",\"info\":{\"last_token_usage\":{\"input_tokens\":100,\"cached_input_tokens\":20,\"output_tokens\":30,\"reasoning_output_tokens\":10,\"total_tokens\":130}}}}",
            };

            var history = UsageHistoryService.BuildFromLines(ProviderId.Codex, lines, now);

            Assert.Equal(130UL, history.Today!.Tokens);
            Assert.Equal(30UL, history.Today.OutputTokens);
            Assert.Equal(10UL, history.Today.ReasoningTokens);
            Assert.NotNull(history.Last7Days);
            Assert.NotNull(history.Last90Days);
        }

        [Fact]
        public void ClaudeAssistantCopies_AreDeduplicatedAndCacheBucketsStayDisjoint()
        {
            var now = new DateTimeOffset(2026, 8, 5, 12, 0, 0, TimeSpan.Zero);
            const string line = "{\"type\":\"assistant\",\"timestamp\":\"2026-08-05T10:00:00Z\",\"sessionId\":\"s1\",\"requestId\":\"r1\",\"message\":{\"id\":\"m1\",\"model\":\"claude-3-7-sonnet\",\"usage\":{\"input_tokens\":100,\"cache_read_input_tokens\":20,\"cache_creation_input_tokens\":10,\"output_tokens\":50}},\"costUSD\":0.42}";

            var history = UsageHistoryService.BuildFromLines(ProviderId.Claude, new[] { line, line }, now);

            Assert.Equal(180UL, history.Today!.Tokens);
            Assert.Equal(100UL, history.Today.UncachedInputTokens);
            Assert.Equal(20UL, history.Today.CachedInputTokens);
            Assert.Equal(10UL, history.Today.CacheCreationTokens);
            Assert.Equal(50UL, history.Today.OutputTokens);
            Assert.Equal(1, history.Today.Records);
            Assert.Equal(1, history.Today.Sessions);
            Assert.Equal(0.42, history.Today.EstimatedCostUsd);
        }

        [Fact]
        public void ClaudeHistory_CountsAssistantRecordLargerThan1MiB()
        {
            var directory = CreateTemporaryDirectory();
            try
            {
                var path = Path.Combine(directory, "session.jsonl");
                var payload = new string('x', (3 * 1024 * 1024) / 2);
                var largeLine = "{\"type\":\"assistant\",\"timestamp\":\"2026-08-05T10:00:00Z\",\"sessionId\":\"s-large\",\"requestId\":\"r-large\",\"message\":{\"id\":\"m-large\",\"model\":\"claude-3-7-sonnet\",\"content\":[{\"type\":\"text\",\"text\":\""
                    + payload
                    + "\"}],\"usage\":{\"input_tokens\":1000,\"cache_read_input_tokens\":200,\"output_tokens\":300}},\"costUSD\":0.15}";
                File.WriteAllText(path, largeLine + "\n");

                var now = new DateTimeOffset(2026, 8, 5, 12, 0, 0, TimeSpan.Zero);
                var history = UsageHistoryService.BuildFromFilesForTesting(ProviderId.Claude, new[] { path }, now);

                Assert.NotNull(history.Today);
                Assert.Equal(1500UL, history.Today!.Tokens);
                Assert.Equal(1000UL, history.Today.UncachedInputTokens);
                Assert.Equal(200UL, history.Today.CachedInputTokens);
                Assert.Equal(300UL, history.Today.OutputTokens);
                Assert.Equal(1, history.Today.Records);
                Assert.Equal(1, history.Today.Sessions);
                Assert.Equal(0.15, history.Today.EstimatedCostUsd);
                Assert.Equal("claude-3-7-sonnet", history.Today.ModelBreakdown!.Models[0].Model);
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Fact]
        public void ClaudeHistory_SkipsRecordOver16MiBAndStillCountsSubsequentRecords()
        {
            var directory = CreateTemporaryDirectory();
            try
            {
                var path = Path.Combine(directory, "session.jsonl");
                using (var stream = File.Create(path))
                {
                    var before = System.Text.Encoding.UTF8.GetBytes(
                        "{\"type\":\"assistant\",\"timestamp\":\"2026-08-05T10:00:00Z\",\"sessionId\":\"s1\",\"requestId\":\"r1\",\"message\":{\"id\":\"m1\",\"model\":\"claude-3-7-sonnet\",\"usage\":{\"input_tokens\":100,\"output_tokens\":20}}}\n");
                    var prefix = System.Text.Encoding.UTF8.GetBytes(
                        "{\"type\":\"assistant\",\"timestamp\":\"2026-08-05T10:01:00Z\",\"sessionId\":\"s1\",\"requestId\":\"r2\",\"message\":{\"id\":\"m2\",\"model\":\"claude-3-7-sonnet\",\"content\":[{\"type\":\"text\",\"text\":\"");
                    var filler = new byte[UsageHistoryService.MaxClaudeHistoryLineBytes];
                    filler.AsSpan().Fill((byte)'a');
                    var suffix = System.Text.Encoding.UTF8.GetBytes(
                        "\"}],\"usage\":{\"input_tokens\":5000,\"output_tokens\":500}}}\n");
                    var after = System.Text.Encoding.UTF8.GetBytes(
                        "{\"type\":\"assistant\",\"timestamp\":\"2026-08-05T10:02:00Z\",\"sessionId\":\"s1\",\"requestId\":\"r3\",\"message\":{\"id\":\"m3\",\"model\":\"claude-3-7-sonnet\",\"usage\":{\"input_tokens\":200,\"output_tokens\":30}}}\n");

                    stream.Write(before);
                    stream.Write(prefix);
                    stream.Write(filler);
                    stream.Write(suffix);
                    stream.Write(after);
                }

                var now = new DateTimeOffset(2026, 8, 5, 12, 0, 0, TimeSpan.Zero);
                var history = UsageHistoryService.BuildFromFilesForTesting(ProviderId.Claude, new[] { path }, now);

                Assert.NotNull(history.Today);
                Assert.Equal(350UL, history.Today!.Tokens);
                Assert.Equal(2, history.Today.Records);
                Assert.Equal(1, history.Today.Sessions);
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Fact]
        public void GrokLogs_EstimateCostFromTheSupplement()
        {
            var now = new DateTimeOffset(2026, 8, 5, 12, 0, 0, TimeSpan.Zero);
            var lines = new[]
            {
                "{\"timestamp\":\"2026-08-05T10:00:00Z\",\"msg\":\"shell.model_selected\",\"pid\":42,\"ctx\":{\"model\":\"grok-composer-2.5-fast\"}}",
                "{\"timestamp\":\"2026-08-05T10:01:00Z\",\"msg\":\"shell.turn.inference_done\",\"pid\":42,\"ctx\":{\"prompt_tokens\":1000,\"cached_prompt_tokens\":800,\"completion_tokens\":100,\"reasoning_tokens\":25}}",
            };

            var history = UsageHistoryService.BuildFromLines(ProviderId.Grok, lines, now);

            Assert.NotNull(history.Today);
            Assert.Equal(1100UL, history.Today!.Tokens);
            Assert.Equal(200UL, history.Today.UncachedInputTokens);
            Assert.Equal(800UL, history.Today.CachedInputTokens);
            // grok-composer-2.5-fast aliases to composer-2.5-fast ($3 in / $15 out / $0.5 cache read):
            // 200*3 + 800*0.5 + 100*15 = $0.0025.
            Assert.Equal(0.0025, history.Today.EstimatedCostUsd!.Value, 4);
            Assert.True(history.Today.EstimateComplete);
            Assert.Equal(0.0025, history.Today.ModelBreakdown!.Models[0].CostUsd!.Value, 4);
            Assert.Contains("estimated", history.Today.ModelBreakdown.SourceNote, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void OpenCodeDatabase_PreservesProviderSplitReportedCostAndReasoning()
        {
            var directory = CreateTemporaryDirectory();
            try
            {
                var path = Path.Combine(directory, "opencode.db");
                var timestamp = new DateTimeOffset(2026, 8, 5, 10, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
                using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
                {
                    connection.Open();
                    Execute(connection, "CREATE TABLE message (id TEXT PRIMARY KEY, session_id TEXT, time_created INTEGER, data TEXT NOT NULL);");
                    InsertOpenCodeMessage(connection, "m1", "s1", timestamp, "opencode", "deepseek-v4-flash-free", 100, 20, 10, 30, 5, 0.40);
                    InsertOpenCodeMessage(connection, "m2", "s2", timestamp, "opencode-go", "kimi-k2.7-code", 200, 40, 0, 50, 10, 0.75);
                }

                var now = new DateTimeOffset(2026, 8, 5, 12, 0, 0, TimeSpan.Zero);
                var zen = UsageHistoryService.BuildFromFilesForTesting(ProviderId.OpenCode, new[] { path }, now);
                var go = UsageHistoryService.BuildFromFilesForTesting(ProviderId.OpenCodeGo, new[] { path }, now);

                Assert.Equal(165UL, zen.Today!.Tokens);
                Assert.Equal(30UL, zen.Today.OutputTokens);
                Assert.Equal(10UL, zen.Today.ReasoningTokens);
                Assert.Equal(0.40, zen.Today.EstimatedCostUsd!.Value, 6);
                Assert.False(zen.Today.CostEstimated);
                Assert.Equal("deepseek-v4-flash-free", zen.Today.ModelBreakdown!.Models[0].Model);
                Assert.Equal(300UL, go.Today!.Tokens);
                Assert.Equal(0.75, go.Today.EstimatedCostUsd!.Value, 6);
                Assert.Equal("kimi-k2.7-code", go.Today.ModelBreakdown!.Models[0].Model);
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Fact]
        public void OpenCodeGoDatabase_MergesProviderPrefixedModelIds()
        {
            var directory = CreateTemporaryDirectory();
            try
            {
                var path = Path.Combine(directory, "opencode.db");
                var timestamp = new DateTimeOffset(2026, 8, 5, 10, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
                using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
                {
                    connection.Open();
                    Execute(connection, "CREATE TABLE message (id TEXT PRIMARY KEY, session_id TEXT, time_created INTEGER, data TEXT NOT NULL);");
                    InsertOpenCodeMessage(connection, "m1", "s1", timestamp, "opencode-go", "opencode-go/kimi-k2.7-code", 200, 40, 0, 50, 10, 0.50);
                    InsertOpenCodeMessage(connection, "m2", "s2", timestamp, "opencode-go", "kimi-k2.7-code", 100, 20, 0, 30, 5, 0.25);
                }

                var now = new DateTimeOffset(2026, 8, 5, 12, 0, 0, TimeSpan.Zero);
                var go = UsageHistoryService.BuildFromFilesForTesting(ProviderId.OpenCodeGo, new[] { path }, now);

                var model = Assert.Single(go.Today!.ModelBreakdown!.Models);
                Assert.Equal("kimi-k2.7-code", model.Model);
                Assert.Equal(455UL, model.TotalTokens);
                Assert.Equal(0.75, model.CostUsd!.Value, 6);
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Fact]
        public void OpenCodeGoDatabase_PrefixedModelWithoutReportedCost_UsesCatalogPricing()
        {
            var directory = CreateTemporaryDirectory();
            try
            {
                var path = Path.Combine(directory, "opencode.db");
                var timestamp = new DateTimeOffset(2026, 8, 5, 10, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
                using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
                {
                    connection.Open();
                    Execute(connection, "CREATE TABLE message (id TEXT PRIMARY KEY, session_id TEXT, time_created INTEGER, data TEXT NOT NULL);");
                    var data = $$"""
                        {
                          "role":"assistant",
                          "providerID":"opencode-go",
                          "modelID":"opencode-go/claude-3-7-sonnet",
                          "time":{"created":{{timestamp}},"completed":{{timestamp}}},
                          "tokens":{"input":1000,"output":200,"reasoning":0,"cache":{"read":0,"write":0},"total":1200}
                        }
                        """;
                    using var command = connection.CreateCommand();
                    command.CommandText = "INSERT INTO message VALUES ($id,$session,$time,$data);";
                    command.Parameters.AddWithValue("$id", "m1");
                    command.Parameters.AddWithValue("$session", "s1");
                    command.Parameters.AddWithValue("$time", timestamp);
                    command.Parameters.AddWithValue("$data", data);
                    command.ExecuteNonQuery();
                }

                var now = new DateTimeOffset(2026, 8, 5, 12, 0, 0, TimeSpan.Zero);
                var go = UsageHistoryService.BuildFromFilesForTesting(ProviderId.OpenCodeGo, new[] { path }, now);

                var model = Assert.Single(go.Today!.ModelBreakdown!.Models);
                Assert.Equal("claude-3-7-sonnet", model.Model);
                // claude-3-7-sonnet compatibility rates ($3/$15 per million): 1000 in + 200 out = $0.006.
                Assert.NotNull(model.CostUsd);
                Assert.InRange(model.CostUsd!.Value, 0.0059, 0.0061);
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Fact]
        public void CodexTranscript_OpenCodeGoModels_AreRoutedToOpenCodeGo()
        {
            var directory = CreateTemporaryDirectory();
            try
            {
                var path = Path.Combine(directory, "t3-codex.jsonl");
                File.WriteAllText(path, string.Join(Environment.NewLine, new[]
                {
                    "{\"timestamp\":\"2026-08-05T10:00:00Z\",\"type\":\"turn_context\",\"payload\":{\"model\":\"gpt-5\"}}",
                    "{\"timestamp\":\"2026-08-05T10:01:00Z\",\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\",\"info\":{\"last_token_usage\":{\"input_tokens\":100,\"output_tokens\":30,\"total_tokens\":130}}}}",
                    "{\"timestamp\":\"2026-08-05T10:02:00Z\",\"type\":\"turn_context\",\"payload\":{\"model\":\"opencode-go/kimi-k2.7-code\"}}",
                    "{\"timestamp\":\"2026-08-05T10:03:00Z\",\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\",\"info\":{\"last_token_usage\":{\"input_tokens\":200,\"output_tokens\":50,\"total_tokens\":250}}}}",
                }));

                var now = new DateTimeOffset(2026, 8, 5, 12, 0, 0, TimeSpan.Zero);
                var codex = UsageHistoryService.BuildFromFilesForTesting(ProviderId.Codex, new[] { path }, now);
                var go = UsageHistoryService.BuildFromFilesForTesting(ProviderId.OpenCodeGo, new[] { path }, now);

                var codexModel = Assert.Single(codex.Today!.ModelBreakdown!.Models);
                Assert.Equal("gpt-5", codexModel.Model);
                Assert.Equal(130UL, codexModel.TotalTokens);

                var goModel = Assert.Single(go.Today!.ModelBreakdown!.Models);
                Assert.Equal("kimi-k2.7-code", goModel.Model);
                Assert.Equal(250UL, goModel.TotalTokens);
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Fact]
        public void GrokEvents_ArePricedFromTheCatalog()
        {
            var now = new DateTimeOffset(2026, 8, 5, 12, 0, 0, TimeSpan.Zero);
            var lines = new[]
            {
                "{\"ts\":\"2026-08-05T10:00:00Z\",\"pid\":100,\"msg\":\"model\",\"model\":\"grok-3\"}",
                "{\"ts\":\"2026-08-05T10:01:00Z\",\"pid\":100,\"msg\":\"shell.turn.inference_done\",\"ctx\":{\"prompt_tokens\":1000,\"cached_prompt_tokens\":0,\"completion_tokens\":200,\"reasoning_tokens\":0}}",
            };

            var history = UsageHistoryService.BuildFromLines(ProviderId.Grok, lines, now);

            var model = Assert.Single(history.Today!.ModelBreakdown!.Models);
            Assert.Equal("grok-3", model.Model);
            Assert.Equal(1200UL, model.TotalTokens);
            Assert.NotNull(model.CostUsd);
            Assert.InRange(model.CostUsd!.Value, 0.0059, 0.0061);
        }

        [Fact]
        public void ClineSessions_FollowCompanionFileAndPreserveSurfaceSplit()
        {
            var directory = CreateTemporaryDirectory();
            try
            {
                var metadataPath = Path.Combine(directory, "session.json");
                var messagesPath = Path.Combine(directory, "session.messages.json");
                var timestamp = new DateTimeOffset(2026, 8, 5, 10, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
                File.WriteAllText(metadataPath, """
                    {"provider":"cline-pass","session_id":"s1","model":"fallback","messages_path":"session.messages.json"}
                    """);
                File.WriteAllText(messagesPath, $$"""
                    [
                      {
                        "id":"m1",
                        "role":"assistant",
                        "ts":{{timestamp}},
                        "modelInfo":{"id":"cline-pass/kimi-k3","provider":"cline-pass"},
                        "metrics":{"inputTokens":100,"cacheReadTokens":30,"cacheWriteTokens":20,"outputTokens":40,"cost":0.25}
                      },
                      {
                        "id":"m1",
                        "role":"assistant",
                        "ts":{{timestamp}},
                        "modelInfo":{"id":"cline-pass/kimi-k3","provider":"cline-pass"},
                        "metrics":{"inputTokens":100,"cacheReadTokens":30,"cacheWriteTokens":20,"outputTokens":40,"cost":0.25}
                      }
                    ]
                    """);

                var now = new DateTimeOffset(2026, 8, 5, 12, 0, 0, TimeSpan.Zero);
                var pass = UsageHistoryService.BuildFromFilesForTesting(ProviderId.ClinePass, new[] { metadataPath }, now);
                var payAsYouGo = UsageHistoryService.BuildFromFilesForTesting(ProviderId.Cline, new[] { metadataPath }, now);

                Assert.Equal(190UL, pass.Today!.Tokens);
                Assert.Equal(30UL, pass.Today.CachedInputTokens);
                Assert.Equal(20UL, pass.Today.CacheCreationTokens);
                Assert.Equal(0.25, pass.Today.EstimatedCostUsd!.Value, 6);
                Assert.False(pass.Today.CostEstimated);
                Assert.Equal(1, pass.Today.Records);
                Assert.Equal("cline-pass/kimi-k3", pass.Today.ModelBreakdown!.Models[0].Model);
                Assert.Null(payAsYouGo.Last90Days);
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Fact]
        public void ZaiModelUsage_SubtractsCachedPromptAndCountsReasoningOnce()
        {
            var directory = CreateTemporaryDirectory();
            try
            {
                var path = Path.Combine(directory, "db.sqlite");
                var timestamp = new DateTimeOffset(2026, 8, 5, 10, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
                using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
                {
                    connection.Open();
                    Execute(connection, """
                        CREATE TABLE model_usage (
                            id TEXT PRIMARY KEY,
                            session_id TEXT,
                            completed_at INTEGER,
                            started_at INTEGER,
                            model_id TEXT,
                            input_tokens INTEGER,
                            output_tokens INTEGER,
                            reasoning_tokens INTEGER,
                            cache_creation_input_tokens INTEGER,
                            cache_read_input_tokens INTEGER,
                            status TEXT
                        );
                        """);
                    using var insert = connection.CreateCommand();
                    insert.CommandText = """
                        INSERT INTO model_usage VALUES
                        ('r1','s1',$time,$time,'GLM-5.2',100,20,5,10,40,'completed');
                        """;
                    insert.Parameters.AddWithValue("$time", timestamp);
                    insert.ExecuteNonQuery();
                }

                var now = new DateTimeOffset(2026, 8, 5, 12, 0, 0, TimeSpan.Zero);
                var history = UsageHistoryService.BuildFromFilesForTesting(ProviderId.Zai, new[] { path }, now);

                Assert.Equal(125UL, history.Today!.Tokens);
                Assert.Equal(50UL, history.Today.UncachedInputTokens);
                Assert.Equal(40UL, history.Today.CachedInputTokens);
                Assert.Equal(10UL, history.Today.CacheCreationTokens);
                Assert.Equal(25UL, history.Today.OutputTokens);
                Assert.Equal(5UL, history.Today.ReasoningTokens);
                Assert.True(history.Today.CostEstimated);
                Assert.Equal("GLM-5.2", history.Today.ModelBreakdown!.Models[0].Model);
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Fact]
        public void CursorDashboardEvents_UseReportedTokenBucketsAndCost()
        {
            var timestamp = new DateTimeOffset(2026, 8, 5, 10, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
            var json = $$"""
                {"totalUsageEventsCount":"2","usageEventsDisplay":[{
                  "timestamp":"{{timestamp}}","model":"composer-2","composerId":"session-1",
                  "chargedCents":"0.40",
                  "tokenUsage":{"inputTokens":"100","outputTokens":20,"cacheWriteTokens":30,"cacheReadTokens":40,"totalCents":"0.25"}
                },{
                  "timestamp":"{{timestamp}}","model":"composer-2","chargedCents":"0.10"
                }]}
                """;

            var events = CursorUsageEventsClient.ParsePageForTesting(json, out var total);
            var history = UsageHistoryService.BuildFromCursorDashboardEvents(
                events, new DateTimeOffset(2026, 8, 5, 12, 0, 0, TimeSpan.Zero));

            Assert.Equal(2, total);
            Assert.Equal(2, events.Count);
            Assert.Equal(190UL, history.Today!.Tokens);
            Assert.Equal(100UL, history.Today.UncachedInputTokens);
            Assert.Equal(30UL, history.Today.CacheCreationTokens);
            Assert.Equal(40UL, history.Today.CachedInputTokens);
            Assert.Equal(20UL, history.Today.OutputTokens);
            Assert.Equal(0.0025, history.Today.EstimatedCostUsd!.Value, 6);
            Assert.False(history.Today.CostEstimated);
            Assert.Equal(1, history.Today.Records);
            Assert.Equal("composer-2", history.Today.ModelBreakdown!.Models[0].Model);
        }

        [Theory]
        [InlineData("grok-4.5")]
        [InlineData("grok-4.6")]
        [InlineData("grok-4.7")]
        [InlineData("composer-2.5")]
        [InlineData("composer-2.5-fast")]
        public void CursorDashboardEvents_OmittedTotalCents_EstimatesFromListPrices(string model)
        {
            var timestamp = new DateTimeOffset(2026, 8, 5, 10, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
            var json = $$"""
                {"totalUsageEventsCount":"1","usageEventsDisplay":[{
                  "timestamp":"{{timestamp}}","model":"{{model}}","composerId":"session-1",
                  "tokenUsage":{"inputTokens":"100000","outputTokens":10000,"cacheReadTokens":50000}
                }]}
                """;

            var events = CursorUsageEventsClient.ParsePageForTesting(json, out _);
            var history = UsageHistoryService.BuildFromCursorDashboardEvents(
                events, new DateTimeOffset(2026, 8, 5, 12, 0, 0, TimeSpan.Zero));

            Assert.Null(events[0].ReportedCostUsd);
            var expected = PricingEngine.EstimateCostUsd(
                model,
                new TokenBreakdown { Input = 100_000, Output = 10_000, CacheRead = 50_000 },
                DateTimeOffset.FromUnixTimeMilliseconds(timestamp));
            Assert.NotNull(expected);
            Assert.True(expected.Value > 0);
            Assert.Equal(expected.Value, history.Today!.EstimatedCostUsd!.Value, 6);
            Assert.True(history.Today.CostEstimated);
            Assert.True(history.Today.EstimateComplete);
        }

        [Theory]
        [InlineData("grok-4.7", "0")]
        [InlineData("composer-2.5-fast", "\"0\"")]
        public void CursorDashboardEvents_ExplicitZeroTotalCents_IsNotOverriddenByListPrices(string model, string totalCentsJson)
        {
            var timestamp = new DateTimeOffset(2026, 8, 5, 10, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
            var json = $$"""
                {"totalUsageEventsCount":"1","usageEventsDisplay":[{
                  "timestamp":"{{timestamp}}","model":"{{model}}","composerId":"session-1",
                  "tokenUsage":{"inputTokens":"100000","outputTokens":10000,"cacheReadTokens":50000,"totalCents":{{totalCentsJson}}}
                }]}
                """;

            var events = CursorUsageEventsClient.ParsePageForTesting(json, out _);
            var history = UsageHistoryService.BuildFromCursorDashboardEvents(
                events, new DateTimeOffset(2026, 8, 5, 12, 0, 0, TimeSpan.Zero));

            Assert.Equal(0.0, events[0].ReportedCostUsd);
            Assert.Equal(0.0, history.Today!.EstimatedCostUsd!.Value, 6);
            Assert.False(history.Today.CostEstimated);
            Assert.True(history.Today.EstimateComplete);
        }

        [Fact]
        public void CursorPagination_RemovesOnlyProvenPageBoundaryOverlap()
        {
            static CursorDashboardUsageEvent Event(string signature) => new(
                DateTimeOffset.UnixEpoch.AddDays(1), "composer-2", new TokenBreakdown { Input = 1 },
                0, 0, null, signature);
            IReadOnlyList<IReadOnlyList<CursorDashboardUsageEvent>> pages =
            [
                new[] { Event("a"), Event("b") },
                new[] { Event("b"), Event("c") },
            ];

            var result = CursorUsageEventsClient.ReconcileBoundaryOverlap(pages, 3);

            Assert.Equal(new[] { "a", "b", "c" }, result.Select(item => item.Signature));
        }

        [Theory]
        [InlineData("MODEL_PLACEHOLDER_M299", 1299UL, "gemini-3.7-flash")]
        [InlineData("MODEL_PLACEHOLDER_M318", 1318UL, "gemini-3.8-flash")]
        [InlineData("MODEL_PLACEHOLDER_M319", 1319UL, "gemini-3.8-flash")]
        [InlineData("MODEL_PLACEHOLDER_M320", 1320UL, "gemini-3.8-flash")]
        [InlineData("MODEL_PLACEHOLDER_M322", 1322UL, "gemini-3.8-flash")]
        public void AntigravityDatabase_ReadsRecordedInputCacheOutputAndReasoning(
            string placeholder,
            ulong modelId,
            string expectedModel)
        {
            var directory = CreateTemporaryDirectory();
            try
            {
                var path = Path.Combine(directory, "session-1.db");
                var timestamp = new DateTimeOffset(2026, 8, 5, 10, 0, 0, TimeSpan.Zero);
                CreateAntigravityDatabase(path, AntigravityGenerationBlob(
                    placeholder, modelId, timestamp,
                    AntigravityUsageBlob(100, 80, 20, 30, 25, 55, "response-1")));

                var history = UsageHistoryService.BuildFromFilesForTesting(
                    ProviderId.Antigravity, new[] { path }, timestamp.AddHours(2));

                Assert.Equal(230UL, history.Today!.Tokens);
                Assert.Equal(100UL, history.Today.UncachedInputTokens);
                Assert.Equal(20UL, history.Today.CacheCreationTokens);
                Assert.Equal(30UL, history.Today.CachedInputTokens);
                Assert.Equal(80UL, history.Today.OutputTokens);
                Assert.Equal(25UL, history.Today.ReasoningTokens);
                Assert.Equal(expectedModel, history.Today.ModelBreakdown!.Models[0].Model);
                Assert.Contains("recorded token", history.Today.ModelBreakdown.SourceNote, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Theory]
        [InlineData("gemini-3.6-flash-tiered", 1196UL, "gemini-3.6-flash")]
        [InlineData("Gemini 3.6 Flash (Medium)", 1072UL, "gemini-3.6-flash")]
        [InlineData("gemini-default", 1187UL, "gemini-3.5-flash")]
        [InlineData("gemini-3-flash-a", 1020UL, "gemini-3.5-flash")]
        [InlineData("claude-sonnet-5-5-medium", 1404UL, "claude-sonnet-5-5")]
        [InlineData("Claude Sonnet 4.6 (Thinking)", 1035UL, "claude-sonnet-4-6")]
        [InlineData("MODEL_PLACEHOLDER_M196", 1196UL, "gemini-3.6-flash")]
        // An id missing from the built-in table still resolves through the recorded name.
        [InlineData("Gemini 3.9 Flash (High)", 1500UL, "gemini-3.9-flash")]
        [InlineData("claude-4.7-opus-thinking", 1501UL, "claude-opus-4-7")]
        public void AntigravityDatabase_MapsModelsToPricingKeys(string recordedName, ulong modelId, string expectedModel)
        {
            var directory = CreateTemporaryDirectory();
            try
            {
                var path = Path.Combine(directory, "session-map.db");
                var timestamp = new DateTimeOffset(2026, 8, 5, 10, 0, 0, TimeSpan.Zero);
                CreateAntigravityDatabase(path, AntigravityGenerationBlob(
                    recordedName, modelId, timestamp,
                    AntigravityUsageBlob(100, 20, 0, 0, 0, 20, "response-map")));

                var history = UsageHistoryService.BuildFromFilesForTesting(
                    ProviderId.Antigravity, new[] { path }, timestamp.AddHours(2));

                Assert.Equal(expectedModel, history.Today!.ModelBreakdown!.Models[0].Model);
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Fact]
        public void AntigravityDatabase_StepsWithOnlyAnIdUseTheNameLearnedFromGenerations()
        {
            var directory = CreateTemporaryDirectory();
            try
            {
                var path = Path.Combine(directory, "session-learn.db");
                var timestamp = new DateTimeOffset(2026, 8, 5, 10, 0, 0, TimeSpan.Zero);
                CreateAntigravityDatabase(path, AntigravityGenerationBlob(
                    "Gemini 3.9 Pro (High)", 1600, timestamp,
                    AntigravityUsageBlob(100, 20, 0, 0, 0, 20, "response-gen")));

                // A step whose usage names only the model id (field 1), as Antigravity writes them.
                var usage = new List<byte>();
                ProtoVarintField(usage, 1, 1600);
                ProtoVarintField(usage, 2, 50);
                ProtoVarintField(usage, 3, 10);
                ProtoBytesField(usage, 11, System.Text.Encoding.UTF8.GetBytes("response-step"));
                var time = new List<byte>();
                ProtoVarintField(time, 1, (ulong)timestamp.ToUnixTimeSeconds());
                var step = new List<byte>();
                ProtoBytesField(step, 1, time.ToArray());
                ProtoBytesField(step, 9, usage.ToArray());
                using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
                {
                    connection.Open();
                    Execute(connection, "CREATE TABLE steps (idx INTEGER PRIMARY KEY, metadata BLOB);");
                    using var command = connection.CreateCommand();
                    command.CommandText = "INSERT INTO steps (idx,metadata) VALUES (0,$data)";
                    command.Parameters.AddWithValue("$data", step.ToArray());
                    command.ExecuteNonQuery();
                }

                var history = UsageHistoryService.BuildFromFilesForTesting(
                    ProviderId.Antigravity, new[] { path }, timestamp.AddHours(2));

                var model = Assert.Single(history.Today!.ModelBreakdown!.Models);
                Assert.Equal("gemini-3.9-pro", model.Model);
                Assert.Equal(180UL, history.Today.Tokens);
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Fact]
        public void AntigravityDatabase_DoesNotGuessUnknownPlaceholderModel()
        {
            var directory = CreateTemporaryDirectory();
            try
            {
                var path = Path.Combine(directory, "session-2.db");
                var timestamp = new DateTimeOffset(2026, 8, 5, 10, 0, 0, TimeSpan.Zero);
                CreateAntigravityDatabase(path, AntigravityGenerationBlob(
                    "MODEL_PLACEHOLDER_M777", 1777, timestamp,
                    AntigravityUsageBlob(100, 20, 0, 0, 0, 20, "response-2")));

                var history = UsageHistoryService.BuildFromFilesForTesting(
                    ProviderId.Antigravity, new[] { path }, timestamp.AddHours(2));

                Assert.Equal("model_placeholder_m777", history.Today!.ModelBreakdown!.Models[0].Model);
                Assert.Null(history.Today.EstimatedCostUsd);
                Assert.False(history.Today.EstimateComplete);
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Fact]
        public void AntigravityDatabase_ReadsLegacySystemPromptAndReasoningCounters()
        {
            var directory = CreateTemporaryDirectory();
            try
            {
                var path = Path.Combine(directory, "legacy.db");
                var timestamp = new DateTimeOffset(2026, 8, 5, 10, 0, 0, TimeSpan.Zero);
                var usage = AntigravityLegacyUsageBlob(80, 20, 30, 40, 10, "legacy-response");
                CreateAntigravityDatabase(path, AntigravityGenerationBlob(
                    "gemini-3.7-flash", 0, timestamp, usage));

                var history = UsageHistoryService.BuildFromFilesForTesting(
                    ProviderId.Antigravity, new[] { path }, timestamp.AddHours(2));

                Assert.Equal(180UL, history.Today!.Tokens);
                Assert.Equal(100UL, history.Today.UncachedInputTokens);
                Assert.Equal(30UL, history.Today.CachedInputTokens);
                Assert.Equal(50UL, history.Today.OutputTokens);
                Assert.Equal(10UL, history.Today.ReasoningTokens);
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Fact]
        public void AntigravityDatabase_OverRowLimit_CapsRowsWithoutThrowing()
        {
            var directory = CreateTemporaryDirectory();
            try
            {
                var path = Path.Combine(directory, "capped.db");
                var timestamp = new DateTimeOffset(2026, 4, 15, 10, 0, 0, TimeSpan.Zero);
                using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
                {
                    connection.Open();
                    Execute(connection, "CREATE TABLE gen_metadata (idx INTEGER PRIMARY KEY, data BLOB, size INTEGER NOT NULL DEFAULT 0);");
                    using var tx = connection.BeginTransaction();
                    using var command = connection.CreateCommand();
                    command.Transaction = tx;
                    command.CommandText = "INSERT INTO gen_metadata (idx,data,size) VALUES ($idx,$data,$size)";
                    var idxParam = command.Parameters.Add("$idx", SqliteType.Integer);
                    var dataParam = command.Parameters.Add("$data", SqliteType.Blob);
                    var sizeParam = command.Parameters.Add("$size", SqliteType.Integer);
                    for (int i = 0; i < 15; i++)
                    {
                        var usage = AntigravityUsageBlob(10, 5, 0, 0, 0, 5, $"resp-{i}");
                        var blob = AntigravityGenerationBlob("gemini-3.7-flash", 0, timestamp, usage);
                        idxParam.Value = i;
                        dataParam.Value = blob;
                        sizeParam.Value = blob.Length;
                        command.ExecuteNonQuery();
                    }
                    tx.Commit();
                }

                var items = AntigravityUsageDatabaseReader.Read(path, maxRowsPerTable: 10);

                Assert.Equal(10, items.Count);
                Assert.True(AntigravityUsageDatabaseReader.MaxRowsPerTable >= 100_000);
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Fact]
        public void AntigravityDatabase_OverTenThousandSteps_ReadsSuccessfullyWithDefaultLimit()
        {
            var directory = CreateTemporaryDirectory();
            try
            {
                var path = Path.Combine(directory, "long-session.db");
                var timestamp = new DateTimeOffset(2026, 4, 15, 10, 0, 0, TimeSpan.Zero);
                using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
                {
                    connection.Open();
                    Execute(connection, "CREATE TABLE steps (idx INTEGER PRIMARY KEY, metadata BLOB);");
                    Execute(connection, "CREATE TABLE gen_metadata (idx INTEGER PRIMARY KEY, data BLOB, size INTEGER NOT NULL DEFAULT 0);");
                    using var tx = connection.BeginTransaction();
                    using (var stepCmd = connection.CreateCommand())
                    {
                        stepCmd.Transaction = tx;
                        stepCmd.CommandText = "INSERT INTO steps (idx,metadata) VALUES ($idx,$meta)";
                        var idxParam = stepCmd.Parameters.Add("$idx", SqliteType.Integer);
                        var metaParam = stepCmd.Parameters.Add("$meta", SqliteType.Blob);
                        var emptyBlob = Array.Empty<byte>();
                        for (int i = 0; i < 10_050; i++)
                        {
                            idxParam.Value = i;
                            metaParam.Value = emptyBlob;
                            stepCmd.ExecuteNonQuery();
                        }
                    }
                    var usage = AntigravityUsageBlob(120, 40, 0, 0, 0, 40, "resp-long");
                    var genBlob = AntigravityGenerationBlob("gemini-3.7-flash", 0, timestamp, usage);
                    using (var genCmd = connection.CreateCommand())
                    {
                        genCmd.Transaction = tx;
                        genCmd.CommandText = "INSERT INTO gen_metadata (idx,data,size) VALUES (0,$data,$size)";
                        genCmd.Parameters.AddWithValue("$data", genBlob);
                        genCmd.Parameters.AddWithValue("$size", genBlob.Length);
                        genCmd.ExecuteNonQuery();
                    }
                    tx.Commit();
                }

                var items = AntigravityUsageDatabaseReader.Read(path);

                var single = Assert.Single(items);
                Assert.Equal(160UL, single.Tokens.TotalTokens);
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        private static void CreateAntigravityDatabase(string path, byte[] generationBlob)
        {
            using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
            connection.Open();
            Execute(connection, "CREATE TABLE gen_metadata (idx INTEGER PRIMARY KEY, data BLOB, size INTEGER NOT NULL DEFAULT 0);");
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO gen_metadata (idx,data,size) VALUES (0,$data,$size)";
            command.Parameters.AddWithValue("$data", generationBlob);
            command.Parameters.AddWithValue("$size", generationBlob.Length);
            command.ExecuteNonQuery();
        }

        private static byte[] AntigravityGenerationBlob(
            string model,
            ulong modelId,
            DateTimeOffset timestamp,
            byte[] usage)
        {
            var chat = new List<byte>();
            ProtoVarintField(chat, 3, modelId);
            ProtoBytesField(chat, 4, usage);
            var time = new List<byte>();
            ProtoVarintField(time, 1, (ulong)timestamp.ToUnixTimeSeconds());
            ProtoVarintField(time, 2, 0);
            var generationInfo = new List<byte>();
            ProtoBytesField(generationInfo, 4, time.ToArray());
            ProtoBytesField(chat, 9, generationInfo.ToArray());
            ProtoBytesField(chat, 19, System.Text.Encoding.UTF8.GetBytes(model));
            var root = new List<byte>();
            ProtoBytesField(root, 1, chat.ToArray());
            return root.ToArray();
        }

        private static byte[] AntigravityUsageBlob(
            ulong input,
            ulong totalOutput,
            ulong cacheWrite,
            ulong cacheRead,
            ulong reasoning,
            ulong visibleOutput,
            string responseId)
        {
            var result = new List<byte>();
            ProtoVarintField(result, 2, input);
            ProtoVarintField(result, 3, totalOutput);
            ProtoVarintField(result, 4, cacheWrite);
            ProtoVarintField(result, 5, cacheRead);
            ProtoVarintField(result, 9, reasoning);
            ProtoVarintField(result, 10, visibleOutput);
            ProtoBytesField(result, 11, System.Text.Encoding.UTF8.GetBytes(responseId));
            return result.ToArray();
        }

        private static byte[] AntigravityLegacyUsageBlob(
            ulong systemPrompt,
            ulong newInput,
            ulong cacheRead,
            ulong output,
            ulong reasoning,
            string responseId)
        {
            var result = new List<byte>();
            ProtoVarintField(result, 1, systemPrompt);
            ProtoVarintField(result, 2, newInput);
            ProtoVarintField(result, 5, cacheRead);
            ProtoVarintField(result, 9, output);
            ProtoVarintField(result, 10, reasoning);
            ProtoBytesField(result, 11, System.Text.Encoding.UTF8.GetBytes(responseId));
            return result.ToArray();
        }

        private static void ProtoVarintField(List<byte> output, ulong number, ulong value)
        {
            ProtoVarint(output, number << 3);
            ProtoVarint(output, value);
        }

        private static void ProtoBytesField(List<byte> output, ulong number, byte[] value)
        {
            ProtoVarint(output, (number << 3) | 2);
            ProtoVarint(output, (ulong)value.Length);
            output.AddRange(value);
        }

        private static void ProtoVarint(List<byte> output, ulong value)
        {
            while (value >= 0x80)
            {
                output.Add((byte)((value & 0x7f) | 0x80));
                value >>= 7;
            }
            output.Add((byte)value);
        }

        [Fact]
        public void CodexArchivedZstdTranscript_IsParsedAlongsideJsonl()
        {
            var directory = CreateTemporaryDirectory();
            try
            {
                var plain = Path.Combine(directory, "active.jsonl");
                File.WriteAllText(plain, string.Join(Environment.NewLine, new[]
                {
                    "{\"timestamp\":\"2026-08-05T10:00:00Z\",\"type\":\"turn_context\",\"payload\":{\"model\":\"gpt-4o\"}}",
                    "{\"timestamp\":\"2026-08-05T10:01:00Z\",\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\",\"info\":{\"last_token_usage\":{\"input_tokens\":100,\"output_tokens\":20,\"total_tokens\":120}}}}",
                }));
                var archived = Path.Combine(directory, "archived.jsonl.zst");
                WriteZstdFile(archived, string.Join("\n", new[]
                {
                    "{\"timestamp\":\"2026-08-05T11:00:00Z\",\"type\":\"turn_context\",\"payload\":{\"model\":\"gpt-5\"}}",
                    "{\"timestamp\":\"2026-08-05T11:01:00Z\",\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\",\"info\":{\"last_token_usage\":{\"input_tokens\":200,\"output_tokens\":50,\"total_tokens\":250}}}}",
                }));

                var now = new DateTimeOffset(2026, 8, 5, 12, 0, 0, TimeSpan.Zero);
                var history = UsageHistoryService.BuildFromFilesForTesting(ProviderId.Codex, new[] { plain, archived }, now);

                Assert.NotNull(history.Today);
                Assert.Equal(370UL, history.Today!.Tokens);
                Assert.Equal(2, history.Today.ModelBreakdown!.Models.Count);
                Assert.Equal(120UL, history.Today.ModelBreakdown.Models.Single(m => m.Model == "gpt-4o").TotalTokens);
                Assert.Equal(250UL, history.Today.ModelBreakdown.Models.Single(m => m.Model == "gpt-5").TotalTokens);
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Fact]
        public void CodexArchivedZstdTranscript_CorruptedAndTruncatedFiles_AreSkippedGracefully()
        {
            var directory = CreateTemporaryDirectory();
            try
            {
                var corrupt = Path.Combine(directory, "corrupt.jsonl.zst");
                File.WriteAllBytes(corrupt, new byte[] { 0x00, 0x01, 0x02, 0xDE, 0xAD, 0xBE, 0xEF });

                var validBytes = CompressZstd(string.Join("\n", new[]
                {
                    "{\"timestamp\":\"2026-08-05T10:00:00Z\",\"type\":\"turn_context\",\"payload\":{\"model\":\"gpt-5\"}}",
                    "{\"timestamp\":\"2026-08-05T10:01:00Z\",\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\",\"info\":{\"last_token_usage\":{\"input_tokens\":500,\"output_tokens\":100,\"total_tokens\":600}}}}",
                }));
                var truncated = Path.Combine(directory, "truncated.jsonl.zst");
                File.WriteAllBytes(truncated, validBytes[..(validBytes.Length / 2)]);

                var valid = Path.Combine(directory, "valid.jsonl.zst");
                File.WriteAllBytes(valid, validBytes);

                var now = new DateTimeOffset(2026, 8, 5, 12, 0, 0, TimeSpan.Zero);
                var history = UsageHistoryService.BuildFromFilesForTesting(
                    ProviderId.Codex,
                    new[] { corrupt, truncated, valid },
                    now);

                Assert.NotNull(history.Today);
                Assert.Equal(600UL, history.Today!.Tokens);
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Fact]
        public void CodexZstdTranscript_OpenCodeGoModels_AreRoutedToOpenCodeGo()
        {
            var directory = CreateTemporaryDirectory();
            try
            {
                var archived = Path.Combine(directory, "mixed.jsonl.zst");
                WriteZstdFile(archived, string.Join("\n", new[]
                {
                    "{\"timestamp\":\"2026-08-05T10:00:00Z\",\"type\":\"turn_context\",\"payload\":{\"model\":\"gpt-5\"}}",
                    "{\"timestamp\":\"2026-08-05T10:01:00Z\",\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\",\"info\":{\"last_token_usage\":{\"input_tokens\":100,\"output_tokens\":30,\"total_tokens\":130}}}}",
                    "{\"timestamp\":\"2026-08-05T10:02:00Z\",\"type\":\"turn_context\",\"payload\":{\"model\":\"opencode-go/kimi-k2.7-code\"}}",
                    "{\"timestamp\":\"2026-08-05T10:03:00Z\",\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\",\"info\":{\"last_token_usage\":{\"input_tokens\":200,\"output_tokens\":50,\"total_tokens\":250}}}}",
                }));

                var now = new DateTimeOffset(2026, 8, 5, 12, 0, 0, TimeSpan.Zero);
                var codex = UsageHistoryService.BuildFromFilesForTesting(ProviderId.Codex, new[] { archived }, now);
                var go = UsageHistoryService.BuildFromFilesForTesting(ProviderId.OpenCodeGo, new[] { archived }, now);

                var codexModel = Assert.Single(codex.Today!.ModelBreakdown!.Models);
                Assert.Equal("gpt-5", codexModel.Model);
                Assert.Equal(130UL, codexModel.TotalTokens);

                var goModel = Assert.Single(go.Today!.ModelBreakdown!.Models);
                Assert.Equal("kimi-k2.7-code", goModel.Model);
                Assert.Equal(250UL, goModel.TotalTokens);
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Fact]
        public void CodexDiscovery_FindsArchivedJsonlZstFilesUnderCodexHome()
        {
            var codexHome = CreateTemporaryDirectory();
            var originalCodexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
            var originalDiscovery = UsageHistoryService.DiscoverFilesOverrideForTesting;
            try
            {
                var sessionsDir = Path.Combine(codexHome, "sessions");
                var archivedDir = Path.Combine(codexHome, "archived_sessions");
                Directory.CreateDirectory(sessionsDir);
                Directory.CreateDirectory(archivedDir);

                var todayIso = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
                File.WriteAllText(Path.Combine(sessionsDir, "active.jsonl"), string.Join("\n", new[]
                {
                    "{\"timestamp\":\"" + todayIso + "\",\"type\":\"turn_context\",\"payload\":{\"model\":\"gpt-5\"}}",
                    "{\"timestamp\":\"" + todayIso + "\",\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\",\"info\":{\"last_token_usage\":{\"input_tokens\":100,\"output_tokens\":10,\"total_tokens\":110}}}}",
                }));
                WriteZstdFile(Path.Combine(archivedDir, "old.jsonl.zst"), string.Join("\n", new[]
                {
                    "{\"timestamp\":\"" + todayIso + "\",\"type\":\"turn_context\",\"payload\":{\"model\":\"gpt-5\"}}",
                    "{\"timestamp\":\"" + todayIso + "\",\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\",\"info\":{\"last_token_usage\":{\"input_tokens\":200,\"output_tokens\":20,\"total_tokens\":220}}}}",
                }));
                // Sibling compressed copy of active.jsonl must be skipped so events are not double-counted.
                WriteZstdFile(Path.Combine(sessionsDir, "active.jsonl.zst"), string.Join("\n", new[]
                {
                    "{\"timestamp\":\"" + todayIso + "\",\"type\":\"turn_context\",\"payload\":{\"model\":\"gpt-5\"}}",
                    "{\"timestamp\":\"" + todayIso + "\",\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\",\"info\":{\"last_token_usage\":{\"input_tokens\":100,\"output_tokens\":10,\"total_tokens\":110}}}}",
                }));
                File.WriteAllBytes(Path.Combine(archivedDir, "broken.jsonl.zst"), new byte[] { 0xFF, 0xFE, 0xFD });

                UsageHistoryService.DiscoverFilesOverrideForTesting = null;
                Environment.SetEnvironmentVariable("CODEX_HOME", codexHome);

                var loaded = UsageHistoryService.TryLoad(ProviderId.Codex, out var history);

                Assert.True(loaded);
                Assert.NotNull(history.Today);
                Assert.Equal(330UL, history.Today!.Tokens);
            }
            finally
            {
                Environment.SetEnvironmentVariable("CODEX_HOME", originalCodexHome);
                UsageHistoryService.DiscoverFilesOverrideForTesting = originalDiscovery;
                Directory.Delete(codexHome, recursive: true);
            }
        }

        private static void WriteZstdFile(string path, string content)
            => File.WriteAllBytes(path, CompressZstd(content));

        private static byte[] CompressZstd(string content)
        {
            using var compressor = new Compressor();
            return compressor.Wrap(Encoding.UTF8.GetBytes(content)).ToArray();
        }

        private static string CreateTemporaryDirectory()
        {
            var path = Path.Combine(Path.GetTempPath(), $"taskbarquota-history-{Guid.NewGuid():N}");
            Directory.CreateDirectory(path);
            return path;
        }

        private static void Execute(SqliteConnection connection, string sql)
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        private static void InsertOpenCodeMessage(
            SqliteConnection connection,
            string id,
            string sessionId,
            long timestamp,
            string provider,
            string model,
            ulong input,
            ulong output,
            ulong reasoning,
            ulong cacheRead,
            ulong cacheWrite,
            double cost)
        {
            var data = $$"""
                {
                  "role":"assistant",
                  "providerID":"{{provider}}",
                  "modelID":"{{model}}",
                  "time":{"created":{{timestamp}},"completed":{{timestamp}}},
                  "tokens":{"input":{{input}},"output":{{output}},"reasoning":{{reasoning}},"cache":{"read":{{cacheRead}},"write":{{cacheWrite}}},"total":{{input + output + reasoning + cacheRead + cacheWrite}}},
                  "cost":{{cost.ToString(System.Globalization.CultureInfo.InvariantCulture)}}
                }
                """;
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO message VALUES ($id,$session,$time,$data);";
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$session", sessionId);
            command.Parameters.AddWithValue("$time", timestamp);
            command.Parameters.AddWithValue("$data", data);
            command.ExecuteNonQuery();
        }
    }
}

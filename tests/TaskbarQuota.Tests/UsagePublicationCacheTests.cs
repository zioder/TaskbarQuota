using System.Threading;
using TaskbarQuota.Usage;
using Xunit;

namespace TaskbarQuota.Tests;

public class UsagePublicationCacheTests
{
    [Fact]
    public void IdenticalSnapshotsAreSuppressedUntilForce()
    {
        var cache = new UsagePublicationCache();
        var result = UsageResult.Failure(ProviderId.Codex, "test");

        Assert.True(cache.ShouldPublish(result, force: false));
        cache.RecordPublished(result);
        Assert.False(cache.ShouldPublish(result, force: false));
        Assert.True(cache.ShouldPublish(result, force: true));
    }

    [Fact]
    public void LocalHistoryChangeTriggersRepublish()
    {
        var cache = new UsagePublicationCache();
        var provider = new StubProvider();
        var usageA = new UsageSnapshot(new RateWindow(0))
        {
            UsageHistory = new UsageHistory
            {
                Daily = [new DailyUsage("2026-01-01", 100)],
            },
        };
        var usageB = new UsageSnapshot(new RateWindow(0))
        {
            UsageHistory = new UsageHistory
            {
                Daily = [new DailyUsage("2026-01-01", 200)],
            },
        };
        var first = UsageResult.Success(ProviderId.Codex, provider, new ProviderFetchResult(usageA, "local"));
        var second = UsageResult.Success(ProviderId.Codex, provider, new ProviderFetchResult(usageB, "local"));

        Assert.True(cache.ShouldPublish(first, force: false));
        cache.RecordPublished(first);
        Assert.True(cache.ShouldPublish(second, force: false));
    }

    [Fact]
    public void ExpiredCachedResetCreditTriggersRepublishWithoutNewQuotaObservation()
    {
        var now = DateTimeOffset.UtcNow;
        var usage = new UsageSnapshot(new RateWindow(34))
        {
            ResetCredits = new ResetCreditsSnapshot(1,
                [new("available", now.AddDays(-1), now.AddSeconds(-1))], now.AddMinutes(-1)),
        };
        var original = UsageResult.Success(ProviderId.Codex, new StubProvider(),
            new ProviderFetchResult(usage, "test", now));
        var cache = new UsagePublicationCache();
        cache.RecordPublished(original);

        var updated = original.AsMemoryCache();
        Assert.Equal(0, updated.Fetch!.Usage.ResetCredits!.AvailableCount);
        Assert.True(cache.ShouldPublish(updated, force: false));
        cache.RecordPublished(updated);
        Assert.False(cache.ShouldPublish(updated, force: false));
    }

    [Fact]
    public void ChangedStaleReasonTriggersRepublish()
    {
        var observedAt = DateTimeOffset.Now;
        var live = UsageResult.Success(ProviderId.Codex, new StubProvider(),
            new ProviderFetchResult(new UsageSnapshot(new RateWindow(34)), "test"));
        var first = live.AsFailureFallback(2, observedAt, "Rate limited. Retrying at 13:52.", rateLimited: true);
        var second = live.AsFailureFallback(2, observedAt, "Rate limited. Retrying at 14:22.", rateLimited: true);
        var cache = new UsagePublicationCache();
        cache.RecordPublished(first);

        Assert.False(cache.ShouldPublish(first, force: false));
        Assert.True(cache.ShouldPublish(second, force: false));
    }

    private sealed class StubProvider : IUsageProvider
    {
        public ProviderId Id => ProviderId.Codex;
        public string DisplayName => "Codex";
        public string SessionLabel => "Session";
        public string WeeklyLabel => "Weekly";
        public BillingKind Billing => BillingKind.Subscription;

        public Task<ProviderFetchResult> FetchUsageAsync(CancellationToken ct = default)
            => throw new NotSupportedException();
    }
}

using TaskbarQuota.Services;
using TaskbarQuota.Usage;

namespace TaskbarQuota.Tests;

[Collection(WidgetRowSettingsCollection.Name)]
public class QuotaAlertServiceTests
{
    [Fact]
    public void ReplenishmentWorksWhenThresholdAlertsAreDisabled()
    {
        using var stateDirectory = new TemporaryDirectory();
        var notifier = new FakeNotifier();
        var settings = Settings(replenishmentEnabled: true);
        var service = new QuotaAlertService(
            notifier,
            clock: Now,
            settingsProvider: () => settings,
            crossSessionTracker: CrossSessionTracker(stateDirectory),
            state: new QuotaAlertState());

        service.OnStateChanged(Result(1, usedPercent: 88));
        service.OnStateChanged(Result(2, usedPercent: 4));

        var notification = Assert.Single(notifier.Notifications);
        Assert.Equal("Codex session quota increased", notification.Title);
        Assert.Equal("Available quota increased from 12% to 96%.", notification.Body);
    }

    [Fact]
    public void DisabledReplenishmentDoesNotNotifyOrRetainBaseline()
    {
        using var stateDirectory = new TemporaryDirectory();
        var notifier = new FakeNotifier();
        var settings = Settings(replenishmentEnabled: false);
        var service = new QuotaAlertService(
            notifier,
            clock: Now,
            settingsProvider: () => settings,
            crossSessionTracker: CrossSessionTracker(stateDirectory),
            state: new QuotaAlertState());

        service.OnStateChanged(Result(1, usedPercent: 88));
        settings = Settings(replenishmentEnabled: true);
        service.OnStateChanged(Result(2, usedPercent: 4));

        Assert.Empty(notifier.Notifications);
    }

    [Fact]
    public void DisablingAndReenablingReplenishmentRequiresANewBaseline()
    {
        using var stateDirectory = new TemporaryDirectory();
        var notifier = new FakeNotifier();
        var settings = Settings(replenishmentEnabled: true);
        var service = new QuotaAlertService(
            notifier,
            clock: Now,
            settingsProvider: () => settings,
            crossSessionTracker: CrossSessionTracker(stateDirectory),
            state: new QuotaAlertState());

        service.OnStateChanged(Result(1, usedPercent: 88));
        settings = Settings(replenishmentEnabled: false);
        service.OnSettingsChanged(null, EventArgs.Empty);
        settings = Settings(replenishmentEnabled: true);
        service.OnSettingsChanged(null, EventArgs.Empty);
        service.OnStateChanged(Result(2, usedPercent: 4));

        Assert.Empty(notifier.Notifications);
    }

    [Fact]
    public void CrossSessionIncreaseIsDeliveredOnFirstLiveReading()
    {
        using var stateDirectory = new TemporaryDirectory();
        var statePath = Path.Combine(stateDirectory.Path, QuotaReplenishmentStateStore.FileName);
        var previousSession = new QuotaReplenishmentCrossSessionTracker(
            new QuotaReplenishmentStateStore(statePath));
        _ = previousSession.Observe(
            Result(1, usedPercent: 88, email: "same@example.test", observedAt: Now().AddHours(-1)),
            Now().AddHours(-1));

        var notifier = new FakeNotifier();
        var settings = Settings(replenishmentEnabled: true, crossSessionEnabled: true);
        var service = new QuotaAlertService(
            notifier,
            clock: Now,
            settingsProvider: () => settings,
            crossSessionTracker: new QuotaReplenishmentCrossSessionTracker(
                new QuotaReplenishmentStateStore(statePath)),
            state: new QuotaAlertState());

        service.OnStateChanged(Result(1, usedPercent: 0, email: "same@example.test"));

        var notification = Assert.Single(notifier.Notifications);
        Assert.Equal("Codex session quota replenished", notification.Title);
        Assert.Equal("Available quota is now 100%.", notification.Body);
    }

    [Fact]
    public void MutedProviderSuppressesThresholdCurrentSessionAndCrossSessionNotifications()
    {
        using var stateDirectory = new TemporaryDirectory();
        var statePath = Path.Combine(stateDirectory.Path, QuotaReplenishmentStateStore.FileName);
        var previousSession = new QuotaReplenishmentCrossSessionTracker(
            new QuotaReplenishmentStateStore(statePath));
        _ = previousSession.Observe(
            Result(1, usedPercent: 88, email: "same@example.test", observedAt: Now().AddHours(-1)),
            Now().AddHours(-1));

        var notifier = new FakeNotifier();
        var settings = Settings(
            enabled: true,
            replenishmentEnabled: true,
            crossSessionEnabled: true,
            mutedProviders: ["cOpIlOt", "CODEX"]);
        var service = new QuotaAlertService(
            notifier,
            clock: Now,
            settingsProvider: () => settings,
            crossSessionTracker: new QuotaReplenishmentCrossSessionTracker(
                new QuotaReplenishmentStateStore(statePath)),
            state: new QuotaAlertState());

        service.OnStateChanged(Result(2, usedPercent: 0, email: "same@example.test"));
        service.OnStateChanged(Result(3, usedPercent: 91, email: "same@example.test"));

        Assert.Empty(notifier.Notifications);
    }

    [Fact]
    public void NonLiveObservationDoesNotTriggerThresholdNotification()
    {
        using var stateDirectory = new TemporaryDirectory();
        var notifier = new FakeNotifier();
        var settings = Settings(enabled: true, replenishmentEnabled: false);
        var service = new QuotaAlertService(
            notifier,
            clock: Now,
            settingsProvider: () => settings,
            crossSessionTracker: CrossSessionTracker(stateDirectory),
            state: new QuotaAlertState());

        service.OnStateChanged(Result(1, usedPercent: 91).AsStale());

        Assert.Empty(notifier.Notifications);
    }

    [Fact]
    public void NotIncludedWindowsDoNotTriggerReplenishmentNotification()
    {
        using var stateDirectory = new TemporaryDirectory();
        var notifier = new FakeNotifier();
        var settings = Settings(replenishmentEnabled: true);
        var service = new QuotaAlertService(
            notifier,
            clock: Now,
            settingsProvider: () => settings,
            crossSessionTracker: CrossSessionTracker(stateDirectory),
            state: new QuotaAlertState());

        service.OnStateChanged(Result(1, usedPercent: 88, included: false));
        service.OnStateChanged(Result(2, usedPercent: 0, included: false));

        Assert.Empty(notifier.Notifications);
    }

    [Fact]
    public void DisablingCrossSessionComparisonClearsItsPersistedState()
    {
        using var stateDirectory = new TemporaryDirectory();
        var statePath = Path.Combine(stateDirectory.Path, QuotaReplenishmentStateStore.FileName);
        var crossSessionTracker = new QuotaReplenishmentCrossSessionTracker(
            new QuotaReplenishmentStateStore(statePath));
        _ = crossSessionTracker.Observe(
            Result(1, usedPercent: 88, email: "same@example.test"),
            Now());
        Assert.True(File.Exists(statePath));

        var notifier = new FakeNotifier();
        var settings = Settings(replenishmentEnabled: true, crossSessionEnabled: true);
        var service = new QuotaAlertService(
            notifier,
            clock: Now,
            settingsProvider: () => settings,
            crossSessionTracker: crossSessionTracker,
            state: new QuotaAlertState());

        settings = Settings(replenishmentEnabled: true, crossSessionEnabled: false);
        service.OnSettingsChanged(null, EventArgs.Empty);

        Assert.False(File.Exists(statePath));
    }

    private static QuotaAlertSettings Settings(
        bool replenishmentEnabled,
        bool crossSessionEnabled = false,
        IReadOnlyList<string>? mutedProviders = null,
        bool enabled = false) => new()
    {
        Enabled = enabled,
        ReplenishmentEnabled = replenishmentEnabled,
        CrossSessionReplenishmentEnabled = crossSessionEnabled,
        WarningThreshold = 75,
        CriticalThreshold = 90,
        CooldownMinutes = 30,
        MutedProviders = mutedProviders ?? Array.Empty<string>(),
    };

    private static UsageResult Result(
        long sequence,
        double usedPercent,
        string? email = null,
        DateTimeOffset? observedAt = null,
        bool included = true)
    {
        var provider = new TestProvider();
        var usage = new UsageSnapshot(new RateWindow(usedPercent, windowMinutes: 300) { IsIncluded = included })
        {
            Email = email,
        };
        return UsageResult.Success(provider.Id, provider, new ProviderFetchResult(usage, "test"))
            .AsLiveObservation(sequence, observedAt ?? Now());
    }

    private static DateTimeOffset Now()
        => new(2026, 7, 28, 12, 0, 0, TimeSpan.Zero);

    private static QuotaReplenishmentCrossSessionTracker CrossSessionTracker(
        TemporaryDirectory directory)
        => new(new QuotaReplenishmentStateStore(
            Path.Combine(directory.Path, QuotaReplenishmentStateStore.FileName)));

    private sealed class FakeNotifier : IQuotaAlertNotifier
    {
        public List<QuotaAlertNotification> Notifications { get; } = new();

        public void Register()
        {
        }

        public bool Show(QuotaAlertNotification notification)
        {
            Notifications.Add(notification);
            return true;
        }
    }

    private sealed class TestProvider : IUsageProvider
    {
        public ProviderId Id => ProviderId.Codex;
        public string DisplayName => "Codex";
        public string SessionLabel => "Session";
        public string WeeklyLabel => "Weekly";
        public BillingKind Billing => BillingKind.Subscription;

        public Task<ProviderFetchResult> FetchUsageAsync(CancellationToken ct = default)
            => throw new NotSupportedException();
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                $"taskbarquota-alert-service-{Guid.NewGuid():N}");
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
    }
}

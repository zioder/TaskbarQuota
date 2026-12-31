using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using TaskbarQuota.Localization;
using TaskbarQuota.Usage;

namespace TaskbarQuota.ViewModels
{
    public sealed partial class DashboardViewModel : ObservableObject, IDisposable
    {
        private readonly DispatcherQueue _dispatcher;
        private IReadOnlyList<UsageResult> _lastResults = Array.Empty<UsageResult>();
        private ProviderId? _lastActive;
        private ProviderId? _lastTopProvider;
        private volatile CancellationTokenSource? _loadCts;
        private readonly Dictionary<ProviderId, string> _cardSignatures = new();
        private readonly DashboardProviderSelection _providerSelection = new();
        private string? _widgetCardSignature;
        private Dictionary<ProviderId, UsageHistory> _lastHistoryOverrideRefs = new();
        private DateTime _lastHistoryOverrideDay;

        public ObservableCollection<ProviderCardViewModel> Cards { get; } = new();
        public ObservableCollection<ProviderCardViewModel> AvailableCards { get; } = new();
        public TotalSpendViewModel TotalSpend { get; } = new();

        [ObservableProperty] public partial ProviderCardViewModel? SelectedCard { get; set; }
        [ObservableProperty] public partial double DetailContentWidth { get; private set; }
        [ObservableProperty] public partial double DetailContentHeight { get; private set; }
        [ObservableProperty] public partial Visibility AvailableCardsVisibility { get; private set; }
        [ObservableProperty] public partial Visibility OnboardingVisibility { get; private set; }

        /// <summary>Raised when the first card changes so the view can scroll back to the top.</summary>
        public event Action? ScrollToTopRequested;
        public event Action<ProviderCardViewModel?>? SelectedCardChanged;
        public event Action<double>? DetailContentWidthChanged;
        public event Action<double>? DetailContentHeightChanged;

        [ObservableProperty] public partial bool IsRefreshing { get; set; }
        [ObservableProperty] public partial string StatusText { get; set; }

        public DashboardViewModel(DispatcherQueue dispatcher)
        {
            _dispatcher = dispatcher;
            StatusText = "";
            OnboardingVisibility = OnboardingStateService.IsDismissed()
                ? Visibility.Collapsed
                : Visibility.Visible;
            WidgetSettingsService.PercentageModeChanged += OnPercentageModeChanged;
            WidgetSettingsService.UsageBarColorModeChanged += OnPercentageModeChanged;
            WidgetSettingsService.Changed += OnWidgetSettingsChanged;
            WidgetSettingsService.DashboardCompositionChanged += OnDashboardCompositionChanged;
            LocalizationService.LanguageChanged += OnLanguageChanged;
            UsageCoordinator.Instance.StateChanged += OnCoordinatorStateChanged;
            UsageCoordinator.Instance.ActiveProviderChanged += OnActiveProviderChanged;
        }

        partial void OnSelectedCardChanged(ProviderCardViewModel? value)
        {
            UpdateDetailContentMetrics(value);
            SelectedCardChanged?.Invoke(value);
        }

        partial void OnDetailContentWidthChanged(double value)
            => DetailContentWidthChanged?.Invoke(value);

        partial void OnDetailContentHeightChanged(double value)
            => DetailContentHeightChanged?.Invoke(value);

        public void ReportMeasuredDetailHeight(double height)
        {
            // The tray flyout intentionally keeps a stable height. Let the inner dashboard scroll
            // instead of resizing the native popup, which makes provider switching feel laggy.
        }

        public void SelectProvider(ProviderId id)
        {
            _providerSelection.ClearWidgetProvider();
            foreach (var card in Cards)
            {
                if (card.ProviderId != id)
                    continue;

                if (!ReferenceEquals(SelectedCard, card))
                    SelectedCard = card;
                return;
            }

            foreach (var card in AvailableCards)
            {
                if (card.ProviderId != id)
                    continue;

                // An explicitly-disabled provider must never be re-enabled by selection —
                // only the Settings toggle opts back in.
                if (!ProviderDiscoveryService.IsExplicitlyDisabled(id))
                    EnableAvailableProvider(id);
                return;
            }
        }

        /// <summary>
        /// Opens the provider represented by a widget tile, even before the dashboard has loaded.
        /// A widget-only provider gets a transient detail card without enabling its dashboard entry.
        /// </summary>
        public void SelectWidgetProvider(ProviderId id)
        {
            if (!_providerSelection.SelectWidgetProvider(id, CanSelectWidgetProvider))
                return;

            RestoreSelectedCard(SelectedCard?.ProviderId);
        }

        private static bool CanSelectWidgetProvider(ProviderId id)
            => !ProviderDiscoveryService.IsExplicitlyDisabled(id)
                && WidgetSettingsService.IsProviderVisible(id)
                && UsageCoordinator.Instance.Service.Get(id) is not null;

        public void EnableAvailableProvider(ProviderId id)
        {
            ProviderDiscoveryService.EnableProvider(id);
            _ = RefreshAsync();
        }

        public void DismissOnboarding()
        {
            OnboardingStateService.Dismiss();
            OnboardingVisibility = Visibility.Collapsed;
        }

        [RelayCommand]
        public async Task RefreshAsync()
        {
            if (IsRefreshing) return;
            IsRefreshing = true;
            StatusText = Loc.Get("Common_Refreshing");
            try
            {
                await LoadProgressiveAsync(force: true);
            }
            finally
            {
                IsRefreshing = false;
            }
        }

        /// <summary>Initial load using cached values (no forced network).</summary>
        public Task LoadAsync() => LoadProgressiveAsync(force: false);

        private void OnPercentageModeChanged(object? sender, EventArgs e)
            => _dispatcher.TryEnqueue(() => UpdateCards(_lastResults, _lastActive, force: true));

        private void OnWidgetSettingsChanged(object? sender, EventArgs e)
            => _dispatcher.TryEnqueue(RefreshCardsVisibility);

        private void OnDashboardCompositionChanged(object? sender, EventArgs e)
            => _dispatcher.TryEnqueue(() => UpdateCards(_lastResults, _lastActive, force: true));

        private void OnLanguageChanged(object? sender, EventArgs e)
            => _dispatcher.TryEnqueue(() =>
            {
                UpdateCards(_lastResults, _lastActive, force: true);
                TotalSpend.RefreshLocalization();
            });

        private void RefreshCardsVisibility()
        {
            RestoreSelectedCard(SelectedCard?.ProviderId);
            foreach (var card in Cards)
                card.RefreshVisibility();
            if (SelectedCard is { } selected && !Cards.Contains(selected))
                selected.RefreshVisibility();
        }

        private async Task LoadProgressiveAsync(bool force)
        {
            TotalSpend.IsLoading = true;
            _loadCts?.Cancel();
            _loadCts?.Dispose();
            var cts = new CancellationTokenSource();
            _loadCts = cts;
            var ct = cts.Token;

            var active = UsageCoordinator.Instance.ActiveProvider;
            var results = await Task.Run(() => BuildDashboardResults(active)).ConfigureAwait(false);
            _dispatcher.TryEnqueue(() =>
            {
                // A newer load may have superseded this one while we were off-thread; only the
                // newest load may touch shared state, or a cancelled load can flip IsLoading off
                // mid-fetch and flash the "No local usage history found" empty state (spinner →
                // empty → data).
                if (!ReferenceEquals(_loadCts, cts))
                    return;
                UpdateCards(results, active);
                StatusText = force ? Loc.Get("Common_Refreshing") : Loc.Get("Common_Loading");
            });

            try
            {
                await UsageCoordinator.Instance.FetchAllProgressiveAsync(
                    force,
                    result =>
                    {
                        if (ct.IsCancellationRequested)
                            return;

                        var index = results.FindIndex(r => r.Id == result.Id);
                        if (index >= 0)
                            results[index] = result;
                        else
                            results.Add(result);

                        var current = UsageCoordinator.Instance.ActiveProvider;
                        var snapshot = results.ToList();
                        _ = Task.Run(() =>
                        {
                            var merged = BuildDashboardResults(current, snapshot);
                            _dispatcher.TryEnqueue(() =>
                            {
                                if (!ReferenceEquals(_loadCts, cts))
                                    return;
                                UpdateCards(merged, current);
                            });
                        });
                    },
                    ct);

                if (!ct.IsCancellationRequested && ReferenceEquals(_loadCts, cts))
                {
                    var finalActive = UsageCoordinator.Instance.ActiveProvider;
                    var finalResults = results.ToList();
                    var completed = await Task.Run(() =>
                    {
                        var merged = BuildDashboardResults(finalActive, finalResults);
                        return (Results: merged, UsageResults: BuildUsageHistoryResults(merged));
                    }).ConfigureAwait(false);
                    _dispatcher.TryEnqueue(() =>
                    {
                        if (!ReferenceEquals(_loadCts, cts))
                            return;
                        UpdateCards(
                            completed.Results,
                            finalActive,
                            refreshUsageSnapshot: true,
                            usageResults: completed.UsageResults);
                        TotalSpend.IsLoading = false;
                        StatusText = Loc.Format("Dashboard_UpdatedAt", $"{DateTime.Now:HH:mm:ss}");
                    });
                }
            }
            catch (OperationCanceledException)
            {
                // A superseded load (cancelled by a newer LoadAsync/RefreshAsync) must not clear
                // the loading state of the load that replaced it — that would show the empty state
                // while the current fetch is still running. Evaluate the identity inside the
                // callback (on the UI thread), not where the exception was caught, so a load that
                // was superseded between the catch and the callback execution is skipped.
                _dispatcher.TryEnqueue(() =>
                {
                    if (ReferenceEquals(_loadCts, cts))
                        TotalSpend.IsLoading = false;
                });
            }
        }

        private void UpdateCards(
            IReadOnlyList<UsageResult> results,
            ProviderId? active,
            bool force = false,
            bool refreshUsageSnapshot = false,
            IReadOnlyList<UsageResult>? usageResults = null)
        {
            Views.DashboardPage.SetSuppressWidgetEvents(true);
            try
            {
                UpdateCardsCore(results, active, force, refreshUsageSnapshot, usageResults);
            }
            finally
            {
                _dispatcher.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    Views.DashboardPage.SetSuppressWidgetEvents(false);
                });
            }
        }

        private void UpdateCardsCore(
            IReadOnlyList<UsageResult> results,
            ProviderId? active,
            bool force,
            bool refreshUsageSnapshot,
            IReadOnlyList<UsageResult>? usageResults)
        {
            var selectedProviderId = SelectedCard?.ProviderId;

            results = BuildDashboardResults(active, results);
            _lastResults = results.ToArray();
            _lastActive = active;

            var dashboardResults = results
                .Where(r => ProviderDiscoveryService.ShouldShowInDashboard(r, active))
                .ToList();
            var availableResults = results
                .Where(r => ProviderDiscoveryService.ShouldShowInAvailable(r, active))
                .ToList();

            Dictionary<ProviderId, UsageHistory> effectiveOverrides;
            if (usageResults is not null)
            {
                effectiveOverrides = usageResults
                    .Where(result => result.Fetch?.Usage.UsageHistory is not null)
                    .ToDictionary(result => result.Id, result => result.Fetch!.Usage.UsageHistory!);
                _lastHistoryOverrideRefs = effectiveOverrides;
                _lastHistoryOverrideDay = DateTime.Today;
            }
            else
            {
                effectiveOverrides = _lastHistoryOverrideRefs;
            }

            SyncCardCollection(Cards, dashboardResults, active, force, effectiveOverrides);
            SyncCardCollection(AvailableCards, availableResults, active: null, force: force, effectiveOverrides);
            // Populate the spend snapshot only from a complete usage-history pass. Progressive quota
            // updates and per-provider callbacks would otherwise flip HasSpendData early and flash a
            // partially-populated Cost surface before the full history is ready.
            if (refreshUsageSnapshot && usageResults is not null)
                TotalSpend.UpdateResults(usageResults, force: true);

            AvailableCardsVisibility = AvailableCards.Count > 0
                ? Visibility.Visible
                : Visibility.Collapsed;

            RestoreSelectedCard(selectedProviderId, force, effectiveOverrides);

            UpdateDetailContentMetrics(SelectedCard);

            var topProvider = dashboardResults.Count > 0 ? dashboardResults[0].Id : (ProviderId?)null;
            if (topProvider != _lastTopProvider)
            {
                _lastTopProvider = topProvider;
                ScrollToTopRequested?.Invoke();
            }
        }

        private void SyncCardCollection(
            ObservableCollection<ProviderCardViewModel> collection,
            IReadOnlyList<UsageResult> results,
            ProviderId? active,
            bool force,
            IReadOnlyDictionary<ProviderId, UsageHistory>? historyOverrides = null)
        {
            var ids = results.Select(r => r.Id).ToHashSet();
            for (int i = collection.Count - 1; i >= 0; i--)
            {
                if (!ids.Contains(collection[i].ProviderId))
                {
                    var removedId = collection[i].ProviderId;
                    _cardSignatures.Remove(removedId);
                    collection.RemoveAt(i);
                }
            }

            for (int targetIndex = 0; targetIndex < results.Count; targetIndex++)
            {
                var result = results[targetIndex];
                UsageHistory? historyOverride = null;
                historyOverrides?.TryGetValue(result.Id, out historyOverride);
                var signature = BuildCardSignature(result, result.Id == active, historyOverride);
                var existingIndex = IndexOfCard(collection, result.Id);

                if (existingIndex < 0)
                {
                    var card = new ProviderCardViewModel(result, result.Id == active, historyOverride);
                    collection.Insert(targetIndex, card);
                    if (ReferenceEquals(collection, Cards) && SelectedCard is null)
                        SelectedCard = card;
                    _cardSignatures[result.Id] = signature;
                    continue;
                }

                if (existingIndex != targetIndex)
                    collection.Move(existingIndex, targetIndex);

                if (force || !_cardSignatures.TryGetValue(result.Id, out var previous) || previous != signature)
                {
                    var wasSelected = SelectedCard?.ProviderId == result.Id;
                    var card = new ProviderCardViewModel(result, result.Id == active, historyOverride);
                    collection[targetIndex] = card;
                    if (ReferenceEquals(collection, Cards) && wasSelected)
                        SelectedCard = card;
                    _cardSignatures[result.Id] = signature;
                }
            }
        }

        private void RestoreSelectedCard(
            ProviderId? selectedProviderId,
            bool force = false,
            IReadOnlyDictionary<ProviderId, UsageHistory>? historyOverrides = null)
        {
            var target = _providerSelection.Resolve(
                selectedProviderId,
                Cards.Select(card => card.ProviderId).ToArray(),
                CanSelectWidgetProvider);

            if (target is { } providerId)
            {
                foreach (var card in Cards)
                {
                    if (card.ProviderId == providerId)
                    {
                        _widgetCardSignature = null;
                        SelectedCard = card;
                        return;
                    }
                }

                // The clicked tile can be visible while its dashboard entry is hidden, or while
                // the first progressive load is still queued. Keep that detail outside Cards so
                // the shared main-window navigation and saved visibility remain unchanged.
                var result = _lastResults.FirstOrDefault(result => result.Id == providerId);
                var service = UsageCoordinator.Instance.Service;
                if (result is null && service.TryGetCached(providerId, out var cached))
                    result = cached;
                if (result is null && service.Get(providerId) is { } provider)
                    result = UsageResult.Pending(providerId, provider, Loc.Get("Common_Loading"));

                if (result is not null)
                {
                    bool isActive = providerId == UsageCoordinator.Instance.ActiveProvider;
                    UsageHistory? historyOverride = null;
                    historyOverrides?.TryGetValue(providerId, out historyOverride);
                    var signature = BuildCardSignature(result, isActive, historyOverride);
                    if (force || SelectedCard?.ProviderId != providerId || _widgetCardSignature != signature)
                    {
                        SelectedCard = new ProviderCardViewModel(result, isActive, historyOverride);
                        _widgetCardSignature = signature;
                    }
                    return;
                }
            }

            _widgetCardSignature = null;
            SelectedCard = null;
        }

        private void UpdateDetailContentMetrics(ProviderCardViewModel? card)
        {
            // Keep the title and header actions on one line. The provider strip may be narrow when
            // only a few providers are installed, so include the widest provider header in the flyout
            // width calculation instead of letting the title column collapse and wrap vertically.
            double widestHeader = Cards.Count == 0
                ? 0
                : Cards.Max(DashboardLayoutMetrics.EstimateHeaderWidth);
            if (card is not null)
                widestHeader = Math.Max(widestHeader, DashboardLayoutMetrics.EstimateHeaderWidth(card));
            int providerCount = Cards.Count + (card is not null && !Cards.Contains(card) ? 1 : 0);
            int flyoutWidth = FlyoutLayout.ComputeLogicalWidth(providerCount, widestHeader);
            DetailContentWidth = flyoutWidth - FlyoutLayout.DetailContentPadding;

            DetailContentHeight = FlyoutLayout.FixedLogicalContentHeight;
        }

        private void OnCoordinatorStateChanged(UsageResult result)
        {
            _dispatcher.TryEnqueue(() =>
            {
                var results = _lastResults.ToList();
                var index = results.FindIndex(r => r.Id == result.Id);
                if (index >= 0)
                    results[index] = result;
                else
                    results.Add(result);

                UpdateCards(results, UsageCoordinator.Instance.ActiveProvider);
            });
        }

        private void OnActiveProviderChanged(ProviderId? _)
            => _dispatcher.TryEnqueue(() => UpdateCards(_lastResults, UsageCoordinator.Instance.ActiveProvider));

        private static IReadOnlyList<UsageResult> OrderResults(IReadOnlyList<UsageResult> results, ProviderId? active)
            => UsageCoordinator.SortByRecentActivity(results, UsageCoordinator.Instance.RecentProviders, active);

        private static List<UsageResult> BuildDashboardResults(ProviderId? active, IReadOnlyList<UsageResult>? live = null)
        {
            var merged = new Dictionary<ProviderId, UsageResult>();
            if (live is not null)
            {
                foreach (var result in live)
                    merged[result.Id] = result;
            }

            var service = UsageCoordinator.Instance.Service;
            foreach (var provider in service.All)
            {
                if (merged.ContainsKey(provider.Id))
                    continue;

                if (ProviderDiscoveryService.ShouldFetch(provider.Id, active))
                {
                    merged[provider.Id] = UsageResult.Pending(provider.Id, provider,
                        active == provider.Id ? "Loading active provider..." : "Loading...");
                    continue;
                }

                if (ProviderDiscoveryService.IsProbed(provider.Id) && service.TryGetCached(provider.Id, out var cached))
                    merged[provider.Id] = cached;
            }

            return OrderResults(merged.Values.ToArray(), active).ToList();
        }

        private static IReadOnlyList<UsageResult> BuildUsageHistoryResults(IReadOnlyList<UsageResult> results)
        {
            var combined = results
                .Where(result => result.Fetch?.Usage.UsageHistory is not null)
                .ToDictionary(result => result.Id);
            var service = UsageCoordinator.Instance.Service;
            foreach (var provider in service.All)
            {
                if (combined.ContainsKey(provider.Id)
                    || !UsageHistoryService.TryLoad(provider.Id, out var history))
                    continue;

                var usage = new UsageSnapshot(new RateWindow(0)) { UsageHistory = history };
                combined[provider.Id] = UsageResult.Success(
                    provider.Id,
                    provider,
                    new ProviderFetchResult(usage, "Local usage history"));
            }
            return combined.Values.OrderBy(result => result.Id).ToArray();
        }

        private static int IndexOfCard(ObservableCollection<ProviderCardViewModel> collection, ProviderId id)
        {
            for (int i = 0; i < collection.Count; i++)
            {
                if (collection[i].ProviderId == id)
                    return i;
            }

            return -1;
        }

        internal static string BuildCardSignature(UsageResult r, bool isActive, UsageHistory? historyOverride = null)
        {
            var sb = new StringBuilder()
                .Append(r.Id).Append('|')
                .Append(isActive).Append('|')
                .Append(r.Error).Append('|')
                .Append(r.ErrorKind).Append('|')
                .Append(r.Source.Kind).Append('|')
                .Append(r.Source.DisplayName);

            var effectiveHistory = r.History ?? historyOverride;
            if (effectiveHistory is { } history)
            {
                sb.Append('|').Append(DateTime.Today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
                AppendUsagePeriod(sb, history.Today);
                AppendUsagePeriod(sb, history.Yesterday);
                AppendUsagePeriod(sb, history.Last30Days);
                foreach (var day in history.Daily)
                {
                    sb.Append('|').Append(day.Date)
                      .Append('|').Append(day.Tokens)
                      .Append('|').Append(day.EstimatedCostUsd)
                      .Append('|').Append(day.EstimateComplete);
                }
            }

            if (r.Fetch is not { } fetch)
                return sb.ToString();

            var usage = fetch.Usage;
            AppendRateWindow(sb, usage.Primary);
            AppendRateWindow(sb, usage.Secondary);
            AppendRateWindow(sb, usage.ModelSpecific);
            AppendRateWindow(sb, usage.Monthly);
            foreach (var extra in usage.ExtraRateWindows)
            {
                sb.Append('|').Append(extra.Id).Append('|').Append(extra.Title);
                AppendRateWindow(sb, extra.Window);
            }

            foreach (var balance in usage.WorkspaceCredits)
                sb.Append('|').Append(balance.Workspace).Append('|').Append(balance.Credits.Display);

            sb.Append('|').Append(usage.LoginMethod)
              .Append('|').Append(usage.Email)
              .Append('|').Append(usage.Cost?.Label)
              .Append('|').Append(usage.Cost?.Display)
              .Append('|').Append(fetch.SourceLabel);

            if (usage.AdditionalUsage is { } additional)
            {
                sb.Append('|').Append(additional.Enabled)
                  .Append('|').Append(additional.SpentUsd)
                  .Append('|').Append(additional.BudgetUsd)
                  .Append('|').Append(additional.IsCredits);
            }

            if (usage.ResetCredits is { } resetCredits)
            {
                sb.Append('|').Append(resetCredits.AvailableCount).Append('|').Append(resetCredits.CachedAt);
                foreach (var credit in resetCredits.Credits)
                {
                    sb.Append('|').Append(credit.Status)
                      .Append('|').Append(credit.GrantedAt)
                      .Append('|').Append(credit.ExpiresAt);
                }
            }

            return sb.ToString();
        }

        private static void AppendUsagePeriod(StringBuilder sb, UsagePeriod? period)
        {
            if (period is null)
            {
                sb.Append("|history-null");
                return;
            }

            sb.Append('|').Append(period.Tokens)
              .Append('|').Append(period.EstimatedCostUsd)
              .Append('|').Append(period.CostEstimated)
              .Append('|').Append(period.EstimateComplete);
        }

        private static void AppendRateWindow(StringBuilder sb, RateWindow? window)
        {
            if (window is null)
            {
                sb.Append("|null");
                return;
            }

            sb.Append('|').Append(window.UsedPercent)
              .Append('|').Append(window.IsIncluded)
              .Append('|').Append(window.ResetDescription)
              .Append('|').Append(window.WindowMinutes)
              .Append('|').Append(window.ResetAt)
              .Append('|').Append(window.Label)
              .Append('|').Append(window.ShowCostValue);
        }

        public void Dispose()
        {
            WidgetSettingsService.PercentageModeChanged -= OnPercentageModeChanged;
            WidgetSettingsService.UsageBarColorModeChanged -= OnPercentageModeChanged;
            WidgetSettingsService.Changed -= OnWidgetSettingsChanged;
            WidgetSettingsService.DashboardCompositionChanged -= OnDashboardCompositionChanged;
            LocalizationService.LanguageChanged -= OnLanguageChanged;
            UsageCoordinator.Instance.StateChanged -= OnCoordinatorStateChanged;
            UsageCoordinator.Instance.ActiveProviderChanged -= OnActiveProviderChanged;
            _loadCts?.Cancel();
            _loadCts?.Dispose();
        }
    }
}

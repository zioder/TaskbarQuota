using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TaskbarQuota.Diagnostics;
using TaskbarQuota.Services;
using TaskbarQuota.Usage.Providers;

namespace TaskbarQuota.Usage
{
    /// <summary>Registry of providers with TTL caching for successful and failed fetches.</summary>
    public sealed class UsageService
    {
        internal static readonly TimeSpan SuccessCacheTtl = TimeSpan.FromSeconds(60);
        internal static readonly TimeSpan FailureCacheTtl = TimeSpan.FromSeconds(45);
        internal static readonly TimeSpan RateLimitedCacheTtl = TimeSpan.FromMinutes(5);

        private readonly Dictionary<ProviderId, IUsageProvider> _providers = new();
        private readonly Dictionary<ProviderId, CacheEntry> _cache = new();
        private readonly Dictionary<ProviderId, UsageResult> _lastSuccessfulLiveResults = new();
        private readonly Dictionary<ProviderId, long> _generations = new();
        private readonly Dictionary<ProviderId, long> _lastCompletedSequences = new();
        private readonly object _lock = new();
        private readonly string? _snapshotDirectory;
        private readonly Action<UsageResult>? _fetchObserver;
        private long _nextObservationSequence;
        private long _snapshotRevision;

        // How long a persisted snapshot may keep its original timestamp while the usage values are
        // unchanged. Well inside UsageSnapshotStore.MaxRestoreAge, so a still-live entry can never age out
        // on disk, while unchanged polls still avoid a write on almost every tick.
        private static readonly TimeSpan SnapshotRefreshInterval = TimeSpan.FromHours(1);

        // Serializes snapshot writes; see QueueSnapshotSave.
        private static readonly SemaphoreSlim SnapshotWriteGate = new(1, 1);

        /// <param name="snapshotDirectory">
        /// Where the last-good snapshots are persisted so the widget can render real numbers at boot
        /// (issue #21). Null disables persistence — the default, so tests never touch %LOCALAPPDATA%.
        /// </param>
        /// <param name="fetchObserver">
        /// Optional bookkeeping for actual provider attempts, before cache/history fallback. Cache reads,
        /// restored snapshots and caller cancellation do not notify it; observer failures are isolated.
        /// </param>
        public UsageService(string? snapshotDirectory = null, Action<UsageResult>? fetchObserver = null)
        {
            _snapshotDirectory = snapshotDirectory;
            _fetchObserver = fetchObserver;
            Register(new CodexProvider());
            Register(new CopilotProvider());
            Register(new ClaudeProvider());
            Register(new AntigravityProvider());
            Register(new CursorProvider());
            Register(new OpenCodeProvider());
            Register(new OpenCodeGoProvider());
            Register(new GrokProvider());
            Register(new DevinProvider());
            Register(new ClineProvider());
            Register(new ClinePassProvider());
            Register(new ZaiProvider());
            Register(new KimiProvider());
            Register(new GeminiWebProvider());

            // Rehydrate the previous session's values so the widget can paint real numbers at boot
            // instead of a placeholder while the first fetch runs (issue #21).
            if (_snapshotDirectory is { } directory)
            {
                foreach (var (id, result) in UsageSnapshotStore.Load(directory, Get))
                {
                    if (!CanRestorePersistedSnapshot(id, result))
                        continue;
                    _lastSuccessfulLiveResults[id] = result;
                }
            }
        }

        public void Register(IUsageProvider provider) => _providers[provider.Id] = provider;

        public IUsageProvider? Get(ProviderId id) => _providers.TryGetValue(id, out var p) ? p : null;

        public IReadOnlyCollection<IUsageProvider> All => _providers.Values;

        public IReadOnlyList<UsageResult> Snapshot(ProviderId? active = null, string message = "Loading...")
            => _providers.Values
                .Select(p => UsageResult.Pending(p.Id, p, active == p.Id ? "Loading active provider..." : message))
                .ToArray();

        public bool TryGetCached(ProviderId id, out UsageResult result)
        {
            lock (_lock)
            {
                if (TryGetValidEntry(id, out var cached))
                {
                    result = cached.Result.AsMemoryCache();
                    return true;
                }
            }

            result = UsageResult.Failure(id, "No cached result.");
            return false;
        }

        /// <summary>
        /// Advances the provider's generation counter and clears cached/persisted snapshots so an
        /// account/profile switch or revoked authorization never reuses stale data or lets an
        /// in-flight request overwrite newer state.
        /// </summary>
        public void InvalidateProvider(ProviderId id)
        {
            Dictionary<ProviderId, UsageResult>? toPersist = null;
            long revision = 0;
            lock (_lock)
            {
                _generations[id] = GetGenerationUnlocked(id) + 1;
                _lastCompletedSequences.Remove(id);
                _cache.Remove(id);
                bool removedLive = _lastSuccessfulLiveResults.Remove(id);
                if (removedLive && _snapshotDirectory is not null)
                {
                    revision = Interlocked.Increment(ref _snapshotRevision);
                    toPersist = new Dictionary<ProviderId, UsageResult>(_lastSuccessfulLiveResults);
                }
            }

            if (toPersist is not null && _snapshotDirectory is { } directory)
                QueueSnapshotSave(directory, toPersist, revision);
        }

        public long GetProviderGeneration(ProviderId id) => GetGeneration(id);

        public bool IsResultCurrent(UsageResult result)
        {
            if (result.IsSuperseded)
                return false;
            if (result.FetchGeneration is not long generation)
                return true;
            return GetGeneration(result.Id) == generation;
        }

        private long GetGeneration(ProviderId id)
        {
            lock (_lock)
                return GetGenerationUnlocked(id);
        }

        private long GetGenerationUnlocked(ProviderId id)
            => _generations.TryGetValue(id, out var generation) ? generation : 0;

        private bool IsSupersededFetch(ProviderId id, long startGeneration, long observationSequence)
        {
            lock (_lock)
            {
                if (GetGenerationUnlocked(id) != startGeneration)
                    return true;
                return _lastCompletedSequences.TryGetValue(id, out var completed)
                    && observationSequence < completed;
            }
        }

        private static bool CanRestorePersistedSnapshot(ProviderId id, UsageResult result)
        {
            if (id != ProviderId.Gemini)
                return true;

            if (!GeminiWebSettingsService.IsConfiguredAndAuthorized)
                return false;

            var currentKey = GeminiWebSettingsService.CurrentAccountKey;
            var snapshotKey = result.Fetch?.Usage.AccountKey;
            return !string.IsNullOrEmpty(currentKey)
                && string.Equals(snapshotKey, currentKey, StringComparison.Ordinal);
        }

        // Callers include UI-thread timers, and the cache-hit path can parse session history for seconds.
        public Task<UsageResult> FetchAsync(ProviderId id, bool force = false, CancellationToken ct = default)
            => Task.Run(() => FetchCoreAsync(id, force, ct), CancellationToken.None);

        private async Task<UsageResult> FetchCoreAsync(ProviderId id, bool force, CancellationToken ct)
        {
            if (!_providers.TryGetValue(id, out var provider))
                return UsageResult.Failure(id, "Provider not available yet.");

            UsageResult? cachedResult = null;
            long startGeneration;
            lock (_lock)
            {
                startGeneration = GetGenerationUnlocked(id);
                if (!force && TryGetValidEntry(id, out var cached))
                    cachedResult = cached.Result.AsMemoryCache();
            }
            // History parsing reads every session log, so it runs outside _lock to keep UI-thread cache reads unblocked.
            if (cachedResult is not null)
                return AttachLocalHistory(id, cachedResult).WithGeneration(startGeneration);

            var observationSequence = Interlocked.Increment(ref _nextObservationSequence);
            try
            {
                var fetch = await FetchProviderAsync(provider, startGeneration, ct).ConfigureAwait(false);
                if (IsSupersededFetch(id, startGeneration, observationSequence))
                    return UsageResult.Superseded(id, provider);

                if (fetch.Usage.UsageHistory is null && UsageHistoryService.TryLoad(id, out var history))
                    fetch.Usage.UsageHistory = history;
                var observedAt = DateTimeOffset.Now;
                var result = UsageResult.Success(id, provider, fetch)
                    .AsLiveObservation(observationSequence, observedAt)
                    .WithGeneration(startGeneration);
                if (TryGetLastSuccessfulLiveResult(id, out var lastSuccess) && IsSuspiciousClaudeZeroResult(result, lastSuccess))
                {
                    Diagnostics.Log.Warning("Claude returned a sudden 0%/0% usage snapshot before the previous window reset; keeping the last good Claude usage values.");
                    // The server answered, so the kept values are confirmed current — drop any stale mark
                    // carried over from a snapshot restored at startup.
                    lastSuccess = lastSuccess.AsFresh()
                        .AsLiveObservation(observationSequence, observedAt)
                        .WithGeneration(startGeneration);
                    if (!TryStoreForGeneration(id, startGeneration, observationSequence, lastSuccess, FetchCachePolicy.TtlForSuccess(), persistAsLastSuccess: true))
                        return UsageResult.Superseded(id, provider);
                    return lastSuccess;
                }

                if (TryGetLastSuccessfulLiveResult(id, out lastSuccess) && SameUsage(lastSuccess, result))
                {
                    lastSuccess = lastSuccess.AsFresh()
                        .AsLiveObservation(observationSequence, observedAt)
                        .WithGeneration(startGeneration);
                    if (!TryStoreForGeneration(id, startGeneration, observationSequence, lastSuccess, FetchCachePolicy.TtlForSuccess(), persistAsLastSuccess: true))
                        return UsageResult.Superseded(id, provider);
                    return lastSuccess;
                }

                if (!TryStoreForGeneration(id, startGeneration, observationSequence, result, FetchCachePolicy.TtlForSuccess(), persistAsLastSuccess: true))
                    return UsageResult.Superseded(id, provider);
                return result;
            }
            catch (ProviderException pe)
            {
                if (IsSupersededFetch(id, startGeneration, observationSequence))
                    return UsageResult.Superseded(id, provider);

                if (ShouldReuseLastSuccessfulResult(pe.Kind)
                    && TryGetLastSuccessfulLiveResult(id, out var lastSuccess)
                    && CanReuseLastSuccessForCurrentContext(id, lastSuccess))
                {
                    var fallback = lastSuccess.AsFailureFallback(observationSequence, DateTimeOffset.Now)
                        .WithGeneration(startGeneration);
                    if (!TryStoreForGeneration(id, startGeneration, observationSequence, fallback, FetchCachePolicy.TtlForFailure(pe.Kind), persistAsLastSuccess: false))
                        return UsageResult.Superseded(id, provider);
                    return fallback;
                }

                if (pe.Kind is not ProviderErrorKind.AuthRequired and not ProviderErrorKind.NotInstalled
                    && TryCreateLocalHistoryResult(id, provider, out var localResult))
                {
                    localResult = localResult.WithGeneration(startGeneration);
                    if (!TryStoreForGeneration(id, startGeneration, observationSequence, localResult, FetchCachePolicy.TtlForFailure(pe.Kind), persistAsLastSuccess: false))
                        return UsageResult.Superseded(id, provider);
                    return localResult;
                }

                var result = UsageResult.Failure(id, pe.Message, provider, pe.Kind).WithGeneration(startGeneration);
                if (!TryStoreForGeneration(id, startGeneration, observationSequence, result, FetchCachePolicy.TtlForFailure(pe.Kind), persistAsLastSuccess: false))
                    return UsageResult.Superseded(id, provider);
                return result;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException) when (IsSupersededFetch(id, startGeneration, observationSequence))
            {
                return UsageResult.Superseded(id, provider);
            }
            catch (Exception ex)
            {
                if (IsSupersededFetch(id, startGeneration, observationSequence))
                    return UsageResult.Superseded(id, provider);

                if (TryCreateLocalHistoryResult(id, provider, out var localResult))
                {
                    localResult = localResult.WithGeneration(startGeneration);
                    if (!TryStoreForGeneration(id, startGeneration, observationSequence, localResult, FetchCachePolicy.TtlForFailure(null), persistAsLastSuccess: false))
                        return UsageResult.Superseded(id, provider);
                    return localResult;
                }

                var result = UsageResult.Failure(id, ex.Message, provider).WithGeneration(startGeneration);
                if (!TryStoreForGeneration(id, startGeneration, observationSequence, result, FetchCachePolicy.TtlForFailure(null), persistAsLastSuccess: false))
                    return UsageResult.Superseded(id, provider);
                return result;
            }
        }

        private async Task<ProviderFetchResult> FetchProviderAsync(IUsageProvider provider, long startGeneration, CancellationToken ct)
        {
            ProviderFetchResult fetch;
            try
            {
                fetch = await provider.FetchUsageAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException) when (GetGeneration(provider.Id) != startGeneration)
            {
                throw;
            }
            catch (ProviderException ex)
            {
                if (GetGeneration(provider.Id) == startGeneration)
                    NotifyFetchObserver(UsageResult.Failure(provider.Id, ex.Message, provider, ex.Kind));
                throw;
            }
            catch (Exception ex)
            {
                if (GetGeneration(provider.Id) == startGeneration)
                    NotifyFetchObserver(UsageResult.Failure(provider.Id, ex.Message, provider));
                throw;
            }

            // Report the provider's actual outcome, before history/cache fallbacks can look successful.
            // Cache hits and restored snapshots never enter this method.
            if (GetGeneration(provider.Id) == startGeneration)
                NotifyFetchObserver(UsageResult.Success(provider.Id, provider, fetch));
            return fetch;
        }

        private bool TryStoreForGeneration(
            ProviderId id,
            long startGeneration,
            long observationSequence,
            UsageResult result,
            TimeSpan ttl,
            bool persistAsLastSuccess)
        {
            Dictionary<ProviderId, UsageResult>? toPersist = null;
            long revision = 0;
            lock (_lock)
            {
                if (GetGenerationUnlocked(id) != startGeneration)
                    return false;
                if (_lastCompletedSequences.TryGetValue(id, out var completed) && observationSequence < completed)
                    return false;

                _lastCompletedSequences[id] = observationSequence;
                _cache[id] = new CacheEntry(DateTimeOffset.Now, result, ttl);

                if (persistAsLastSuccess)
                {
                    if (_snapshotDirectory is null)
                    {
                        _lastSuccessfulLiveResults[id] = result;
                    }
                    else if (_lastSuccessfulLiveResults.TryGetValue(id, out var existing)
                        && SameUsage(existing, result)
                        && existing.Fetch is { } existingFetch
                        && DateTimeOffset.Now - existingFetch.FetchedAt < SnapshotRefreshInterval)
                    {
                        _lastSuccessfulLiveResults[id] = result;
                    }
                    else
                    {
                        _lastSuccessfulLiveResults[id] = result;
                        revision = Interlocked.Increment(ref _snapshotRevision);
                        toPersist = new Dictionary<ProviderId, UsageResult>(_lastSuccessfulLiveResults);
                    }
                }
            }

            if (toPersist is not null && _snapshotDirectory is { } directory)
                QueueSnapshotSave(directory, toPersist, revision);

            return true;
        }

        private static bool CanReuseLastSuccessForCurrentContext(ProviderId id, UsageResult lastSuccess)
        {
            if (id != ProviderId.Gemini)
                return true;

            if (!GeminiWebSettingsService.IsConfiguredAndAuthorized)
                return false;

            var currentKey = GeminiWebSettingsService.CurrentAccountKey;
            return !string.IsNullOrEmpty(currentKey)
                && string.Equals(lastSuccess.Fetch?.Usage.AccountKey, currentKey, StringComparison.Ordinal);
        }

        private void NotifyFetchObserver(UsageResult result)
        {
            try { _fetchObserver?.Invoke(result); }
            catch (Exception ex)
            {
                // Discovery is best effort; an observer must not change the usage result or retry a fetch.
                Log.Warning(ex, "Provider fetch observer failed");
            }
        }

        /// <summary>
        /// Persists a snapshot set on a background thread, one write at a time. Callers hand off and
        /// return immediately; failures are logged rather than surfaced, since losing a snapshot only
        /// costs the next boot its restored values. Older revisions are skipped so a late save cannot
        /// overwrite a newer invalidation or account reset.
        /// </summary>
        private void QueueSnapshotSave(
            string directory,
            IReadOnlyDictionary<ProviderId, UsageResult> toPersist,
            long revision)
            => _ = SaveSnapshotRevisionAsync(directory, toPersist, revision);

        internal Task SaveSnapshotRevisionAsync(
            string directory,
            IReadOnlyDictionary<ProviderId, UsageResult> toPersist,
            long revision)
            => Task.Run(async () =>
            {
                await SnapshotWriteGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (revision < Volatile.Read(ref _snapshotRevision))
                        return;
                    UsageSnapshotStore.Save(directory, toPersist);
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Failed to persist the usage snapshot");
                }
                finally
                {
                    SnapshotWriteGate.Release();
                }
            });

        internal long CurrentSnapshotRevisionForTesting => Volatile.Read(ref _snapshotRevision);

        public bool TryGetLastSuccessfulLiveResult(ProviderId id, out UsageResult result)
        {
            lock (_lock)
            {
                if (_lastSuccessfulLiveResults.TryGetValue(id, out var stored))
                {
                    result = stored.AsMemoryCache();
                    return true;
                }
            }

            result = UsageResult.Failure(id, "No successful live result.");
            return false;
        }

        private bool TryGetValidEntry(ProviderId id, out CacheEntry entry)
        {
            if (_cache.TryGetValue(id, out entry!) && entry.IsValid)
                return true;

            entry = default;
            return false;
        }

        private static bool ShouldReuseLastSuccessfulResult(ProviderErrorKind kind)
            => kind is not ProviderErrorKind.AuthRequired and not ProviderErrorKind.NotInstalled;

        private static bool IsSuspiciousClaudeZeroResult(UsageResult result, UsageResult previous)
            => result.Id == ProviderId.Claude
            && result.Fetch?.Usage is { } usage
            && previous.Fetch?.Usage is { } previousUsage
            && usage.Primary.UsedPercent == 0
            && usage.Secondary?.UsedPercent == 0
            && (previousUsage.Primary.UsedPercent > 0 || previousUsage.Secondary?.UsedPercent > 0)
            && !WindowResetAdvancedOrPassed(previousUsage.Primary, usage.Primary)
            && !WindowResetAdvancedOrPassed(previousUsage.Secondary, usage.Secondary);

        private static bool WindowResetAdvancedOrPassed(RateWindow? previous, RateWindow? current)
        {
            if (previous?.ResetAt is not { } previousReset)
                return false;

            if (DateTimeOffset.Now >= previousReset)
                return true;

            return current?.ResetAt is { } currentReset && currentReset > previousReset;
        }

        private static bool SameUsage(UsageResult left, UsageResult right)
            => left.Fetch is { } lf
            && right.Fetch is { } rf
            && lf.SourceLabel == rf.SourceLabel
            && SameSnapshot(lf.Usage, rf.Usage);

        private static bool SameSnapshot(UsageSnapshot left, UsageSnapshot right)
        {
            if (left.HasPrimaryWindow != right.HasPrimaryWindow
                || !SameWindow(left.Primary, right.Primary)
                || !SameWindow(left.Secondary, right.Secondary)
                || !SameWindow(left.ModelSpecific, right.ModelSpecific)
                || !SameWindow(left.Monthly, right.Monthly)
                || left.LoginMethod != right.LoginMethod
                || left.Email != right.Email
                || left.AccountKey != right.AccountKey
                || !SameHistory(left.UsageHistory, right.UsageHistory)
                || !SameCost(left.Cost, right.Cost)
                || !SameAdditional(left.AdditionalUsage, right.AdditionalUsage)
                || !SameResetCredits(left.ResetCredits, right.ResetCredits)
                || left.UsageDashboardUrl != right.UsageDashboardUrl
                || left.ExtraRateWindows.Count != right.ExtraRateWindows.Count)
                return false;

            for (int i = 0; i < left.ExtraRateWindows.Count; i++)
            {
                var l = left.ExtraRateWindows[i];
                var r = right.ExtraRateWindows[i];
                if (l.Id != r.Id || l.Title != r.Title || !SameWindow(l.Window, r.Window))
                    return false;
            }

            return true;
        }

        private static UsageResult AttachLocalHistory(ProviderId id, UsageResult result)
        {
            if (result.Fetch?.Usage is not { } usage)
                return result;

            if (usage.UsageHistory is null && UsageHistoryService.TryLoad(id, out var history))
            {
                usage.UsageHistory = history;
            }

            return result;
        }

        private static bool TryCreateLocalHistoryResult(
            ProviderId id,
            IUsageProvider provider,
            out UsageResult result)
        {
            if (!UsageHistoryService.TryLoad(id, out var history))
            {
                result = UsageResult.Failure(id, "No local usage history found.", provider);
                return false;
            }

            var usage = new UsageSnapshot(new RateWindow(0))
            {
                UsageHistory = history,
            };
            result = UsageResult.Success(
                id,
                provider,
                new ProviderFetchResult(usage, "Local usage history"));
            return true;
        }

        private static bool SameHistory(UsageHistory? left, UsageHistory? right)
        {
            if (left is null || right is null)
                return left is null && right is null;

            return SamePeriod(left.Today, right.Today)
                && SamePeriod(left.Yesterday, right.Yesterday)
                && SamePeriod(left.Last7Days, right.Last7Days)
                && SamePeriod(left.Last30Days, right.Last30Days)
                && SamePeriod(left.Last90Days, right.Last90Days)
                && left.Daily.Count == right.Daily.Count
                && left.Daily.Zip(right.Daily).All(pair =>
                    pair.First.Date == pair.Second.Date
                    && pair.First.Tokens == pair.Second.Tokens
                    && NullableNearlyEqual(pair.First.EstimatedCostUsd, pair.Second.EstimatedCostUsd)
                    && SameTokens(pair.First.TokenBreakdown, pair.Second.TokenBreakdown)
                    && NearlyEqual(pair.First.CacheSavingsUsd, pair.Second.CacheSavingsUsd));
        }

        private static bool SamePeriod(UsagePeriod? left, UsagePeriod? right)
        {
            if (left is null || right is null)
                return left is null && right is null;
            if (left.Tokens != right.Tokens
                || !NullableNearlyEqual(left.EstimatedCostUsd, right.EstimatedCostUsd)
                || left.CostEstimated != right.CostEstimated
                || left.EstimateComplete != right.EstimateComplete
                || !SameTokens(left.TokenBreakdown, right.TokenBreakdown)
                || !NearlyEqual(left.CacheSavingsUsd, right.CacheSavingsUsd))
                return false;

            var leftModels = left.ModelBreakdown?.Models ?? Array.Empty<ModelUsageEntry>();
            var rightModels = right.ModelBreakdown?.Models ?? Array.Empty<ModelUsageEntry>();
            return leftModels.Count == rightModels.Count
                && leftModels.Zip(rightModels).All(pair =>
                    pair.First.Model == pair.Second.Model
                    && pair.First.TotalTokens == pair.Second.TotalTokens
                    && NullableNearlyEqual(pair.First.CostUsd, pair.Second.CostUsd));
        }

        private static bool SameTokens(TokenBreakdown left, TokenBreakdown right)
            => left.Input == right.Input
                && left.CacheWrite5m == right.CacheWrite5m
                && left.CacheWrite1h == right.CacheWrite1h
                && left.CacheRead == right.CacheRead
                && left.Output == right.Output
                && left.Reasoning == right.Reasoning;

        private static bool SameWindow(RateWindow? left, RateWindow? right)
            => (left, right) switch
            {
                (null, null) => true,
                ({ } l, { } r) =>
                    NearlyEqual(l.UsedPercent, r.UsedPercent)
                    && l.IsIncluded == r.IsIncluded
                    && l.WindowMinutes == r.WindowMinutes
                    && l.ResetAt == r.ResetAt
                    && l.ResetDescription == r.ResetDescription,
                _ => false,
            };

        private static bool SameCost(CostSnapshot? left, CostSnapshot? right)
            => (left, right) switch
            {
                (null, null) => true,
                ({ } l, { } r) =>
                    NearlyEqual(l.Amount, r.Amount)
                    && l.Currency == r.Currency
                    && l.Label == r.Label
                    && NullableNearlyEqual(l.Limit, r.Limit)
                    && l.ResetsAt == r.ResetsAt,
                _ => false,
            };

        private static bool SameAdditional(AdditionalUsageSnapshot? left, AdditionalUsageSnapshot? right)
            => (left, right) switch
            {
                (null, null) => true,
                ({ } l, { } r) =>
                    l.Enabled == r.Enabled
                    && NearlyEqual(l.SpentUsd, r.SpentUsd)
                    && NullableNearlyEqual(l.BudgetUsd, r.BudgetUsd),
                _ => false,
            };

        private static bool SameResetCredits(ResetCreditsSnapshot? left, ResetCreditsSnapshot? right)
        {
            if (left is null || right is null)
                return left is null && right is null;
            if (left.AvailableCount != right.AvailableCount || left.Credits.Count != right.Credits.Count
                || left.CachedAt != right.CachedAt)
                return false;

            for (int i = 0; i < left.Credits.Count; i++)
            {
                var l = left.Credits[i];
                var r = right.Credits[i];
                if (l.Status != r.Status || l.GrantedAt != r.GrantedAt || l.ExpiresAt != r.ExpiresAt)
                    return false;
            }

            return true;
        }

        private static bool NullableNearlyEqual(double? left, double? right)
            => (left, right) switch
            {
                (null, null) => true,
                ({ } l, { } r) => NearlyEqual(l, r),
                _ => false,
            };

        private static bool NearlyEqual(double left, double right)
            => Math.Abs(left - right) < 0.0001;

        private readonly record struct CacheEntry(DateTimeOffset At, UsageResult Result, TimeSpan Ttl)
        {
            public bool IsValid => DateTimeOffset.Now - At < Ttl;
        }
    }

    internal static class FetchCachePolicy
    {
        public static TimeSpan TtlForSuccess() => UsageService.SuccessCacheTtl;

        public static TimeSpan TtlForFailure(ProviderErrorKind? kind) => kind switch
        {
            ProviderErrorKind.RateLimited => UsageService.RateLimitedCacheTtl,
            _ => UsageService.FailureCacheTtl,
        };
    }

    internal enum UsageObservationOrigin
    {
        Unknown,
        Live,
        MemoryCache,
        RestoredSnapshot,
        FailureFallback,
    }

    public sealed class UsageResult
    {
        public ProviderId Id { get; private init; }
        public IUsageProvider? Provider { get; private init; }
        public ProviderFetchResult? Fetch { get; private init; }
        public string? Error { get; private init; }
        public ProviderErrorKind? ErrorKind { get; private init; }
        public ProviderSource Source { get; private init; } = ProviderSource.Unknown;
        /// <summary>
        /// True for a placeholder created before any fetch has completed. Distinguishes "no data yet"
        /// from "the fetch failed" so the taskbar widget can show a loading state instead of the red
        /// error bar it used to render for both (issue #21).
        /// </summary>
        public bool IsPending { get; private init; }
        /// <summary>
        /// True for a snapshot restored from disk at startup: real numbers from the previous session that
        /// no live fetch has confirmed yet. The widget renders these dimmed with an "as of" tooltip.
        /// </summary>
        public bool IsStale { get; private init; }
        /// <summary>True when a fetch completed after the provider's account/context generation changed and must be ignored.</summary>
        internal bool IsSuperseded { get; private init; }
        /// <summary>Provider generation active when this result was fetched; null for synthetic/unscoped results.</summary>
        internal long? FetchGeneration { get; private init; }
        internal UsageObservationOrigin ObservationOrigin { get; private init; }
        internal long ObservationSequence { get; private init; }
        internal DateTimeOffset? ObservedAt { get; private init; }
        public bool Ok => Fetch != null;
        public string DisplayName => Provider?.DisplayName ?? Id.ToString();

        public static UsageResult Success(ProviderId id, IUsageProvider provider, ProviderFetchResult fetch)
            => new() { Id = id, Provider = provider, Fetch = fetch };

        public static UsageResult Failure(ProviderId id, string error, IUsageProvider? provider = null, ProviderErrorKind? kind = null)
            => new() { Id = id, Provider = provider, Error = error, ErrorKind = kind };

        public static UsageResult Pending(ProviderId id, IUsageProvider provider, string message)
            => new() { Id = id, Provider = provider, Error = message, IsPending = true };

        internal static UsageResult Superseded(ProviderId id, IUsageProvider? provider = null)
            => new() { Id = id, Provider = provider, IsSuperseded = true };

        public UsageResult WithSource(ProviderSource? source)
            => new()
            {
                Id = Id,
                Provider = Provider,
                Fetch = Fetch,
                Error = Error,
                ErrorKind = ErrorKind,
                IsPending = IsPending,
                IsStale = IsStale,
                IsSuperseded = IsSuperseded,
                FetchGeneration = FetchGeneration,
                ObservationOrigin = ObservationOrigin,
                ObservationSequence = ObservationSequence,
                ObservedAt = ObservedAt,
                Source = source ?? ProviderSource.Unknown,
            };

        internal UsageResult WithGeneration(long generation)
            => new()
            {
                Id = Id,
                Provider = Provider,
                Fetch = Fetch,
                Error = Error,
                ErrorKind = ErrorKind,
                IsPending = IsPending,
                IsStale = IsStale,
                IsSuperseded = IsSuperseded,
                FetchGeneration = generation,
                ObservationOrigin = ObservationOrigin,
                ObservationSequence = ObservationSequence,
                ObservedAt = ObservedAt,
                Source = Source,
            };

        /// <summary>Marks a snapshot as restored-from-disk (see <see cref="IsStale"/>).</summary>
        public UsageResult AsStale()
            => WithObservation(UsageObservationOrigin.RestoredSnapshot, ObservationSequence, ObservedAt, isStale: true);

        /// <summary>
        /// Clears the stale mark once a live fetch has confirmed the values. FetchedAt is deliberately
        /// left alone: it means "when these values last changed", which is what the widget's
        /// "Last updated" line reports. Snapshot expiry tracks confirmation separately, via the SavedAt
        /// stamp UsageSnapshotStore writes on each persist.
        /// </summary>
        public UsageResult AsFresh() => IsStale ? WithStale(false) : this;

        internal UsageResult AsLiveObservation(long sequence, DateTimeOffset observedAt)
            => WithObservation(UsageObservationOrigin.Live, sequence, observedAt, isStale: false);

        internal UsageResult AsMemoryCache()
            => WithObservation(
                ObservationOrigin switch
                {
                    UsageObservationOrigin.FailureFallback => UsageObservationOrigin.FailureFallback,
                    UsageObservationOrigin.RestoredSnapshot => UsageObservationOrigin.RestoredSnapshot,
                    _ => UsageObservationOrigin.MemoryCache,
                },
                ObservationSequence,
                ObservedAt,
                IsStale);

        internal UsageResult AsFailureFallback(long sequence, DateTimeOffset observedAt)
            => WithObservation(UsageObservationOrigin.FailureFallback, sequence, observedAt, isStale: false);

        private UsageResult WithStale(bool isStale)
            => WithObservation(ObservationOrigin, ObservationSequence, ObservedAt, isStale);

        private UsageResult WithObservation(
            UsageObservationOrigin origin,
            long sequence,
            DateTimeOffset? observedAt,
            bool isStale)
            => new()
            {
                Id = Id,
                Provider = Provider,
                Fetch = CurrentFetch(Fetch),
                Error = Error,
                ErrorKind = ErrorKind,
                IsPending = IsPending,
                IsStale = isStale,
                IsSuperseded = IsSuperseded,
                FetchGeneration = FetchGeneration,
                ObservationOrigin = origin,
                ObservationSequence = sequence,
                ObservedAt = observedAt,
                Source = Source,
            };

        private static ProviderFetchResult? CurrentFetch(ProviderFetchResult? fetch)
        {
            if (fetch?.Usage.ResetCredits is not { IsCached: true } cached)
                return fetch;
            var current = cached.CurrentAt(DateTimeOffset.UtcNow);
            return ReferenceEquals(current, cached) ? fetch : new ProviderFetchResult(
                fetch.Usage.CopyWithResetCredits(current), fetch.SourceLabel, fetch.FetchedAt);
        }
    }
}

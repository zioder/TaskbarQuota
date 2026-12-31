using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TaskbarQuota.Diagnostics;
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
        private readonly object _lock = new();
        private readonly SemaphoreSlim _antigravityFetchGate = new(1, 1);
        private readonly string? _snapshotDirectory;
        private readonly Action<UsageResult>? _fetchObserver;
        private long _nextObservationSequence;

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

            // Rehydrate the previous session's values so the widget can paint real numbers at boot
            // instead of a placeholder while the first fetch runs (issue #21).
            if (_snapshotDirectory is { } directory)
                foreach (var (id, result) in UsageSnapshotStore.Load(directory, Get))
                    _lastSuccessfulLiveResults[id] = result;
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

        // Callers include UI-thread timers, and the cache-hit path can parse session history for seconds.
        public Task<UsageResult> FetchAsync(ProviderId id, bool force = false, CancellationToken ct = default)
            => Task.Run(() => id == ProviderId.Antigravity
                ? FetchAntigravityAsync(force, ct)
                : FetchCoreAsync(id, force, ct), CancellationToken.None);

        private async Task<UsageResult> FetchAntigravityAsync(bool force, CancellationToken ct)
        {
            await _antigravityFetchGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return await FetchCoreAsync(ProviderId.Antigravity, force, ct).ConfigureAwait(false);
            }
            finally
            {
                _antigravityFetchGate.Release();
            }
        }

        private async Task<UsageResult> FetchCoreAsync(ProviderId id, bool force, CancellationToken ct)
        {
            if (!_providers.TryGetValue(id, out var provider))
                return UsageResult.Failure(id, "Provider not available yet.");

            UsageResult? cachedResult = null;
            lock (_lock)
            {
                if (!force && TryGetValidEntry(id, out var cached))
                    cachedResult = cached.Result.AsMemoryCache();
            }
            // History parsing reads every session log, so it runs outside _lock to keep UI-thread cache reads unblocked.
            if (cachedResult is not null)
                return AttachLocalHistory(id, cachedResult);

            var observationSequence = Interlocked.Increment(ref _nextObservationSequence);
            try
            {
                var fetch = await FetchProviderAsync(provider, ct).ConfigureAwait(false);
                if (fetch.Usage.UsageHistory is null && TryLoadLocalHistorySafe(id, out var history))
                    fetch.Usage.UsageHistory = history;
                var observedAt = DateTimeOffset.Now;
                var result = UsageResult.Success(id, provider, fetch)
                    .AsLiveObservation(observationSequence, observedAt);
                if (TryGetLastSuccessfulLiveResult(id, out var lastSuccess) && IsSuspiciousClaudeZeroResult(result, lastSuccess))
                {
                    Diagnostics.Log.Warning("Claude returned a sudden 0%/0% usage snapshot before the previous window reset; keeping the last good Claude usage values.");
                    // The server answered, so the kept values are confirmed current — drop any stale mark
                    // carried over from a snapshot restored at startup.
                    lastSuccess = lastSuccess.AsFresh()
                        .AsLiveObservation(observationSequence, observedAt);
                    Store(id, lastSuccess, FetchCachePolicy.TtlForSuccess());
                    StoreLastSuccessfulLiveResult(id, lastSuccess);
                    return lastSuccess;
                }

                if (id != ProviderId.Antigravity && TryGetLastSuccessfulLiveResult(id, out lastSuccess) && SameUsage(lastSuccess, result))
                {
                    lastSuccess = lastSuccess.AsFresh()
                        .AsLiveObservation(observationSequence, observedAt);
                    Store(id, lastSuccess, FetchCachePolicy.TtlForSuccess());
                    StoreLastSuccessfulLiveResult(id, lastSuccess);
                    return lastSuccess;
                }

                Store(id, result, FetchCachePolicy.TtlForSuccess());
                StoreLastSuccessfulLiveResult(id, result);
                return result;
            }
            catch (ProviderException pe)
            {
                if (id == ProviderId.Antigravity)
                    return StoreAntigravityFailure(provider, pe.Kind, pe.Message, observationSequence);

                if (ShouldReuseLastSuccessfulResult(pe.Kind) && TryGetLastSuccessfulLiveResult(id, out var lastSuccess))
                {
                    var fallback = lastSuccess.AsFailureFallback(
                        observationSequence, DateTimeOffset.Now, pe.Message, pe.Kind == ProviderErrorKind.RateLimited);
                    Store(id, fallback, FetchCachePolicy.TtlForFailure(pe.Kind));
                    UpdateLastSuccessfulLiveFallback(id, fallback);
                    return fallback;
                }

                if (pe.Kind is not ProviderErrorKind.AuthRequired and not ProviderErrorKind.NotInstalled
                    && TryCreateLocalHistoryResult(id, provider, out var localResult))
                {
                    Store(id, localResult, FetchCachePolicy.TtlForFailure(pe.Kind));
                    return localResult;
                }

                var result = UsageResult.Failure(id, pe.Message, provider, pe.Kind);
                Store(id, result, FetchCachePolicy.TtlForFailure(pe.Kind));
                return result;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (id == ProviderId.Antigravity)
                    return StoreAntigravityFailure(provider, null, "Could not read Antigravity quota.", observationSequence);

                if (TryCreateLocalHistoryResult(id, provider, out var localResult))
                {
                    Store(id, localResult, FetchCachePolicy.TtlForFailure(null));
                    return localResult;
                }

                var result = UsageResult.Failure(id, ex.Message, provider);
                Store(id, result, FetchCachePolicy.TtlForFailure(null));
                return result;
            }
        }

        private UsageResult StoreAntigravityFailure(
            IUsageProvider provider, ProviderErrorKind? kind, string message, long sequence)
        {
            // Other and parse failures can also mean the user signed out.
            if (kind == ProviderErrorKind.Timeout &&
                TryGetLastSuccessfulLiveResult(provider.Id, out var previous))
            {
                var fallback = previous.AsFailureFallback(sequence, DateTimeOffset.Now, message);
                Store(provider.Id, fallback, FetchCachePolicy.TtlForFailure(kind));
                UpdateLastSuccessfulLiveFallback(provider.Id, fallback);
                return fallback;
            }

            ForgetLastSuccessfulLiveResult(provider.Id);
            var history = UsageHistoryService.TryLoad(provider.Id, out var localHistory) ? localHistory : null;
            var result = UsageResult.QuotaUnavailable(provider, message, kind, history);
            Store(provider.Id, result, FetchCachePolicy.TtlForFailure(kind));
            return result;
        }

        private async Task<ProviderFetchResult> FetchProviderAsync(IUsageProvider provider, CancellationToken ct)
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
            catch (ProviderException ex)
            {
                NotifyFetchObserver(UsageResult.Failure(provider.Id, ex.Message, provider, ex.Kind));
                throw;
            }
            catch (Exception ex)
            {
                NotifyFetchObserver(UsageResult.Failure(provider.Id, ex.Message, provider));
                throw;
            }

            // Report the provider's actual outcome, before history/cache fallbacks can look successful.
            // Cache hits and restored snapshots never enter this method.
            NotifyFetchObserver(UsageResult.Success(provider.Id, provider, fetch));
            return fetch;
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

        private void Store(ProviderId id, UsageResult result, TimeSpan ttl)
        {
            lock (_lock)
            {
                _cache[id] = new CacheEntry(CacheNow(id), result, ttl);
            }
        }

        private void StoreLastSuccessfulLiveResult(ProviderId id, UsageResult result)
        {
            Dictionary<ProviderId, UsageResult> toPersist;
            lock (_lock)
            {
                if (_snapshotDirectory is null)
                {
                    _lastSuccessfulLiveResults[id] = result;
                    return;
                }

                // Unchanged usage re-stores an equivalent value every poll, so skip the disk write for
                // those — but re-persist periodically anyway, because each write refreshes the SavedAt
                // stamp that UsageSnapshotStore expiry reads. Skipping forever would let a continuously
                // confirmed entry age past MaxRestoreAge and be discarded on the next boot. The older
                // instance stays as the comparison baseline: its age is what triggers the next rewrite.
                // Antigravity results never keep that baseline, so they are written on every live fetch.
                if (id != ProviderId.Antigravity
                    && _lastSuccessfulLiveResults.TryGetValue(id, out var existing)
                    && SameUsage(existing, result)
                    && existing.Fetch is { } existingFetch
                    && DateTimeOffset.Now - existingFetch.FetchedAt < SnapshotRefreshInterval)
                {
                    _lastSuccessfulLiveResults[id] = result;
                    return;
                }

                _lastSuccessfulLiveResults[id] = result;
                toPersist = new Dictionary<ProviderId, UsageResult>(_lastSuccessfulLiveResults);
            }

            // Off the fetch path: persistence is best-effort and must never delay a usage update. Writes
            // are serialized because Save stages through a single shared temp path — two providers
            // persisting concurrently would otherwise interleave the write/move and could leave a
            // truncated file or let an older snapshot land on top of a newer one.
            QueueSnapshotSave(_snapshotDirectory, toPersist);
        }

        /// <summary>
        /// Persists a snapshot set on a background thread, one write at a time. Callers hand off and
        /// return immediately; failures are logged rather than surfaced, since losing a snapshot only
        /// costs the next boot its restored values.
        /// </summary>
        private static void QueueSnapshotSave(string directory, IReadOnlyDictionary<ProviderId, UsageResult> toPersist)
            => _ = Task.Run(async () =>
            {
                await SnapshotWriteGate.WaitAsync().ConfigureAwait(false);
                try
                {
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

        private void UpdateLastSuccessfulLiveFallback(ProviderId id, UsageResult fallback)
        {
            lock (_lock)
            {
                if (_lastSuccessfulLiveResults.ContainsKey(id))
                    _lastSuccessfulLiveResults[id] = fallback;
            }
        }

        /// <summary>Drops the kept values from memory and disk, so they can't come back after a restart.</summary>
        private void ForgetLastSuccessfulLiveResult(ProviderId id)
        {
            Dictionary<ProviderId, UsageResult> toPersist;
            lock (_lock)
            {
                if (!_lastSuccessfulLiveResults.Remove(id) || _snapshotDirectory is null)
                    return;
                toPersist = new Dictionary<ProviderId, UsageResult>(_lastSuccessfulLiveResults);
            }

            QueueSnapshotSave(_snapshotDirectory, toPersist);
        }

        public bool TryGetLastSuccessfulLiveResult(ProviderId id, out UsageResult result)
        {
            lock (_lock)
            {
                if (_lastSuccessfulLiveResults.TryGetValue(id, out var stored) &&
                    (id == ProviderId.Antigravity ? ReusableAntigravityQuota(stored) : stored.AsMemoryCache()) is { } usable)
                {
                    result = usable;
                    return true;
                }
            }

            result = UsageResult.Failure(id, "No successful live result.");
            return false;
        }

        internal Func<DateTimeOffset> AntigravityNow { get; init; } = () => DateTimeOffset.UtcNow;

        private DateTimeOffset CacheNow(ProviderId id)
            => id == ProviderId.Antigravity ? AntigravityNow() : DateTimeOffset.Now;

        /// <summary>
        /// Last confirmed Antigravity quota for the seconds the CLI needs to answer, so the tile never falls
        /// back to "--". The CLI reports no account, so older values come back stale (dimmed) until a live
        /// fetch confirms them.
        /// </summary>
        private UsageResult? ReusableAntigravityQuota(UsageResult stored)
        {
            var now = AntigravityNow();
            return stored.Fetch is { } fetch && IsRecentAntigravityQuota(stored, fetch, now) &&
                AntigravityProvider.CurrentQuota(fetch.Usage, now) is { } current
                    ? stored.AsMemoryCache(now, new ProviderFetchResult(current, fetch.SourceLabel, fetch.FetchedAt))
                    : null;
        }

        private static bool IsRecentAntigravityQuota(UsageResult result, ProviderFetchResult fetch, DateTimeOffset now)
            => now - (result.LastConfirmedAt ?? fetch.FetchedAt) < UsageSnapshotStore.MaxRestoreAge;

        private bool TryGetValidEntry(ProviderId id, out CacheEntry entry)
        {
            if (_cache.TryGetValue(id, out entry!) && entry.IsValid(CacheNow(id)) &&
                (id != ProviderId.Antigravity || entry.Result.Fetch is not { } fetch ||
                    (IsRecentAntigravityQuota(entry.Result, fetch, AntigravityNow()) &&
                        !AntigravityProvider.HasExpiredQuota(fetch.Usage, AntigravityNow()))))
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
            if (!SameWindow(left.Primary, right.Primary)
                || !SameWindow(left.Secondary, right.Secondary)
                || !SameWindow(left.ModelSpecific, right.ModelSpecific)
                || !SameWindow(left.Monthly, right.Monthly)
                || left.LoginMethod != right.LoginMethod
                || left.Email != right.Email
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

        private static bool TryLoadLocalHistorySafe(ProviderId id, out UsageHistory history)
        {
            try
            {
                return UsageHistoryService.TryLoad(id, out history);
            }
            catch (Exception ex)
            {
                Diagnostics.Log.Warning(ex, $"[history] failed to load local history for {id}");
                history = new UsageHistory();
                return false;
            }
        }

        private static UsageResult AttachLocalHistory(ProviderId id, UsageResult result)
        {
            if (result.Fetch?.Usage is not { } usage)
                return result;

            if (usage.UsageHistory is null && TryLoadLocalHistorySafe(id, out var history))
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
            if (!TryLoadLocalHistorySafe(id, out var history))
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
            public bool IsValid(DateTimeOffset now) => now - At < Ttl;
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
        private UsageHistory? LocalHistory { get; init; }
        internal UsageHistory? History => Fetch?.Usage.UsageHistory ?? LocalHistory;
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
        /// <summary>Why the last fetch failed when <see cref="IsStale"/> values are a failure fallback; null otherwise.</summary>
        public string? StaleReason { get; private init; }
        private string? PendingStaleReason { get; init; }
        /// <summary>
        /// When a live fetch last confirmed these values. Differs from FetchedAt (last change) and from a
        /// failure fallback's ObservedAt (the failed attempt).
        /// </summary>
        public DateTimeOffset? LastConfirmedAt { get; private init; }
        internal UsageObservationOrigin ObservationOrigin { get; private init; }
        internal long ObservationSequence { get; private init; }
        internal DateTimeOffset? ObservedAt { get; private init; }
        public bool Ok => Fetch != null;
        public string DisplayName => Provider?.DisplayName ?? Id.ToString();

        public static UsageResult Success(ProviderId id, IUsageProvider provider, ProviderFetchResult fetch)
            => new() { Id = id, Provider = provider, Fetch = fetch };

        public static UsageResult Failure(ProviderId id, string error, IUsageProvider? provider = null, ProviderErrorKind? kind = null)
            => new() { Id = id, Provider = provider, Error = error, ErrorKind = kind };

        internal static UsageResult QuotaUnavailable(IUsageProvider provider, string error, ProviderErrorKind? kind,
            UsageHistory? history)
            => new()
            {
                Id = provider.Id, Provider = provider, Error = error, ErrorKind = kind,
                LocalHistory = history,
            };

        public static UsageResult Pending(ProviderId id, IUsageProvider provider, string message)
            => new() { Id = id, Provider = provider, Error = message, IsPending = true };

        public UsageResult WithSource(ProviderSource? source)
            => new()
            {
                Id = Id,
                Provider = Provider,
                Fetch = Fetch,
                Error = Error,
                ErrorKind = ErrorKind,
                LocalHistory = LocalHistory,
                IsPending = IsPending,
                IsStale = IsStale,
                StaleReason = StaleReason,
                PendingStaleReason = PendingStaleReason,
                LastConfirmedAt = LastConfirmedAt,
                ObservationOrigin = ObservationOrigin,
                ObservationSequence = ObservationSequence,
                ObservedAt = ObservedAt,
                Source = source ?? ProviderSource.Unknown,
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

        internal UsageResult AsMemoryCache(DateTimeOffset? now = null, ProviderFetchResult? fetch = null)
        {
            bool isStale = IsStale;
            string? staleReason = StaleReason;
            if (!isStale && (ObservationOrigin == UsageObservationOrigin.FailureFallback || Id == ProviderId.Antigravity))
            {
                var confirmedAt = LastConfirmedAt ?? Fetch?.FetchedAt;
                if (confirmedAt.HasValue && (now ?? DateTimeOffset.Now) - confirmedAt.Value >= FailureFallbackStaleAfter)
                {
                    isStale = true;
                    staleReason = PendingStaleReason;
                }
            }

            return WithObservation(
                ObservationOrigin switch
                {
                    UsageObservationOrigin.FailureFallback => UsageObservationOrigin.FailureFallback,
                    UsageObservationOrigin.RestoredSnapshot => UsageObservationOrigin.RestoredSnapshot,
                    _ => UsageObservationOrigin.MemoryCache,
                },
                ObservationSequence,
                ObservedAt,
                isStale,
                staleReason,
                fetch);
        }

        /// <summary>
        /// Last good values kept after a failed fetch. Marked stale, so the widget dims them instead of passing
        /// hours-old numbers off as live, once a rate limit makes the outage long or the values outlive
        /// <see cref="FailureFallbackStaleAfter"/>. Antigravity has no account identity, so flag even the first failure.
        /// </summary>
        internal UsageResult AsFailureFallback(long sequence, DateTimeOffset observedAt, string? reason = null, bool rateLimited = false)
        {
            var confirmedAt = LastConfirmedAt ?? Fetch?.FetchedAt ?? observedAt;
            bool isStale = IsStale || rateLimited || Id == ProviderId.Antigravity || observedAt - confirmedAt >= FailureFallbackStaleAfter;
            return WithObservation(UsageObservationOrigin.FailureFallback, sequence, observedAt, isStale, reason);
        }

        internal static readonly TimeSpan FailureFallbackStaleAfter = TimeSpan.FromMinutes(3);

        private UsageResult WithStale(bool isStale)
            => WithObservation(ObservationOrigin, ObservationSequence, ObservedAt, isStale);

        private UsageResult WithObservation(
            UsageObservationOrigin origin,
            long sequence,
            DateTimeOffset? observedAt,
            bool isStale,
            string? staleReason = null,
            ProviderFetchResult? fetch = null)
            => new()
            {
                Id = Id,
                Provider = Provider,
                Fetch = CurrentFetch(fetch ?? Fetch),
                Error = Error,
                ErrorKind = ErrorKind,
                LocalHistory = LocalHistory,
                IsPending = IsPending,
                IsStale = isStale,
                StaleReason = isStale ? staleReason ?? StaleReason ?? PendingStaleReason : null,
                PendingStaleReason = origin == UsageObservationOrigin.FailureFallback ? staleReason ?? PendingStaleReason : null,
                LastConfirmedAt = origin == UsageObservationOrigin.Live ? observedAt : LastConfirmedAt,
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

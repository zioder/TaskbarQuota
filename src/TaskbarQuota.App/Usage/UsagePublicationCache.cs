using System;
using System.Collections.Generic;

namespace TaskbarQuota.Usage;

/// <summary>
/// Suppresses redundant <see cref="UsageCoordinator.StateChanged"/> notifications when consecutive
/// fetches produce the same observable quota snapshot for a provider.
/// </summary>
internal sealed class UsagePublicationCache
{
    private readonly Dictionary<ProviderId, UsageFingerprint> _last = new();
    private readonly object _gate = new();

    private readonly record struct UsageFingerprint(
        bool Ok,
        bool HasPrimaryWindow,
        double PrimaryPercent,
        double? SecondaryPercent,
        string? AccountKey,
        string? Error,
        bool Pending,
        bool Stale,
        long ObservationSequence,
        DateTimeOffset? ObservedAt,
        DateTimeOffset? FetchedAt,
        long UsageHistorySignature,
        int? ResetCreditsSignature,
        ProviderSourceKind SourceKind,
        string? SourceName);

    internal bool ShouldPublish(UsageResult result, bool force)
    {
        if (force)
            return true;

        var fingerprint = Fingerprint(result);
        lock (_gate)
            return !_last.TryGetValue(result.Id, out var prev) || prev != fingerprint;
    }

    internal void RecordPublished(UsageResult result)
    {
        lock (_gate)
            _last[result.Id] = Fingerprint(result);
    }

    internal void Invalidate(ProviderId id)
    {
        lock (_gate)
            _last.Remove(id);
    }

    private static UsageFingerprint Fingerprint(UsageResult result)
    {
        bool hasPrimary = result.Fetch?.Usage.HasPrimaryWindow ?? true;
        double primary = result.Fetch?.Usage.Primary.UsedPercent ?? -1;
        double? secondary = result.Fetch?.Usage.Secondary?.UsedPercent;
        string? accountKey = result.Fetch?.Usage.AccountKey;
        return new(
            result.Ok,
            hasPrimary,
            primary,
            secondary,
            accountKey,
            result.Error,
            result.IsPending,
            result.IsStale,
            result.ObservationSequence,
            result.ObservedAt,
            result.Fetch?.FetchedAt,
            HistorySignature(result.Fetch?.Usage.UsageHistory),
            ResetCreditsSignature(result.Fetch?.Usage.ResetCredits),
            result.Source.Kind,
            result.Source.Name);
    }

    private static int? ResetCreditsSignature(ResetCreditsSnapshot? credits)
    {
        if (credits is null)
            return null;

        var hash = new HashCode();
        hash.Add(credits.AvailableCount);
        hash.Add(credits.CachedAt);
        foreach (var grant in credits.Credits)
        {
            hash.Add(grant.Status);
            hash.Add(grant.GrantedAt);
            hash.Add(grant.ExpiresAt);
        }
        return hash.ToHashCode();
    }

    private static long HistorySignature(UsageHistory? history)
    {
        if (history is null)
            return 0;

        unchecked
        {
            long sig = HashCode.Combine(
                history.Daily.Count,
                history.Today?.Tokens,
                history.Yesterday?.Tokens,
                history.Last7Days?.Tokens);
            if (history.Daily.Count > 0)
            {
                var latest = history.Daily[^1];
                sig = HashCode.Combine(sig, latest.Date, latest.Tokens);
            }

            return sig;
        }
    }
}

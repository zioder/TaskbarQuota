using System;
using TaskbarQuota.Localization;

namespace TaskbarQuota.Usage;

public enum PaceSeverity { Untracked, Healthy, Close, RunningOut, Spent }

public sealed record PaceProjection(
    PaceSeverity Severity,
    double? ProjectedUsedPercent,
    double? IdealPacePercent,
    DateTimeOffset? RunOutAt,
    double? AheadBehindPercent)
{
    public bool HasForecast => ProjectedUsedPercent is not null;
}

public static class QuotaPacing
{
    public static PaceProjection Evaluate(RateWindow window, DateTimeOffset now, bool isSessionWindow = false)
    {
        var used = Math.Clamp(window.UsedPercent, 0, 100);
        if (used >= 100)
            return new(PaceSeverity.Spent, 100, null, now, null);
        if (window.ResetAt is not { } reset || window.WindowMinutes is not > 0 || reset <= now)
            return Untracked();

        var period = TimeSpan.FromMinutes(window.WindowMinutes.Value);
        if (isSessionWindow && used <= 0 && reset - now >= period - TimeSpan.FromSeconds(1))
            return Untracked();
        var start = reset - period;
        var elapsed = now - start;
        if (elapsed < TimeSpan.FromSeconds(Math.Max(60, period.TotalSeconds * .01)))
            return Untracked();

        var progress = Math.Clamp(elapsed.TotalSeconds / period.TotalSeconds, 0, 1);
        if (progress <= 0) return Untracked();
        var projected = used / progress;
        var ideal = progress * 100;
        var delta = (double?)((used / ideal - 1) * 100);
        if (projected <= 90)
            return new(PaceSeverity.Healthy, projected, ideal, null, delta);
        if (used < 5)
            return Untracked();
        if (projected <= 100)
            return new(PaceSeverity.Close, projected, ideal, null, delta);

        DateTimeOffset? runOut = start + TimeSpan.FromSeconds(elapsed.TotalSeconds * 100 / used);
        if (runOut <= now || runOut >= reset) runOut = null;
        return new(PaceSeverity.RunningOut, projected, ideal, runOut, delta);
    }

    public static string? Tooltip(PaceProjection projection, DateTimeOffset now)
    {
        if (projection.Severity == PaceSeverity.Spent)
            return Loc.Get("Pace_LimitReached");
        if (!projection.HasForecast)
            return null;
        return projection.Severity switch
        {
            PaceSeverity.Healthy when projection.ProjectedUsedPercent is { } p
                => Loc.Format("Pace_TooltipHealthy", $"{Math.Max(0, Math.Round(100 - p)):0}") + FormatDelta(projection),
            PaceSeverity.Close when projection.ProjectedUsedPercent is { } p
                => Loc.Format("Pace_TooltipClose", $"{Math.Round(p):0}", FormatSpare(p)),
            PaceSeverity.RunningOut when projection.RunOutAt is { } at
                => Loc.Format("Pace_TooltipRunningOutAt", FormatRelative(at, now), FormatAbsolute(at, now), $"{Math.Round(projection.ProjectedUsedPercent ?? 100):0}"),
            PaceSeverity.RunningOut
                => Loc.Format("Pace_TooltipRunningOutBefore", $"{Math.Round(projection.ProjectedUsedPercent ?? 100):0}"),
            _ => null,
        };
    }

    /// <summary>Short one-line status for cards, e.g. "On pace", "~3% spare", "Runs out today at 3:23 AM". The
    /// longer projection lives in <see cref="Tooltip"/>.</summary>
    public static string? CardText(PaceProjection projection, DateTimeOffset now)
    {
        if (projection.Severity == PaceSeverity.Spent)
            return Loc.Get("Pace_LimitReached");
        if (!projection.HasForecast)
            return null;
        return projection.Severity switch
        {
            PaceSeverity.Healthy => Loc.Get("Pace_OnPace"),
            PaceSeverity.Close when projection.ProjectedUsedPercent is { } p
                => FormatSpare(p),
            PaceSeverity.RunningOut when projection.RunOutAt is { } at
                => Loc.Format("Pace_RunsOutRelative", FormatRelative(at, now)),
            PaceSeverity.RunningOut => Loc.Get("Pace_RunsOutBeforeReset"),
            _ => null,
        };
    }

    public static string? WarningText(PaceProjection projection, DateTimeOffset now)
    {
        if (projection.Severity == PaceSeverity.Spent)
            return Loc.Get("Pace_LimitReached");
        if (projection.Severity == PaceSeverity.RunningOut && projection.RunOutAt is { } at)
            return Loc.Format("Pace_LimitRelative", FormatRelative(at, now));
        if (projection.Severity == PaceSeverity.Close && projection.ProjectedUsedPercent is { } p)
            return FormatSpare(p);
        return null;
    }

    private static string FormatSpare(double projectedUsedPercent)
    {
        var spare = 100 - projectedUsedPercent;
        if (spare <= 0)
            return Loc.Get("Pace_ZeroSpare");
        if (spare < 1)
            return Loc.Get("Pace_LessThanOneSpare");
        return Loc.Format("Pace_ApproxSpare", $"{Math.Round(spare):0}");
    }

    private static PaceProjection Untracked() => new(PaceSeverity.Untracked, null, null, null, null);
    private static string FormatDelta(PaceProjection p)
        => p.AheadBehindPercent is { } d && Math.Abs(d) >= 1
            ? Loc.Format(d < 0 ? "Pace_TooltipDeltaAhead" : "Pace_TooltipDeltaBehind", $"{Math.Abs(d):0}") : string.Empty;
    private static string FormatAbsolute(DateTimeOffset target, DateTimeOffset now)
    {
        var local = target.ToLocalTime();
        var current = now.ToLocalTime();
        if (local.Date == current.Date) return Loc.Format("Pace_TodayAt", $"{local:h:mm tt}");
        if (local.Date == current.Date.AddDays(1)) return Loc.Format("Pace_TomorrowAt", $"{local:h:mm tt}");
        return Loc.Format("Pace_DateAt", $"{local:MMM d}", $"{local:h:mm tt}");
    }

    private static string FormatRelative(DateTimeOffset target, DateTimeOffset now)
    {
        var diff = target - now;
        if (diff <= TimeSpan.Zero) return Loc.Get("Pace_Soon");
        if (diff.TotalDays >= 1) return Loc.Format("Pace_InDaysHours", (int)diff.TotalDays, diff.Hours);
        if (diff.TotalHours >= 1) return Loc.Format("Pace_InHoursMinutes", (int)diff.TotalHours, diff.Minutes);
        return Loc.Format("Pace_InMinutes", Math.Max(1, diff.Minutes));
    }
}

/// <summary>Window lengths providers pass to <see cref="RateWindow"/> so pace can be forecast.</summary>
public static class QuotaWindowLength
{
    public const int FiveHours = 300;
    public const int Daily = 1440;
    public const int Weekly = 10080;

    /// <summary>Length of the billing month that ends at <paramref name="resetAt"/> (one calendar month back),
    /// or null when no reset time is known. Months vary, so this is the real cycle, not a flat 30 days.</summary>
    public static int? Monthly(DateTimeOffset? resetAt)
        => resetAt is { } reset ? (int)Math.Round((reset - reset.AddMonths(-1)).TotalMinutes) : null;
}

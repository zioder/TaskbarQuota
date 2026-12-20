using System;

namespace TaskbarQuota.Usage
{
    /// <summary>
    /// Shared countdown formatting for provider quota reset timestamps.
    /// </summary>
    internal static class ResetTimeFormatter
    {
        public static string? FormatCountdown(DateTimeOffset? resetAt)
            => FormatCountdown(resetAt, DateTimeOffset.UtcNow);

        public static string? FormatCountdown(DateTimeOffset? resetAt, DateTimeOffset now)
        {
            if (resetAt is not DateTimeOffset dt) return null;
            var diff = dt - now;
            if (diff <= TimeSpan.Zero) return "now";
            int hours = (int)diff.TotalHours;
            int mins = diff.Minutes;
            if (hours >= 24)
            {
                int days = hours / 24, remH = hours % 24;
                return remH == 0 ? $"{days}d" : $"{days}d {remH}h";
            }
            if (hours > 0) return mins == 0 ? $"{hours}h" : $"{hours}h {mins}m";
            return $"{mins}m";
        }

        public static string FormatTimeUntil(DateTimeOffset at)
            => FormatTimeUntil(at, DateTimeOffset.Now);

        public static string FormatTimeUntil(DateTimeOffset at, DateTimeOffset now)
        {
            var span = at - now;
            if (span < TimeSpan.Zero) span = TimeSpan.Zero;
            if (span.TotalDays >= 2) return $"{span.TotalDays:0}d";
            if (span.TotalHours >= 1) return $"{(int)span.TotalHours}h {span.Minutes}m";
            return $"{Math.Max(0, (int)span.TotalMinutes)}m";
        }
    }
}

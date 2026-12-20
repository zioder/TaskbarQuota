using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using TaskbarQuota.Diagnostics;
using TaskbarQuota.Interop;
using TaskbarQuota.Localization;

namespace TaskbarQuota.Taskbar
{
    /// <summary>Which monitor edge a taskbar is docked to. Windows terminal taskbars can sit on any
    /// edge; the widget's whole layout (axis, tile orientation, flyout side) follows from this.</summary>
    public enum TaskbarEdge
    {
        Bottom,
        Top,
        Left,
        Right,
    }

    internal static class TaskbarEdgeDetection
    {
        public static bool IsVertical(this TaskbarEdge edge)
            => edge is TaskbarEdge.Left or TaskbarEdge.Right;

        /// <summary>
        /// Classifies a taskbar rect against its monitor rect. Returns false when the taskbar or monitor
        /// rectangle is invalid so callers can avoid misclassifying a right-edge bar as Left during
        /// transient topology updates.
        /// </summary>
        internal static bool TryDetect(RECT taskbar, RECT monitor, out TaskbarEdge edge)
        {
            int width = taskbar.right - taskbar.left;
            int height = taskbar.bottom - taskbar.top;
            if (width <= 0 || height <= 0)
            {
                edge = TaskbarEdge.Bottom;
                return false;
            }

            bool monitorValid = monitor.right > monitor.left && monitor.bottom > monitor.top;
            if (!monitorValid)
            {
                edge = width >= height ? TaskbarEdge.Bottom : TaskbarEdge.Left;
                return false;
            }

            if (width >= height)
            {
                int distBottom = Math.Abs(monitor.bottom - taskbar.bottom);
                int distTop = Math.Abs(taskbar.top - monitor.top);
                edge = distTop < distBottom ? TaskbarEdge.Top : TaskbarEdge.Bottom;
                return true;
            }

            int distLeft = Math.Abs(taskbar.left - monitor.left);
            int distRight = Math.Abs(monitor.right - taskbar.right);
            edge = distRight < distLeft ? TaskbarEdge.Right : TaskbarEdge.Left;
            return true;
        }

        internal static TaskbarEdge Detect(RECT taskbar, RECT monitor)
        {
            TryDetect(taskbar, monitor, out var edge);
            return edge;
        }
    }

    internal readonly record struct DisplayIdentity(
        string DisplayKey, string GdiDeviceName, bool IsPrimary,
        string LegacyDisplayKey = "", string LegacySuffixedDisplayKey = "");

    internal readonly record struct TaskbarWindowTarget(
        IntPtr Handle,
        bool IsPrimary,
        string DisplayKey,
        string GdiDeviceName = "",
        IntPtr Monitor = default,
        RECT Bounds = default,
        string LegacyDisplayKey = "",
        string LegacySuffixedDisplayKey = "",
        TaskbarEdge Edge = TaskbarEdge.Bottom,
        bool EdgeKnown = true)
    {
        internal const string PrimaryClassName = "Shell_TrayWnd";
        internal const string SecondaryClassName = "Shell_SecondaryTrayWnd";

        public int DisplayNumber
        {
            get
            {
                int fromGdi = TryGetDisplayNumber(GdiDeviceName);
                return fromGdi > 0 ? fromGdi : TryGetDisplayNumber(DisplayKey);
            }
        }

        public DisplayIdentity ToIdentity()
            => new(DisplayKey, GdiDeviceName, IsPrimary, LegacyDisplayKey, LegacySuffixedDisplayKey);

        public static bool TryFindAll(out IReadOnlyList<TaskbarWindowTarget> result)
        {
            var targets = new List<TaskbarWindowTarget>();
            var gc = GCHandle.Alloc(targets);
            bool success;
            try
            {
                success = User32.EnumWindows(EnumTaskbarWindow, GCHandle.ToIntPtr(gc));
            }
            finally
            {
                gc.Free();
            }

            var canonical = SelectCanonicalTaskbars(targets);
            result = OrderForDisplay(canonical);
            return success;
        }

        public string GetPositionPath()
            => GetPositionPath(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TaskbarQuota"));

        internal string GetPositionPath(string directory)
        {
            string baseFileName = BuildPositionFileName(DisplayKey);
            if (Edge.IsVertical())
            {
                // Keep vertical layouts in a dedicated file set so dragging or resetting on a
                // left/right taskbar never overwrites the user's saved horizontal positions/order.
                return Path.Combine(directory, baseFileName + ".vertical");
            }

            string path = Path.Combine(directory, baseFileName);

            // Prefer layouts saved by earlier PR builds over the original GDI-keyed layout.
            foreach (string legacyKey in new[] { LegacySuffixedDisplayKey, LegacyDisplayKey })
            {
                if (legacyKey.Length > 0 && !string.Equals(legacyKey, DisplayKey, StringComparison.OrdinalIgnoreCase))
                    MigratePositionFiles(Path.Combine(directory, BuildPositionFileName(legacyKey)), path);
            }

            string gdiKey = SanitizeDisplayToken(GdiDeviceName);
            if (gdiKey.Length > 0 && !string.Equals(gdiKey, DisplayKey, StringComparison.OrdinalIgnoreCase))
                MigratePositionFiles(Path.Combine(directory, BuildPositionFileName(gdiKey)), path);

            if (IsPrimary)
                MigratePositionFiles(Path.Combine(directory, "taskbar-widget-position.txt"), path);

            return path;
        }

        internal static bool IsTaskbarClassName(string className, out bool isPrimary)
        {
            isPrimary = string.Equals(className, PrimaryClassName, StringComparison.Ordinal);
            return isPrimary || string.Equals(className, SecondaryClassName, StringComparison.Ordinal);
        }

        internal static string SanitizeDisplayToken(string? value)
        {
            var builder = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(value))
            {
                foreach (char c in value)
                {
                    if (char.IsLetterOrDigit(c) || c is '-' or '_')
                        builder.Append(c);
                }
            }

            return builder.ToString();
        }

        internal static string BuildDisplayKey(string? displayId, RECT bounds)
            => BuildDisplayKey(displayId, monitorInterfaceName: null, bounds);

        internal static string BuildDisplayKey(string? displayId, string? monitorInterfaceName, RECT bounds)
        {
            // Windows registers this interface per monitor instance. Hash the complete path
            // (including separators) to retain its identity in a bounded, file-safe key.
            if (!string.IsNullOrWhiteSpace(monitorInterfaceName))
                return "MONITOR_" + Convert.ToHexString(SHA256.HashData(
                    Encoding.UTF8.GetBytes(monitorInterfaceName.Trim().ToUpperInvariant())));

            string sanitized = SanitizeDisplayToken(displayId);
            return sanitized.Length > 0
                ? sanitized
                : string.Create(
                    CultureInfo.InvariantCulture,
                    $"{bounds.left}_{bounds.top}_{bounds.right}_{bounds.bottom}");
        }

        internal static string BuildPositionFileName(string displayKey)
            => $"taskbar-widget-position-{displayKey}.txt";

        internal static int TryGetDisplayNumber(string? displayKey)
        {
            const string prefix = "DISPLAY";
            if (string.IsNullOrWhiteSpace(displayKey)
                || !displayKey.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return 0;
            }

            return int.TryParse(
                displayKey.AsSpan(prefix.Length),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out int number)
                    ? number
                    : 0;
        }

        internal static string FormatScreenLabel(int ordinal, bool isPrimary, bool includePrimarySuffix = true)
        {
            string label = Loc.Format("Screen_Number", Math.Max(1, ordinal));
            return includePrimarySuffix && isPrimary ? Loc.Format("Screen_Primary", label) : label;
        }

        internal static string GetDisplayLabel(string displayKey)
            => GetDisplayLabel(displayKey, liveTargets: null);

        internal static string GetDisplayLabel(string displayKey, IReadOnlyList<TaskbarWindowTarget>? liveTargets)
        {
            if (displayKey == WidgetSettingsService.AllDisplaysPinDestination)
                return Loc.Get("Screen_All");

            if (liveTargets is { Count: > 0 })
            {
                var ordered = OrderForDisplay(liveTargets);
                for (int i = 0; i < ordered.Count; i++)
                {
                    if (MatchesIdentity(ordered[i].ToIdentity(), displayKey))
                        return FormatScreenLabel(i + 1, ordered[i].IsPrimary, includePrimarySuffix: false);
                }
            }

            int number = TryGetDisplayNumber(displayKey);
            return number > 0 ? Loc.Format("Screen_Number", number) : Loc.Get("Screen_This");
        }

        internal static IReadOnlyList<TaskbarWindowTarget> OrderForDisplay(
            IEnumerable<TaskbarWindowTarget> targets)
            => targets
                .OrderByDescending(target => target.IsPrimary)
                .ThenBy(target => target.Bounds.left)
                .ThenBy(target => target.Bounds.top)
                .ThenBy(target => target.DisplayKey, StringComparer.OrdinalIgnoreCase)
                .ToList();

        /// <summary>
        /// Keeps one taskbar per monitor so leftover Explorer <c>Shell_SecondaryTrayWnd</c> windows
        /// do not appear as extra screens.
        /// </summary>
        internal static IReadOnlyList<TaskbarWindowTarget> SelectCanonicalTaskbars(
            IEnumerable<TaskbarWindowTarget> candidates)
        {
            var chosen = new List<TaskbarWindowTarget>();
            foreach (var group in candidates
                .Where(IsUsableCandidate)
                .GroupBy(target => target.Monitor))
            {
                chosen.Add(group
                    .OrderByDescending(target => target.IsPrimary)
                    .ThenByDescending(target => DisplayArea(target.Bounds))
                    .First());
            }

            // Older builds used model/driver IDs, sometimes shared by multiple monitors.
            // Only offer an unqualified legacy alias when it has one possible live owner.
            var legacyCounts = chosen.Where(target => target.LegacyDisplayKey.Length > 0)
                .GroupBy(target => target.LegacyDisplayKey, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
            return chosen.Select(target => target.LegacyDisplayKey.Length > 0
                    && legacyCounts[target.LegacyDisplayKey] > 1
                ? target with { LegacyDisplayKey = string.Empty }
                : target).ToList();
        }

        /// <summary>
        /// Maps a persisted GDI name such as <c>DISPLAY2</c> onto the current monitor identity.
        /// Windows increments <c>\\.\DISPLAYn</c> across driver resets, so last session's
        /// DISPLAY2 is often today's DISPLAY7 on the same physical screen.
        /// </summary>
        internal static string ResolvePersistedDisplayKey(
            string? persisted,
            IReadOnlyList<DisplayIdentity> live)
        {
            if (string.IsNullOrWhiteSpace(persisted) || live.Count == 0)
                return persisted?.Trim() ?? string.Empty;

            string key = persisted.Trim();
            if (key == WidgetSettingsService.AllDisplaysPinDestination)
                return key;

            foreach (var item in live)
            {
                if (MatchesIdentity(item, key))
                    return item.DisplayKey;
            }

            int persistedNumber = TryGetDisplayNumber(key);
            if (persistedNumber == 1)
            {
                foreach (var item in live)
                {
                    if (item.IsPrimary)
                        return item.DisplayKey;
                }
            }

            if (persistedNumber > 1)
            {
                DisplayIdentity? secondary = null;
                foreach (var item in live)
                {
                    if (item.IsPrimary)
                        continue;
                    if (secondary is not null)
                        return key;
                    secondary = item;
                }

                if (secondary is { } onlySecondary)
                    return onlySecondary.DisplayKey;
            }

            return key;
        }

        internal static bool TryMigratePersistedKey(
            string persisted,
            IReadOnlyList<DisplayIdentity> live,
            out string resolved)
        {
            // The primary/sole-secondary heuristics are temporary routing fallbacks, not proof
            // of identity. Persisting one during an incomplete scan loses the original choice.
            resolved = persisted;
            if (string.IsNullOrWhiteSpace(persisted))
                return false;
            foreach (var item in live)
            {
                if (MatchesIdentity(item, persisted.Trim()))
                {
                    resolved = item.DisplayKey;
                    return !string.Equals(resolved, persisted, StringComparison.OrdinalIgnoreCase);
                }
            }

            return false;
        }

        internal static string GetDisplayKeyForWindow(
            IntPtr hwnd,
            IReadOnlyList<TaskbarWindowTarget>? liveTargets = null)
        {
            if (hwnd == IntPtr.Zero || !User32.IsWindow(hwnd))
                return string.Empty;

            var monitor = User32.MonitorFromWindow(hwnd, MonitorFromFlags.MONITOR_DEFAULTTONULL);
            if (monitor == IntPtr.Zero)
                return string.Empty;

            if (liveTargets is null)
                TryFindAll(out liveTargets);
            string canonicalKey = GetDisplayKeyForMonitor(monitor, liveTargets);
            if (canonicalKey.Length > 0)
                return canonicalKey;

            var info = MONITORINFOEX.Create();
            if (!User32.GetMonitorInfo(monitor, ref info))
                return string.Empty;

            return BuildDisplayKey(
                info.szDevice,
                TryGetMonitorDeviceId(info.szDevice),
                info.rcMonitor);
        }

        internal static string GetDisplayKeyForMonitor(
            IntPtr monitor,
            IReadOnlyList<TaskbarWindowTarget> liveTargets)
        {
            if (monitor != IntPtr.Zero)
            {
                foreach (var target in liveTargets)
                {
                    if (target.Monitor == monitor)
                        return target.DisplayKey;
                }
            }

            return string.Empty;
        }

        internal static string TryGetMonitorDeviceId(string? gdiDeviceName)
        {
            if (string.IsNullOrWhiteSpace(gdiDeviceName))
                return string.Empty;

            var device = DISPLAY_DEVICE.Create();
            for (uint index = 0; User32.EnumDisplayDevices(
                gdiDeviceName, index, ref device, User32.EDD_GET_DEVICE_INTERFACE_NAME); index++)
            {
                if ((device.StateFlags & User32.DISPLAY_DEVICE_ACTIVE) != 0)
                    return device.DeviceID;
                device = DISPLAY_DEVICE.Create();
            }

            return string.Empty;
        }

        private static bool MatchesIdentity(DisplayIdentity identity, string key)
            => string.Equals(identity.DisplayKey, key, StringComparison.OrdinalIgnoreCase)
                || (identity.LegacyDisplayKey.Length > 0
                    && string.Equals(identity.LegacyDisplayKey, key, StringComparison.OrdinalIgnoreCase))
                || (identity.LegacySuffixedDisplayKey.Length > 0
                    && string.Equals(identity.LegacySuffixedDisplayKey, key, StringComparison.OrdinalIgnoreCase))
                || string.Equals(identity.GdiDeviceName, key, StringComparison.OrdinalIgnoreCase)
                || string.Equals(
                    SanitizeDisplayToken(identity.GdiDeviceName),
                    SanitizeDisplayToken(key),
                    StringComparison.OrdinalIgnoreCase);

        private static bool IsUsableCandidate(TaskbarWindowTarget target)
            => target.Monitor != IntPtr.Zero
                && target.Bounds.right > target.Bounds.left
                && target.Bounds.bottom > target.Bounds.top;

        private static int DisplayArea(RECT bounds)
            => Math.Max(0, bounds.right - bounds.left) * Math.Max(0, bounds.bottom - bounds.top);

        private static bool EnumTaskbarWindow(IntPtr hwnd, IntPtr lParam)
        {
            var builder = new StringBuilder(64);
            User32.GetClassName(hwnd, builder, builder.Capacity);
            if (!IsTaskbarClassName(builder.ToString(), out bool isPrimary)
                || !User32.IsWindow(hwnd)
                || IsCloaked(hwnd)
                || GCHandle.FromIntPtr(lParam).Target is not List<TaskbarWindowTarget> targets)
            {
                return true;
            }

            var monitor = User32.MonitorFromWindow(hwnd, MonitorFromFlags.MONITOR_DEFAULTTONULL);
            if (monitor == IntPtr.Zero)
                return true;

            var bounds = GetBounds(hwnd);
            if (bounds.right <= bounds.left || bounds.bottom <= bounds.top)
                return true;

            var info = MONITORINFOEX.Create();
            string gdiDevice = User32.GetMonitorInfo(monitor, ref info)
                ? info.szDevice
                : string.Empty;
            var keyBounds = info.rcMonitor.right > info.rcMonitor.left ? info.rcMonitor : bounds;
            string gdiKey = SanitizeDisplayToken(gdiDevice);
            var legacyDevice = DISPLAY_DEVICE.Create();
            string legacyKey = gdiDevice.Length > 0
                && User32.EnumDisplayDevices(gdiDevice, 0, ref legacyDevice, 0)
                    ? SanitizeDisplayToken(legacyDevice.DeviceID)
                    : string.Empty;
            bool edgeKnown = TaskbarEdgeDetection.TryDetect(bounds, info.rcMonitor, out var edge);
            targets.Add(new TaskbarWindowTarget(
                hwnd,
                isPrimary,
                BuildDisplayKey(gdiDevice, TryGetMonitorDeviceId(gdiDevice), keyBounds),
                gdiKey,
                monitor,
                bounds,
                legacyKey,
                legacyKey.Length > 0 && gdiKey.Length > 0 ? $"{legacyKey}_{gdiKey}" : string.Empty,
                edge,
                edgeKnown));
            return true;
        }

        private static bool IsCloaked(IntPtr hwnd)
            => DwmApi.DwmGetWindowAttribute(hwnd, DwmApi.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0
                && cloaked != 0;

        private static RECT GetBounds(IntPtr hwnd)
            => User32.GetWindowRect(hwnd, out var bounds) ? bounds : default;

        private static void MigratePositionFiles(string sourcePath, string destinationPath)
        {
            string migrationMarker = destinationPath + ".migrated";
            if (File.Exists(migrationMarker))
                return;

            try
            {
                // An earlier identity may already have migrated and then had its layout reset.
                // Carry that completion forward even when no layout files remain to copy.
                bool foundSource = File.Exists(sourcePath + ".migrated");
                foreach (string suffix in new[] { "", ".order", ".activity", ".activity.manual" })
                {
                    string source = sourcePath + suffix;
                    string destination = destinationPath + suffix;
                    if (!File.Exists(source))
                        continue;

                    foundSource = true;
                    // Preserve the original for retries and older app versions. Never overwrite
                    // a position the user has already saved under the new monitor identity.
                    if (!File.Exists(destination))
                        File.Copy(source, destination);
                }

                // A later user reset may delete a position or manual-position marker. Do not
                // restore those deliberately removed files the next time the host is created.
                if (foundSource)
                    File.WriteAllText(migrationMarker, "1");
            }
            catch (Exception ex)
            {
                Log.Warning(ex, $"Could not migrate taskbar layout {Path.GetFileName(sourcePath)}");
            }
        }
    }
}

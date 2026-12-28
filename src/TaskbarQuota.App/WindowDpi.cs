using System;
using TaskbarQuota.Interop;
using Windows.Graphics;

namespace TaskbarQuota
{
    internal static class WindowDpi
    {
        public const uint StandardDpi = 96;

        public static int ToPhysical(double logicalValue, double rasterizationScale)
            => (int)Math.Round(logicalValue * rasterizationScale);

        public static SizeInt32 ToPhysicalSize(double logicalWidth, double logicalHeight, double rasterizationScale)
            => new(ToPhysical(logicalWidth, rasterizationScale), ToPhysical(logicalHeight, rasterizationScale));

        public static uint GetEffectiveDpiForMonitor(IntPtr monitor)
        {
            if (monitor == IntPtr.Zero)
                return 0;

            try
            {
                return Shcore.GetDpiForMonitor(monitor, Shcore.MDT_EFFECTIVE_DPI, out uint dpiX, out _) == 0
                    ? dpiX
                    : 0;
            }
            catch
            {
                return 0;
            }
        }

        public static uint GetEffectiveDpiForWindowMonitor(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero)
                return 0;

            var monitor = User32.MonitorFromWindow(hwnd, MonitorFromFlags.MONITOR_DEFAULTTONEAREST);
            var monitorDpi = GetEffectiveDpiForMonitor(monitor);
            return monitorDpi > 0 ? monitorDpi : User32.GetDpiForWindow(hwnd);
        }

        public static uint GetEffectiveDpiForPrimaryMonitor()
        {
            var monitor = User32.MonitorFromPoint(default, MonitorFromFlags.MONITOR_DEFAULTTOPRIMARY);
            return GetEffectiveDpiForMonitor(monitor);
        }

        public static bool IsDpiMismatch(uint windowDpi, double? xamlRasterizationScale, uint expectedDpi)
        {
            if (expectedDpi == 0)
                return false;

            if (windowDpi > 0 && windowDpi != expectedDpi)
                return true;

            if (xamlRasterizationScale is > 0 and var scale)
            {
                int xamlDpi = (int)Math.Round(scale * StandardDpi);
                if (Math.Abs(xamlDpi - (int)expectedDpi) > 1)
                    return true;
            }

            return false;
        }

        public static double ResolveScaleForMonitor(
            double? xamlRasterizationScale,
            uint windowDpi,
            uint targetMonitorDpi)
        {
            if (targetMonitorDpi > 0)
                return targetMonitorDpi / (double)StandardDpi;

            if (xamlRasterizationScale is > 0 and var scale)
                return scale;

            return windowDpi > 0 ? windowDpi / (double)StandardDpi : 1d;
        }
    }
}

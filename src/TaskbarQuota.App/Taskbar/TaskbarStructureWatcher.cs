using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using global::Interop.UIAutomationClient;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using TaskbarQuota.Interop;

namespace TaskbarQuota.Taskbar
{

    internal sealed class TaskbarStructureWatcher : IDisposable
    {
        private const string WidgetsButtonAutomationId = "WidgetsButton";

        private readonly IntPtr hwndTaskbar;
        private readonly IntPtr hwndReBar;
        private Timer? _timer;
        private IUIAutomation? _automation;
        private RECT? _lastWidgetsButtonRect;
        private DateTime _lastWidgetsButtonRectAt = DateTime.MinValue;
        private static readonly TimeSpan WidgetsButtonRectMaxAge = TimeSpan.FromSeconds(30);
        private List<RECT>? _lastTaskButtonRects;
        private DateTime _lastTaskButtonRectsAt = DateTime.MinValue;
        private static readonly TimeSpan TaskButtonRectsMaxAge = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan GeometryCacheTtl = TimeSpan.FromSeconds(1);
        private volatile int _geometryGeneration;
        private int _widgetsRectCommittedGeneration = -1;
        private int _taskRectsCommittedGeneration = -1;
        private int _widgetsScanId;
        private int _taskRectsScanId;

        private bool widgetsButtonEnabled;
        private bool taskbarCentered;
        private bool taskbarHidden;

        public event EventHandler<TaskbarChangedEventArgs>? TaskbarChangedNotificationCompleted;

        public TaskbarStructureWatcher(IntPtr hwndTaskbar, IntPtr hwndReBar)
        {
            this.hwndTaskbar = hwndTaskbar;
            this.hwndReBar = hwndReBar;

            widgetsButtonEnabled = SystemInfos.IsTaskBarWidgetsEnabled();
            taskbarCentered = SystemInfos.IsTaskBarCentered();
            taskbarHidden = IsTaskbarHidden();

            _timer = new Timer(_ => Poll(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
        }

        private void Poll()
        {
            try
            {
                bool isWidgets = SystemInfos.IsTaskBarWidgetsEnabled();
                bool isCentered = SystemInfos.IsTaskBarCentered();
                bool isHidden = IsTaskbarHidden();

                var reason = DetectChangeReason(
                    widgetsButtonEnabled,
                    taskbarCentered,
                    taskbarHidden,
                    isWidgets,
                    isCentered,
                    isHidden);
                if (reason == TaskbarChangeReason.None)
                    return;

                _geometryGeneration++;

                // Commit one coherent snapshot. If several shell properties changed together, the priority
                // reason still describes the refresh while the next poll sees the complete new baseline.
                widgetsButtonEnabled = isWidgets;
                taskbarCentered = isCentered;
                taskbarHidden = isHidden;

                TaskbarChangedNotificationCompleted?.Invoke(this, new TaskbarChangedEventArgs
                {
                    Reason = reason,
                    IsTaskbarHidden = taskbarHidden,
                    IsTaskbarCentered = taskbarCentered,
                    IsTaskbarWidgetsEnabled = widgetsButtonEnabled,
                });
            }
            catch { /* best-effort */ }
        }

        internal static TaskbarChangeReason DetectChangeReason(
            bool previousWidgets,
            bool previousCentered,
            bool previousHidden,
            bool currentWidgets,
            bool currentCentered,
            bool currentHidden)
        {
            if (currentWidgets != previousWidgets)
                return TaskbarChangeReason.WidgetsButton;
            if (currentCentered != previousCentered)
                return TaskbarChangeReason.Alignment;
            if (currentHidden != previousHidden)
                return TaskbarChangeReason.Visibility;
            return TaskbarChangeReason.None;
        }

        /// <summary>
        /// Screen bounds (physical px) of the taskbar Widgets button via UI Automation, or null when it
        /// can't be found (disabled, or the tree isn't ready). Runs off the UI thread — the UIA cross-
        /// process walk can block. Lets the default anchor sit clear of the Widgets pill (issue #10).
        /// </summary>
        public Task<RECT?> GetWidgetsButtonRectAsync() => Task.Run(TryGetWidgetsButtonRect);

        private RECT? TryGetWidgetsButtonRect()
        {
            if (hwndTaskbar == IntPtr.Zero || !SystemInfos.IsTaskBarWidgetsEnabled())
                return null;

            if (_lastWidgetsButtonRect is { } widgetsCached
                && DateTime.UtcNow - _lastWidgetsButtonRectAt < GeometryCacheTtl
                && _widgetsRectCommittedGeneration == _geometryGeneration)
                return widgetsCached;

            int generation = _geometryGeneration;
            int scanId = Interlocked.Increment(ref _widgetsScanId);
            IUIAutomationElement? root = null;
            IUIAutomationCondition? condition = null;
            IUIAutomationElement? button = null;
            try
            {
                _automation ??= new CUIAutomation();
                root = _automation.ElementFromHandle(hwndTaskbar);
                if (root is null)
                    return CachedWidgetsButtonRect();

                condition = _automation.CreatePropertyCondition(
                    UIA_PropertyIds.UIA_AutomationIdPropertyId, WidgetsButtonAutomationId);
                button = root.FindFirst(TreeScope.TreeScope_Descendants, condition);
                if (button is null)
                    return CachedWidgetsButtonRect();

                var r = button.CurrentBoundingRectangle;
                if (r.right <= r.left || r.bottom <= r.top)
                    return CachedWidgetsButtonRect();

                var rect = new RECT { left = r.left, top = r.top, right = r.right, bottom = r.bottom };
                // The Widgets flyout hosts a "WidgetsButton" element of its own; that one floats above the
                // bar and its x-span covers the whole left half, which would wipe out every left-hand gap.
                if (!IsOnTaskbarBand(rect))
                    return CachedWidgetsButtonRect();

                if (!TryCommitWidgetsRect(scanId, generation, rect))
                    return CachedWidgetsButtonRect() ?? _lastWidgetsButtonRect;

                return rect;
            }
            catch (Exception ex)
            {
                // Cross-process UIA reads fail intermittently (shell busy, tree rebuilding). Returning null
                // here makes the caller anchor the widget at x=0 — right on top of the weather/Widgets pill.
                // Fall back to the last known-good rect so a transient failure never causes the overlap (#17).
                Diagnostics.Log.Debug($"widgets-button UIA lookup failed: {ex.Message}");
                _automation = null;
                return CachedWidgetsButtonRect();
            }
            finally
            {
                ReleaseCom(button);
                ReleaseCom(condition);
                ReleaseCom(root);
            }
        }

        private RECT? CachedWidgetsButtonRect()
            => _lastWidgetsButtonRect is { } rect && DateTime.UtcNow - _lastWidgetsButtonRectAt < WidgetsButtonRectMaxAge
                ? rect
                : null;

        /// <summary>
        /// Screen bounds (physical px) of every Button in the taskbar UIA tree — the running-app icons plus
        /// system buttons (Start, Search, Widgets, tray). On Win11 the app icons are XAML, not classic
        /// MSTask* child windows, so an HWND scan can't see them; treating each button rect as an obstacle
        /// keeps the widget from ever landing on top of the app cluster (issue #17). Falls back to the last
        /// good set on transient UIA failure.
        /// </summary>
        public Task<List<RECT>?> GetTaskbarButtonRectsAsync(bool force = false)
            => Task.Run(() => TryGetTaskbarButtonRects(force));

        private List<RECT>? TryGetTaskbarButtonRects(bool force)
        {
            if (hwndTaskbar == IntPtr.Zero)
                return CachedTaskButtonRects();

            if (!force && _lastTaskButtonRects is { } cached
                && DateTime.UtcNow - _lastTaskButtonRectsAt < GeometryCacheTtl
                && _taskRectsCommittedGeneration == _geometryGeneration)
                return cached;

            int generation = _geometryGeneration;
            int scanId = Interlocked.Increment(ref _taskRectsScanId);
            IUIAutomationElement? root = null;
            IUIAutomationCondition? condition = null;
            IUIAutomationElementArray? buttons = null;
            try
            {
                _automation ??= new CUIAutomation();
                root = _automation.ElementFromHandle(hwndTaskbar);
                if (root is null)
                    return CachedTaskButtonRects();

                condition = _automation.CreatePropertyCondition(
                    UIA_PropertyIds.UIA_ControlTypePropertyId, UIA_ControlTypeIds.UIA_ButtonControlTypeId);
                buttons = root.FindAll(TreeScope.TreeScope_Descendants, condition);
                if (buttons is null)
                    return CachedTaskButtonRects();

                var rects = new List<RECT>(buttons.Length);
                for (int i = 0; i < buttons.Length; i++)
                {
                    IUIAutomationElement? button = null;
                    try
                    {
                        button = buttons.GetElement(i);
                        // Nút trong cửa sổ Agent Activity cũng nằm dưới cây UIA của taskbar.
                        if (button.CurrentProcessId == Environment.ProcessId)
                            continue;
                        var r = button.CurrentBoundingRectangle;
                        if (r.right <= r.left || r.bottom <= r.top)
                            continue;

                        var rect = new RECT { left = r.left, top = r.top, right = r.right, bottom = r.bottom };
                        // The taskbar UIA tree also carries buttons that are not ON the bar: the Widgets/weather
                        // flyout, the hidden-icons overflow popup, jump lists and tooltips all hang off the same
                        // root. Their bounds sit above the taskbar but span wide horizontal ranges, so treating
                        // them as obstacles erases whole zones and the widget can no longer be dragged into them
                        // (issue #21 follow-up: drag moved right but never left while the Widgets flyout tree was
                        // present). Keep only elements that actually live in the taskbar band.
                        if (!IsOnTaskbarBand(rect))
                            continue;

                        rects.Add(rect);
                    }
                    finally
                    {
                        ReleaseCom(button);
                    }
                }

                if (!TryCommitTaskRects(scanId, generation, rects))
                    return CachedTaskButtonRects() ?? _lastTaskButtonRects;

                return rects;
            }
            catch (Exception ex)
            {
                Diagnostics.Log.Debug($"taskbar-button UIA scan failed: {ex.Message}");
                _automation = null;
                return CachedTaskButtonRects();
            }
            finally
            {
                ReleaseCom(buttons);
                ReleaseCom(condition);
                ReleaseCom(root);
            }
        }

        /// <summary>
        /// True when <paramref name="rect"/> vertically belongs to the taskbar itself rather than to a popup
        /// hosted in the same UIA tree. Requires most of the element's height to fall inside the bar, which
        /// keeps genuine bar items (a pixel or two of rounding outside) and drops flyout content above it.
        /// </summary>
        private bool IsOnTaskbarBand(RECT rect)
        {
            if (!User32.GetWindowRect(hwndTaskbar, out var bar) || bar.bottom <= bar.top)
                return true;

            // On a left/right bar the band is horizontal (popups hang off the inner edge, to the
            // side of the bar) instead of vertical.
            return bar.right - bar.left < bar.bottom - bar.top
                ? TaskBarWidget.IsInHorizontalBand(rect, bar.left, bar.right)
                : TaskBarWidget.IsInVerticalBand(rect, bar.top, bar.bottom);
        }

        private List<RECT>? CachedTaskButtonRects()
            => _lastTaskButtonRects is { } rects && DateTime.UtcNow - _lastTaskButtonRectsAt < TaskButtonRectsMaxAge
                ? rects
                : null;

        private bool TryCommitWidgetsRect(int scanId, int generation, RECT rect)
        {
            if (generation != _geometryGeneration)
                return false;
            if (scanId != Volatile.Read(ref _widgetsScanId))
                return false;

            _lastWidgetsButtonRect = rect;
            _lastWidgetsButtonRectAt = DateTime.UtcNow;
            _widgetsRectCommittedGeneration = generation;
            return true;
        }

        private bool TryCommitTaskRects(int scanId, int generation, List<RECT> rects)
        {
            if (generation != _geometryGeneration)
                return false;
            if (scanId != Volatile.Read(ref _taskRectsScanId))
                return false;

            _lastTaskButtonRects = rects;
            _lastTaskButtonRectsAt = DateTime.UtcNow;
            _taskRectsCommittedGeneration = generation;
            return true;
        }

        private bool IsTaskbarHidden()
        {
            IntPtr p = User32.GetProp(hwndTaskbar, "IsAutoHideEnabled");
            if (p != (IntPtr)1) return false;
            WindowId id = Win32Interop.GetWindowIdFromWindow(hwndTaskbar);
            var area = DisplayArea.GetFromWindowId(id, DisplayAreaFallback.Primary);
            User32.GetWindowRect(hwndTaskbar, out var rect);
            return IsAutoHideTaskbarOffscreen(rect, area.OuterBounds);
        }

        internal static bool IsAutoHideTaskbarOffscreen(int taskbarBottom, int displayTop, int displayHeight)
            => taskbarBottom > displayTop + displayHeight;

        /// <summary>Edge-aware auto-hide test: an auto-hidden bar slides partly or completely past its
        /// display's edge (typically leaving a 2px activation strip inside the display).</summary>
        internal static bool IsAutoHideTaskbarOffscreen(RECT taskbar, Windows.Graphics.RectInt32 bounds)
        {
            int width = taskbar.right - taskbar.left;
            int height = taskbar.bottom - taskbar.top;
            if (width <= 0 || height <= 0)
                return false;

            int displayRight = bounds.X + bounds.Width;
            int displayBottom = bounds.Y + bounds.Height;
            if (width < height)
            {
                return taskbar.left < bounds.X
                    || taskbar.right > displayRight
                    || taskbar.top < bounds.Y
                    || taskbar.bottom > displayBottom;
            }

            return taskbar.top < bounds.Y || taskbar.bottom > displayBottom;
        }

        private static void ReleaseCom(object? obj)
        {
            if (obj is null)
                return;
            try
            {
                if (System.Runtime.InteropServices.Marshal.IsComObject(obj))
                    System.Runtime.InteropServices.Marshal.ReleaseComObject(obj);
            }
            catch { }
        }

        public void Dispose()
        {
            _timer?.Dispose();
            _timer = null;
            _automation = null;
        }
    }

    public sealed class TaskbarChangedEventArgs : EventArgs
    {
        public TaskbarChangeReason Reason { get; init; }
        public bool IsTaskbarHidden { get; init; }
        public bool IsTaskbarCentered { get; init; }
        public bool IsTaskbarWidgetsEnabled { get; init; }
    }

    public enum TaskbarChangeReason { None, Alignment, Visibility, WidgetsButton, TabletMode, Other }
}

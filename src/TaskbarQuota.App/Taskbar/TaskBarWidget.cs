using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics;
using Windows.System;
using TaskbarQuota.Controls;
using TaskbarQuota.Diagnostics;
using TaskbarQuota.Interop;
using TaskbarQuota.Usage;
using TaskbarQuota.AgentActivity;
using Anim = Microsoft.UI.Xaml.Media.Animation;

namespace TaskbarQuota.Taskbar
{
    /// <summary>
    /// Hosts a XAML island inside the Windows taskbar by SetParent-ing a layered popup window into
    /// a primary or secondary taskbar. Auto-positions next to the system tray on the primary taskbar and
    /// at the free outer edge on secondary taskbars. Adapted from Awqat-Salaat's TaskBarWidget.
    /// </summary>
    internal sealed class TaskBarWidget : IDisposable
    {
        private const string ReBarWindow32ClassName = "ReBarWindow32";
        private const string NotificationAreaClassName = "TrayNotifyWnd";
        private const string WidgetsButtonAutomationId = "WidgetsButton";
        private const int DefaultWidgetHostWidth = 172;
        private const int TrayClearanceLogicalPx = 6;
        // Each tile carries a 2px left + 2px right margin that its own desired width excludes, so the host
        // width has to add this back per visible tile or a multi-tile layout clips its last column.
        // Kept tight deliberately: with three tiles, margins and dividers were costing 42px of a ~730px
        // taskbar span, which is the difference between a third provider fitting and being refused.
        private const int TileHorizontalMarginLogicalPx = 4;
        // Fixed width of the "|" divider drawn between adjacent tiles. Fixed rather than measured so the
        // fit math stays exact and doesn't depend on a layout pass having run.
        private const int TileSeparatorLogicalPx = 7;
        // The activity summary is separated from the quota row by its own left margin.
        internal const int ActivitySummaryMarginLogicalPx = 8;
        private const int DockClearanceLogicalPx = 16;
        // Keep enough text visible to recognize the activity while dragging, while still fitting beside a
        // wide two-column quota tile in the normal left taskbar lane.
        private const int ActivityDragLogicalWidth = 240;
        private const int PartnerSnapLogicalPx = 32;
        private const int LayoutTransitionMilliseconds = 190;
        // Space assumed available before the first position pass has measured the real taskbar gap. Wide
        // enough for three tiles; the first pass corrects it either way.
        private const int DefaultAvailableLogicalWidth = 640;
        // A tile only animates when it genuinely moved; below this a value simply changed width.
        private const int TileMoveThresholdLogicalPx = 8;
        // How far a newly shown tile eases in from. Short enough to stay inside the host window, so it
        // reads as arriving rather than being clipped off the taskbar edge.
        private const int TileEntryOffsetLogicalPx = 28;
        private static readonly TimeSpan PositionDisposeWait = TimeSpan.FromSeconds(3);
        private const int ERROR_CLASS_ALREADY_EXISTS = 1410;
        // Approx width of the Win11 far-left Widgets/weather pill; used to reserve clearance when its exact
        // bounds can't be read via UIA, so the widget never anchors on top of it (issue #17).
        private const int WidgetsButtonFallbackLogicalPx = 160;
        private const int VK_LBUTTON = 0x01;

        private static readonly bool IsRtlUI = System.Globalization.CultureInfo.CurrentUICulture.TextInfo.IsRightToLeft;
        private static readonly object WindowClassLock = new();
        private static readonly ConcurrentDictionary<IntPtr, WeakReference<TaskBarWidget>> HostOwners = new();
        private static readonly WndProc SharedWndProc = SharedWindowProc;
        private static bool windowClassRegistered;
        private static int windowClassUsers;
        private static int userRepositioningCount;

        // Minimum horizontal recompute delta (logical px, DPI-scaled) before the resting widget is moved.
        private int RepositionDeadbandPx => (int)Math.Ceiling(2 * dpiScale);
        private int TrayClearancePx => (int)Math.Ceiling(TrayClearanceLogicalPx * dpiScale);

        private double dpiScale;
        private uint taskbarDpi;
        private readonly IntPtr hwndShell;
        private readonly IntPtr hwndTrayNotify;
        private readonly IntPtr hwndReBar;
        private readonly IntPtr hwndStart;
        private readonly bool isPrimaryTaskbar;
        // Which monitor edge this taskbar is docked to, fixed at construction. A runtime edge change
        // (user drags the bar from bottom to left) recreates the widget via IsConfirmedTargetMismatch,
        // so tile orientation built from this value never has to be rebuilt in place.
        private readonly TaskbarEdge taskbarEdge;
        private readonly string displayKey;
        private readonly string WidgetClassName = "TaskbarQuotaWidgetWinRT";
        private readonly TaskbarStructureWatcher taskbarWatcher;
        private readonly ClassicTaskbarSpaceReservation classicTaskbarReservation;
        private readonly string positionPath;
        private readonly string orderPath;
        private readonly string activityPositionPath;
        private readonly string activityManualPositionPath;
        private readonly CancellationTokenSource positionUpdateCancellation = new();
        private readonly SemaphoreSlim positionUpdateGate = new(1, 1);
        private readonly object positionRequestLock = new();
        private readonly DpiChangeDebouncer dpiChangeDebouncer = new();
        private string? pendingDisplayKey;
        private int pendingDisplayKeySamples;

        private IntPtr hwnd;
        private AppWindow? appWindow;
        private IntPtr activityHwnd;
        private AppWindow? activityAppWindow;
        // Fixed pool of tile slots, created once and reused. Slot i renders tileProviders[i]; reassigning a
        // slot to another provider re-renders it through WidgetSummary's normal provider-switch path. A
        // growing pool means existing children stay attached, so no tile is ever unloaded and re-loaded
        // (which would drop its WidgetSettingsService subscription) when the display order shifts.
        private WidgetSummary[] tiles = [];
        private AgentActivitySummary? activitySummary;
        private AgentActivitySnapshot activitySnapshot = new(Array.Empty<AgentActivityItem>());
        private AgentActivitySnapshot? pendingEmptyActivitySnapshot;
        private readonly Microsoft.UI.Xaml.DispatcherTimer activityEmptySnapshotTimer;
        // separators[i] is the divider between slot i and slot i+1 ("|" horizontally, crisp hairline vertically).
        private Microsoft.UI.Xaml.FrameworkElement[] separators = [];
        private ProviderId?[] tileProviders = [];
        // Slot has a provider AND fits inside the measured taskbar gap. A pinned tile is never suppressed;
        // the active tile is the courtesy tile that gives way when the pins fill the gap.
        private bool[] tileFits = [];
        // Has a provider, but is being held back this pass because the row would otherwise overflow. Only
        // ever the active tool's tile when that provider is not pinned.
        private bool[] tileSuppressed = [];
        // Scratch buffers for one layout pass, held as fields because that pass runs on every usage publish
        // and on the 5s health tick. layoutSlots[0..count) are the occupied slot indices in render order.
        private int[] layoutSlots = [];
        private int[] layoutWidths = [];
        private ProviderId? activeTileProvider;
        private IReadOnlyList<AgentActivityItem>? appliedCompactActivity;
        private bool activitySnapshotRenderPending;
        // Where each shown provider sat in the last layout, so the next one can animate the difference.
        // Double-buffered and swapped each pass so a layout allocates no dictionary.
        private Dictionary<ProviderId, int> lastTilePositions = new();
        private Dictionary<ProviderId, int> tilePositions = new();
        private Microsoft.UI.Xaml.Media.Brush? separatorBrush;
        private bool? separatorBrushIsLight;
        private Microsoft.UI.Xaml.Controls.StackPanel? summaryPanel;
        private int availableLogicalWidth = DefaultAvailableLogicalWidth;
        private List<(int start, int end)>? measuredGaps;
        private int measuredQuotaAnchor;
        // Display set handed over before Initialize() built the panel, replayed once it has.
        private IReadOnlyList<ProviderId>? pendingProviders;
        private ProviderId? pendingActiveProvider;
        private bool isRecomputingLayout;
        private bool layoutRepositionPending;
        // Null until the first pass, so that pass always logs. A plain int seeded at 0 could match the first
        // real hash and swallow the only line that says whether the widget ever laid its tiles out.
        private int? lastLayoutHash;
        private bool loggedMissingPanel;
        private DesktopWindowXamlSource? host;
        private DesktopWindowXamlSource? activityHost;
        private Microsoft.UI.Xaml.FrameworkElement? hostContent;
        private Microsoft.UI.Dispatching.DispatcherQueue? widgetDispatcher;
        private Microsoft.UI.Xaml.FrameworkElement? activityHostContent;
        // Show/hide cross-fade state. Short on purpose: the widget lives on the taskbar, so anything
        // slower reads as lag rather than as a transition.
        private const int HostFadeMilliseconds = 160;
        private Anim.Storyboard? hostFadeStoryboard;
        private Anim.Storyboard? activityFadeStoryboard;
        private Anim.Storyboard? quotaLayoutStoryboard;
        private Anim.Storyboard? activityLayoutStoryboard;
        private int hostFadeGeneration;
        private int activityFadeGeneration;
        private bool quotaHideInProgress;
        private int WidgetHostWidth;
        private int ActivityHostWidth;
        private int currentAxisOffset = int.MinValue;
        private int activityAxisOffset = int.MinValue;
        // Runtime placement updates activityAxisOffset on every adaptive pass. Only a coordinate loaded from
        // disk or committed by an Activity drag is user-owned and must survive later quota width changes.
        private bool hasManualActivityPosition;
        private int currentCrossOffset = 0;
        // Last known Widgets/weather pill bounds in taskbar-client coords, captured during the resting
        // reposition so the synchronous drag path can avoid it without an async UIA read.
        private RECT? lastWidgetsButtonClientRect;
        // Last known taskbar button bounds (app icons + system buttons) in taskbar-client coords. On Win11
        // the app icons are XAML, not classic child windows, so they only come from a UIA scan; cached here
        // so the synchronous drag path avoids them without an async read (issue #17).
        private List<RECT> lastTaskButtonClientRects = new();
        private bool isDragging;
        private bool isPointerTracking;
        private bool isDirectDrag;
        private Microsoft.UI.Xaml.DispatcherTimer? dragPollTimer;
        private bool draggingActivity;
        private TaskbarWidgetOrder widgetOrder = TaskbarWidgetOrder.QuotaFirst;

        // True while the user is actively repositioning the widget (tray "Move" mode or a direct pointer
        // drag). Background repositions (2s watcher poll, taskbar events) must not fire during this, or the
        // widget snaps back to a computed lane mid-drag (issue #17 case 2).
        // isSettling covers the async snap right after release: without it a watcher poll landing mid-snap
        // would recompute a resting position from the not-yet-saved offset and yank the widget away.
        // Public so the coordinator can treat the widget as our own UI while the user is moving it. Without
        // this, the focus-following option sees the drag host become foreground, hides the widget, and the
        // hide path restores the old position in the middle of the drag.
        public bool IsUserRepositioning => isDragging || isPointerTracking || isDirectDrag || isSettling;
        public static bool IsAnyUserRepositioning => Volatile.Read(ref userRepositioningCount) > 0;
        private bool userRepositioningRegistered;
        private bool isSettling;
        private int draggingInnerAxis;
        // Where the drag currently sits, and the free gap it is tracking the cursor inside.
        private int? dragPreviewAxis;
        private (int start, int end)? activeDragGap;
        // Last drag solve written to the log, so a held drag logs on change instead of once per pointer sample.
        private (int start, int end)? loggedDragZone;
        private int loggedDragGapHash;
        private int lastCursorAxis;
        private int pressCursorAxis;
        private int dragOriginX;
        private int dragPartnerOriginX;
        private TaskbarWidgetOrder dragOriginOrder;
        private int? pendingSwapDraggedX;
        private (int quotaOld, int quotaNew, int activityOld, int activityNew)? pendingSwapVisual;
        private Anim.Storyboard? swapVisualStoryboard;
        private bool initialized;
        private bool destroyed;
        private bool isVisible;
        private bool isActivityVisible;
        private bool windowClassAcquired;
        private bool disposedValue;
        private bool positionRunnerActive;
        private bool positionUpdatePending;
        private TaskbarChangeReason pendingPositionReason;
        private bool pendingFreshObstacleScan;
        private bool pendingTaskbarCentered;
        private bool pendingTaskbarWidgetsEnabled;

        public IntPtr Handle => hwnd != IntPtr.Zero ? hwnd : throw new InvalidOperationException("Widget not initialized.");
        public IntPtr ActivityHandle => activityHwnd != IntPtr.Zero && activityAppWindow?.IsVisible == true
            ? activityHwnd
            : Handle;
        public bool IsAlive => hwnd != IntPtr.Zero && User32.IsWindow(hwnd);
        private AppWindow? DragAppWindow => draggingActivity ? activityAppWindow : appWindow;
        private Microsoft.UI.Xaml.FrameworkElement? DragContent => draggingActivity ? activityHostContent : hostContent;
        private int DragWidth => draggingActivity ? ActivityHostWidth : WidgetHostWidth;
        private int DragCurrentOffsetX => draggingActivity ? activityAxisOffset : currentAxisOffset;
        internal TaskbarEdge Edge => taskbarEdge;
        internal bool IsVerticalBar => taskbarEdge.IsVertical();

        /// <summary>Axis size of a client rect (width on a horizontal bar, height on a vertical bar).</summary>
        private int AxisLengthOf(RECT rect)
            => IsVerticalBar ? rect.bottom - rect.top : rect.right - rect.left;

        /// <summary>Cross-axis size of a client rect (the bar's thickness).</summary>
        private int CrossLengthOf(RECT rect)
            => IsVerticalBar ? rect.right - rect.left : rect.bottom - rect.top;

        /// <summary>Host window size for an axis length + cross length, in the right order per edge.</summary>
        private SizeInt32 HostSize(int axisPhysical, int crossPhysical)
            => IsVerticalBar
                ? new SizeInt32(crossPhysical, axisPhysical)
                : new SizeInt32(axisPhysical, crossPhysical);

        /// <summary>Child-window position (taskbar-client coords) for an axis + cross offset.</summary>
        private PointInt32 PositionPoint(int axisOffset, int crossOffset)
            => IsVerticalBar
                ? new PointInt32(crossOffset, axisOffset)
                : new PointInt32(axisOffset, crossOffset);

        private int AxisPositionOf(AppWindow window)
            => IsVerticalBar ? window.Position.Y : window.Position.X;

        /// <summary>Screen coordinate along the bar axis (Y for left/right bars, X otherwise).</summary>
        private int ScreenAxisOf(POINT point) => IsVerticalBar ? point.y : point.x;

        /// <summary>Cursor position along the bar axis in taskbar-client coordinates.</summary>
        private int ClientAxisOf(POINT point, RECT taskbarScreenRect)
            => IsVerticalBar ? point.y - taskbarScreenRect.top : point.x - taskbarScreenRect.left;

        /// <summary>Maps a screen rect onto 1-D axis spans as left/right rects the gap solver consumes.</summary>
        private List<RECT> ToAxisSpans(List<RECT> rects)
        {
            if (!IsVerticalBar)
                return rects;
            var spans = new List<RECT>(rects.Count);
            foreach (var r in rects)
                spans.Add(new RECT { left = r.top, top = 0, right = r.bottom, bottom = 1 });
            return spans;
        }

        /// <summary>Builds a client rect spanning [start,end) along the bar axis, full cross size.</summary>
        private RECT AxisSpanRect(int start, int end, int crossLength)
            => IsVerticalBar
                ? new RECT { left = 0, top = start, right = crossLength, bottom = end }
                : new RECT { left = start, top = 0, right = end, bottom = crossLength };
        /// <summary>True once <see cref="Initialize"/> has built the tile panel. A live window without it can
        /// render nothing at all, so the manager treats that pairing as a dead widget and recreates it.</summary>
        public bool IsHostContentReady => summaryPanel is not null;
        public uint CurrentDpi => taskbarDpi;
        public IntPtr TaskbarHandle => hwndShell;
        public bool IsPrimaryTaskbar => isPrimaryTaskbar;
        public string DisplayKey => displayKey;
        /// <summary>
        /// Supplies the best available snapshot for a provider when a slot is (re)assigned to it, so a
        /// re-ordered tile paints its new provider immediately instead of holding the previous one's rows
        /// until the next fetch lands. Set by <see cref="TaskBarManager"/>.
        /// </summary>
        public Func<ProviderId, UsageResult?>? HydrateProvider { get; set; }
        /// <summary>Raised when any quota tile is clicked; provider-agnostic, it opens the provider flyout.</summary>
        public event Action<ProviderId>? Clicked;
        /// <summary>Raised when the agent activity summary is clicked, so its activity panel can open.</summary>
        public event Action<AgentActivityItem?>? ActivityClicked;

        /// <summary>
        /// Whether the activity island is backed by the snapshot currently applied to this widget. The
        /// applied snapshot can intentionally lag a transient empty scan during the grace period.
        /// </summary>
        public bool HasVisibleActivity => WidgetSettingsService.ShowAgentActivityInWidget
            && activitySnapshot.Primary is not null;
        public event EventHandler? Destroying;

        public TaskBarWidget(TaskbarWindowTarget target)
        {
            activityEmptySnapshotTimer = new Microsoft.UI.Xaml.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(650),
            };
            activityEmptySnapshotTimer.Tick += ActivityEmptySnapshotTimer_Tick;

            hwndShell = target.Handle;
            isPrimaryTaskbar = target.IsPrimary;
            taskbarEdge = DetectEdgeForWindow(hwndShell, target.Edge);
            displayKey = target.DisplayKey;
            hwndTrayNotify = User32.FindWindowEx(hwndShell, IntPtr.Zero, NotificationAreaClassName, null);
            hwndReBar = User32.FindWindowEx(hwndShell, IntPtr.Zero, ReBarWindow32ClassName, null);
            hwndStart = User32.FindWindowEx(hwndShell, IntPtr.Zero, "Start", null);

            if (hwndShell == IntPtr.Zero || !User32.IsWindow(hwndShell)
                || (isPrimaryTaskbar && (hwndTrayNotify == IntPtr.Zero || hwndReBar == IntPtr.Zero)))
                throw new InvalidOperationException("Windows taskbar is not ready.");

            // Register the identity before the first layout pass. A widget whose geometry is temporarily
            // unavailable is still a relevant display, but its zero width must remain permissive.
            TaskbarSpace.ReportAvailableWidth(displayKey, TaskbarSpace.UnknownWidth, isPrimaryTaskbar, IsVerticalBar);

            uint detectedDpi = User32.GetDpiForWindow(hwndShell);
            taskbarDpi = detectedDpi == 0 ? 96u : detectedDpi;
            dpiScale = taskbarDpi / 96d;
            WidgetHostWidth = (int)Math.Ceiling(dpiScale * DefaultWidgetHostWidth);
            ActivityHostWidth = (int)Math.Ceiling(dpiScale * AgentActivitySummary.DefaultLogicalWidth);
            Log.Debug($"Widget ctor: taskbar=0x{hwndShell.ToInt64():X}, primary={isPrimaryTaskbar}, edge={taskbarEdge}, targetEdge={target.Edge}, targetBounds={target.Bounds.left},{target.Bounds.top},{target.Bounds.right},{target.Bounds.bottom}, DPI={taskbarDpi}, Width={WidgetHostWidth}");
            positionPath = target.GetPositionPath();
            orderPath = positionPath + ".order";
            activityPositionPath = positionPath + ".activity";
            activityManualPositionPath = positionPath + ".activity.manual";

            taskbarWatcher = new TaskbarStructureWatcher(hwndShell, hwndReBar);
            classicTaskbarReservation = new ClassicTaskbarSpaceReservation(hwndShell);
            taskbarWatcher.TaskbarChangedNotificationCompleted += (_, e) =>
            {
                if (initialized)
                    QueuePositionUpdate(e.Reason, e.IsTaskbarCentered, e.IsTaskbarWidgetsEnabled);
            };
        }

        public void Initialize()
        {
            Log.Information("Initializing widget host");
            host = new DesktopWindowXamlSource();
            hwnd = CreateHostWindow(hwndShell);

            var id = Win32Interop.GetWindowIdFromWindow(hwnd);
            appWindow = AppWindow.GetFromWindowId(id);
            appWindow.IsShownInSwitchers = false;
            appWindow.Destroying += AppWindow_Destroying;

            if (!User32.GetWindowRect(hwndShell, out var taskbarRect)
                || taskbarRect.right <= taskbarRect.left
                || taskbarRect.bottom <= taskbarRect.top)
            {
                throw new InvalidOperationException("Windows taskbar bounds are not ready.");
            }
            appWindow.ResizeClient(HostSize(WidgetHostWidth, CrossLengthOf(taskbarRect)));

            host.Initialize(id);
            host.SiteBridge.ResizePolicy = Microsoft.UI.Content.ContentSizePolicy.ResizeContentToParentWindow;
            summaryPanel = BuildSummaryPanel();
            hostContent = new Microsoft.UI.Xaml.Controls.Grid
            {
                Children = { summaryPanel },
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Transparent),
                RenderTransform = new Microsoft.UI.Xaml.Media.CompositeTransform(),
            };
            host.Content = hostContent;
            widgetDispatcher = hostContent.DispatcherQueue;
            ResizeWidgetHost(WidgetWidthForMode(WidgetSettingsService.Current));

            InitializeActivityHost(taskbarRect);

            InjectIntoTaskbar();
            QueuePositionUpdate(TaskbarChangeReason.None);

            initialized = true;
            Log.Information("Widget host initialization done");

            // A provider set that arrived before the host content existed was dropped, and nothing re-sent
            // it: the manager only calls SetDisplayProviders when the set changes, and RefreshLayout hit the
            // same "no panel yet" early-out on every health tick. That left the host injected with every
            // tile still collapsed — an invisible widget for the life of the process.
            ApplyPendingDisplayProviders();
        }

        private void InitializeActivityHost(RECT taskbarRect)
        {
            activityHost = new DesktopWindowXamlSource();
            activityHwnd = CreateHostWindow(hwndShell);
            var activityId = Win32Interop.GetWindowIdFromWindow(activityHwnd);
            activityAppWindow = AppWindow.GetFromWindowId(activityId);
            activityAppWindow.IsShownInSwitchers = false;
            activityAppWindow.Destroying += ActivityAppWindow_Destroying;
            activityAppWindow.ResizeClient(HostSize(ActivityHostWidth, CrossLengthOf(taskbarRect)));
            activityHost.Initialize(activityId);
            activityHost.SiteBridge.ResizePolicy = Microsoft.UI.Content.ContentSizePolicy.ResizeContentToParentWindow;
            activitySummary = CreateActivitySummary();
            activityHostContent = new Microsoft.UI.Xaml.Controls.Grid
            {
                Children = { activitySummary },
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Transparent),
                RenderTransform = new Microsoft.UI.Xaml.Media.CompositeTransform(),
            };
            activityHost.Content = activityHostContent;
            User32.SetParent(activityHwnd, hwndShell);
            if (User32.GetAncestor(activityHwnd, GetAncestorFlags.GA_PARENT) != hwndShell)
                throw new InvalidOperationException("Could not inject the activity widget into the taskbar.");
            activityAppWindow.Move(new PointInt32(0, 0));
            activityAppWindow.Hide();
            LoadWidgetOrder();
            LoadActivityPosition();
        }

        private int ActivityMinimumLogicalLength => IsVerticalBar
            ? AgentActivitySummary.VerticalMinimumLogicalHeight
            : AgentActivitySummary.MinimumLogicalWidth;

        private int ActivityDesiredLogicalLength => IsVerticalBar
            ? AgentActivitySummary.VerticalDesiredLogicalHeight
            : AgentActivitySummary.DesiredLogicalWidth;

        private double CurrentCrossLogicalWidth()
        {
            int crossPx = 0;
            if (appWindow is not null)
                crossPx = IsVerticalBar ? appWindow.Size.Width : appWindow.Size.Height;
            if (crossPx <= 0 && User32.GetWindowRect(hwndShell, out RECT rect))
                crossPx = CrossLengthOf(rect);
            double scale = dpiScale > 0 ? dpiScale : 1d;
            return crossPx > 0 ? crossPx / scale : 48d;
        }

        private void SyncVerticalColumnWidths(int targetCrossPx)
        {
            if (!IsVerticalBar || targetCrossPx <= 0)
                return;
            double crossLogical = targetCrossPx / (dpiScale > 0 ? dpiScale : 1d);
            foreach (var tile in tiles)
            {
                if (tile is not null)
                    tile.VerticalColumnWidth = crossLogical;
            }
            if (activitySummary is not null)
                activitySummary.VerticalColumnWidth = crossLogical;
        }

        private AgentActivitySummary CreateActivitySummary()
        {
            var summary = new AgentActivitySummary
            {
                Visibility = Microsoft.UI.Xaml.Visibility.Collapsed,
                HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Center,
                VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Stretch,
            };
            if (IsVerticalBar)
            {
                summary.VerticalColumnWidth = CurrentCrossLogicalWidth();
                summary.IsVerticalLayout = true;
            }
            // Listen even when a child button marks the press handled. Dragging starts only after the
            // movement threshold, so a normal click still activates the button while the whole surface
            // remains draggable.
            summary.AddHandler(
                Microsoft.UI.Xaml.UIElement.PointerPressedEvent,
                new Microsoft.UI.Xaml.Input.PointerEventHandler(WidgetSummary_PointerPressed),
                true);
            summary.PointerMoved += WidgetSummary_PointerMoved;
            summary.PointerReleased += WidgetSummary_PointerReleased;
            summary.PointerCanceled += WidgetSummary_PointerCanceled;
            summary.Clicked += OnActivityClicked;
            return summary;
        }

        private void ActivityAppWindow_Destroying(AppWindow sender, object args)
        {
            if (activityAppWindow is not null)
                activityAppWindow.Destroying -= ActivityAppWindow_Destroying;
        }

        /// <summary>Replays the provider set that arrived before <see cref="Initialize"/> built the panel.</summary>
        private void ApplyPendingDisplayProviders()
        {
            if (pendingProviders is not { } providers)
                return;

            pendingProviders = null;
            Log.Debug($"[widget] replaying {providers.Count} display provider(s) queued before the host was built");
            SetDisplayProviders(providers, pendingActiveProvider);
        }

        private void InjectIntoTaskbar()
        {
            Log.Information("Injecting widget into taskbar");
            int attempts = 0;
            while (attempts++ <= 3)
            {
                var previousParent = User32.SetParent(hwnd, hwndShell);
                if (previousParent != IntPtr.Zero || IsParentedToTaskbar())
                {
                    Log.Information("Widget injected successfully");
                    return;
                }
            }
            Dispose();
            throw new InvalidOperationException("Could not inject the widget into the taskbar.");
        }

        private bool IsParentedToTaskbar()
            => User32.GetAncestor(hwnd, GetAncestorFlags.GA_PARENT) == hwndShell;

        private void AppWindow_Destroying(AppWindow sender, object args)
        {
            appWindow!.Destroying -= AppWindow_Destroying;
            destroyed = true;
            Destroying?.Invoke(this, EventArgs.Empty);
        }

        public bool MatchesTarget(TaskbarWindowTarget target)
            => target.Handle == hwndShell
                && target.IsPrimary == isPrimaryTaskbar
                && string.Equals(target.DisplayKey, displayKey, StringComparison.Ordinal)
                && (!target.EdgeKnown || target.Edge == taskbarEdge);

        /// <summary>
        /// Display identity can be temporarily unavailable while Explorer rebuilds its monitor topology.
        /// Require the same changed key twice before replacing a healthy XAML island.
        /// </summary>
        public bool IsConfirmedTargetMismatch(TaskbarWindowTarget target)
        {
            if (target.Handle != hwndShell || target.IsPrimary != isPrimaryTaskbar)
                return true;
            // Moving the taskbar to another edge (e.g. Bottom -> Left) immediately changes its
            // window rectangle geometry, so rebuild right away instead of stranding the old axis.
            // Ignore transient scans where monitor geometry was unavailable and the edge is unknown.
            if (target.EdgeKnown && target.Edge != taskbarEdge)
                return true;
            if (string.Equals(target.DisplayKey, displayKey, StringComparison.OrdinalIgnoreCase))
            {
                pendingDisplayKey = null;
                pendingDisplayKeySamples = 0;
                return false;
            }

            if (!string.Equals(pendingDisplayKey, target.DisplayKey, StringComparison.OrdinalIgnoreCase))
            {
                pendingDisplayKey = target.DisplayKey;
                pendingDisplayKeySamples = 1;
                return false;
            }

            return ++pendingDisplayKeySamples >= 2;
        }

        /// <summary>Health-check fallback for DPI notifications lost during an Explorer topology rebuild.</summary>
        public void RefreshDpiFromWindows()
        {
            // The Explorer taskbar is the canonical scale owner. The injected host can briefly retain its
            // previous DPI while parent-change messages are still traversing the child window tree.
            IntPtr source = hwndShell;
            if (source == IntPtr.Zero || !User32.IsWindow(source))
                return;

            uint observed = User32.GetDpiForWindow(source);
            observed = observed == 0 ? 96u : observed;
            if (dpiChangeDebouncer.Observe(taskbarDpi, observed))
                ApplyDpi(observed, "health-check");
        }

        private void HandleHostDpiNotification(IntPtr changedHwnd, bool authoritative)
        {
            if (disposedValue || changedHwnd == IntPtr.Zero || !User32.IsWindow(changedHwnd))
                return;

            uint observed = User32.GetDpiForWindow(changedHwnd);
            observed = observed == 0 ? 96u : observed;
            if (authoritative || dpiChangeDebouncer.Observe(taskbarDpi, observed))
                ApplyDpi(observed, authoritative ? "window-message" : "display-change");
        }

        private void ApplyDpi(uint newDpi, string source)
        {
            if (newDpi == 0)
                newDpi = 96;
            if (newDpi == taskbarDpi)
            {
                dpiChangeDebouncer.Reset();
                return;
            }

            uint previousDpi = taskbarDpi;
            int nextActivityWidth = RescalePhysicalWidth(
                ActivityHostWidth,
                previousDpi,
                newDpi,
                ActivityMinimumLogicalLength);
            taskbarDpi = newDpi;
            dpiScale = newDpi / 96d;
            dpiChangeDebouncer.Reset();

            ActivityHostWidth = nextActivityWidth;
            int taskbarCross = IsVerticalBar
                ? appWindow?.Size.Width ?? 0
                : appWindow?.Size.Height ?? 0;
            if (User32.GetWindowRect(hwndShell, out RECT taskbarRect)
                && CrossLengthOf(taskbarRect) > 0)
            {
                taskbarCross = CrossLengthOf(taskbarRect);
            }

            if (taskbarCross > 0)
            {
                SyncVerticalColumnWidths(taskbarCross);
                appWindow?.ResizeClient(HostSize(WidgetHostWidth, taskbarCross));
                activityAppWindow?.ResizeClient(HostSize(ActivityHostWidth, taskbarCross));
            }

            lastWidgetsButtonClientRect = null;
            lastTaskButtonClientRects = new();
            measuredGaps = null;
            availableLogicalWidth = DefaultAvailableLogicalWidth;
            TaskbarSpace.ReportAvailableWidth(displayKey, TaskbarSpace.UnknownWidth, isPrimaryTaskbar, IsVerticalBar);
            Log.Information(
                $"Taskbar widget DPI updated in place: taskbar=0x{hwndShell.ToInt64():X}, {previousDpi}->{newDpi}, source={source}");
            RecomputeLayout(forceReposition: true);
        }

        internal static int RescalePhysicalWidth(
            int physicalWidth,
            uint previousDpi,
            uint newDpi,
            int minimumLogicalWidth = 0)
        {
            double oldScale = (previousDpi == 0 ? 96u : previousDpi) / 96d;
            double nextScale = (newDpi == 0 ? 96u : newDpi) / 96d;
            int logicalWidth = Math.Max(
                minimumLogicalWidth,
                (int)Math.Round(physicalWidth / oldScale));
            return (int)Math.Ceiling(logicalWidth * nextScale);
        }

        /// <summary>
        /// Shows or hides the widget with a short cross-fade. A native window can't be animated, so the
        /// XAML content carries the fade and the window is only hidden once it has finished — otherwise
        /// the "hide when no provider is focused" setting made the widget vanish in a single frame.
        /// </summary>
        public void SetVisible(bool visible)
        {
            if (appWindow is null)
                return;

            // The cached flag is only our requested state. During Explorer/XAML-island startup the native
            // window can remain hidden even after an earlier Show request, so an equal cached value must not
            // suppress recovery when AppWindow reports a different actual state.
            if (isVisible == visible && appWindow.IsVisible == visible)
                return;

            isVisible = visible;
            // Invalidates any fade still in flight, so a show landing mid-hide cancels that hide's window
            // teardown instead of racing it.
            hostFadeGeneration++;

            if (visible)
            {
                quotaHideInProgress = false;
                QueuePositionUpdate(TaskbarChangeReason.None);
                if (hostContent is not null)
                    hostContent.Opacity = 0;
                appWindow.Show(false);
                AnimateHostOpacity(1);
                if (isActivityVisible)
                    activityAppWindow?.Show(false);
                return;
            }

            if (isDragging)
                EndDragging(revert: true);

            if (hostContent is null)
            {
                classicTaskbarReservation.Restore();
                appWindow.Hide();
                activityAppWindow?.Hide();
                return;
            }

            int generation = hostFadeGeneration;
            AnimateHostOpacity(0, () =>
            {
                if (generation != hostFadeGeneration || destroyed || appWindow is null)
                    return;

                classicTaskbarReservation.Restore();
                appWindow.Hide();
                activityAppWindow?.Hide();
                // Leave the content opaque again so the next Show has nothing to undo if it takes the
                // no-animation path (e.g. the host was rebuilt in between).
                if (hostContent is { } content)
                    content.Opacity = 1;
            });
        }

        private void AnimateHostOpacity(double to, Action? completed = null)
        {
            if (hostContent is not { } content)
            {
                InvokeAnimationCompletion(completed);
                return;
            }

            try
            {
                hostFadeStoryboard?.Stop();

                double from = content.Opacity;

                // When hiding (to == 0) we always run the storyboard, even if the content is already
                // near-transparent: skipping it would call the completion immediately, which hides the
                // window without any animation and is the "instant disappear" the user saw.
                // When showing (to == 1) skip is fine — nothing to animate if we're already opaque.
                bool skip = Math.Abs(from - to) < 0.01 && to > 0.5;
                if (skip)
                {
                    content.Opacity = to;
                    InvokeAnimationCompletion(completed);
                    return;
                }

                // Park the local value at the destination and let the animation supply the start through From,
                // the same rule the tile animations follow: an interrupted fade then settles visible rather
                // than leaving the host stuck transparent.
                content.Opacity = to;

                var animation = new Anim.DoubleAnimation
                {
                    From = from < 0.01 ? 0.15 : from, // guarantee at least a short visible flash so the fade is perceptible
                    To = to,
                    Duration = new Microsoft.UI.Xaml.Duration(TimeSpan.FromMilliseconds(HostFadeMilliseconds)),
                    EasingFunction = new Anim.CubicEase { EasingMode = Anim.EasingMode.EaseOut },
                };
                Anim.Storyboard.SetTarget(animation, content);
                Anim.Storyboard.SetTargetProperty(animation, "Opacity");

                var storyboard = new Anim.Storyboard();
                storyboard.Children.Add(animation);
                if (completed is not null)
                    storyboard.Completed += (_, _) => InvokeAnimationCompletion(completed);

                hostFadeStoryboard = storyboard;
                storyboard.Begin();
            }
            catch (Exception ex)
            {
                hostFadeStoryboard = null;
                try { content.Opacity = to; } catch { }
                InvokeAnimationCompletion(completed);
                Log.Warning(ex, "[widget] host fade skipped");
            }
        }

        private static void InvokeAnimationCompletion(Action? completed)
        {
            if (completed is null)
                return;

            try { completed(); }
            catch (Exception ex) { Log.Debug($"[widget] animation completion skipped: {ex.Message}"); }
        }

        public void Destroy()
        {
            StopHostStoryboards();
            appWindow?.Destroy();
        }

        public void UpdatePosition(bool resetManualPosition = false)
        {
            if (resetManualPosition)
            {
                SaveCustomPosition(-1);
                widgetOrder = TaskbarWidgetOrder.QuotaFirst;
                SaveWidgetOrder();
                activityAxisOffset = int.MinValue;
                hasManualActivityPosition = false;
                try { if (File.Exists(activityPositionPath)) File.Delete(activityPositionPath); }
                catch (Exception ex) { Log.Warning(ex, "Could not clear detached activity position"); }
                try { if (File.Exists(activityManualPositionPath)) File.Delete(activityManualPositionPath); }
                catch (Exception ex) { Log.Warning(ex, "Could not clear manual activity position marker"); }
            }
            QueuePositionUpdate(TaskbarChangeReason.None);
        }

        /// <summary>Shows or hides only the quota host, leaving the independent activity host untouched.</summary>
        public void SetQuotaVisible(bool visible)
        {
            if (appWindow is null || isVisible == visible && appWindow.IsVisible == visible)
                return;

            isVisible = visible;
            if (visible)
            {
                QueuePositionUpdate(TaskbarChangeReason.None);
                appWindow.Show(false);
            }
            else
            {
                classicTaskbarReservation.Restore();
                appWindow.Hide();
            }
        }

        /// <summary>
        /// Fades the outgoing quota content before clearing its slots. Keeping the old pixels alive for
        /// the fade lets another display reveal the incoming provider in the same frame, producing a
        /// cross-screen handoff instead of an empty-window blink.
        /// </summary>
        public void HideDisplayProviders(ProviderId? activeProvider, bool keepActivityVisible)
        {
            if (appWindow is null)
                return;

            // A hide already in flight owns the eventual clear. Re-entering on every activity/usage
            // publish would restart the storyboard indefinitely.
            if (quotaHideInProgress || !isVisible && !appWindow.IsVisible)
                return;

            isVisible = false;
            quotaHideInProgress = true;
            hostFadeGeneration++;
            int generation = hostFadeGeneration;

            if (isDragging)
                EndDragging(revert: true);

            void CompleteHide()
            {
                if (generation != hostFadeGeneration || destroyed || appWindow is null)
                    return;

                quotaHideInProgress = false;
                SetDisplayProviders(Array.Empty<ProviderId>(), activeProvider);
                classicTaskbarReservation.Restore();
                appWindow.Hide();
                if (!keepActivityVisible)
                    activityAppWindow?.Hide();
                if (hostContent is { } content)
                    content.Opacity = 1;
            }

            if (hostContent is null)
            {
                CompleteHide();
                return;
            }

            AnimateHostOpacity(0, CompleteHide);
        }

        private Microsoft.UI.Xaml.Controls.StackPanel BuildSummaryPanel()
        {
            var panel = new Microsoft.UI.Xaml.Controls.StackPanel
            {
                // The inter-tile gap comes from each tile's own 4px axis margin plus the divider, so no
                // StackPanel.Spacing — that keeps the axis math to content + margins + separators.
                // On a vertical bar the panel runs top-to-bottom with native upright vertical tiles.
                Orientation = IsVerticalBar
                    ? Microsoft.UI.Xaml.Controls.Orientation.Vertical
                    : Microsoft.UI.Xaml.Controls.Orientation.Horizontal,
                HorizontalAlignment = IsVerticalBar
                    ? Microsoft.UI.Xaml.HorizontalAlignment.Stretch
                    : Microsoft.UI.Xaml.HorizontalAlignment.Center,
                VerticalAlignment = IsVerticalBar
                    ? Microsoft.UI.Xaml.VerticalAlignment.Center
                    : Microsoft.UI.Xaml.VerticalAlignment.Stretch,
            };

            return panel;
        }

        private void EnsureTileCapacity(Microsoft.UI.Xaml.Controls.StackPanel panel, int count)
        {
            int previousCount = tiles.Length;
            if (count <= previousCount)
                return;

            Array.Resize(ref tiles, count);
            Array.Resize(ref separators, count - 1);
            Array.Resize(ref tileProviders, count);
            Array.Resize(ref tileFits, count);
            Array.Resize(ref tileSuppressed, count);
            Array.Resize(ref layoutSlots, count);
            Array.Resize(ref layoutWidths, count);

            for (int i = previousCount; i < count; i++)
            {
                if (i > 0)
                {
                    separators[i - 1] = CreateSeparator();
                    panel.Children.Add(separators[i - 1]);
                }

                tiles[i] = CreateTile();
                tiles[i].IsHitTestVisible = !isDragging;
                tiles[i].SetAgentActivity(activitySnapshot);
                panel.Children.Add(tiles[i]);
            }
        }

        private WidgetSummary CreateTile()
        {
            var summary = new WidgetSummary
            {
                Margin = IsVerticalBar
                    ? new Microsoft.UI.Xaml.Thickness(0, 2, 0, 2)
                    : new Microsoft.UI.Xaml.Thickness(2, 0, 2, 0),
                HorizontalAlignment = IsVerticalBar
                    ? Microsoft.UI.Xaml.HorizontalAlignment.Stretch
                    : Microsoft.UI.Xaml.HorizontalAlignment.Center,
                VerticalAlignment = IsVerticalBar
                    ? Microsoft.UI.Xaml.VerticalAlignment.Center
                    : Microsoft.UI.Xaml.VerticalAlignment.Stretch,
                Visibility = Microsoft.UI.Xaml.Visibility.Collapsed,
            };
            if (IsVerticalBar)
            {
                summary.VerticalColumnWidth = CurrentCrossLogicalWidth();
                summary.IsVerticalLayout = true;
            }
            summary.DesiredHostWidthChanged += WidgetSummary_DesiredHostWidthChanged;
            summary.PointerPressed += WidgetSummary_PointerPressed;
            summary.PointerMoved += WidgetSummary_PointerMoved;
            summary.PointerReleased += WidgetSummary_PointerReleased;
            summary.PointerCanceled += WidgetSummary_PointerCanceled;
            summary.Clicked += OnTileClicked;
            return summary;
        }

        private Microsoft.UI.Xaml.FrameworkElement CreateSeparator()
        {
            if (IsVerticalBar)
            {
                // Sleek 1px horizontal hairline between vertically stacked tiles.
                // Margin 3px top + 1px height + 3px bottom = 7px == TileSeparatorLogicalPx.
                return new Microsoft.UI.Xaml.Controls.Border
                {
                    Width = 24,
                    Height = 1,
                    CornerRadius = new Microsoft.UI.Xaml.CornerRadius(0.5),
                    Margin = new Microsoft.UI.Xaml.Thickness(0, 3, 0, 3),
                    Opacity = 0.25,
                    HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Center,
                    VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Center,
                    Visibility = Microsoft.UI.Xaml.Visibility.Collapsed,
                    IsHitTestVisible = false,
                };
            }

            return new Microsoft.UI.Xaml.Controls.TextBlock
            {
                Text = "|",
                Width = TileSeparatorLogicalPx,
                FontSize = 12,
                Opacity = 0.35,
                TextAlignment = Microsoft.UI.Xaml.TextAlignment.Center,
                HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Center,
                VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Center,
                Visibility = Microsoft.UI.Xaml.Visibility.Collapsed,
                IsHitTestVisible = false,
            };
        }

        private void OnTileClicked(ProviderId provider) => Clicked?.Invoke(provider);

        private void OnActivityClicked(AgentActivityItem? item) => ActivityClicked?.Invoke(item);

        private void WidgetSummary_DesiredHostWidthChanged(int logicalWidth) => RecomputeLayout();

        public void SetActivitySnapshot(AgentActivitySnapshot snapshot, bool allowEmptyGrace = true)
        {
            if (ShouldDeferEmptyActivitySnapshot(activitySnapshot, snapshot, allowEmptyGrace))
            {
                // Discovery can publish an empty intermediate snapshot while transcript sources are being
                // rescanned. Keep the visible activity island for a short grace period instead of hiding
                // and recreating the native host on the next non-empty publish.
                pendingEmptyActivitySnapshot = snapshot;
                activityEmptySnapshotTimer.Stop();
                activityEmptySnapshotTimer.Start();
                return;
            }

            activityEmptySnapshotTimer.Stop();
            pendingEmptyActivitySnapshot = null;
            ApplyActivitySnapshot(snapshot);
        }

        internal static bool ShouldDeferEmptyActivitySnapshot(
            AgentActivitySnapshot current,
            AgentActivitySnapshot next,
            bool allowEmptyGrace)
            => allowEmptyGrace && next.Primary is null && current.Primary is not null;

        private void ActivityEmptySnapshotTimer_Tick(object? sender, object e)
        {
            activityEmptySnapshotTimer.Stop();
            if (pendingEmptyActivitySnapshot is not { } snapshot)
                return;
            if (IsUserRepositioning)
                return;

            pendingEmptyActivitySnapshot = null;
            ApplyActivitySnapshot(snapshot);
        }

        private void ApplyActivitySnapshot(AgentActivitySnapshot snapshot, bool forceRender = false)
        {
            var compact = snapshot.CompactItems;
            bool unchanged = !forceRender
                && IsActivitySnapshotUnchanged(activitySnapshot, snapshot, appliedCompactActivity, compact);
            activitySnapshot = snapshot;
            // Transcript discovery publishes about once per second. Rebuilding and resizing the separate
            // activity island while its pointer is captured makes the native drag visibly stutter and can
            // change which gap fits underneath the cursor. Keep the newest snapshot and render it as soon
            // as the drag settles instead.
            if (IsUserRepositioning)
            {
                if (!unchanged)
                    activitySnapshotRenderPending = true;
                return;
            }
            if (unchanged)
                return;
            activitySnapshotRenderPending = false;
            appliedCompactActivity = compact;
            pendingFreshObstacleScan = true;
            activitySummary?.Apply(snapshot, activeTileProvider);
            foreach (var tile in tiles)
                tile?.SetAgentActivity(snapshot);
            RecomputeLayout(forceReposition: true);
        }

        internal static bool IsActivitySnapshotUnchanged(
            AgentActivitySnapshot current,
            AgentActivitySnapshot next,
            IReadOnlyList<AgentActivityItem>? appliedCompact,
            IReadOnlyList<AgentActivityItem> nextCompact)
            => appliedCompact is not null
                && current.Items.SequenceEqual(next.Items)
                && appliedCompact.SequenceEqual(nextCompact);

        /// <summary>
        /// Binds the tile slots to <paramref name="providers"/> in order (leftmost first) and re-lays out.
        /// The coordinator supplies an ordering-only candidate list; the manager applies the effective cap
        /// after routing each display.
        /// </summary>
        public void SetDisplayProviders(IReadOnlyList<ProviderId> providers, ProviderId? activeProvider)
        {
            // A stale reconciliation callback must never bind the same provider into two slots. The
            // coordinator normally guarantees uniqueness, but normalizing at the widget boundary keeps
            // an out-of-order foreground update from briefly rendering duplicate quota tiles.
            providers = providers.Distinct().ToArray();

            // Before Initialize() there are no tiles to bind. Hold the set instead of dropping it — the
            // manager re-sends only on a change, so a dropped first set never came back and the widget
            // stayed empty forever.
            if (summaryPanel is null)
            {
                pendingProviders = providers;
                pendingActiveProvider = activeProvider;
                return;
            }

            if (activeTileProvider == activeProvider
                && tileProviders.Where(provider => provider.HasValue).Select(provider => provider!.Value)
                    .SequenceEqual(providers))
                return;

            activeTileProvider = activeProvider;
            activitySummary?.Apply(activitySnapshot, activeTileProvider);
            EnsureTileCapacity(summaryPanel, providers.Count);

            bool changed = false;
            for (int i = 0; i < tiles.Length; i++)
            {
                ProviderId? desired = i < providers.Count ? providers[i] : null;
                if (tileProviders[i] == desired)
                    continue;

                tileProviders[i] = desired;
                changed = true;
                // Repaint the slot for its new provider straight away, so a re-order never leaves a tile
                // showing the previous provider's rows under the new provider's turn to be fetched. The
                // cross-fade is suppressed because the movement is carried by the slide animation instead;
                // doing both at once is what made adding a third provider look like a flicker.
                if (desired is { } provider && HydrateProvider?.Invoke(provider) is { } seed)
                {
                    tiles[i].SuppressNextTransition = true;
                    tiles[i].Apply(seed, force: true);
                }
            }

            // Always re-run the layout, even when the set is unchanged: the same providers in the same order
            // can still swap which one is active (nothing focused -> Claude focused), and that alone changes
            // how many rows each tile is allowed.
            RecomputeLayout(forceReposition: changed);
        }

        /// <summary>Routes a fetch result to the slot that owns its provider; no-op if it isn't shown.</summary>
        public void ApplyResult(UsageResult result, bool force = false)
        {
            for (int i = 0; i < tiles.Length; i++)
            {
                if (tileProviders[i] != result.Id)
                    continue;

                tiles[i].Apply(result, force);
                tiles[i].SetActiveToolVisible(true);
                return;
            }
        }

        /// <summary>Re-runs the fit math against the currently measured taskbar gap.</summary>
        public void RefreshLayout() => RecomputeLayout(forceReposition: isVisible || isActivityVisible);

        /// <summary>
        /// Lays the tiles out and resizes the host to the result.
        ///
        /// Ưu tiên chỗ cho Agent Activity trước khi quyết định giữ lại các ô chưa ghim.
        ///
        /// Widths are measured, never rendered: <see cref="WidgetSummary.MeasureDesiredWidth"/> is a pure
        /// calculation over the columns, whereas rendering to read a width restarted the tile's refresh
        /// animation on every usage publish and read as a tile flashing once a second.
        /// </summary>
        private void RecomputeLayout(bool forceReposition = false)
        {
            if (summaryPanel is null)
            {
                // Silent before Initialize(); a live window with no panel is the invisible-widget state and
                // has to be visible in the log, but only once — this runs on every health tick.
                if (IsAlive && !loggedMissingPanel)
                {
                    loggedMissingPanel = true;
                    Log.Warning("[widget] layout skipped: the window is up but the host content is not built");
                }
                return;
            }

            loggedMissingPanel = false;

            // Re-entrant calls are this pass's own re-renders raising DesiredHostWidthChanged. Everything
            // runs on the UI thread with no awaits, so nothing external can interleave — the pass already
            // has the settled widths and re-running would just repeat itself.
            if (isRecomputingLayout)
            {
                layoutRepositionPending |= forceReposition;
                return;
            }

            isRecomputingLayout = true;
            try
            {
                bool showActivity = WidgetSettingsService.ShowAgentActivityInWidget
                    && activitySnapshot.Primary is not null
                    && activityAppWindow is not null;

                Array.Clear(tileSuppressed);

                // Slot and width buffers are fields because this pass runs on
                // every usage publish and every 5s health tick across every taskbar.
                int count = 0;
                for (int i = 0; i < tiles.Length; i++)
                {
                    if (tileProviders[i] is not null)
                        layoutSlots[count++] = i;
                }

                count = HoldBackTilesThatDoNotFit(layoutSlots, count, showActivity);
                FitCodexResetCredits(count, showActivity);

                // Widths are measured, never rendered — MeasureDesiredWidth is a pure calculation.
                // Rendering to measure made the tile restart its refresh animation on every usage publish,
                // which read as a tile flashing about once a second.
                var brush = TaskbarForegroundBrush();
                int total = 0;
                for (int n = 0; n < count; n++)
                {
                    int i = layoutSlots[n];
                    int width = tiles[i].MeasureDesiredWidth();
                    layoutWidths[n] = width;
                    if (tileProviders[i] is { } measuredProvider)
                        TaskbarSpace.RecordTileWidth(displayKey, measuredProvider, width, IsVerticalBar);
                    total += width + TileHorizontalMarginLogicalPx + (n > 0 ? TileSeparatorLogicalPx : 0);
                }

                // The activity island is placed independently from the quota island. Keep its current
                // width during layout/drag; the resting-position solver below expands it against the exact
                // free lane it occupies, rather than an approximate shared-row budget.
                int activityWidth = 0;
                if (showActivity && activitySummary is not null)
                {
                    int quotaWidth = (int)Math.Ceiling((total == 0 ? DefaultWidgetHostWidth : total) * dpiScale);
                    if (availableLogicalWidth < ActivityMinimumLogicalLength
                        || (measuredGaps is not null && TaskbarWidgetPlacement.PlaceActivityBesideQuota(
                            measuredQuotaAnchor, quotaWidth, hasManualActivityPosition ? activityAxisOffset : int.MinValue,
                            dpiScale, widgetOrder, measuredGaps, IsVerticalBar) is null))
                        showActivity = false;
                    else
                    {
                        activityWidth = Math.Clamp(
                            (int)Math.Floor(ActivityHostWidth / dpiScale),
                            ActivityMinimumLogicalLength,
                            ActivityDesiredLogicalLength);
                        activitySummary.SetLogicalWidth(activityWidth);
                    }
                }

                if (activitySummary is not null && showActivity)
                    activitySummary.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
                bool activityVisibilityChanged = SetActivityHostVisible(showActivity);

                for (int i = 0; i < tiles.Length; i++)
                {
                    // A suppressed slot still HAS a provider — it is the courtesy tile that had to give way
                    // — so visibility has to consult the suppression too, or this loop hands it straight
                    // back with no width assigned, which is what left a stray divider on the bar.
                    bool shown = tileProviders[i] is not null && !tileSuppressed[i];
                    tileFits[i] = shown;
                    tiles[i].Visibility = shown ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
                    tiles[i].SetActiveToolVisible(shown);
                }

                for (int i = 0; i < separators.Length; i++)
                {
                    separators[i].Visibility = tileFits[i] && tileFits[i + 1]
                        ? Microsoft.UI.Xaml.Visibility.Visible
                        : Microsoft.UI.Xaml.Visibility.Collapsed;
                    if (separators[i] is Microsoft.UI.Xaml.Controls.TextBlock tb)
                        tb.Foreground = brush;
                    else if (separators[i] is Microsoft.UI.Xaml.Controls.Border divider)
                        divider.Background = brush;
                }

                AnimateTileMovement(layoutSlots, count, layoutWidths);

                // The layout is recomputed on every usage publish, so only report an actual change — and
                // decide that from a hash, so the unchanged case (nearly all of them) formats no string.
                int hash = LayoutHash(count, total);
                if (hash != lastLayoutHash)
                {
                    lastLayoutHash = hash;
                    Log.Debug($"[widget] layout {DescribeLayout(count, total)}");
                }

                bool resized = ResizeWidgetHost(total == 0 ? DefaultWidgetHostWidth : total);
                bool activityResized = ResizeActivityHost(activityWidth);
                if (resized || activityResized || activityVisibilityChanged || forceReposition)
                    UpdatePosition();
            }
            catch (Exception ex)
            {
                // A pass that throws before the visibility loop leaves every tile collapsed, which reads as
                // "the widget never appeared". Swallowing it here keeps the failure to one pass — the health
                // tick runs the next one five seconds later — and puts it in the log either way.
                Log.Warning(ex, "[widget] layout pass failed; tiles keep their previous visibility");
            }
            finally
            {
                isRecomputingLayout = false;
            }

            if (!layoutRepositionPending)
                return;

            layoutRepositionPending = false;
            UpdatePosition();
        }

        private bool IsPinnedTile(int slot)
            => tileProviders[slot] is { } provider && WidgetSettingsService.IsProviderPinned(provider);

        private void FitCodexResetCredits(int count, bool showActivity)
        {
            if (measuredGaps is null)
                return;
            for (int n = 0; n < count; n++)
            {
                int slot = layoutSlots[n];
                var tile = tiles[slot];
                if (tileProviders[slot] != ProviderId.Codex || !tile.HasCodexResetCredits)
                    continue;

                int rest = MeasureRow(layoutSlots, count) - tile.MeasureDesiredWidth();
                int full = rest + tile.MeasureDesiredWidth(hideCodexResetCredits: false);
                int compact = rest + tile.MeasureDesiredWidth(hideCodexResetCredits: true);
                bool hide = TaskbarWidgetPlacement.ShouldHideCodexResetCredits(full, compact,
                    tile.HideCodexResetCredits, dpiScale, measuredQuotaAnchor,
                    hasManualActivityPosition ? activityAxisOffset : int.MinValue,
                    showActivity, widgetOrder, measuredGaps, IsVerticalBar);
                if (hide != tile.HideCodexResetCredits)
                {
                    Log.Debug($"[widget] Codex ResetCredits hidden={hide} full={full} compact={compact} budget={availableLogicalWidth} activity={showActivity}");
                    tile.SetHideCodexResetCredits(hide);
                }
                break;
            }
        }

        private int LayoutHash(int count, int total)
        {
            var hash = new HashCode();
            hash.Add(availableLogicalWidth);
            hash.Add(total);
            for (int n = 0; n < count; n++)
            {
                hash.Add(tileProviders[layoutSlots[n]]);
                hash.Add(layoutWidths[n]);
            }
            return hash.ToHashCode();
        }

        private string DescribeLayout(int count, int total)
        {
            var text = new StringBuilder(128);
            text.Append("budget=").Append(availableLogicalWidth).Append(" tiles=[");
            for (int n = 0; n < count; n++)
            {
                if (n > 0) text.Append(',');
                text.Append(tileProviders[layoutSlots[n]]).Append(':').Append(layoutWidths[n]);
            }
            return text.Append("] total=").Append(total).ToString();
        }

        /// <summary>
        /// Holds tiles back until the row fits the free taskbar span, so the widget never grows over the
        /// shell's own buttons.
        ///
        /// A PINNED tile is the one thing never given up — it is the user's explicit "always show this"
        /// request. The ACTIVE tool's tile is the cheaper courtesy tile to lose for a moment when pins fill
        /// the measured gap. Pins are kept by the provider list and come straight back when the active tile
        /// no longer needs the space.
        /// </summary>
        /// <param name="slots">Occupied slot indices; compacted in place. Returns how many survive.</param>
        private int HoldBackTilesThatDoNotFit(int[] slots, int count, bool showActivity)
        {
            if (count <= 1)
                return count;

            var recent = UsageCoordinator.Instance.RecentProviders;

            // Drop the least recently used non-pinned tile, one at a time, until the row fits. Selection is
            // a linear scan rather than an ordered projection because this runs on every
            // usage publish, so the LINQ pipeline it replaces was allocating a dictionary, a lambda closure
            // and two lists per pass to sort three items.
            while (count > 1)
            {
                int rowWidth = MeasureRow(slots, count, allowCompact: measuredGaps is not null);
                if (TaskbarWidgetPlacement.CanFitQuotaRow(rowWidth, availableLogicalWidth, measuredQuotaAnchor,
                    hasManualActivityPosition ? activityAxisOffset : int.MinValue, dpiScale, showActivity, widgetOrder, measuredGaps, IsVerticalBar))
                    break;

                int worstAt = -1;
                int worstRecency = int.MinValue;
                for (int n = 0; n < count; n++)
                {
                    if (IsPinnedTile(slots[n]))
                        continue;

                    int recency = RecencyOf(tileProviders[slots[n]], recent);
                    if (recency > worstRecency)
                    {
                        worstRecency = recency;
                        worstAt = n;
                    }
                }

                if (worstAt < 0)
                    break;

                tileSuppressed[slots[worstAt]] = true;
                Array.Copy(slots, worstAt + 1, slots, worstAt, count - worstAt - 1);
                count--;
            }

            return count;
        }

        /// <summary>Position in the recently-active list; <see cref="int.MaxValue"/> when never active, so
        /// "never used" sorts as least recent.</summary>
        internal static int RecencyOf(ProviderId? provider, IReadOnlyList<ProviderId> recent)
        {
            if (provider is not { } id)
                return int.MaxValue;

            for (int i = 0; i < recent.Count; i++)
            {
                if (recent[i] == id)
                    return i;
            }

            return int.MaxValue;
        }

        private int MeasureRow(int[] slots, int count, bool allowCompact = false)
        {
            int total = 0;
            for (int n = 0; n < count; n++)
            {
                var tile = tiles[slots[n]];
                int width = tile.MeasureDesiredWidth();
                if (allowCompact && tile.HasCodexResetCredits)
                    width = Math.Min(width, tile.MeasureDesiredWidth(hideCodexResetCredits: true));
                total += width
                    + TileHorizontalMarginLogicalPx
                    + (n > 0 ? TileSeparatorLogicalPx : 0);
            }

            return total;
        }

        /// <summary>
        /// Animates tiles from wherever their provider sat last time to wherever it sits now, so a set or
        /// order change reads as movement: the tiles already on the bar travel sideways to make room and a
        /// newly shown provider eases in rather than appearing fully formed.
        ///
        /// Positions are tracked per PROVIDER, not per slot, which is what makes this work at all — the
        /// slots are a fixed pool and providers move between them, so slot identity says nothing about what
        /// the user saw move.
        /// </summary>
        private void AnimateTileMovement(int[] slots, int count, int[] widths)
        {
            // Scratch dictionary owned by this widget and cleared per pass, then swapped with the previous
            // one below — the layout runs on every usage publish, so a fresh dictionary each time was the
            // single largest per-pass allocation here.
            var positions = tilePositions;
            positions.Clear();

            int x = TileHorizontalMarginLogicalPx / 2;
            for (int n = 0; n < count; n++)
            {
                if (tileProviders[slots[n]] is { } provider)
                    positions[provider] = x;
                x += widths[n] + TileHorizontalMarginLogicalPx + TileSeparatorLogicalPx;
            }

            // First layout of the session: the tiles have their own reveal animation, nothing to move from.
            bool hadPositions = lastTilePositions.Count > 0;

            // An animation racing a widget teardown raises XAML exceptions that can escalate into stowed
            // exceptions and take down the whole dispatcher thread (issue #70). Tiles keep their previous
            // positions on failure; the next health tick re-runs this pass.
            try
            {
                for (int n = 0; n < count; n++)
                {
                    if (tileProviders[slots[n]] is not { } provider)
                        continue;

                    int target = positions[provider];
                    if (lastTilePositions.TryGetValue(provider, out int previous))
                    {
                        // Ignore sub-threshold drift from a value changing width; only real moves animate.
                        if (Math.Abs(previous - target) >= TileMoveThresholdLogicalPx)
                            tiles[slots[n]].AnimateSlide(previous - target);
                    }
                    else if (hadPositions)
                    {
                        tiles[slots[n]].AnimateSlide(-TileEntryOffsetLogicalPx);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[widget] tile move animation failed");
                return;
            }

            // Swap rather than reassign: the outgoing dictionary becomes next pass's scratch buffer.
            (lastTilePositions, tilePositions) = (positions, lastTilePositions);
        }

        /// <summary>
        /// Separator colour for the current system theme. Cached: the layout pass runs on every usage
        /// publish and on the 5s health tick, and a fresh SolidColorBrush per separator per pass was steady
        /// garbage for a value that only changes when the user switches theme.
        /// </summary>
        private Microsoft.UI.Xaml.Media.Brush TaskbarForegroundBrush()
        {
            bool light = SystemInfos.IsSystemLightThemeUsed() == true;
            if (separatorBrush is null || separatorBrushIsLight != light)
            {
                separatorBrushIsLight = light;
                separatorBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                    light ? Windows.UI.Color.FromArgb(255, 28, 28, 28) : Colors.White);
            }

            return separatorBrush;
        }

        private void UpdateAvailableWidth(List<(int start, int end)> gaps, int quotaAnchor)
        {
            if (measuredQuotaAnchor == quotaAnchor && measuredGaps is not null && measuredGaps.SequenceEqual(gaps))
                return;
            measuredGaps = gaps;
            measuredQuotaAnchor = quotaAnchor;
            int widest = 0;
            foreach (var (start, end) in gaps)
                widest = Math.Max(widest, end - start);

            availableLogicalWidth = widest <= 0
                ? TaskbarSpace.UnknownWidth
                : (int)Math.Floor(widest / dpiScale);
            // Published with the widget's display identity so another monitor cannot overwrite this
            // taskbar's measurement. Zero is retained as an unknown marker during transient shell rebuilds.
            TaskbarSpace.ReportAvailableWidth(displayKey, availableLogicalWidth, isPrimaryTaskbar, IsVerticalBar);
            RecomputeLayout();
        }

        private bool ResizeWidgetHost(int logicalWidth)
        {
            if (appWindow is null)
                return false;

            var width = (int)Math.Ceiling(dpiScale * logicalWidth);
            if (WidgetHostWidth == width)
                return false;

            WidgetHostWidth = width;
            int cross = IsVerticalBar ? appWindow.Size.Width : appWindow.Size.Height;
            appWindow.ResizeClient(HostSize(WidgetHostWidth, cross));
            AnimateLayoutSurface(hostContent, ref quotaLayoutStoryboard, 0);
            return true;
        }

        private bool ResizeActivityHost(int logicalWidth)
        {
            if (activityAppWindow is null || logicalWidth <= 0)
                return false;

            int width = (int)Math.Ceiling(dpiScale * logicalWidth);
            if (ActivityHostWidth != width)
            {
                ActivityHostWidth = width;
                int cross = IsVerticalBar ? activityAppWindow.Size.Width : activityAppWindow.Size.Height;
                activityAppWindow.ResizeClient(HostSize(width, cross));
                AnimateLayoutSurface(activityHostContent, ref activityLayoutStoryboard, 0);
                return true;
            }
            return false;
        }

        private static void AnimateLayoutSurface(
            Microsoft.UI.Xaml.FrameworkElement? content,
            ref Anim.Storyboard? storyboard,
            int travel,
            bool vertical = false)
        {
            if (content?.RenderTransform is not Microsoft.UI.Xaml.Media.CompositeTransform transform)
                return;

            try
            {
                storyboard?.Stop();
                if (vertical)
                {
                    transform.TranslateY = travel;
                    transform.ScaleY = 0.985;
                }
                else
                {
                    transform.TranslateX = travel;
                    transform.ScaleX = 0.985;
                }
                content.Opacity = Math.Min(content.Opacity <= 0 ? 1 : content.Opacity, 0.94);

                var easing = new Anim.CubicEase { EasingMode = Anim.EasingMode.EaseOut };
                var slide = new Anim.DoubleAnimation
                {
                    To = 0,
                    Duration = new Microsoft.UI.Xaml.Duration(TimeSpan.FromMilliseconds(LayoutTransitionMilliseconds)),
                    EasingFunction = easing,
                    EnableDependentAnimation = true,
                };
                Anim.Storyboard.SetTarget(slide, transform);
                Anim.Storyboard.SetTargetProperty(slide, vertical ? "TranslateY" : "TranslateX");

                var scale = new Anim.DoubleAnimation
                {
                    To = 1,
                    Duration = new Microsoft.UI.Xaml.Duration(TimeSpan.FromMilliseconds(LayoutTransitionMilliseconds)),
                    EasingFunction = easing,
                };
                Anim.Storyboard.SetTarget(scale, transform);
                Anim.Storyboard.SetTargetProperty(scale, vertical ? "ScaleY" : "ScaleX");

                var fade = new Anim.DoubleAnimation
                {
                    To = 1,
                    Duration = new Microsoft.UI.Xaml.Duration(TimeSpan.FromMilliseconds(LayoutTransitionMilliseconds)),
                    EasingFunction = easing,
                };
                Anim.Storyboard.SetTarget(fade, content);
                Anim.Storyboard.SetTargetProperty(fade, "Opacity");

                var next = new Anim.Storyboard();
                next.Children.Add(slide);
                next.Children.Add(scale);
                next.Children.Add(fade);
                storyboard = next;
                next.Begin();
            }
            catch (Exception ex)
            {
                storyboard = null;
                try
                {
                    transform.TranslateX = 0;
                    transform.TranslateY = 0;
                    transform.ScaleX = 1;
                    transform.ScaleY = 1;
                    content.Opacity = 1;
                }
                catch { }
                Log.Warning(ex, "[widget] layout animation skipped");
            }
        }

        private bool SetActivityHostVisible(bool visible)
        {
            if (activityAppWindow is null || activityHostContent is null)
                return false;
            if (visible == isActivityVisible && activityAppWindow.IsVisible == visible)
                return false;

            activityFadeGeneration++;
            int generation = activityFadeGeneration;
            isActivityVisible = visible;
            if (visible)
            {
                activitySummary!.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
                activityAppWindow.Show(false);
                AnimateActivityHostOpacity(1);
            }
            else
            {
                AnimateActivityHostOpacity(0, () =>
                {
                    if (generation != activityFadeGeneration || disposedValue)
                        return;
                    activityAppWindow.Hide();
                    activitySummary!.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
                    activityHostContent.Opacity = 1;
                });
            }
            return true;
        }

        private void AnimateActivityHostOpacity(double to, Action? completed = null)
        {
            if (activityHostContent is not { } content)
            {
                InvokeAnimationCompletion(completed);
                return;
            }

            try
            {
                activityFadeStoryboard?.Stop();
                double from = content.Opacity;
                bool skip = Math.Abs(from - to) < 0.01 && to > 0.5;
                if (skip)
                {
                    content.Opacity = to;
                    InvokeAnimationCompletion(completed);
                    return;
                }

                content.Opacity = to;
                var animation = new Anim.DoubleAnimation
                {
                    From = from < 0.01 ? 0.15 : from,
                    To = to,
                    Duration = new Microsoft.UI.Xaml.Duration(TimeSpan.FromMilliseconds(HostFadeMilliseconds)),
                    EasingFunction = new Anim.CubicEase { EasingMode = Anim.EasingMode.EaseOut },
                };
                Anim.Storyboard.SetTarget(animation, content);
                Anim.Storyboard.SetTargetProperty(animation, "Opacity");

                var storyboard = new Anim.Storyboard();
                storyboard.Children.Add(animation);
                if (completed is not null)
                    storyboard.Completed += (_, _) => InvokeAnimationCompletion(completed);
                activityFadeStoryboard = storyboard;
                storyboard.Begin();
            }
            catch (Exception ex)
            {
                activityFadeStoryboard = null;
                try { content.Opacity = to; } catch { }
                InvokeAnimationCompletion(completed);
                Log.Warning(ex, "[widget] activity fade skipped");
            }
        }

        private static int WidgetWidthForMode(WidgetDisplayMode mode) => mode switch
        {
            WidgetDisplayMode.PercentagesOnly => 220,
            WidgetDisplayMode.BarsAndPercentages => 280,
            _ => DefaultWidgetHostWidth,
        };

        private void QueuePositionUpdate(TaskbarChangeReason reason)
            => QueuePositionUpdate(reason, SystemInfos.IsTaskBarCentered(), SystemInfos.IsTaskBarWidgetsEnabled());

        private void QueuePositionUpdate(TaskbarChangeReason reason, bool isCentered, bool isWidgetsEnabled)
        {
            lock (positionRequestLock)
            {
                if (disposedValue)
                    return;

                // Coalesce any number of watcher/layout requests into the latest pending state. Alignment
                // invalidates a saved manual position, so preserve that reason until the pending pass runs.
                if (!positionUpdatePending || reason == TaskbarChangeReason.Alignment)
                    pendingPositionReason = reason;
                pendingTaskbarCentered = isCentered;
                pendingTaskbarWidgetsEnabled = isWidgetsEnabled;
                positionUpdatePending = true;

                if (positionRunnerActive)
                    return;

                positionRunnerActive = true;
            }

            _ = Task.Run(ProcessPositionUpdatesAsync);
        }

        private async Task ProcessPositionUpdatesAsync()
        {
            while (true)
            {
                TaskbarChangeReason reason;
                bool isCentered;
                bool isWidgetsEnabled;
                lock (positionRequestLock)
                {
                    if (disposedValue || !positionUpdatePending)
                    {
                        positionRunnerActive = false;
                        return;
                    }

                    reason = pendingPositionReason;
                    isCentered = pendingTaskbarCentered;
                    isWidgetsEnabled = pendingTaskbarWidgetsEnabled;
                    positionUpdatePending = false;
                }

                await UpdatePositionImpl(reason, isCentered, isWidgetsEnabled);
            }
        }

        private async Task UpdatePositionImpl(TaskbarChangeReason reason, bool isCentered, bool isWidgetsEnabled)
        {
            bool gateAcquired = false;
            var cancellationToken = positionUpdateCancellation.Token;
            try
            {
                await positionUpdateGate.WaitAsync(cancellationToken);
                gateAcquired = true;
                cancellationToken.ThrowIfCancellationRequested();

                if (disposedValue || appWindow is null || IsUserRepositioning)
                    return;
                if (!TryGetLayoutRects(
                        out RECT taskbarScreenRect,
                        out RECT notificationScreenRect,
                        out RECT barScreenRect,
                        out bool hasNotificationArea))
                {
                    return;
                }

                var taskbarRect = ToTaskbarClientRect(taskbarScreenRect, taskbarScreenRect);
                var trayNotifyRect = ToTaskbarClientRect(notificationScreenRect, taskbarScreenRect);
                var barRect = ToTaskbarClientRect(barScreenRect, taskbarScreenRect);

                int offsetX = LoadCustomPosition();
                // Taskbar alignment flipped (e.g. centered -> left): the old manual position now sits on the
                // wrong side, so discard it and re-anchor to the new side's default lane (issue #10).
                if (reason == TaskbarChangeReason.Alignment && offsetX != -1)
                {
                    SaveCustomPosition(-1);
                    offsetX = -1;
                }
                bool useDefault = offsetX == -1;

                // The widget is a left-side taskbar surface by default. Do not reserve the tray-side slot:
                // that reservation made every fresh install land on the right and also competed with the
                // drag solver. A saved custom position remains authoritative.
                classicTaskbarReservation.Restore();

                // The Widgets/weather pill is a XAML element the child-window scan can't see, so fetch its
                // bounds separately (UIA, with a cached fallback) and treat it as an obstacle like any other.
                RECT? wbRect = isWidgetsEnabled ? await taskbarWatcher.GetWidgetsButtonRectAsync() : null;
                cancellationToken.ThrowIfCancellationRequested();
                RECT? wbClient = wbRect is { } wb && wb.right > wb.left ? ToTaskbarClientRect(wb, taskbarScreenRect) : null;
                lastWidgetsButtonClientRect = wbClient;

                // UIA scan of the taskbar's buttons — the only way to see the Win11 XAML app icons. Cache the
                // client rects so the synchronous drag path can reuse them without an async read.
                bool forceObstacles = pendingFreshObstacleScan;
                pendingFreshObstacleScan = false;
                var taskButtonRects = await taskbarWatcher.GetTaskbarButtonRectsAsync(force: forceObstacles);
                cancellationToken.ThrowIfCancellationRequested();
                if (taskButtonRects is not null)
                {
                    var converted = new List<RECT>(taskButtonRects.Count);
                    foreach (var r in taskButtonRects)
                        converted.Add(ToTaskbarClientRect(r, taskbarScreenRect));
                    lastTaskButtonClientRects = converted;
                }

                // All placement below runs along the bar's axis: X for top/bottom bars, Y for left/right
                // bars. Obstacles are mapped to 1-D axis spans so the existing gap/placement solvers
                // (written for X) apply unchanged.
                var (axisStart, axisEnd) = IsVerticalBar
                    ? ComputeUsableVerticalBounds(
                        taskbarRect,
                        hasNotificationArea ? trayNotifyRect : null,
                        TrayClearancePx)
                    : ComputeUsableHorizontalBounds(
                        taskbarRect,
                        hasNotificationArea ? trayNotifyRect : null,
                        TrayClearancePx,
                        IsRtlUI);

                // Preferred axis position: the saved manual position, or the side-appropriate default
                // anchor. On a vertical bar the default is the top of the usable lane (past the Start
                // button, which the gap solver treats as an obstacle either way).
                int preferredX;
                if (!useDefault)
                    preferredX = offsetX;
                else if (IsVerticalBar)
                    preferredX = axisStart;
                else if (IsRtlUI && hasNotificationArea)
                    preferredX = ComputeFarLeftAnchor(taskbarRect, trayNotifyRect, wbRect, taskbarScreenRect, isCentered, isWidgetsEnabled);
                else if (IsRtlUI)
                    preferredX = axisEnd - WidgetHostWidth;
                else if (hasNotificationArea)
                    preferredX = ComputeFarLeftAnchor(taskbarRect, trayNotifyRect, wbRect, taskbarScreenRect, isCentered, isWidgetsEnabled);
                else
                    preferredX = axisStart;

                // Every taskbar button (app icons + system buttons) is an obstacle, so the widget can never rest
                // on top of the app cluster — same set for resting and dragging (issue #17).
                double measuredScale = dpiScale;
                var obstacles = CollectObstacleClientRects(taskbarScreenRect, wbClient, lastTaskButtonClientRects,
                    isCentered, hasNotificationArea ? trayNotifyRect : null);

                // Only ever rest inside a gap that FULLY fits the widget; if none does, don't move it into an
                // overlap — keep the last valid spot (issue #17). First run with no fit hugs the tray.
                var gaps = ComputeFreeGaps(axisStart, axisEnd, ToAxisSpans(obstacles));
                // The widget is not one of its own obstacles, so the gap it sits in measures the full space
                // it may occupy. That is the budget the tile-fit math trims against.
                await RunOnWidgetDispatcherAsync(() =>
                {
                    if (!disposedValue && !IsUserRepositioning && measuredScale == dpiScale)
                        UpdateAvailableWidth(gaps, preferredX);
                }, cancellationToken);
                if (disposedValue || IsUserRepositioning || measuredScale != dpiScale)
                    return;

                // Solve the two native windows together. Using the activity window's previous rectangle as
                // an obstacle made a wider quota tile chase stale bounds; the quota would jump first, then
                // the activity solver could no longer find a lane and hid its window. Only the activity
                // width is flexible, so the quota anchor and the user's chosen left/right order stay stable.
                var pairPlacement = isActivityVisible
                    ? TaskbarWidgetPlacement.PlaceActivityBesideQuota(preferredX, WidgetHostWidth,
                        hasManualActivityPosition ? activityAxisOffset : int.MinValue, dpiScale, widgetOrder, gaps, IsVerticalBar)
                    : null;

                int? placed = pairPlacement is { } pair
                    ? pair.QuotaX
                    : PlaceInFittingGap(preferredX, gaps, WidgetHostWidth);
                if (placed is not { } fitX)
                {
                    if (currentAxisOffset != int.MinValue)
                        return;
                    offsetX = Math.Clamp(preferredX, axisStart, Math.Max(axisStart, axisEnd - WidgetHostWidth));
                }
                else
                {
                    offsetX = fitX;
                }

                int adaptiveLogicalWidth = 0;
                int adaptivePhysicalWidth = 0;
                if (pairPlacement is { } adaptivePair)
                {
                    adaptiveLogicalWidth = Math.Clamp(
                        (int)Math.Floor(adaptivePair.ActivityWidth / dpiScale),
                        ActivityMinimumLogicalLength,
                        ActivityDesiredLogicalLength);
                    adaptivePhysicalWidth = (int)Math.Ceiling(adaptiveLogicalWidth * dpiScale);
                }

                offsetX = ClampToTaskbarMonitor(
                    offsetX,
                    WidgetHostWidth,
                    taskbarScreenRect,
                    notificationScreenRect,
                    barScreenRect,
                    hwndShell,
                    hasNotificationArea,
                    IsVerticalBar);

                int crossOffset = IsVerticalBar ? barRect.left : barRect.top;
                cancellationToken.ThrowIfCancellationRequested();
                if (disposedValue || appWindow is null || !IsAlive)
                    return;

                int activityX = pairPlacement is { } resolvedPair
                    ? resolvedPair.ActivityX + (offsetX - resolvedPair.QuotaX)
                    : int.MinValue;
                int targetX = offsetX;
                int targetY = crossOffset;
                int targetCross = CrossLengthOf(barRect);
                int measuredActivityWidth = ActivityHostWidth;
                await RunOnWidgetDispatcherAsync(() =>
                {
                    if (disposedValue || appWindow is null || IsUserRepositioning)
                        return;

                    // A DPI change or drag on the UI thread since the measurement wins over this pass's width.
                    if (adaptivePhysicalWidth > 0 && ActivityHostWidth == measuredActivityWidth)
                    {
                        if (ActivityHostWidth != adaptivePhysicalWidth)
                            Log.Debug($"activity width adapted to {adaptiveLogicalWidth} logical px beside quota");
                        ActivityHostWidth = adaptivePhysicalWidth;
                        activitySummary?.SetLogicalWidth(adaptiveLogicalWidth);
                    }

                    int previousQuotaOffsetX = currentAxisOffset;
                    int currentHostCross = IsVerticalBar ? appWindow.Size.Width : appWindow.Size.Height;
                    if (currentCrossOffset != targetY || currentHostCross != targetCross)
                    {
                        SyncVerticalColumnWidths(targetCross);
                        var size = HostSize(WidgetHostWidth, targetCross);
                        appWindow.MoveAndResize(new RectInt32(
                            PositionPoint(targetX, targetY).X,
                            PositionPoint(targetX, targetY).Y,
                            size.Width,
                            size.Height));
                        currentAxisOffset = targetX;
                        currentCrossOffset = targetY;
                    }
                    else if (ShouldReposition(currentAxisOffset, targetX, RepositionDeadbandPx))
                    {
                        appWindow.Move(PositionPoint(targetX, targetY));
                        currentAxisOffset = targetX;
                    }
                    if (previousQuotaOffsetX != int.MinValue && previousQuotaOffsetX != targetX)
                        AnimateLayoutSurface(hostContent, ref quotaLayoutStoryboard, previousQuotaOffsetX - targetX, IsVerticalBar);

                    if (!isActivityVisible || activityAppWindow is null)
                        return;
                    if (activityX == int.MinValue)
                    {
                        Log.Debug("activity hidden: no taskbar lane can fit quota plus the minimum activity width");
                        SetActivityHostVisible(false);
                        return;
                    }

                    int previousActivityOffsetX = activityAxisOffset;
                    var activitySize = HostSize(ActivityHostWidth, targetCross);
                    var activityPoint = PositionPoint(activityX, targetY);
                    activityAppWindow.MoveAndResize(new RectInt32(
                        activityPoint.X, activityPoint.Y, activitySize.Width, activitySize.Height));
                    activityAxisOffset = activityX;
                    if (previousActivityOffsetX != int.MinValue && previousActivityOffsetX != activityX)
                        AnimateLayoutSurface(activityHostContent, ref activityLayoutStoryboard, previousActivityOffsetX - activityX, IsVerticalBar);
                }, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                // Widget disposal/topology reconciliation cancels pending UIA placement work.
            }
            catch (Exception ex)
            {
                Log.Warning(ex, $"Taskbar widget position update failed for taskbar=0x{hwndShell.ToInt64():X}");
            }
            finally
            {
                if (gateAcquired)
                    positionUpdateGate.Release();
            }
        }

        private Task RunOnWidgetDispatcherAsync(Action action, CancellationToken cancellationToken)
        {
            var dispatcher = widgetDispatcher ?? throw new InvalidOperationException("Widget dispatcher is unavailable.");
            return DispatchPositionUpdateAsync(dispatcher.HasThreadAccess,
                callback => dispatcher.TryEnqueue(() => callback()), action, cancellationToken);
        }

        internal static Task DispatchPositionUpdateAsync(
            bool hasThreadAccess,
            Func<Action, bool> tryEnqueue,
            Action action,
            CancellationToken cancellationToken)
        {
            if (hasThreadAccess)
            {
                action();
                return Task.CompletedTask;
            }

            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!tryEnqueue(() =>
                {
                    try
                    {
                        action();
                        completion.TrySetResult();
                    }
                    catch (Exception ex)
                    {
                        completion.TrySetException(ex);
                    }
                }))
                completion.TrySetException(new InvalidOperationException("Could not enqueue widget position update."));
            return completion.Task.WaitAsync(cancellationToken);
        }

        /// <summary>Deadband: ignore sub-threshold recompute deltas (rounding / transient tray width
        /// changes) so the widget doesn't visibly twitch on routine taskbar events.</summary>
        /// <remarks><paramref name="currentAxisOffset"/> is <see cref="int.MinValue"/> until the widget
        /// has been placed once, which must always reposition. Subtracting from that sentinel
        /// overflows: when <paramref name="offsetX"/> is 0 the difference is exactly
        /// <see cref="int.MinValue"/>, and <c>Math.Abs</c> of that throws. Widen to long.</remarks>
        internal static bool ShouldReposition(int currentAxisOffset, int offsetX, int deadbandPx)
            => currentAxisOffset == int.MinValue
            || Math.Abs((long)currentAxisOffset - offsetX) >= deadbandPx;

        public void StartDragging()
        {
            if (isDragging || appWindow is null || hostContent is null || summaryPanel is null) return;
            draggingActivity = false;
            CaptureDragOrigins();
            BeginUserRepositioning();
            isDragging = true;
            SetVisible(true);
            classicTaskbarReservation.Restore();
            SetTilesHitTestVisible(false);
            User32.GetWindowRect(hwndShell, out var taskbarRect);
            User32.SetCursorPos(
                taskbarRect.left + appWindow.Position.X + appWindow.Size.Width / 2,
                taskbarRect.top + appWindow.Position.Y + appWindow.Size.Height / 2);
            hostContent.KeyUp += Content_KeyUp;
            hostContent.PointerPressed += Content_PointerPressed;
            hostContent.PointerReleased += Content_PointerReleased;
            PrimeObstacleCacheForDrag();
            if (!host!.HasFocus && hwnd != User32.GetForegroundWindow())
                User32.SetForegroundWindow(hwnd);
        }

        public void EndDragging(bool revert)
        {
            StopDragPolling();
            var dragWindow = DragAppWindow;
            var dragContent = DragContent;
            if (!isDragging || dragWindow is null || dragContent is null || summaryPanel is null)
            {
                if (!isDragging && !isPointerTracking && !isDirectDrag)
                    EndUserRepositioning();
                return;
            }
            isDragging = false;
            dragContent.ReleasePointerCaptures();
            dragContent.KeyUp -= Content_KeyUp;
            dragContent.PointerMoved -= Content_PointerMoved;
            dragContent.PointerPressed -= Content_PointerPressed;
            dragContent.PointerReleased -= Content_PointerReleased;
            SetTilesHitTestVisible(true);
            if (revert)
            {
                RestoreDragOrigins();
                QueuePositionUpdate(TaskbarChangeReason.None);
                EndUserRepositioning();
                RenderDeferredActivitySnapshot();
                return;
            }
            _ = SnapToValidPositionAsync(dragPreviewAxis ?? AxisPositionOf(dragWindow));
        }

        private void Content_KeyUp(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Escape)
                EndDragging(true);
        }

        private void Content_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            var dragWindow = DragAppWindow;
            var dragContent = DragContent;
            if (dragWindow is null || dragContent is null) return;
            e.Handled = true;
            dragContent.PointerMoved += Content_PointerMoved;
            dragContent.CapturePointer(e.Pointer);
            User32.GetCursorPos(out var point);
            lastCursorAxis = ScreenAxisOf(point);
            User32.GetWindowRect(hwndShell, out var taskbarRect);
            draggingInnerAxis = ClientAxisOf(point, taskbarRect) - AxisPositionOf(dragWindow);
            StartDragPolling();
        }

        private void Content_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            StopDragPolling();
            EndDragging(false);
        }

        private void Content_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (appWindow is null || hostContent is null) return;
            hostContent.Focus(Microsoft.UI.Xaml.FocusState.Programmatic);
        }

        private void WidgetSummary_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            var dragWindow = ReferenceEquals(sender, activitySummary) ? activityAppWindow : appWindow;
            if (dragWindow is null || sender is not Microsoft.UI.Xaml.UIElement element) return;
            draggingActivity = ReferenceEquals(sender, activitySummary);
            CaptureDragOrigins();
            BeginUserRepositioning();
            isPointerTracking = true;
            isDirectDrag = false;
            PrimeObstacleCacheForDrag();
            element.CapturePointer(e.Pointer);
            User32.GetCursorPos(out var point);
            pressCursorAxis = ScreenAxisOf(point);
            lastCursorAxis = ScreenAxisOf(point);
            User32.GetWindowRect(hwndShell, out var taskbarRect);
            draggingInnerAxis = ClientAxisOf(point, taskbarRect) - AxisPositionOf(dragWindow);
            StartDragPolling();
        }

        private void WidgetSummary_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (!isPointerTracking || DragAppWindow is null || sender is not Microsoft.UI.Xaml.UIElement) return;
            User32.GetCursorPos(out var point);
            if (!isDirectDrag)
            {
                if (Math.Abs(ScreenAxisOf(point) - pressCursorAxis) < Math.Ceiling(4 * dpiScale))
                    return;
                BeginDirectDrag();
                e.Handled = true;
            }

            SuppressTileClicks();
        }

        private void WidgetSummary_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            StopDragPolling();
            if (!isPointerTracking)
                return;
            bool wasDirectDrag = isDirectDrag;
            (sender as Microsoft.UI.Xaml.UIElement)?.ReleasePointerCaptures();
            if (wasDirectDrag && DragAppWindow is not null)
            {
                _ = SnapToValidPositionAsync(dragPreviewAxis ?? AxisPositionOf(DragAppWindow));
                SuppressTileClicks();
                e.Handled = true;
            }
            isPointerTracking = false;
            isDirectDrag = false;
            if (!wasDirectDrag)
            {
                draggingActivity = false;
                EndUserRepositioning();
                RenderDeferredActivitySnapshot();
            }
        }

        private void WidgetSummary_PointerCanceled(object sender, PointerRoutedEventArgs e)
        {
            StopDragPolling();
            if (!isPointerTracking)
                return;
            bool wasDirectDrag = isDirectDrag;
            isPointerTracking = false;
            isDirectDrag = false;
            (sender as Microsoft.UI.Xaml.UIElement)?.ReleasePointerCaptures();
            if (wasDirectDrag)
            {
                RestoreDragOrigins();
                QueuePositionUpdate(TaskbarChangeReason.None);
            }
            draggingActivity = false;
            EndUserRepositioning();
            RenderDeferredActivitySnapshot();
        }

        private void StartDragPolling()
        {
            dragPollTimer ??= new Microsoft.UI.Xaml.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(16),
            };
            dragPollTimer.Tick -= DragPollTimer_Tick;
            dragPollTimer.Tick += DragPollTimer_Tick;
            dragPollTimer.Start();
        }

        private void StopDragPolling()
        {
            if (dragPollTimer is null)
                return;
            dragPollTimer.Stop();
            dragPollTimer.Tick -= DragPollTimer_Tick;
        }

        private void DragPollTimer_Tick(object? sender, object e)
        {
            if (!isDragging && !isPointerTracking)
            {
                StopDragPolling();
                return;
            }

            bool leftButtonDown = (User32.GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0;
            if (!leftButtonDown)
            {
                StopDragPolling();
                if (isDragging)
                {
                    EndDragging(false);
                    return;
                }

                FinishDirectDragFromPolling();
                return;
            }

            if (!User32.GetCursorPos(out var point))
                return;

            if (isPointerTracking && !isDirectDrag)
            {
                if (Math.Abs(ScreenAxisOf(point) - pressCursorAxis) < Math.Ceiling(4 * dpiScale))
                    return;
                BeginDirectDrag();
            }

            // Pointer events and the polling timer used to solve and move the native window in parallel.
            // Polling is now the single clock; skip an unchanged sample unless a partner exchange is still
            // easing to its destination.
            if (ScreenAxisOf(point) == lastCursorAxis && pendingSwapDraggedX is null)
                return;

            MoveWidgetWithCursor(ScreenAxisOf(point));
        }

        private void BeginDirectDrag()
        {
            isDirectDrag = true;
            if (draggingActivity)
                CompactActivityForDrag();
            classicTaskbarReservation.Restore();
            SuppressTileClicks();
        }

        private void CompactActivityForDrag()
        {
            int dragLogicalWidth = Math.Clamp(
                ActivityDragLogicalWidth,
                ActivityMinimumLogicalLength,
                ActivityDesiredLogicalLength);
            activitySummary?.SetLogicalWidth(dragLogicalWidth);
            ResizeActivityHost(dragLogicalWidth);
            // A drag may begin from the far-right side of the expanded summary. Once compacted, keep the
            // cursor's grab point inside the native window so crossing the centred icon cluster stays smooth.
            draggingInnerAxis = Math.Clamp(draggingInnerAxis, 0, ActivityHostWidth);
        }

        private void FinishDirectDragFromPolling()
        {
            bool wasDirectDrag = isDirectDrag;
            activitySummary?.ReleasePointerCaptures();
            foreach (var tile in tiles)
                tile?.ReleasePointerCaptures();

            isPointerTracking = false;
            isDirectDrag = false;
            if (wasDirectDrag && DragAppWindow is not null)
            {
                _ = SnapToValidPositionAsync(dragPreviewAxis ?? AxisPositionOf(DragAppWindow));
                SuppressTileClicks();
            }
            else
            {
                draggingActivity = false;
                EndUserRepositioning();
                RenderDeferredActivitySnapshot();
            }
        }

        private void BeginUserRepositioning()
        {
            if (userRepositioningRegistered)
                return;

            userRepositioningRegistered = true;
            Interlocked.Increment(ref userRepositioningCount);
        }

        private void EndUserRepositioning()
        {
            if (!userRepositioningRegistered)
                return;

            userRepositioningRegistered = false;
            Interlocked.Decrement(ref userRepositioningCount);
        }

        private void CaptureDragOrigins()
        {
            dragOriginX = DragCurrentOffsetX != int.MinValue
                ? DragCurrentOffsetX
                : DragAppWindow is { } w ? AxisPositionOf(w) : 0;
            dragPartnerOriginX = draggingActivity ? currentAxisOffset : activityAxisOffset;
            dragOriginOrder = widgetOrder;
            pendingSwapDraggedX = null;
            pendingSwapVisual = null;
        }

        private void RestoreDragOrigins()
        {
            if (draggingActivity)
            {
                activityAppWindow?.Move(PositionPoint(dragOriginX, currentCrossOffset));
                if (dragPartnerOriginX != int.MinValue)
                    appWindow?.Move(PositionPoint(dragPartnerOriginX, currentCrossOffset));
                activityAxisOffset = dragOriginX;
                currentAxisOffset = dragPartnerOriginX;
            }
            else
            {
                appWindow?.Move(PositionPoint(dragOriginX, currentCrossOffset));
                if (dragPartnerOriginX != int.MinValue)
                    activityAppWindow?.Move(PositionPoint(dragPartnerOriginX, currentCrossOffset));
                currentAxisOffset = dragOriginX;
                activityAxisOffset = dragPartnerOriginX;
            }

            widgetOrder = dragOriginOrder;
            pendingSwapDraggedX = null;
            pendingSwapVisual = null;
            dragPreviewAxis = null;
            activeDragGap = null;
        }

        private void SetTilesHitTestVisible(bool visible)
        {
            foreach (var tile in tiles)
            {
                if (tile is not null)
                    tile.IsHitTestVisible = visible;
            }
            if (activitySummary is not null)
                activitySummary.IsHitTestVisible = visible;
        }

        // A drag can cross tiles, so every tile swallows the click that ends it — otherwise releasing over
        // a neighbour opens the flyout right after a reposition.
        private void SuppressTileClicks()
        {
            foreach (var tile in tiles)
            {
                if (tile is not null)
                    tile.SuppressNextClick = true;
            }
            if (activitySummary is not null)
                activitySummary.SuppressNextClick = true;
        }

        /// <summary>
        /// Drags the widget with the cursor inside whichever free gap the CURSOR currently occupies, so it
        /// tracks the pointer smoothly across a whole zone and never overlaps a shell element.
        ///
        /// Selecting the gap by cursor position (rather than by distance to the widget, as before) is what
        /// fixes issue #21: while the cursor crosses the centred icon cluster the widget simply waits,
        /// pinned to the edge of the gap it is in, and picks up the pointer again the moment the cursor
        /// enters the next gap. The old "nearest fitting gap" rule flipped between the left and right zones
        /// mid-drag, which read as the widget jumping between lanes at random or refusing to move.
        /// </summary>
        private void MoveWidgetWithCursor(int cursorAxisScreen)
        {
            var dragWindow = DragAppWindow;
            if (dragWindow is null) return;
            if (!TryGetLayoutRects(
                    out RECT taskbarRect,
                    out RECT notificationRect,
                    out _,
                    out bool hasNotificationArea))
            {
                return;
            }
            var taskbarClientRect = ToTaskbarClientRect(taskbarRect, taskbarRect);
            var trayNotifyClientRect = ToTaskbarClientRect(notificationRect, taskbarRect);

            // Axis-space throughout: bounds/gaps/desired/target are positions along the bar (Y on a
            // vertical bar), only the final Move translates back to a window Point.
            var (leftBound, rightBound) = IsVerticalBar
                ? ComputeUsableVerticalBounds(
                    taskbarClientRect,
                    hasNotificationArea ? trayNotifyClientRect : null,
                    TrayClearancePx)
                : ComputeUsableHorizontalBounds(
                    taskbarClientRect,
                    hasNotificationArea ? trayNotifyClientRect : null,
                    TrayClearancePx,
                    IsRtlUI);
            var obstacles = CollectObstacleClientRects(taskbarRect, lastWidgetsButtonClientRect, lastTaskButtonClientRects,
                pendingTaskbarCentered, hasNotificationArea ? trayNotifyClientRect : null);
            var gaps = ComputeFreeGaps(leftBound, rightBound, ToAxisSpans(obstacles));

            int cursorClientX = cursorAxisScreen - (IsVerticalBar ? taskbarRect.top : taskbarRect.left);
            int desiredX = cursorClientX - draggingInnerAxis;

            var gap = SelectDragGap(gaps, cursorClientX, desiredX, DragWidth, activeDragGap);
            // A separated pair can share one shell lane. While the pointer crosses the partner, the
            // current lane is still the correct lane even if its cached bounds moved by a pixel or its
            // width is temporarily tight. Keep the drag alive long enough for the partner swap to start.
            if (gap is null && activeDragGap is { } rememberedGap
                && rememberedGap.end - rememberedGap.start >= DragWidth)
            {
                gap = rememberedGap;
            }
            if (gap is not { } selectedZone)
            {
                // No gap can hold the widget at all (very crowded bar): leave it where it is.
                LogDragState(cursorClientX, desiredX, leftBound, rightBound, gaps, obstacles, null, currentAxisOffset);
                lastCursorAxis = cursorAxisScreen;
                return;
            }

            activeDragGap = selectedZone;
            UpdatePartnerSwap(desiredX, gaps);
            var swapVisual = pendingSwapVisual;
            int targetX = pendingSwapDraggedX
                ?? Math.Clamp(desiredX, selectedZone.start, selectedZone.end - DragWidth);
            pendingSwapDraggedX = null;

            // Never allow the two native windows to occupy the same pixels. A pointer crossing the
            // partner is held at the nearest separated edge until the atomic pair swap takes over.
            int partnerX = draggingActivity ? currentAxisOffset : activityAxisOffset;
            int partnerWidth = draggingActivity ? WidgetHostWidth : ActivityHostWidth;
            if (partnerX != int.MinValue
                && targetX < partnerX + partnerWidth
                && targetX + DragWidth > partnerX)
            {
                int separation = (int)Math.Ceiling(ActivitySummaryMarginLogicalPx * dpiScale);
                bool draggedGoesLeft = desiredX + DragWidth / 2 < partnerX + partnerWidth / 2;
                int separatedX = draggedGoesLeft
                    ? partnerX - separation - DragWidth
                    : partnerX + partnerWidth + separation;
                targetX = separatedX >= selectedZone.start
                    && separatedX + DragWidth <= selectedZone.end
                    ? separatedX
                    : (DragCurrentOffsetX != int.MinValue ? DragCurrentOffsetX : targetX);
            }

            if (draggingActivity && partnerX != int.MinValue
                && TaskbarWidgetPlacement.SnapNextToPartner(
                    targetX,
                    DragWidth,
                    partnerX,
                    partnerWidth,
                    (int)Math.Ceiling(ActivitySummaryMarginLogicalPx * dpiScale),
                    (int)Math.Ceiling(PartnerSnapLogicalPx * dpiScale),
                    gaps) is { } liveSnapX)
            {
                targetX = liveSnapX;
            }

            LogDragState(cursorClientX, desiredX, leftBound, rightBound, gaps, obstacles, selectedZone, targetX);
            dragWindow.Move(PositionPoint(targetX, currentCrossOffset));
            dragPreviewAxis = targetX;
            if (swapVisual is { } visual)
                AnimatePairSwapVisual(visual.quotaOld, visual.quotaNew, visual.activityOld, visual.activityNew);
            pendingSwapVisual = null;
            ResyncGrabPoint(cursorClientX, targetX, desiredX);
            lastCursorAxis = cursorAxisScreen;
        }

        private void UpdatePartnerSwap(int draggedX, List<(int start, int end)> gaps)
        {
            int partnerX = draggingActivity ? currentAxisOffset : activityAxisOffset;
            if (partnerX == int.MinValue)
                return;

            var nextOrder = TaskbarWidgetPlacement.OrderForDraggedWidget(
                draggingActivity ? TaskbarWidgetRole.Activity : TaskbarWidgetRole.Quota,
                draggedX,
                DragWidth,
                partnerX,
                draggingActivity ? WidgetHostWidth : ActivityHostWidth,
                widgetOrder,
                (int)Math.Ceiling(12 * dpiScale));
            if (nextOrder != widgetOrder)
            {
                int anchor = Math.Min(dragOriginX, dragPartnerOriginX);
                int separation = (int)Math.Ceiling(ActivitySummaryMarginLogicalPx * dpiScale);
                var pair = TaskbarWidgetPlacement.PlacePair(
                    anchor,
                    WidgetHostWidth,
                    ActivityHostWidth,
                    separation,
                    nextOrder,
                    gaps);
                if (pair is not { } placement)
                    return;

                int oldQuotaX = currentAxisOffset;
                int oldActivityX = activityAxisOffset;
                int partnerTarget = draggingActivity ? placement.QuotaX : placement.ActivityX;
                int draggedTarget = draggingActivity ? placement.ActivityX : placement.QuotaX;
                if (draggingActivity)
                {
                    appWindow?.Move(PositionPoint(partnerTarget, currentCrossOffset));
                    currentAxisOffset = partnerTarget;
                }
                else
                {
                    activityAppWindow?.Move(PositionPoint(partnerTarget, currentCrossOffset));
                    activityAxisOffset = partnerTarget;
                }

                widgetOrder = nextOrder;
                pendingSwapDraggedX = draggedTarget;
                if (oldQuotaX != int.MinValue && oldActivityX != int.MinValue)
                    pendingSwapVisual = (oldQuotaX, placement.QuotaX, oldActivityX, placement.ActivityX);
            }
        }

        private void AnimatePairSwapVisual(int quotaOldX, int quotaNewX, int activityOldX, int activityNewX)
        {
            if (hostContent is null || activityHostContent is null)
                return;

            var quotaTransform = hostContent.RenderTransform as Microsoft.UI.Xaml.Media.CompositeTransform;
            var activityTransform = activityHostContent.RenderTransform as Microsoft.UI.Xaml.Media.CompositeTransform;
            if (quotaTransform is null || activityTransform is null)
                return;

            try
            {
                swapVisualStoryboard?.Stop();
                string axisProperty = IsVerticalBar ? "TranslateY" : "TranslateX";
                if (IsVerticalBar)
                {
                    quotaTransform.TranslateY = quotaOldX - quotaNewX;
                    activityTransform.TranslateY = activityOldX - activityNewX;
                }
                else
                {
                    quotaTransform.TranslateX = quotaOldX - quotaNewX;
                    activityTransform.TranslateX = activityOldX - activityNewX;
                }

                var storyboard = new Anim.Storyboard();
                var quotaSlide = new Anim.DoubleAnimation
                {
                    To = 0,
                    Duration = TimeSpan.FromMilliseconds(180),
                    EasingFunction = new Anim.CubicEase { EasingMode = Anim.EasingMode.EaseOut },
                    EnableDependentAnimation = true,
                };
                Anim.Storyboard.SetTarget(quotaSlide, quotaTransform);
                Anim.Storyboard.SetTargetProperty(quotaSlide, axisProperty);

                var activitySlide = new Anim.DoubleAnimation
                {
                    To = 0,
                    Duration = TimeSpan.FromMilliseconds(180),
                    EasingFunction = new Anim.CubicEase { EasingMode = Anim.EasingMode.EaseOut },
                    EnableDependentAnimation = true,
                };
                Anim.Storyboard.SetTarget(activitySlide, activityTransform);
                Anim.Storyboard.SetTargetProperty(activitySlide, axisProperty);

                storyboard.Children.Add(quotaSlide);
                storyboard.Children.Add(activitySlide);
                swapVisualStoryboard = storyboard;
                storyboard.Begin();
            }
            catch (Exception ex)
            {
                swapVisualStoryboard = null;
                try
                {
                    quotaTransform.TranslateX = 0;
                    quotaTransform.TranslateY = 0;
                    activityTransform.TranslateX = 0;
                    activityTransform.TranslateY = 0;
                }
                catch { }
                Log.Warning(ex, "[widget] pair-swap animation skipped");
            }
        }

        /// <summary>
        /// Records the drag solve whenever the picture changes (a different gap is tracked, or the gap set
        /// itself changed). One line per change keeps the log small while still showing exactly which
        /// obstacle pinned the widget — a drag that only moves one way looks identical to the user whether the
        /// cause is a phantom obstacle, a bad grab offset, or clamped bounds.
        ///
        /// The gap set is compared by SHAPE, not by count: obstacles move and resize far more often than they
        /// appear or disappear, so counting alone silently swallowed the changes most worth seeing.
        /// </summary>
        private void LogDragState(
            int cursorClientX,
            int desiredX,
            int leftBound,
            int rightBound,
            List<(int start, int end)> gaps,
            List<RECT> obstacles,
            (int start, int end)? zone,
            int targetX)
        {
            int gapHash = HashSpans(gaps);
            if (zone == loggedDragZone && gapHash == loggedDragGapHash)
                return;

            loggedDragZone = zone;
            loggedDragGapHash = gapHash;

            // Built in one buffer rather than via ConvertAll + Join, which allocated two intermediate
            // string lists per line on a path that runs inside a live drag.
            var text = new StringBuilder(256);
            text.Append("drag solve: cursor=").Append(cursorClientX)
                .Append(" grab=").Append(draggingInnerAxis)
                .Append(" desired=").Append(desiredX)
                .Append(" width=").Append(DragWidth)
                .Append(" bounds=[").Append(leftBound).Append(',').Append(rightBound).Append(')')
                .Append(" zone=");
            if (zone is { } z)
                text.Append('[').Append(z.start).Append(',').Append(z.end).Append(')');
            else
                text.Append("none");
            text.Append(" target=").Append(targetX).Append(" gaps=");
            AppendSpans(text, gaps);
            text.Append(" obstacles=");
            AppendObstacles(text, obstacles, IsVerticalBar);
            Log.Debug(text.ToString());
        }

        private static int HashSpans(List<(int start, int end)> spans)
        {
            var hash = new HashCode();
            foreach (var (start, end) in spans)
            {
                hash.Add(start);
                hash.Add(end);
            }
            return hash.ToHashCode();
        }

        private static void AppendSpans(StringBuilder text, List<(int start, int end)> spans)
        {
            if (spans.Count == 0) { text.Append('-'); return; }
            for (int i = 0; i < spans.Count; i++)
            {
                if (i > 0) text.Append(',');
                text.Append('[').Append(spans[i].start).Append(',').Append(spans[i].end).Append(')');
            }
        }

        private static void AppendObstacles(StringBuilder text, List<RECT> obstacles, bool vertical = false)
        {
            if (obstacles.Count == 0) { text.Append('-'); return; }
            for (int i = 0; i < obstacles.Count; i++)
            {
                if (i > 0) text.Append(',');
                var o = obstacles[i];
                text.Append('[').Append(vertical ? o.top : o.left).Append(',').Append(vertical ? o.bottom : o.right).Append(')');
            }
        }

        /// <summary>
        /// Re-anchors the grab point whenever the widget is pinned and the cursor has run past it (span end
        /// or icon cluster). Without this the pointer builds up an invisible offset and the drag feels dead
        /// until the hand travels all the way back.
        ///
        /// Awqat-Salaat solves the same problem by clamping the physical cursor with SetCursorPos, but that
        /// traps the user's mouse — it cannot be moved past the taskbar end while a drag is held. Moving the
        /// grab point instead keeps the pointer completely free and still responds the instant the user
        /// reverses direction. The offset stays within the widget so the grab never leaves the control.
        /// </summary>
        private void ResyncGrabPoint(int cursorClientX, int targetX, int desiredX)
        {
            if (desiredX == targetX)
                return;

            draggingInnerAxis = Math.Clamp(cursorClientX - targetX, 0, DragWidth);
        }

        /// <summary>
        /// Chooses the gap the dragged widget lives in for this pointer sample:
        /// the gap under the cursor when it fits the widget; otherwise the gap the drag is already in
        /// (so passing over an icon cluster doesn't teleport the widget); otherwise the nearest fitting gap.
        /// Returns null when no gap can hold the widget.
        /// </summary>
        internal static (int start, int end)? SelectDragGap(
            List<(int start, int end)> gaps, int cursorX, int desiredX, int width, (int start, int end)? current)
        {
            (int start, int end)? underCursor = null;
            (int start, int end)? sticky = null;
            (int start, int end)? directionalHandoff = null;
            (int start, int end)? nearest = null;
            long nearestDistance = long.MaxValue;

            foreach (var gap in gaps)
            {
                if (gap.end - gap.start < width)
                    continue;

                if (cursorX >= gap.start && cursorX < gap.end)
                    underCursor = gap;

                // The current gap is matched by overlap, not equality: obstacle bounds shift by a pixel or
                // two between samples as the shell relayouts, which would otherwise drop the sticky gap.
                if (current is { } c && gap.start < c.end && gap.end > c.start)
                    sticky = gap;

                long distance = Math.Abs((long)Math.Clamp(desiredX, gap.start, gap.end - width) - desiredX);
                if (distance < nearestDistance)
                {
                    nearestDistance = distance;
                    nearest = gap;
                }
            }

            // While the pointer crosses an occupied center, hand off at the midpoint between the current
            // lane and the next lane in the direction of travel. This gives one predictable snap and then
            // continuous tracking, instead of pinning the widget until the pointer reaches the far lane.
            if (sticky is { } currentGap)
            {
                if (cursorX >= currentGap.end)
                {
                    var nextCandidates = gaps
                        .Where(gap => gap.end - gap.start >= width && gap.start >= currentGap.end)
                        .OrderBy(gap => gap.start);
                    if (nextCandidates.Any())
                    {
                        var next = nextCandidates.First();
                        if (cursorX > currentGap.end + (next.start - currentGap.end) / 2)
                            directionalHandoff = next;
                    }
                }
                else if (cursorX < currentGap.start)
                {
                    var previousCandidates = gaps
                        .Where(gap => gap.end - gap.start >= width && gap.end <= currentGap.start)
                        .OrderByDescending(gap => gap.end);
                    if (previousCandidates.Any())
                    {
                        var previous = previousCandidates.First();
                        if (cursorX < previous.end + (currentGap.start - previous.end) / 2)
                            directionalHandoff = previous;
                    }
                }
            }

            return underCursor ?? directionalHandoff ?? sticky ?? nearest;
        }

        /// <summary>
        /// Settles the widget after a drag: snaps the dropped position to the nearest gap that fully fits
        /// it, so it rests beside shell elements instead of on top of them. Obstacle bounds are re-read
        /// here (UIA, off the UI thread) rather than during the drag, which keeps the drag itself smooth.
        /// Falls back to the pre-drag position when nothing fits.
        /// </summary>
        private async Task SnapToValidPositionAsync(int droppedX)
        {
            if (DragAppWindow is null)
            {
                EndUserRepositioning();
                return;
            }

            bool activityWasDragged = draggingActivity;
            isSettling = true;
            try
            {
                if (!TryGetLayoutRects(
                        out RECT taskbarScreenRect,
                        out RECT notificationScreenRect,
                        out _,
                        out bool hasNotificationArea))
                {
                    return;
                }
                var taskbarRect = ToTaskbarClientRect(taskbarScreenRect, taskbarScreenRect);
                var trayNotifyRect = ToTaskbarClientRect(notificationScreenRect, taskbarScreenRect);

                await RefreshObstacleCacheAsync(taskbarScreenRect);

                // A newer drag or press may have started while this settle was suspended on the UIA read
                // above, and the widget may have been torn down. Either way this result is stale: letting
                // it run would move the window, clear the new drag's dragPreviewAxis/activeDragGap, and
                // persist a position the user has already dragged away from.
                if (disposedValue || appWindow is null || !IsAlive || isDragging || isPointerTracking)
                    return;

                var obstacles = CollectObstacleClientRects(taskbarScreenRect, lastWidgetsButtonClientRect, lastTaskButtonClientRects,
                    pendingTaskbarCentered, hasNotificationArea ? trayNotifyRect : null);
                var (leftBound, rightBound) = IsVerticalBar
                    ? ComputeUsableVerticalBounds(
                        taskbarRect,
                        hasNotificationArea ? trayNotifyRect : null,
                        TrayClearancePx)
                    : ComputeUsableHorizontalBounds(
                        taskbarRect,
                        hasNotificationArea ? trayNotifyRect : null,
                        TrayClearancePx,
                        IsRtlUI);
                var gaps = ComputeFreeGaps(leftBound, rightBound, ToAxisSpans(obstacles));

                int snapGap = (int)Math.Ceiling(ActivitySummaryMarginLogicalPx * dpiScale);
                int crossLength = CrossLengthOf(taskbarRect);
                var independentObstacles = new List<RECT>(obstacles);
                if (draggingActivity && currentAxisOffset != int.MinValue)
                {
                    independentObstacles.Add(AxisSpanRect(
                        currentAxisOffset - snapGap,
                        currentAxisOffset + WidgetHostWidth + snapGap,
                        crossLength));
                }
                else if (!draggingActivity && activityAxisOffset != int.MinValue)
                {
                    independentObstacles.Add(AxisSpanRect(
                        activityAxisOffset - snapGap,
                        activityAxisOffset + ActivityHostWidth + snapGap,
                        crossLength));
                }
                var independentGaps = ComputeFreeGaps(leftBound, rightBound, ToAxisSpans(independentObstacles));
                int settledX = PlaceInFittingGap(droppedX, independentGaps, DragWidth)
                    ?? (DragCurrentOffsetX != int.MinValue
                        ? DragCurrentOffsetX
                        : ClampToSpan(droppedX, leftBound, rightBound, DragWidth));
                bool activitySnappedToQuota = false;
                if (activityWasDragged && currentAxisOffset != int.MinValue
                    && TaskbarWidgetPlacement.SnapNextToPartner(
                        droppedX,
                        DragWidth,
                        currentAxisOffset,
                        WidgetHostWidth,
                        snapGap,
                        (int)Math.Ceiling(PartnerSnapLogicalPx * dpiScale),
                        independentGaps) is { } partnerSnapX)
                {
                    settledX = partnerSnapX;
                    activitySnappedToQuota = true;
                    widgetOrder = settledX < currentAxisOffset
                        ? TaskbarWidgetOrder.ActivityFirst
                        : TaskbarWidgetOrder.QuotaFirst;
                }

                DragAppWindow!.Move(PositionPoint(settledX, currentCrossOffset));
                if (draggingActivity)
                {
                    activityAxisOffset = settledX;
                }
                else
                {
                    currentAxisOffset = settledX;
                }
                if (currentAxisOffset != int.MinValue)
                    SaveCustomPosition(currentAxisOffset);
                if (activitySnappedToQuota)
                {
                    ClearManualActivityPosition();
                }
                else if (activityAxisOffset != int.MinValue
                    && (activityWasDragged || hasManualActivityPosition))
                {
                    SaveActivityPosition(activityAxisOffset);
                }
                dragPreviewAxis = null;
                activeDragGap = null;
                pendingSwapDraggedX = null;
                pendingSwapVisual = null;
                SaveWidgetOrder();
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Failed to settle widget after drag");
            }
            finally
            {
                isSettling = false;
                draggingActivity = false;
                if (!isDragging && !isPointerTracking && !isDirectDrag)
                {
                    EndUserRepositioning();
                    RenderDeferredActivitySnapshot();
                    if (activityWasDragged)
                        QueuePositionUpdate(TaskbarChangeReason.None);
                }
            }
        }

        private void RenderDeferredActivitySnapshot()
        {
            if (disposedValue || activitySummary is null)
                return;
            if (pendingEmptyActivitySnapshot is { } pending)
            {
                pendingEmptyActivitySnapshot = null;
                activityEmptySnapshotTimer.Stop();
                activitySnapshotRenderPending = true;
                ApplyActivitySnapshot(pending, forceRender: true);
                return;
            }

            if (!activitySnapshotRenderPending)
                return;

            activitySnapshotRenderPending = false;
            ApplyActivitySnapshot(activitySnapshot, forceRender: true);
        }

        /// <summary>
        /// Re-reads the obstacle bounds only visible through UI Automation (the Win11 XAML app icons and
        /// the Widgets/weather pill) into the caches the synchronous drag path reads. Called when a drag
        /// starts and when it ends, so the gaps the drag tracks reflect the bar as it is right now.
        /// </summary>
        private async Task RefreshObstacleCacheAsync(RECT taskbarScreenRect)
        {
            if (SystemInfos.IsTaskBarWidgetsEnabled()
                && await taskbarWatcher.GetWidgetsButtonRectAsync() is { } wb && wb.right > wb.left)
            {
                lastWidgetsButtonClientRect = ToTaskbarClientRect(wb, taskbarScreenRect);
            }

            if (await taskbarWatcher.GetTaskbarButtonRectsAsync(force: true) is { } taskButtonRects)
            {
                var converted = new List<RECT>(taskButtonRects.Count);
                foreach (var r in taskButtonRects)
                    converted.Add(ToTaskbarClientRect(r, taskbarScreenRect));
                lastTaskButtonClientRects = converted;
            }
        }

        private void PrimeObstacleCacheForDrag()
        {
            activeDragGap = null;
            loggedDragZone = null;
            loggedDragGapHash = 0;
            User32.GetWindowRect(hwndShell, out RECT taskbarScreenRect);
            _ = PrimeObstacleCacheAsync(taskbarScreenRect);
        }

        /// <summary>
        /// Fire-and-forget wrapper for the drag-start cache prime. A UIA read can fail while Explorer is
        /// rebuilding; without this the discarded task would surface an unobserved exception instead of a
        /// warning, and the drag simply falls back to the previously cached obstacle bounds.
        /// </summary>
        private async Task PrimeObstacleCacheAsync(RECT taskbarScreenRect)
        {
            try
            {
                await RefreshObstacleCacheAsync(taskbarScreenRect);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Failed to prime the taskbar obstacle cache for a drag");
            }
        }

        /// <summary>Keeps a widget of <paramref name="width"/> inside [leftBound, rightBound].</summary>
        internal static int ClampToSpan(int desiredX, int leftBound, int rightBound, int width)
        {
            int maxX = rightBound - width;
            return maxX <= leftBound ? leftBound : Math.Clamp(desiredX, leftBound, maxX);
        }

        // Collects the taskbar-client rects of everything the widget must not overlap: the Start button and
        // search box (classic child windows), every taskbar button from the UIA scan (the Win11 XAML app
        // icons plus system buttons), the Widgets/weather pill, and any other injected sibling widgets. The
        // ReBarWindow32 container is excluded — it spans the whole item area and would leave no gaps.
        // taskButtonClientRects is the cached UIA set so both the resting and drag paths use identical
        // obstacles (issue #17).
        private List<RECT> CollectObstacleClientRects(RECT taskbarScreenRect, RECT? widgetsPillClient,
            List<RECT> taskButtonClientRects, bool isCentered, RECT? tray)
        {
            var result = new List<RECT>();

            if (hwndStart != IntPtr.Zero
                && User32.IsWindowVisible(hwndStart)
                && User32.GetWindowRect(hwndStart, out RECT startRect)
                && startRect.right > startRect.left)
            {
                result.Add(ToTaskbarClientRect(startRect, taskbarScreenRect));
            }

            // Classic taskbars (Win10 / third-party shells) expose Start/search as child windows here; on
            // Win11 these return little and the UIA button set below carries the app icons.
            foreach (var bounds in GetTaskbarItemBandWindows(includeAppButtons: true, excludeContainer: true))
                result.Add(ToTaskbarClientRect(bounds, taskbarScreenRect));

            result.AddRange(taskButtonClientRects);
            // Container filtering is by span ALONG the bar axis: a vertical bar's icons are as wide as
            // the bar but short along Y, so measuring width there would discard every real obstacle.
            int axisLength = AxisLengthOf(taskbarScreenRect);
            result = FilterContainerRects(result, axisLength, IsVerticalBar);
            if (isCentered && !IsVerticalBar)
                ApplyDockClearance(result, dpiScale, widgetsPillClient, tray);

            if (widgetsPillClient is { } pill && pill.right > pill.left && FitsObstacleWidth(pill, axisLength, IsVerticalBar))
                result.Add(pill);

            try
            {
                foreach (var wnd in GetOtherInjectedWindows())
                {
                    // Hidden siblings (a widget whose provider is off, or a host left over from an earlier
                    // taskbar rebuild) keep their last rect. Counting those as obstacles blocks a zone the
                    // user can see is empty, so the widget refuses to be dragged into it.
                    if (!User32.IsWindowVisible(wnd))
                        continue;
                    if (User32.GetWindowRect(wnd, out var injectedBounds) && injectedBounds.right > injectedBounds.left
                        && FitsObstacleWidth(injectedBounds, axisLength, IsVerticalBar))
                        result.Add(ToTaskbarClientRect(injectedBounds, taskbarScreenRect));
                }
            }
            catch (Exception ex) { Log.Warning(ex, "overlap scan failed"); }

            return IsVerticalBar
                ? FilterOffBandRects(result, CrossLengthOf(taskbarScreenRect), vertical: true)
                : FilterOffBandRects(result, taskbarScreenRect.bottom - taskbarScreenRect.top);
        }

        internal static void ApplyDockClearance(List<RECT> buttons, double scale, RECT? pill, RECT? tray)
        {
            int clearance = (int)Math.Ceiling(DockClearanceLogicalPx * scale);
            for (int i = 0; i < buttons.Count; i++)
            {
                var button = buttons[i];
                if (button.right <= button.left
                    || (pill is { } p && button.left < p.right && button.right > p.left)
                    || (tray is { } t && button.left < t.right && button.right > t.left))
                    continue;
                button.left -= clearance;
                buttons[i] = button;
            }
        }

        /// <summary>
        /// Drops obstacle rects that do not sit in the taskbar band. Everything reaching the gap solver is in
        /// taskbar-client coords, so the band is [0, taskbarHeight); rects above it come from popups hosted in
        /// the taskbar's window/UIA tree (Widgets flyout, icon overflow, jump lists, tooltips). They span wide
        /// horizontal ranges, and keeping them erases the free gaps under them — the widget then drags in one
        /// direction only, or not at all.
        /// </summary>
        internal static List<RECT> FilterOffBandRects(List<RECT> rects, int taskbarHeight, bool vertical = false)
        {
            if (taskbarHeight <= 0)
                return rects;

            var kept = new List<RECT>(rects.Count);
            foreach (var r in rects)
            {
                // On a vertical bar the cross band is horizontal: popups hang off the bar's inner
                // edge (to its right on a left bar), outside the bar's client width.
                bool onBand = vertical
                    ? IsInHorizontalBand(r, 0, taskbarHeight)
                    : IsInVerticalBand(r, 0, taskbarHeight);
                if (onBand)
                    kept.Add(r);
            }
            return kept;
        }

        /// <summary>Horizontal mirror of <see cref="IsInVerticalBand"/> for left/right bars.</summary>
        internal static bool IsInHorizontalBand(RECT rect, int bandLeft, int bandRight)
        {
            int width = rect.right - rect.left;
            if (width <= 0)
                return true;

            int overlap = Math.Min(rect.right, bandRight) - Math.Max(rect.left, bandLeft);
            return overlap * 2 >= width;
        }

        /// <summary>
        /// True when most of <paramref name="rect"/>'s height falls inside [bandTop, bandBottom). Zero-height
        /// rects are kept: some shell elements report an empty vertical extent while still occupying the bar.
        /// </summary>
        internal static bool IsInVerticalBand(RECT rect, int bandTop, int bandBottom)
        {
            int height = rect.bottom - rect.top;
            if (height <= 0)
                return true;

            int overlap = Math.Min(rect.bottom, bandBottom) - Math.Max(rect.top, bandTop);
            return overlap * 2 >= height;
        }

        /// <summary>
        /// Drops obstacle rects that are really containers, not elements. The UIA tree exposes grouping
        /// elements whose bounds span most of the bar; treating one as an obstacle wipes out every free gap,
        /// which is why the widget could get stuck in a narrow band or refuse to move at all (issue #21).
        /// </summary>
        internal static List<RECT> FilterContainerRects(List<RECT> rects, int taskbarWidth)
            => FilterContainerRects(rects, taskbarWidth, vertical: false);

        internal static List<RECT> FilterContainerRects(List<RECT> rects, int axisLength, bool vertical)
        {
            if (axisLength <= 0)
                return rects;

            var kept = new List<RECT>(rects.Count);
            foreach (var r in rects)
            {
                if (FitsObstacleWidth(r, axisLength, vertical))
                    kept.Add(r);
            }
            return kept;
        }

        private static bool FitsObstacleWidth(RECT rect, int taskbarWidth)
            => FitsObstacleWidth(rect, taskbarWidth, vertical: false);

        private static bool FitsObstacleWidth(RECT rect, int axisLength, bool vertical)
        {
            if (axisLength <= 0)
                return true;
            int span = vertical ? rect.bottom - rect.top : rect.right - rect.left;
            return span <= axisLength / 2;
        }

        // Merges the obstacle rects (clipped to [leftBound, rightBound]) and returns the free horizontal
        // gaps between them. Each gap is a [start, end) span the widget could occupy.
        internal static List<(int start, int end)> ComputeFreeGaps(int leftBound, int rightBound, List<RECT> obstacles)
        {
            var gaps = new List<(int, int)>();
            if (rightBound <= leftBound)
                return gaps;

            var blocked = new List<(int start, int end)>();
            foreach (var o in obstacles)
            {
                int s = Math.Max(leftBound, o.left);
                int e = Math.Min(rightBound, o.right);
                if (e > s)
                    blocked.Add((s, e));
            }
            blocked.Sort((a, b) => a.start.CompareTo(b.start));

            int cursor = leftBound;
            foreach (var (s, e) in blocked)
            {
                if (s > cursor)
                    gaps.Add((cursor, s));
                cursor = Math.Max(cursor, e);
            }
            if (cursor < rightBound)
                gaps.Add((cursor, rightBound));

            return gaps;
        }

        // Picks the position closest to preferredX that fully fits a widget of the given width inside one of
        // the free gaps. Returns null when no gap is wide enough — the caller then declines to move rather
        // than force an overlap (issue #17).
        internal static int? PlaceInFittingGap(int preferredX, IReadOnlyList<(int start, int end)> gaps, int width)
        {
            int? best = null;
            long bestDist = long.MaxValue;
            foreach (var (start, end) in gaps)
            {
                if (end - start < width)
                    continue;
                int candidate = Math.Clamp(preferredX, start, end - width);
                long dist = Math.Abs((long)candidate - preferredX);
                if (dist < bestDist)
                {
                    bestDist = dist;
                    best = candidate;
                }
            }
            return best;
        }

        internal static (int left, int right) ComputeUsableHorizontalBounds(
            RECT taskbarRect,
            RECT? notificationRect,
            int clearance,
            bool isRtl)
        {
            if (notificationRect is not { } tray)
            {
                int left = isRtl ? Math.Min(taskbarRect.right, Math.Max(taskbarRect.left, clearance)) : taskbarRect.left;
                int right = isRtl
                    ? taskbarRect.right
                    : Math.Max(left, taskbarRect.right - clearance);
                return (left, right);
            }

            int leftBound = isRtl ? Math.Max(taskbarRect.left, tray.right) : taskbarRect.left;
            int rightBound = Math.Max(
                leftBound,
                (isRtl ? taskbarRect.right : tray.left) - clearance);
            if (!isRtl)
                rightBound = Math.Min(rightBound, taskbarRect.right);
            return (leftBound, rightBound);
        }

        /// <summary>
        /// Vertical-bar mirror of <see cref="ComputeUsableHorizontalBounds"/>: the usable lane runs from
        /// the top of the bar down to the notification area (clock/tray cluster at the bottom of a
        /// left/right bar), minus clearance.
        /// </summary>
        internal static (int top, int bottom) ComputeUsableVerticalBounds(
            RECT taskbarRect,
            RECT? notificationRect,
            int clearance)
        {
            int top = taskbarRect.top;
            if (notificationRect is not { } tray)
            {
                int bottom = Math.Max(top, taskbarRect.bottom - Math.Max(0, clearance));
                return (top, bottom);
            }

            int bottomBound = Math.Max(top, Math.Min(taskbarRect.bottom, tray.top - clearance));
            return (top, bottomBound);
        }

        // The default "far left" X: hugging the left end of the taskbar's item area. On Win11 the Widgets
        // button is pinned far-left, so we sit just right of it; on a left-aligned classic taskbar we sit
        // right of the Start button; otherwise the very left edge. RTL mirrors to the visual start (right).
        private int ComputeFarLeftAnchor(RECT taskbarRect, RECT trayNotifyRect, RECT? wbRect, RECT taskbarScreenRect, bool isCentered, bool isWidgetsEnabled)
        {
            int fallbackPillWidth = (int)Math.Ceiling(WidgetsButtonFallbackLogicalPx * dpiScale);

            if (IsRtlUI)
            {
                if (wbRect is { } wb && wb.right > wb.left)
                    return ToTaskbarClientRect(wb, taskbarScreenRect).left - WidgetHostWidth;
                // Widgets pill sits at the visual start (right) but its bounds are unknown: reserve clearance.
                int rightAnchor = taskbarRect.right - WidgetHostWidth;
                if (isWidgetsEnabled)
                    rightAnchor -= fallbackPillWidth;
                return rightAnchor;
            }

            int anchor = Math.Max(0, taskbarRect.left);
            if (wbRect is { } w && w.right > w.left)
                anchor = Math.Max(anchor, ToTaskbarClientRect(w, taskbarScreenRect).right);
            else if (isWidgetsEnabled)
                // Widgets enabled but its exact bounds are unavailable (UIA not ready): step past a
                // conservative pill width so we don't anchor on top of the weather pill (issue #17).
                anchor = Math.Max(anchor, Math.Max(0, taskbarRect.left) + fallbackPillWidth);
            else if (!isCentered && hwndStart != IntPtr.Zero
                     && User32.GetWindowRect(hwndStart, out RECT startRect) && startRect.right > startRect.left)
                anchor = Math.Max(anchor, ToTaskbarClientRect(startRect, taskbarScreenRect).right);
            return anchor;
        }

        // On multi-monitor setups where one taskbar spans displays (e.g. Open-Shell), the widget can land
        // straddling the seam. Primary widgets follow the notification area's monitor; secondary widgets
        // follow the monitor that owns their taskbar window.
        private static int ClampToTaskbarMonitor(
            int offsetX,
            int widgetHostWidth,
            RECT taskbarRect,
            RECT trayNotifyRect,
            RECT barRect,
            IntPtr hwndTaskbar,
            bool hasNotificationArea,
            bool vertical = false)
        {
            IntPtr monitor;
            if (hasNotificationArea)
            {
                var anchor = vertical
                    ? new POINT { x = (barRect.left + barRect.right) / 2, y = trayNotifyRect.top - 1 }
                    : new POINT { x = trayNotifyRect.left - 1, y = (barRect.top + barRect.bottom) / 2 };
                monitor = User32.MonitorFromPoint(anchor, MonitorFromFlags.MONITOR_DEFAULTTONEAREST);
            }
            else
            {
                monitor = User32.MonitorFromWindow(hwndTaskbar, MonitorFromFlags.MONITOR_DEFAULTTONEAREST);
            }

            if (monitor == IntPtr.Zero)
                return offsetX;

            var info = MONITORINFO.Create();
            if (!User32.GetMonitorInfo(monitor, ref info))
                return offsetX;

            var m = info.rcMonitor;
            if (vertical)
            {
                if (m.bottom - m.top < widgetHostWidth)
                    return offsetX;
                int screenY = taskbarRect.top + offsetX;
                screenY = Math.Clamp(screenY, m.top, m.bottom - widgetHostWidth);
                return screenY - taskbarRect.top;
            }

            if (m.right - m.left < widgetHostWidth)
                return offsetX;

            int screenX = taskbarRect.left + offsetX;
            screenX = Math.Clamp(screenX, m.left, m.right - widgetHostWidth);
            return screenX - taskbarRect.left;
        }

        /// <summary>Live edge of a taskbar window from its current rect vs. its monitor. The enumeration
        /// snapshot (<see cref="TaskbarWindowTarget.Edge"/>) is taken moments earlier and this agrees
        /// with it; re-reading here keeps a stale snapshot from building a wrongly oriented widget.</summary>
        internal static TaskbarEdge DetectEdgeForWindow(IntPtr hwndTaskbar, TaskbarEdge fallback)
        {
            if (hwndTaskbar == IntPtr.Zero || !User32.IsWindow(hwndTaskbar)
                || !User32.GetWindowRect(hwndTaskbar, out var bounds))
            {
                return fallback;
            }

            var monitor = User32.MonitorFromWindow(hwndTaskbar, MonitorFromFlags.MONITOR_DEFAULTTONULL);
            var info = MONITORINFO.Create();
            RECT monitorRect = monitor != IntPtr.Zero && User32.GetMonitorInfo(monitor, ref info)
                ? info.rcMonitor
                : default;
            return TaskbarEdgeDetection.Detect(bounds, monitorRect);
        }

        private bool TryGetLayoutRects(
            out RECT taskbarScreenRect,
            out RECT notificationScreenRect,
            out RECT barScreenRect,
            out bool hasNotificationArea)
        {
            notificationScreenRect = default;
            barScreenRect = default;
            hasNotificationArea = false;

            if (!User32.GetWindowRect(hwndShell, out taskbarScreenRect)
                || taskbarScreenRect.right <= taskbarScreenRect.left
                || taskbarScreenRect.bottom <= taskbarScreenRect.top)
            {
                return false;
            }

            if (hwndTrayNotify != IntPtr.Zero
                && User32.IsWindow(hwndTrayNotify)
                && User32.GetWindowRect(hwndTrayNotify, out var trayRect)
                && trayRect.right > trayRect.left
                && trayRect.bottom > trayRect.top)
            {
                notificationScreenRect = GetNotificationAreaScreenRect(taskbarScreenRect, trayRect);
                hasNotificationArea = true;
            }
            else if (IsVerticalBar)
            {
                notificationScreenRect = new RECT
                {
                    left = taskbarScreenRect.left,
                    top = taskbarScreenRect.bottom,
                    right = taskbarScreenRect.right,
                    bottom = taskbarScreenRect.bottom,
                };
            }
            else
            {
                int edge = IsRtlUI ? taskbarScreenRect.left : taskbarScreenRect.right;
                notificationScreenRect = new RECT
                {
                    left = edge,
                    top = taskbarScreenRect.top,
                    right = edge,
                    bottom = taskbarScreenRect.bottom,
                };
            }

            if (hwndReBar != IntPtr.Zero
                && User32.IsWindow(hwndReBar)
                && User32.GetWindowRect(hwndReBar, out var rebarRect)
                && rebarRect.right > rebarRect.left
                && rebarRect.bottom > rebarRect.top)
            {
                barScreenRect = rebarRect;
            }
            else
            {
                barScreenRect = taskbarScreenRect;
            }

            return true;
        }

        private static RECT ToTaskbarClientRect(RECT rect, RECT taskbarScreenRect)
            => new()
            {
                left = rect.left - taskbarScreenRect.left,
                top = rect.top - taskbarScreenRect.top,
                right = rect.right - taskbarScreenRect.left,
                bottom = rect.bottom - taskbarScreenRect.top,
            };

        private RECT GetNotificationAreaScreenRect(RECT taskbarScreenRect, RECT trayNotifyScreenRect)
        {
            var result = trayNotifyScreenRect;
            IncludeTaskbarChildBounds("ClockButton", taskbarScreenRect, ref result);
            IncludeTaskbarChildBounds("TrayClockWClass", taskbarScreenRect, ref result);
            IncludeTaskbarChildBounds("TrayShowDesktopButtonWClass", taskbarScreenRect, ref result);
            return result;
        }

        private void IncludeTaskbarChildBounds(string className, RECT taskbarScreenRect, ref RECT result)
        {
            for (var child = User32.FindWindowEx(hwndShell, IntPtr.Zero, className, null);
                 child != IntPtr.Zero;
                 child = User32.FindWindowEx(hwndShell, child, className, null))
            {
                if (!User32.GetWindowRect(child, out var bounds)
                    || bounds.right <= bounds.left
                    || bounds.bottom <= bounds.top
                    || !RectsIntersect(bounds, taskbarScreenRect))
                {
                    continue;
                }

                result = Union(result, bounds);
            }
        }

        private static bool RectsIntersect(RECT a, RECT b)
            => a.left < b.right && a.right > b.left && a.top < b.bottom && a.bottom > b.top;

        private static RECT Union(RECT a, RECT b)
            => new()
            {
                left = Math.Min(a.left, b.left),
                top = Math.Min(a.top, b.top),
                right = Math.Max(a.right, b.right),
                bottom = Math.Max(a.bottom, b.bottom),
            };

        // Carries per-pass options through the EnumChildWindows callback via its GCHandle lParam, so the
        // scan is reentrancy-safe (UpdatePositionImpl runs on background threads while a drag runs on the
        // UI thread) instead of relying on a shared field.
        private sealed class BandEnumContext
        {
            public readonly List<RECT> List = new();
            public bool IncludeAppButtons;
            public bool ExcludeContainer;
        }

        private List<RECT> GetTaskbarItemBandWindows(bool includeAppButtons = true, bool excludeContainer = false)
        {
            var ctx = new BandEnumContext { IncludeAppButtons = includeAppButtons, ExcludeContainer = excludeContainer };
            var gc = GCHandle.Alloc(ctx);
            try { User32.EnumChildWindows(hwndShell, EnumTaskbarItemBandWindow, GCHandle.ToIntPtr(gc)); }
            finally { gc.Free(); }
            return ctx.List;
        }

        private static bool EnumTaskbarItemBandWindow(IntPtr hWnd, IntPtr lParam)
        {
            if (GCHandle.FromIntPtr(lParam).Target is not BandEnumContext ctx)
                return true;

            var builder = new StringBuilder(256);
            User32.GetClassName(hWnd, builder, builder.Capacity);
            string className = builder.ToString();
            // MSTaskSwWClass / MSTaskListWClass are the running-app buttons (volatile width). Skip them when
            // computing the stable resting position so opening/focusing an app never nudges the widget.
            bool isVolatileAppButton = className is "MSTaskSwWClass" or "MSTaskListWClass";
            if (isVolatileAppButton && !ctx.IncludeAppButtons)
                return true;
            // ReBarWindow32 is the container spanning the whole item area — excluded for gap solving so it
            // doesn't swallow every free gap; still included for the legacy forbidden-band callers.
            if (className == "ReBarWindow32" && ctx.ExcludeContainer)
                return true;
            if (className is not ("Start" or "TrayDummySearchControl" or "ReBarWindow32" or "MSTaskSwWClass" or "MSTaskListWClass"))
                return true;

            // A hidden shell element takes up no room on screen, so reserving its bounds costs the widget
            // real width for nothing. Windows keeps the Start button and the legacy task list around as
            // hidden windows with live rects, which was quietly stealing ~45px from the free span.
            if (!User32.IsWindowVisible(hWnd))
                return true;

            if (!User32.GetWindowRect(hWnd, out RECT bounds))
                return true;
            int width = bounds.right - bounds.left;
            int height = bounds.bottom - bounds.top;
            if (width <= 0 || height <= 0)
                return true;

            ctx.List.Add(bounds);
            return true;
        }

        /// <summary>
        /// Saved axis positions are tagged with the bar orientation they were captured on ("H:x" for
        /// top/bottom bars, "V:y" for left/right bars) so moving the taskbar to another edge never
        /// replays an X offset as a Y offset. Untagged legacy values are horizontal X positions.
        /// </summary>
        private string FormatAxisPosition(int offset)
            => (IsVerticalBar ? "V:" : "H:") + offset.ToString(CultureInfo.InvariantCulture);

        internal static bool TryParseAxisPosition(string? text, bool vertical, out int offset)
        {
            offset = -1;
            if (string.IsNullOrWhiteSpace(text))
                return false;

            string trimmed = text.Trim();
            if (trimmed.StartsWith("V:", StringComparison.OrdinalIgnoreCase))
            {
                return vertical
                    && int.TryParse(trimmed[2..], NumberStyles.Integer, CultureInfo.InvariantCulture, out offset);
            }
            if (trimmed.StartsWith("H:", StringComparison.OrdinalIgnoreCase))
            {
                return !vertical
                    && int.TryParse(trimmed[2..], NumberStyles.Integer, CultureInfo.InvariantCulture, out offset);
            }

            // Legacy untagged file: a horizontal X offset from before edge support.
            return !vertical
                && int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out offset);
        }

        private int LoadCustomPosition()
        {
            try
            {
                if (!File.Exists(positionPath))
                    return -1;
                if (!TryParseAxisPosition(File.ReadAllText(positionPath), IsVerticalBar, out int offset))
                    return -1;

                // Zero is a valid left-edge position. It used to be treated as the default sentinel, which
                // made a drag released at the far-left edge snap back to the right on the next refresh.
                return offset;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Could not read widget position");
                return -1;
            }
        }

        private void SaveCustomPosition(int offset)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(positionPath)!);
                File.WriteAllText(positionPath, FormatAxisPosition(offset));
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Could not save widget position");
            }
        }

        private void LoadWidgetOrder()
        {
            try
            {
                if (File.Exists(orderPath)
                    && Enum.TryParse<TaskbarWidgetOrder>(File.ReadAllText(orderPath), true, out var order))
                    widgetOrder = order;
            }
            catch (Exception ex) { Log.Warning(ex, "Could not read widget order"); }
        }

        private void SaveWidgetOrder()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(orderPath)!);
                File.WriteAllText(orderPath, widgetOrder.ToString());
            }
            catch (Exception ex) { Log.Warning(ex, "Could not save widget order"); }
        }

        private void LoadActivityPosition()
        {
            try
            {
                // Older builds wrote .activity while settling either widget, so that file by itself does
                // not prove the user positioned Activity. Only coordinates accompanied by the explicit
                // marker introduced with manual-position ownership are authoritative.
                if (File.Exists(activityManualPositionPath)
                    && File.Exists(activityPositionPath)
                    && TryParseAxisPosition(File.ReadAllText(activityPositionPath), IsVerticalBar, out var offset))
                {
                    activityAxisOffset = offset;
                    hasManualActivityPosition = true;
                    int minimumWidth = (int)Math.Ceiling(ActivityMinimumLogicalLength * dpiScale);
                    ActivityHostWidth = minimumWidth;
                    activitySummary?.SetLogicalWidth(ActivityMinimumLogicalLength);
                    int cross = IsVerticalBar
                        ? activityAppWindow?.Size.Width ?? 0
                        : activityAppWindow?.Size.Height ?? 0;
                    activityAppWindow?.ResizeClient(HostSize(minimumWidth, cross));
                }
            }
            catch (Exception ex) { Log.Warning(ex, "Could not read detached activity position"); }
        }

        private void SaveActivityPosition(int offset)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(activityPositionPath)!);
                File.WriteAllText(activityPositionPath, FormatAxisPosition(offset));
                File.WriteAllText(activityManualPositionPath, "1");
                hasManualActivityPosition = true;
            }
            catch (Exception ex) { Log.Warning(ex, "Could not save detached activity position"); }
        }

        private void ClearManualActivityPosition()
        {
            hasManualActivityPosition = false;
            try { if (File.Exists(activityPositionPath)) File.Delete(activityPositionPath); }
            catch (Exception ex) { Log.Warning(ex, "Could not clear detached activity position"); }
            try { if (File.Exists(activityManualPositionPath)) File.Delete(activityManualPositionPath); }
            catch (Exception ex) { Log.Warning(ex, "Could not clear manual activity position marker"); }
        }


        private IntPtr CreateHostWindow(IntPtr parent)
        {
            IntPtr previousContext = IntPtr.Zero;
            IntPtr targetContext = User32.GetWindowDpiAwarenessContext(parent);
            if (targetContext != IntPtr.Zero)
                previousContext = User32.SetThreadDpiAwarenessContext(targetContext);

            try
            {
                RegisterWindowClass();
                // A layered popup is retained for compatibility with the existing XAML-island injection,
                // but create it on the target monitor rather than at virtual-screen (0,0). This gives the
                // host the correct initial per-monitor scale before it is reparented into Explorer.
                int x = 0;
                int y = 0;
                if (User32.GetWindowRect(parent, out RECT parentRect))
                {
                    x = parentRect.left;
                    y = parentRect.top;
                }

                IntPtr created = User32.CreateWindowEx(
                    WindowStylesExtended.WS_EX_LAYERED, WidgetClassName, "WidgetHost",
                    WindowStyles.WS_POPUP, x, y, 0, 0, parent, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                if (created == IntPtr.Zero)
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not create the taskbar widget host window.");

                HostOwners[created] = new WeakReference<TaskBarWidget>(this);
                return created;
            }
            finally
            {
                if (previousContext != IntPtr.Zero)
                    User32.SetThreadDpiAwarenessContext(previousContext);
            }
        }

        private void RegisterWindowClass()
        {
            lock (WindowClassLock)
            {
                if (!windowClassRegistered)
                {
                    var wndClass = new WNDCLASSEX
                    {
                        cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                        hInstance = Kernel32.GetModuleHandle(null),
                        lpfnWndProc = SharedWndProc,
                        lpszClassName = WidgetClassName,
                    };
                    if (User32.RegisterClassEx(ref wndClass) == 0)
                    {
                        // A prior UnregisterClass may have failed while a window still held the class, in
                        // which case it is still registered and usable — that is not a failure to create.
                        int error = Marshal.GetLastWin32Error();
                        if (error != ERROR_CLASS_ALREADY_EXISTS)
                            throw new Win32Exception(error, "Could not register the taskbar widget window class.");
                    }
                    windowClassRegistered = true;
                }

                if (!windowClassAcquired)
                {
                    windowClassUsers++;
                    windowClassAcquired = true;
                }
            }
        }

        private static IntPtr SharedWindowProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam)
        {
            if (uMsg == User32.WM_NCDESTROY)
            {
                HostOwners.TryRemove(hWnd, out _);
            }
            else if (uMsg is User32.WM_DPICHANGED
                or User32.WM_DPICHANGED_BEFOREPARENT
                or User32.WM_DPICHANGED_AFTERPARENT
                or User32.WM_DISPLAYCHANGE)
            {
                bool authoritative = uMsg is User32.WM_DPICHANGED
                    or User32.WM_DPICHANGED_BEFOREPARENT
                    or User32.WM_DPICHANGED_AFTERPARENT;
                if (HostOwners.TryGetValue(hWnd, out var weak)
                    && weak.TryGetTarget(out var owner))
                {
                    App.Dispatcher?.TryEnqueue(
                        () => owner.HandleHostDpiNotification(hWnd, authoritative));
                }
            }

            return User32.DefWindowProc(hWnd, uMsg, wParam, lParam);
        }

        private void ReleaseWindowClass()
        {
            lock (WindowClassLock)
            {
                if (!windowClassAcquired)
                    return;

                windowClassAcquired = false;
                windowClassUsers--;
                if (windowClassUsers == 0 && windowClassRegistered)
                {
                    // Clear the flag even when UnregisterClass fails. Leaving it set with zero users makes
                    // the next RegisterWindowClass skip registration and hand out a class that may no longer
                    // exist, so every later widget creation fails until the app restarts. Re-registering an
                    // already-registered class is a recoverable no-op; the reverse is not.
                    if (!User32.UnregisterClass(WidgetClassName, Kernel32.GetModuleHandle(null)))
                        Log.Warning("Could not unregister the taskbar widget window class; will re-register on next use");
                    windowClassRegistered = false;
                }
            }
        }

        private List<IntPtr> GetOtherInjectedWindows()
        {
            var childHandles = new List<IntPtr>();
            var gc = GCHandle.Alloc(childHandles);
            try { User32.EnumChildWindows(hwndShell, EnumWindow, GCHandle.ToIntPtr(gc)); }
            finally { gc.Free(); }
            return childHandles;
        }

        private bool EnumWindow(IntPtr hWnd, IntPtr lParam)
        {
            if (hWnd != hwnd && hWnd != activityHwnd
                && User32.IsWindowVisible(hWnd)
                && User32.GetAncestor(hWnd, GetAncestorFlags.GA_PARENT) == hwndShell)
            {
                var builder = new StringBuilder(256);
                User32.GetClassName(hWnd, builder, builder.Capacity);
                var className = builder.ToString();
                if (!IsSystemWindow(className) && className != "#32770")
                {
                    var list = GCHandle.FromIntPtr(lParam).Target as List<IntPtr>;
                    list?.Add(hWnd);
                }
            }
            return true;

            static bool IsSystemWindow(string c) => c is "Start" or "TrayDummySearchControl" or "ReBarWindow32" or "WorkerW"
                or "TrayNotifyWnd" or "TrayButton" or "DynamicContent2"
                or "Windows.UI.Core.CoreWindow" or "Windows.UI.Composition.DesktopWindowContentBridge";
        }

        public void Dispose()
        {
            if (disposedValue)
                return;

            disposedValue = true;
            TaskbarSpace.ForgetDisplay(displayKey);
            StopDragPolling();
            EndUserRepositioning();
            initialized = false;
            isVisible = false;
            positionUpdateCancellation.Cancel();
            classicTaskbarReservation.Dispose();
            try { appWindow?.Hide(); } catch { }
            foreach (var tile in tiles)
            {
                if (tile is null)
                    continue;

                tile.PointerPressed -= WidgetSummary_PointerPressed;
                tile.DesiredHostWidthChanged -= WidgetSummary_DesiredHostWidthChanged;
                tile.PointerMoved -= WidgetSummary_PointerMoved;
                tile.PointerReleased -= WidgetSummary_PointerReleased;
                tile.PointerCanceled -= WidgetSummary_PointerCanceled;
                tile.Clicked -= OnTileClicked;
            }
            _ = CompleteDisposeAfterPositionUpdatesAsync();
            GC.SuppressFinalize(this);
        }

        private async Task CompleteDisposeAfterPositionUpdatesAsync()
        {
            var gateWait = positionUpdateGate.WaitAsync();
            if (await Task.WhenAny(gateWait, Task.Delay(PositionDisposeWait)) != gateWait)
            {
                // A cross-process UIA call can stall while Explorer is rebuilding. The canceled update checks
                // its token before touching AppWindow again, so release the hidden window/XAML resources now
                // and defer only the watcher/COM cleanup until that call returns.
                Log.Warning($"Taskbar position update did not stop within {PositionDisposeWait.TotalSeconds:0}s; deferring watcher cleanup");
                DisposeWindowResources();
                ReleaseWindowClass();
                _ = DisposeWatcherAfterPositionUpdateAsync(gateWait);
                return;
            }

            try
            {
                DisposeWindowResources();
                try { taskbarWatcher.Dispose(); }
                catch (Exception ex) { Log.Warning(ex, "Failed to dispose the taskbar watcher"); }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, $"Failed to finish disposing taskbar widget for taskbar=0x{hwndShell.ToInt64():X}");
            }
            finally
            {
                ReleaseWindowClass();
                positionUpdateGate.Release();
                DisposeSynchronizationPrimitives();
            }
        }

        private async Task DisposeWatcherAfterPositionUpdateAsync(Task gateWait)
        {
            try
            {
                await gateWait;
                try { taskbarWatcher.Dispose(); }
                catch (Exception ex) { Log.Warning(ex, "Failed to dispose the deferred taskbar watcher"); }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Failed while waiting to dispose the deferred taskbar watcher");
            }
            finally
            {
                positionUpdateGate.Release();
                DisposeSynchronizationPrimitives();
            }
        }

        /// <summary>
        /// Releases the cancellation source and gate. Called only from the two terminal dispose paths,
        /// after the final Release, since a stalled UpdatePositionImpl reads positionUpdateCancellation.Token
        /// and would throw ObjectDisposedException if these were freed in Dispose itself. Without this each
        /// widget recreation (DPI change, monitor plug, Explorer restart) leaked both handles.
        /// </summary>
        private void DisposeSynchronizationPrimitives()
        {
            try { positionUpdateCancellation.Dispose(); } catch { }
            try { positionUpdateGate.Dispose(); } catch { }
        }

        private void StopHostStoryboards()
        {
            StopStoryboard(ref hostFadeStoryboard);
            StopStoryboard(ref activityFadeStoryboard);
            StopStoryboard(ref quotaLayoutStoryboard);
            StopStoryboard(ref activityLayoutStoryboard);
            StopStoryboard(ref swapVisualStoryboard);
            foreach (var tile in tiles)
                tile?.StopAnimations();
            activitySummary?.StopAnimations();
        }

        private static void StopStoryboard(ref Anim.Storyboard? storyboard)
        {
            try { storyboard?.Stop(); }
            catch { }
            storyboard = null;
        }

        private void DisposeWindowResources()
        {
            StopHostStoryboards();
            if (hwnd != IntPtr.Zero)
                HostOwners.TryRemove(hwnd, out _);
            if (activityHwnd != IntPtr.Zero)
                HostOwners.TryRemove(activityHwnd, out _);
            try
            {
                if (!destroyed)
                    appWindow?.Destroy();
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Failed to destroy the taskbar widget window");
            }
            try { activityAppWindow?.Destroy(); }
            catch (Exception ex) { Log.Warning(ex, "Failed to destroy the activity widget window"); }
            try { host?.Dispose(); }
            catch (Exception ex) { Log.Warning(ex, "Failed to dispose the taskbar XAML host"); }
            try { activityHost?.Dispose(); }
            catch (Exception ex) { Log.Warning(ex, "Failed to dispose the activity XAML host"); }
            appWindow = null;
            activityAppWindow = null;
            activityHwnd = IntPtr.Zero;
            host = null;
            activityHost = null;
            hostContent = null;
            activityHostContent = null;
            summaryPanel = null;
            if (activitySummary is not null)
            {
                activitySummary.RemoveHandler(
                    Microsoft.UI.Xaml.UIElement.PointerPressedEvent,
                    new Microsoft.UI.Xaml.Input.PointerEventHandler(WidgetSummary_PointerPressed));
                activitySummary.PointerMoved -= WidgetSummary_PointerMoved;
                activitySummary.PointerReleased -= WidgetSummary_PointerReleased;
                activitySummary.PointerCanceled -= WidgetSummary_PointerCanceled;
                activitySummary.Clicked -= OnActivityClicked;
            }
            ActivityClicked = null;
            activitySummary = null;
            pendingProviders = null;
            pendingActiveProvider = null;
            Array.Clear(tiles);
            Array.Clear(separators);
            Array.Clear(tileProviders);
            Array.Clear(tileFits);
            Array.Clear(tileSuppressed);
            lastTilePositions.Clear();
            tilePositions.Clear();
            separatorBrush = null;
            separatorBrushIsLight = null;
        }
    }
}

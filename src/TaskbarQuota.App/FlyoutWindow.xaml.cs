using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Shapes;

using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;
using Windows.Graphics;
using TaskbarQuota.Controls;
using TaskbarQuota.AgentActivity;
using TaskbarQuota.Diagnostics;
using TaskbarQuota.Interop;
using TaskbarQuota.Localization;
using TaskbarQuota.Services;
using TaskbarQuota.Taskbar;
using TaskbarQuota.Usage;
using TaskbarQuota.ViewModels;
using TaskbarQuota.Views;

namespace TaskbarQuota
{
    /// <summary>
    /// A borderless, always-on-top acrylic flyout shown just above the taskbar widget — a compact
    /// "mini dashboard". Reuses DashboardPage. Hides itself when it loses focus.
    /// </summary>
    public sealed partial class FlyoutWindow : Window
    {
        private const int PrewarmOffscreenCoordinate = -32000;

        private IntPtr _widgetHandle;
        private TaskbarEdge? _anchorEdge;
        private FlyoutOpenDirection _lastOpenDirection = FlyoutOpenDirection.BottomToTop;
        private Storyboard? _openStoryboard;
        private bool _shown;
        private bool _closed;
        private bool _prewarmed;
        private bool _prewarmCloaked;
        private PointInt32 _prewarmRestorePosition;
        private bool _hasPrewarmRestorePosition;
        private bool _dashboardLoaded;
        private string? _selectedActivityId;
        private bool _showingActivity;
        private bool _showingCost;
        private bool _sizeHooksRegistered;
        private bool _applyingBounds;
        private bool _suppressSurfaceControlEvents;
        private DispatcherQueueTimer? _boundsUpdateTimer;
        private readonly DispatcherQueueTimer _activityElapsedTimer;
        private readonly List<(TextBlock Text, AgentActivityItem Item)> _activityMetadataBlocks = new();
        private RectInt32? _lastAppliedBounds;
        private double _lastObservedScale = -1;
        private readonly DashboardViewModel _dashboardViewModel;
        private readonly Dictionary<ProviderId, FlyoutProviderStripItem> _providerStripItems = new();
        private int _stripIconCount;
        private Slider? _floatingOpacitySlider;
        private static readonly TimeSpan BoundsCoalesceDelay = TimeSpan.FromMilliseconds(80);

        public bool IsShown => _shown;

        public bool IsAlive
        {
            get
            {
                if (_closed)
                    return false;

                try
                {
                    var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                    return hwnd != IntPtr.Zero && User32.IsWindow(hwnd);
                }
                catch
                {
                    return false;
                }
            }
        }

        public FlyoutWindow()
        {
            InitializeComponent();
            BuildFloatingOpacitySlider();
            UpdateActivityControls();
            UpdateSurfaceControls();
            _dashboardViewModel = DashboardPage.SharedViewModel ?? new DashboardViewModel(DispatcherQueue);
            DashboardPage.SharedViewModel = _dashboardViewModel;
            _dashboardViewModel.Cards.CollectionChanged += DashboardCards_CollectionChanged;
            _dashboardViewModel.SelectedCardChanged += DashboardSelectedCardChanged;
            _dashboardViewModel.DetailContentWidthChanged += DashboardDetailContentWidthChanged;
            _dashboardViewModel.DetailContentHeightChanged += DashboardDetailContentHeightChanged;
            ProviderStrip.Loaded += (_, _) => RebuildProviderStrip();
            WidgetSettingsService.Changed += OnWidgetSettingsChanged;
            AgentActivityService.Instance.Changed += OnActivityChanged;
            // Status durations ("Idle · 12m") tick on their own; refresh just those labels between scans.
            _activityElapsedTimer = DispatcherQueue.CreateTimer();
            _activityElapsedTimer.Interval = TimeSpan.FromSeconds(30);
            _activityElapsedTimer.Tick += (_, _) => RefreshActivityElapsed();
            _activityElapsedTimer.Start();

            SystemBackdrop = new DesktopAcrylicBackdrop();
            ThemeService.Register(Root);
            LocalizationService.RegisterFlowDirection(Root);
            LocalizationService.LanguageChanged += OnLanguageChanged;
            Root.Loaded += (_, _) => RegisterWindowSizeHooks();
            _boundsUpdateTimer = DispatcherQueue.CreateTimer();
            _boundsUpdateTimer.Interval = BoundsCoalesceDelay;
            _boundsUpdateTimer.Tick += (_, _) =>
            {
                _boundsUpdateTimer.Stop();
                ApplyFlyoutBounds();
            };

            var presenter = OverlappedPresenter.CreateForContextMenu();
            presenter.IsAlwaysOnTop = true;
            var appWindow = GetAppWindow();
            // The flyout is transient taskbar UI, not an application window. Keep it out of the
            // taskbar/Alt+Tab representation; the main window opts in only when Settings or the app
            // itself is explicitly opened.
            appWindow.IsShownInSwitchers = false;
            appWindow.SetPresenter(presenter);
            var cornerPreference = DwmWindowCornerPreference.Round;
            _ = DwmApi.DwmSetWindowAttribute(
                Win32Interop.GetWindowFromWindowId(appWindow.Id),
                DwmApi.DWMWA_WINDOW_CORNER_PREFERENCE,
                ref cornerPreference,
                sizeof(int));

            Activated += OnActivated;
            Closed += OnClosed;
        }

        /// <summary>
        /// Drops every subscription the window owns. <see cref="WidgetSettingsService.Changed"/> is static
        /// and the flyout is discarded and rebuilt (TaskBarManager nulls it on shutdown and on a failed
        /// show), so without this each rebuilt flyout stays rooted for the life of the process and keeps
        /// enqueuing strip refreshes onto a closed window's dispatcher.
        /// </summary>
        private void OnClosed(object sender, WindowEventArgs args)
        {
            _closed = true;
            _shown = false;
            _hasPrewarmRestorePosition = false;
            Closed -= OnClosed;
            Activated -= OnActivated;
            ThemeService.Unregister(Root);
            LocalizationService.UnregisterFlowDirection(Root);
            LocalizationService.LanguageChanged -= OnLanguageChanged;
            WidgetSettingsService.Changed -= OnWidgetSettingsChanged;
            AgentActivityService.Instance.Changed -= OnActivityChanged;
            _dashboardViewModel.Cards.CollectionChanged -= DashboardCards_CollectionChanged;
            _dashboardViewModel.SelectedCardChanged -= DashboardSelectedCardChanged;
            _dashboardViewModel.DetailContentWidthChanged -= DashboardDetailContentWidthChanged;
            _dashboardViewModel.DetailContentHeightChanged -= DashboardDetailContentHeightChanged;
            _boundsUpdateTimer?.Stop();
            _activityElapsedTimer.Stop();
            _providerStripItems.Clear();
        }

        private void OnWidgetSettingsChanged(object? sender, EventArgs e)
            => DispatcherQueue.TryEnqueue(() =>
            {
                SyncProviderStripPins();
                UpdateActivityControls();
                UpdateSurfaceControls();
            });

        private void OnLanguageChanged(object? sender, EventArgs e)
            => DispatcherQueue.TryEnqueue(() =>
            {
                SyncProviderStripPins();
                UpdateActivityControls();
                UpdateSurfaceControls();
                RenderActivity(AgentActivityService.Instance.Snapshot);
            });

        private void OnActivated(object sender, WindowActivatedEventArgs args)
        {
            Log.Debug($"[cost-flyout] activated state={args.WindowActivationState} showingCost={_showingCost} shown={_shown} foreground=0x{User32.GetForegroundWindow().ToInt64():X} widget=0x{_widgetHandle.ToInt64():X}");
            if (args.WindowActivationState == WindowActivationState.Deactivated
                && User32.GetForegroundWindow() != _widgetHandle
                && !IsPointerOverWidget())
            {
                Hide();
            }
        }

        public void ToggleAbove(IntPtr widgetHandle, ProviderId provider, TaskbarEdge? anchorEdge = null)
        {
            if (FlyoutNavigation.ShouldHideProvider(
                _shown, _showingActivity, _showingCost, _widgetHandle, widgetHandle,
                _dashboardViewModel.SelectedCard?.ProviderId, provider))
            {
                Hide();
                return;
            }

            ShowAbove(widgetHandle, provider, anchorEdge);
        }

        public void ToggleActivityAbove(IntPtr widgetHandle, string? selectedActivityId = null, TaskbarEdge? anchorEdge = null)
        {
            if (_shown && _showingActivity && _selectedActivityId == selectedActivityId)
            {
                Hide();
                return;
            }

            ShowActivityAbove(widgetHandle, selectedActivityId, anchorEdge);
        }

        /// <summary>
        /// Compose the first XAML frame and spin up the acrylic backdrop off-screen once, so the first
        /// real open doesn't flash a black slab while WinUI warms up composition. Restores the window
        /// onto an active display before hiding so Windows continues to deliver DPI changes while hidden.
        /// </summary>
        public void Prewarm()
        {
            if (_prewarmed || _closed || _shown)
                return;
            _prewarmed = true;

            EnsureDashboardLoaded();

            var appWindow = GetAppWindow();
            _prewarmRestorePosition = ResolvePrewarmRestorePosition(appWindow.Position);
            _hasPrewarmRestorePosition = true;
            SetPrewarmCloak(true);
            appWindow.Move(new PointInt32(PrewarmOffscreenCoordinate, PrewarmOffscreenCoordinate));
            appWindow.Show(false);

            // Give Loaded/layout and one compositor turn a chance to complete before restoring the
            // window back onto a display and hiding it. Leaving a hidden window parked at
            // (-32000, -32000) causes Windows to skip DPI updates when monitors or scale change.
            DispatcherQueue.TryEnqueue(
                DispatcherQueuePriority.Low,
                () => DispatcherQueue.TryEnqueue(
                    DispatcherQueuePriority.Low,
                    () =>
                    {
                        if (_closed)
                            return;

                        if (_shown)
                            return;

                        RestorePrewarmPosition(appWindow);
                        if (appWindow.IsVisible)
                            appWindow.Hide();
                        SetPrewarmCloak(false);
                    }));
        }

        private PointInt32 ResolvePrewarmRestorePosition(PointInt32 currentPosition)
        {
            bool onMonitor = User32.MonitorFromPoint(
                new POINT { x = currentPosition.X, y = currentPosition.Y },
                MonitorFromFlags.MONITOR_DEFAULTTONULL) != IntPtr.Zero;
            return ChoosePrewarmRestorePosition(currentPosition, onMonitor, GetPrimaryWorkAreaOrigin());
        }

        internal static PointInt32 ChoosePrewarmRestorePosition(
            PointInt32 currentPosition,
            bool currentPositionOnMonitor,
            PointInt32 primaryWorkOrigin)
            => currentPositionOnMonitor ? currentPosition : primaryWorkOrigin;

        private static PointInt32 GetPrimaryWorkAreaOrigin()
        {
            var monitor = User32.MonitorFromPoint(default, MonitorFromFlags.MONITOR_DEFAULTTOPRIMARY);
            var info = MONITORINFO.Create();
            if (monitor != IntPtr.Zero && User32.GetMonitorInfo(monitor, ref info))
                return new PointInt32(info.rcWork.left, info.rcWork.top);

            return new PointInt32(0, 0);
        }

        private void RestorePrewarmPosition(AppWindow appWindow)
        {
            if (!_hasPrewarmRestorePosition)
                return;

            appWindow.Move(_prewarmRestorePosition);
            _hasPrewarmRestorePosition = false;
        }

        private void SetPrewarmCloak(bool cloaked)
        {
            try
            {
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                if (hwnd == IntPtr.Zero)
                    return;

                int value = cloaked ? 1 : 0;
                if (DwmApi.DwmSetWindowAttribute(hwnd, DwmApi.DWMWA_CLOAK, ref value, sizeof(int)) == 0)
                    _prewarmCloaked = cloaked;
            }
            catch
            {
                // Cloaking is a visual warm-up optimization; prewarm still completes off-screen if
                // DWM rejects the attribute.
            }
        }

        /// <summary>
        /// True when this window's cached Win32 DPI or WinUI rasterization scale disagrees with the
        /// effective DPI of the monitor it sits on (or the target/primary monitor when off-screen).
        /// </summary>
        public bool HasStaleDpi(IntPtr? anchorHandle = null)
        {
            if (!IsAlive)
                return true;

            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            if (hwnd == IntPtr.Zero)
                return true;

            uint windowDpi = User32.GetDpiForWindow(hwnd);
            double? xamlScale = Root.XamlRoot?.RasterizationScale;
            var currentMonitor = User32.MonitorFromWindow(hwnd, MonitorFromFlags.MONITOR_DEFAULTTONULL);
            uint currentMonitorDpi = currentMonitor != IntPtr.Zero
                ? WindowDpi.GetEffectiveDpiForMonitor(currentMonitor)
                : 0;
            uint fallbackExpectedDpi = currentMonitor == IntPtr.Zero
                ? (anchorHandle is { } anchor && anchor != IntPtr.Zero
                    ? WindowDpi.GetEffectiveDpiForWindowMonitor(anchor)
                    : WindowDpi.GetEffectiveDpiForPrimaryMonitor())
                : 0;

            return IsWindowDpiStale(
                currentMonitor != IntPtr.Zero,
                currentMonitorDpi,
                fallbackExpectedDpi,
                windowDpi,
                xamlScale);
        }

        internal static bool IsWindowDpiStale(
            bool isOnMonitor,
            uint currentMonitorDpi,
            uint fallbackExpectedDpi,
            uint windowDpi,
            double? xamlRasterizationScale)
        {
            uint expectedDpi = isOnMonitor ? currentMonitorDpi : fallbackExpectedDpi;
            return WindowDpi.IsDpiMismatch(windowDpi, xamlRasterizationScale, expectedDpi);
        }

        private void EnsureDashboardLoaded()
        {
            if (_dashboardLoaded && ContentFrame.CurrentSourcePageType == typeof(DashboardPage))
                return;

            ContentFrame.Navigate(typeof(DashboardPage), true, new SuppressNavigationTransitionInfo());
            _dashboardLoaded = true;
        }

        private void EnsureCostLoaded()
        {
            if (ContentFrame.CurrentSourcePageType == typeof(CostPage))
                return;

            ContentFrame.Navigate(typeof(CostPage), true, new SuppressNavigationTransitionInfo());
        }

        public void ShowAbove(IntPtr widgetHandle, ProviderId provider, TaskbarEdge? anchorEdge = null)
            => ShowSurfaceAbove(widgetHandle, showActivity: false, selectedActivityId: null, provider, anchorEdge);

        public void ShowActivityAbove(IntPtr widgetHandle, string? selectedActivityId = null, TaskbarEdge? anchorEdge = null)
            => ShowSurfaceAbove(widgetHandle, showActivity: true, selectedActivityId, provider: null, anchorEdge);

        private void ShowCostPage()
        {
            if (_showingActivity)
                AgentActivityService.Instance.AcknowledgeAll();
            _selectedActivityId = null;
            _showingActivity = false;
            _showingCost = true;
            ActivityPanel.Visibility = Visibility.Collapsed;
            ContentFrame.Visibility = Visibility.Visible;
            EnsureCostLoaded();
            ScheduleFlyoutBoundsUpdate();
        }

        private void ShowSurfaceAbove(
            IntPtr widgetHandle,
            bool showActivity,
            string? selectedActivityId,
            ProviderId? provider = null,
            TaskbarEdge? anchorEdge = null)
        {
            bool wasAlreadyShown = _shown;
            _widgetHandle = widgetHandle;
            _anchorEdge = anchorEdge;
            _selectedActivityId = showActivity ? selectedActivityId : null;
            _showingCost = false;
            EnsureDashboardLoaded();
            if (ContentFrame.Content is DashboardPage dashboard)
                dashboard.SetPinHereDisplay(TaskbarWindowTarget.GetDisplayKeyForWindow(widgetHandle));
            if (showActivity)
                ShowActivityPanel();
            else
                ShowProviderDashboard();
            RenderActivity(AgentActivityService.Instance.Snapshot);

            if (!showActivity && provider is { } clickedProvider)
                _dashboardViewModel.SelectWidgetProvider(clickedProvider);

            PresentAbove(animateEntrance: !wasAlreadyShown);
        }

        private void PresentAbove(bool animateEntrance = true)
        {
            Log.Debug("[cost-flyout] present above");
            _hasPrewarmRestorePosition = false;
            if (_prewarmCloaked)
                SetPrewarmCloak(false);
            _shown = true;
            UpdateSurfaceControls();
            ApplyFlyoutBounds();
            if (animateEntrance)
                PlayOpenAnimation(_lastOpenDirection);
            GetAppWindow().Show();
            ActivateFlyout();
            ScheduleFlyoutBoundsUpdate();

            _ = UpdateAvailabilityService.Instance.CheckSilentlyAsync();
        }

        private void PlayOpenAnimation(FlyoutOpenDirection direction)
        {
            try
            {
                _openStoryboard?.Stop();

                const double horizontalSlidePx = 22;
                const double verticalSlidePx = 16;
                string axisProperty = direction is FlyoutOpenDirection.LeftToRight or FlyoutOpenDirection.RightToLeft
                    ? "X"
                    : "Y";
                double fromOffset = direction switch
                {
                    FlyoutOpenDirection.LeftToRight => -horizontalSlidePx,
                    FlyoutOpenDirection.RightToLeft => horizontalSlidePx,
                    FlyoutOpenDirection.TopToBottom => -verticalSlidePx,
                    _ => verticalSlidePx,
                };

                RootTranslate.X = 0;
                RootTranslate.Y = 0;
                Root.Opacity = 1;

                var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
                var slide = new DoubleAnimation
                {
                    From = fromOffset,
                    To = 0,
                    Duration = TimeSpan.FromMilliseconds(190),
                    EasingFunction = ease,
                };
                Storyboard.SetTarget(slide, RootTranslate);
                Storyboard.SetTargetProperty(slide, axisProperty);

                var fade = new DoubleAnimation
                {
                    From = 0.2,
                    To = 1.0,
                    Duration = TimeSpan.FromMilliseconds(150),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                };
                Storyboard.SetTarget(fade, Root);
                Storyboard.SetTargetProperty(fade, "Opacity");

                _openStoryboard = new Storyboard();
                _openStoryboard.Children.Add(slide);
                _openStoryboard.Children.Add(fade);
                _openStoryboard.Begin();
            }
            catch
            {
                RootTranslate.X = 0;
                RootTranslate.Y = 0;
                Root.Opacity = 1;
            }
        }

        private void ActivateFlyout()
        {
            Activate();

            // Activity can be opened directly from the injected taskbar island. In that path WinUI's
            // Activate() is not always enough to transfer foreground ownership from Explorer, leaving
            // DesktopAcrylic in its inactive/transparent state until the user clicks the flyout again.
            // Quota normally gets this transfer as a side effect of its provider interaction, so make it
            // explicit for the shared path instead.
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            if (hwnd == IntPtr.Zero)
                return;

            var foreground = User32.GetForegroundWindow();
            var foregroundThread = foreground == IntPtr.Zero
                ? 0u
                : User32.GetWindowThreadProcessId(foreground, out _);
            var currentThread = User32.GetCurrentThreadId();
            bool attached = foregroundThread != 0
                && foregroundThread != currentThread
                && User32.AttachThreadInput(foregroundThread, currentThread, true);
            try
            {
                if (User32.GetForegroundWindow() != hwnd)
                    User32.SetForegroundWindow(hwnd);
                User32.SetActiveWindow(hwnd);
                User32.SetFocus(hwnd);
            }
            finally
            {
                if (attached)
                    User32.AttachThreadInput(foregroundThread, currentThread, false);
            }
        }

        private void ShowProviderDashboard()
        {
            if (_showingActivity)
                AgentActivityService.Instance.AcknowledgeAll();
            _showingActivity = false;
            _showingCost = false;
            EnsureDashboardLoaded();
            ActivityPanel.Visibility = Visibility.Collapsed;
            ContentFrame.Visibility = Visibility.Visible;
            ScheduleFlyoutBoundsUpdate();
        }

        private void ShowActivityPanel()
        {
            _showingActivity = true;
            _showingCost = false;
            EnsureDashboardLoaded();
            ActivityPanel.Visibility = Visibility.Visible;
            ContentFrame.Visibility = Visibility.Collapsed;
            UpdateActivityControls();
            ScheduleFlyoutBoundsUpdate();
        }

        private void UpdateActivityControls()
        {
            bool widgetEnabled = WidgetSettingsService.ShowAgentActivityInWidget;
            bool monitoringEnabled = WidgetSettingsService.EnableAgentActivityMonitoring;
            ActivityWidgetButton.IsChecked = widgetEnabled;
            ActivityWidgetButton.IsEnabled = monitoringEnabled;
            ActivityMonitoringButton.IsChecked = monitoringEnabled;
            ToolTipService.SetToolTip(ActivityWidgetButton,
                widgetEnabled ? "Hide agent activity from usage widget" : "Show agent activity in usage widget");
            AutomationProperties.SetName(ActivityWidgetButton,
                widgetEnabled ? "Hide agent activity from usage widget" : "Show agent activity in usage widget");
            ToolTipService.SetToolTip(ActivityMonitoringButton,
                monitoringEnabled ? "Stop monitoring local agent activity" : "Start monitoring local agent activity");
            AutomationProperties.SetName(ActivityMonitoringButton,
                monitoringEnabled ? "Stop monitoring local agent activity" : "Start monitoring local agent activity");
        }

        /// <summary>
        /// Builds the opacity slider in code. WinUI RangeBase defaults Maximum=1; assigning Minimum=35
        /// from XAML throws XamlParseException regardless of attribute order.
        /// </summary>
        private void BuildFloatingOpacitySlider()
        {
            if (_floatingOpacitySlider is not null)
                return;

            var slider = new Slider
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Center,
                StepFrequency = 1,
            };
            // Order matters: raise Maximum first, then Minimum, then Value.
            slider.Maximum = 100;
            slider.Minimum = 35;
            slider.Value = Math.Clamp(
                Math.Round(WidgetSettingsService.FloatingOpacity * 100),
                35,
                100);
            AutomationProperties.SetName(slider, Loc.Get("Settings_FloatingOpacity_Header"));
            AutomationProperties.SetAutomationId(slider, "FlyoutFloatingOpacitySlider");
            ToolTipService.SetToolTip(slider, Loc.Get("Settings_FloatingOpacity_Description"));
            slider.ValueChanged += FloatingOpacitySlider_ValueChanged;

            FloatingOpacitySliderHost.Children.Clear();
            FloatingOpacitySliderHost.Children.Add(slider);
            _floatingOpacitySlider = slider;
        }

        private void UpdateSurfaceControls()
        {
            _suppressSurfaceControlEvents = true;
            try
            {
                bool floating = WidgetSettingsService.CurrentSurface == WidgetSurfaceMode.Floating;
                FloatingSurfaceButton.IsChecked = floating;
                FloatingSurfaceButtonLabel.Text = floating ? Loc.Get("Flyout_Floating") : Loc.Get("Flyout_Taskbar");
                ToolTipService.SetToolTip(FloatingSurfaceButton, Loc.Get("Flyout_FloatingTooltip"));
                AutomationProperties.SetName(FloatingSurfaceButton, Loc.Get("Flyout_FloatingAutomation"));

                int percent = (int)Math.Round(WidgetSettingsService.FloatingOpacity * 100);
                if (_floatingOpacitySlider is { } slider)
                {
                    slider.Value = percent;
                    slider.IsEnabled = floating;
                    AutomationProperties.SetName(slider, Loc.Get("Settings_FloatingOpacity_Header"));
                    ToolTipService.SetToolTip(slider, Loc.Get("Settings_FloatingOpacity_Header"));
                }
                FloatingOpacityLabel.Text = $"{percent}%";
                FloatingOpacityLabel.Opacity = floating ? 0.9 : 0.45;
            }
            finally
            {
                _suppressSurfaceControlEvents = false;
            }
        }

        private void FloatingSurfaceButton_Click(object sender, RoutedEventArgs e)
        {
            if (_suppressSurfaceControlEvents)
                return;

            bool wantFloating = FloatingSurfaceButton.IsChecked == true;
            WidgetSettingsService.ApplySurface(
                wantFloating ? WidgetSurfaceMode.Floating : WidgetSurfaceMode.Taskbar);
            UpdateSurfaceControls();
        }

        private void FloatingOpacitySlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
        {
            if (_suppressSurfaceControlEvents)
                return;

            int percent = (int)Math.Round(e.NewValue);
            FloatingOpacityLabel.Text = $"{percent}%";
            WidgetSettingsService.ApplyFloatingOpacity(percent / 100d);
        }

        private void OnActivityChanged(AgentActivitySnapshot snapshot)
            => DispatcherQueue.TryEnqueue(() => RenderActivity(snapshot));

        private void RenderActivity(AgentActivitySnapshot snapshot)
        {
            ActivityList.Children.Clear();
            _activityMetadataBlocks.Clear();
            var now = DateTimeOffset.Now;
            var items = snapshot.ItemsForDisplay(_selectedActivityId);
            bool monitoringEnabled = WidgetSettingsService.EnableAgentActivityMonitoring;
            ActivityEmptyState.Text = monitoringEnabled ? Loc.Get("Flyout_NoRecentActivity") : Loc.Get("Flyout_MonitoringOff");
            ActivityEmptyState.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            ActivityScrollViewer.Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            FrameworkElement? selectedCard = null;

            foreach (var item in items)
            {
                var statusBrush = AgentActivityVisuals.StatusBrush(
                    item.Status,
                    (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"]);
                var card = new Border
                {
                    Padding = new Thickness(12, 8, 12, 8),
                    CornerRadius = new CornerRadius(8),
                    Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
                    BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
                    BorderThickness = new Thickness(1),
                };
                var statusDuration = item.StatusDurationText(now);
                var accessibleName = statusDuration is null
                    ? $"{ActivityTitle(item)}, {ActivityProviderLabel(item)}, {item.StatusText}. {item.Step}"
                    : $"{ActivityTitle(item)}, {ActivityProviderLabel(item)}, {item.StatusText}, {statusDuration}. {item.Step}";
                AutomationProperties.SetName(card, accessibleName);
                AutomationProperties.SetAutomationId(card, $"AgentActivityCard_{ActivityList.Children.Count}");
                if (item.Id == _selectedActivityId)
                {
                    card.BorderBrush = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"];
                    card.BorderThickness = new Thickness(2);
                    selectedCard = card;
                    AutomationProperties.SetName(ActivityScrollViewer, $"Selected agent activity. {accessibleName}");
                }
                var row = new Grid { ColumnSpacing = 10 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.Children.Add(CreateActivityProviderVisual(item));
                var text = new StackPanel { Spacing = 2 };
                text.Children.Add(new TextBlock { Text = ActivityTitle(item), Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] });
                var mutedTextBrush = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
                var metadataBlock = new TextBlock { Text = ActivityMetadata(item, now), Foreground = mutedTextBrush, Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"] };
                _activityMetadataBlocks.Add((metadataBlock, item));
                text.Children.Add(metadataBlock);
                text.Children.Add(new TextBlock { Text = item.Step, Foreground = mutedTextBrush, TextTrimming = TextTrimming.CharacterEllipsis, Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"] });
                if (item.SubagentCount > 0)
                    text.Children.Add(new TextBlock { Text = $"▸ {Loc.Format("Activity_Subagents", item.SubagentCount)}", Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"] });
                Grid.SetColumn(text, 1);
                row.Children.Add(text);
                if (CanDismissActivity(item))
                    AddActivityDismissAffordances(card, row, item, ActivityTitle(item), ActivityList.Children.Count);
                card.Child = row;
                ActivityList.Children.Add(card);
            }

            if (_showingActivity && selectedCard is not null)
            {
                DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
                {
                    selectedCard.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = true });
                    ActivityScrollViewer.Focus(FocusState.Programmatic);
                });
            }
        }

        private static string ActivityMetadata(AgentActivityItem item, DateTimeOffset now)
        {
            var status = item.StatusDurationText(now) is { } duration ? $"{item.StatusText} · {duration}" : item.StatusText;
            return string.IsNullOrWhiteSpace(item.Model)
                ? $"{ActivityProviderLabel(item)} · {status}"
                : $"{ActivityProviderLabel(item)} · {item.Model} · {status}";
        }

        private void RefreshActivityElapsed()
        {
            if (!_shown || !_showingActivity)
                return;
            var now = DateTimeOffset.Now;
            foreach (var (block, item) in _activityMetadataBlocks)
                block.Text = ActivityMetadata(item, now);
        }

        // Working/Waiting sessions would reappear on the next scan, so only settled rows are dismissible.
        private static bool CanDismissActivity(AgentActivityItem item)
            => item.Status is not (AgentActivityStatus.Working or AgentActivityStatus.Waiting);

        private static void AddActivityDismissAffordances(Border card, Grid row, AgentActivityItem item, string title, int index)
        {
            var id = item.Id;
            var dismissName = $"Dismiss {title}";
            var dismissButton = new Button
            {
                Width = 28,
                Height = 28,
                MinWidth = 0,
                MinHeight = 0,
                Padding = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Top,
                BorderThickness = new Thickness(0),
                Background = new SolidColorBrush(Colors.Transparent),
                Opacity = 0,
                Content = new FontIcon
                {
                    Glyph = "",
                    FontSize = 12,
                    Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                },
            };
            AutomationProperties.SetName(dismissButton, dismissName);
            AutomationProperties.SetAutomationId(dismissButton, $"AgentActivityDismiss_{index}");
            ToolTipService.SetToolTip(dismissButton, "Dismiss");
            dismissButton.Click += (_, _) => AgentActivityService.Instance.Dismiss(id);

            // Keep the close X out of the way until the card is hovered or the button has keyboard focus.
            bool hovered = false, focused = false;
            void UpdateVisibility() => dismissButton.Opacity = hovered || focused ? 1 : 0;
            card.PointerEntered += (_, _) => { hovered = true; UpdateVisibility(); };
            card.PointerExited += (_, _) => { hovered = false; UpdateVisibility(); };
            card.PointerCanceled += (_, _) => { hovered = false; UpdateVisibility(); };
            dismissButton.GotFocus += (_, _) => { focused = true; UpdateVisibility(); };
            dismissButton.LostFocus += (_, _) => { focused = false; UpdateVisibility(); };

            Grid.SetColumn(dismissButton, 2);
            row.Children.Add(dismissButton);

            var dismissItem = new MenuFlyoutItem { Text = "Dismiss", Icon = new FontIcon { Glyph = "" } };
            AutomationProperties.SetName(dismissItem, dismissName);
            dismissItem.Click += (_, _) => AgentActivityService.Instance.Dismiss(id);
            var menu = new MenuFlyout();
            menu.Items.Add(dismissItem);
            card.ContextFlyout = menu;
        }

        private static string ActivityProviderDisplayName(ProviderId provider) => provider switch
        {
            ProviderId.ClinePass => "Cline Pass",
            ProviderId.OpenCodeGo => "OpenCode Go",
            ProviderId.Copilot => "GitHub Copilot",
            _ => provider.ToString(),
        };

        private static string ActivityProviderLabel(AgentActivityItem item)
        {
            var provider = ActivityProviderDisplayName(item.Provider);
            return string.IsNullOrWhiteSpace(item.Host) ? provider : Loc.Format("Activity_ProviderThroughHost", provider, item.Host);
        }

        private static string ActivityTitle(AgentActivityItem item)
            => !string.IsNullOrWhiteSpace(item.Host)
                && string.Equals(item.Title, ActivityProviderDisplayName(item.Provider), StringComparison.OrdinalIgnoreCase)
                ? ActivityProviderLabel(item)
                : item.Title;

        private static FrameworkElement CreateActivityProviderVisual(AgentActivityItem item)
        {
            var visual = new Grid { Width = 30, Height = 24 };
            var foreground = AgentActivityVisuals.StatusBrush(
                item.Status,
                (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"]);
            var avatar = new ProviderAvatar
            {
                Width = 22,
                Height = 22,
                ProviderId = item.Provider,
                Initial = ActivityProviderDisplayName(item.Provider) is { Length: > 0 } name ? name[0].ToString() : "?",
                ForegroundBrush = foreground,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
            };
            visual.Children.Add(avatar);

            var dot = new Border
            {
                Width = 6,
                Height = 6,
                CornerRadius = new CornerRadius(3),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Bottom,
                Background = foreground,
            };
            visual.Children.Add(dot);

            if (string.Equals(item.Host, "T3 Code", StringComparison.OrdinalIgnoreCase)
                && Ui.ParseFreshGeometry(ProviderGlyphs.T3Code) is { } t3Glyph)
            {
                var hostMark = new Path
                {
                    Width = 11,
                    Height = 11,
                    Data = t3Glyph,
                    Stretch = Stretch.Uniform,
                    Fill = new SolidColorBrush(Colors.White),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Bottom,
                };
                visual.Children.Add(hostMark);
            }

            ToolTipService.SetToolTip(visual, ActivityProviderLabel(item));
            Grid.SetColumn(visual, 0);
            return visual;
        }

        private void ActivityButton_Click(object sender, RoutedEventArgs e)
        {
            if (_showingActivity)
                ShowProviderDashboard();
            else
                ShowActivityPanel();
        }

        private void CostButton_Click(object sender, RoutedEventArgs e)
        {
            if (_showingCost)
                ShowProviderDashboard();
            else
                ShowCostPage();
        }

        private void ActivityWidgetButton_Click(object sender, RoutedEventArgs e)
        {
            WidgetSettingsService.ApplyShowAgentActivityInWidget(
                !WidgetSettingsService.ShowAgentActivityInWidget);
            UpdateActivityControls();
        }

        private void ActivityMonitoringButton_Click(object sender, RoutedEventArgs e)
        {
            WidgetSettingsService.ApplyEnableAgentActivityMonitoring(
                !WidgetSettingsService.EnableAgentActivityMonitoring);
            UpdateActivityControls();
            RenderActivity(AgentActivityService.Instance.Snapshot);
        }

        private void RegisterWindowSizeHooks()
        {
            if (_sizeHooksRegistered)
                return;

            _sizeHooksRegistered = true;
            if (Root.XamlRoot is { } xamlRoot)
            {
                _lastObservedScale = xamlRoot.RasterizationScale;
                xamlRoot.Changed += (_, _) =>
                {
                    double scale = xamlRoot.RasterizationScale;
                    if (Math.Abs(scale - _lastObservedScale) <= 0.001)
                        return;

                    _lastObservedScale = scale;
                    ScheduleFlyoutBoundsUpdate();
                };
            }
        }

        private void ScheduleFlyoutBoundsUpdate()
        {
            if (!_shown)
                return;

            if (_boundsUpdateTimer is null)
            {
                DispatcherQueue.TryEnqueue(ApplyFlyoutBounds);
                return;
            }

            _boundsUpdateTimer.Interval = BoundsCoalesceDelay;
            _boundsUpdateTimer.Stop();
            _boundsUpdateTimer.Start();
        }

        private void ApplyFlyoutBounds()
        {
            if (!_shown || _widgetHandle == IntPtr.Zero || _applyingBounds)
                return;

            _applyingBounds = true;
            try
            {
                uint targetMonitorDpi = WindowDpi.GetEffectiveDpiForWindowMonitor(_widgetHandle);
                var scale = WindowDpi.ResolveScaleForMonitor(
                    Root.XamlRoot?.RasterizationScale,
                    GetWindowDpi(),
                    targetMonitorDpi);
                int w = WindowDpi.ToPhysical(
                    FlyoutLayout.ComputeLogicalWidth(_stripIconCount, _dashboardViewModel.DetailContentWidth),
                    scale);
                int h = WindowDpi.ToPhysical(
                    FlyoutLayout.ComputeLogicalHeight(_dashboardViewModel.DetailContentHeight),
                    scale);

                if (!User32.GetWindowRect(_widgetHandle, out RECT wr))
                    return;

                int gap = WindowDpi.ToPhysical(8, scale);

                // Confine to the monitor that hosts the widget so it never straddles a display
                // (issue #10). Prefer above the anchor; flip below when the top would crush height
                // (floating window near the top of the screen).
                RECT work;
                if (!TryGetWorkArea(_widgetHandle, out work))
                {
                    work = new RECT
                    {
                        left = 0,
                        top = 0,
                        right = Math.Max(w, wr.right),
                        bottom = Math.Max(h + wr.bottom, wr.bottom + h),
                    };
                }

                // Prefer the explicit taskbar edge passed by TaskBarWidget; fall back to anchor
                // geometry inference when opened from a floating widget or external handle.
                TaskbarEdge edge;
                if (_anchorEdge is { } explicitEdge)
                {
                    edge = explicitEdge;
                }
                else if (wr.bottom - wr.top > wr.right - wr.left)
                {
                    int distToWorkLeft = wr.left - work.left;
                    int distToWorkRight = work.right - wr.right;
                    edge = distToWorkLeft <= distToWorkRight
                        ? TaskbarEdge.Left
                        : TaskbarEdge.Right;
                }
                else
                {
                    edge = TaskbarEdge.Bottom;
                }

                var placement = FlyoutLayout.ComputePlacement(
                    wr.left, wr.top, wr.right, wr.bottom,
                    work.left, work.top, work.right, work.bottom,
                    w, h, gap, edge);
                _lastOpenDirection = placement.Direction;

                var bounds = new RectInt32(
                    placement.X, placement.Y, placement.Width, placement.Height);
                if (_lastAppliedBounds is { } last
                    && last.X == bounds.X
                    && last.Y == bounds.Y
                    && last.Width == bounds.Width
                    && last.Height == bounds.Height)
                    return;

                _lastAppliedBounds = bounds;
                GetAppWindow().MoveAndResize(bounds);
            }
            finally
            {
                _applyingBounds = false;
            }
        }

        private uint GetWindowDpi()
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            return hwnd != IntPtr.Zero ? User32.GetDpiForWindow(hwnd) : 0;
        }

        // Work area (taskbar-excluded) of the monitor hosting the given window, in physical pixels.
        private static bool TryGetWorkArea(IntPtr hwnd, out RECT work)
        {
            work = default;
            if (hwnd == IntPtr.Zero)
                return false;

            var monitor = User32.MonitorFromWindow(hwnd, MonitorFromFlags.MONITOR_DEFAULTTONEAREST);
            if (monitor == IntPtr.Zero)
                return false;

            var info = MONITORINFO.Create();
            if (!User32.GetMonitorInfo(monitor, ref info))
                return false;

            work = info.rcWork;
            return work.right > work.left && work.bottom > work.top;
        }

        public void Hide()
        {
            if (!_shown) return;
            Log.Debug($"[cost-flyout] hide showingCost={_showingCost}");
            _shown = false;
            _lastAppliedBounds = null;
            _openStoryboard?.Stop();
            GetAppWindow().Hide();
            if (_showingActivity)
                AgentActivityService.Instance.AcknowledgeAll();
        }

        private void DashboardCards_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if ((e.Action == NotifyCollectionChangedAction.Replace
                    || e.Action == NotifyCollectionChangedAction.Move)
                && ProviderStripStillMatchesProviders())
            {
                SyncProviderStripSelection(animate: true);
                return;
            }

            RebuildProviderStrip();
        }

        private void DashboardSelectedCardChanged(ProviderCardViewModel? card)
        {
            // A widget-only provider gets a temporary strip item in this popup, without
            // adding it to the main dashboard's provider list.
            if (!ProviderStripStillMatchesProviders())
            {
                RebuildProviderStrip();
                return;
            }

            // Option A: the flyout is sized to the tallest provider and grows only. Switching
            // providers leaves bounds unchanged (ApplyFlyoutBounds early-returns on equal bounds),
            // so the content cross-fades inside a fixed frame with no native resize.
            SyncProviderStripSelection(animate: true);
            ScheduleFlyoutBoundsUpdate();
        }

        private void DashboardDetailContentWidthChanged(double _)
            => ScheduleFlyoutBoundsUpdate();

        private void DashboardDetailContentHeightChanged(double _)
            => ScheduleFlyoutBoundsUpdate();

        private void RebuildProviderStrip()
        {
            ProviderStrip.Children.Clear();
            _providerStripItems.Clear();

            _stripIconCount = 0;
            foreach (var card in _dashboardViewModel.Cards)
            {
                ProviderStrip.Children.Add(CreateStripButton(card));
                _stripIconCount++;
            }

            if (_dashboardViewModel.SelectedCard is { } selected
                && !_providerStripItems.ContainsKey(selected.ProviderId))
            {
                ProviderStrip.Children.Add(CreateStripButton(selected));
                _stripIconCount++;
            }

            SyncProviderStripSelection(animate: false);
            ScheduleFlyoutBoundsUpdate();
        }

        private Button CreateStripButton(ProviderCardViewModel card)
        {
            var icon = new ProviderAvatar
            {
                Width = 24,
                Height = 24,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                ProviderId = card.ProviderId,
                Initial = card.DisplayName.Length > 0 ? card.DisplayName[0].ToString() : "?",
                ForegroundBrush = GetSelectionBrush(isSelected: false),
                Opacity = 0.78,
            };
            var indicator = new Border
            {
                Width = 24,
                Height = 3,
                CornerRadius = new CornerRadius(2),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Bottom,
                Background = GetSelectionBrush(isSelected: true),
                Opacity = 0,
            };

            // Pin mark, top-right of the glyph. The strip is icons only, so without it there is no way to
            // tell which providers are pinned to the taskbar without opening each one.
            var pin = new FontIcon
            {
                Glyph = PinGlyph,
                FontSize = 9,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 2, 2, 0),
                Foreground = GetSelectionBrush(isSelected: true),
                Visibility = Visibility.Collapsed,
            };

            var buttonContent = new Grid
            {
                Width = FlyoutLayout.IconButtonWidth,
                Height = FlyoutLayout.IconButtonWidth,
            };
            buttonContent.Children.Add(icon);
            buttonContent.Children.Add(indicator);
            buttonContent.Children.Add(pin);

            var button = new Button
            {
                Width = FlyoutLayout.IconButtonWidth,
                Height = FlyoutLayout.IconButtonWidth,
                MinWidth = 0,
                MinHeight = 0,
                Padding = new Thickness(0),
                BorderThickness = new Thickness(0),
                Background = new SolidColorBrush(Colors.Transparent),
                Tag = card.ProviderId,
                Content = buttonContent,
            };
            button.Click += ProviderStripButton_Click;
            AutomationProperties.SetName(button, card.DisplayName);
            AutomationProperties.SetAutomationId(button, $"FlyoutProvider{card.ProviderId}Button");

            _providerStripItems[card.ProviderId] = new FlyoutProviderStripItem(icon, indicator, pin);
            ApplyStripPin(card.ProviderId, button, card.DisplayName);
            return button;
        }

        // Segoe Fluent Icons "Pin".
        private const string PinGlyph = "";

        private void ApplyStripPin(ProviderId id, Button button, string displayName)
        {
            bool pinned = WidgetSettingsService.IsProviderPinned(id);
            if (_providerStripItems.TryGetValue(id, out var item))
                item.Pin.Visibility = pinned ? Visibility.Visible : Visibility.Collapsed;

            string? fixedDisplay = WidgetSettingsService.GetPinnedProviderDisplay(id);
            TaskbarWindowTarget.TryFindAll(out var pinDisplays);
            string pinDescription = fixedDisplay is null
                ? Loc.Get("Flyout_PinnedFollowsApp")
                : Loc.Format("Flyout_PinnedToDisplay", TaskbarWindowTarget.GetDisplayLabel(fixedDisplay, pinDisplays));
            ToolTipService.SetToolTip(button, pinned ? $"{displayName} — {pinDescription}" : displayName);
        }

        /// <summary>
        /// Refreshes the pin marks in place. Pins change from the dashboard card, from Settings, and when
        /// the pin budget auto-unpins one, and the flyout may be open while any of those happen.
        /// </summary>
        private void SyncProviderStripPins()
        {
            foreach (var child in ProviderStrip.Children)
            {
                if (child is not Button { Tag: ProviderId id } button)
                    continue;

                var card = _dashboardViewModel.Cards.FirstOrDefault(c => c.ProviderId == id);
                ApplyStripPin(id, button, card?.DisplayName ?? id.ToString());
            }
        }

        private void ProviderStripButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { Tag: ProviderId providerId })
            {
                ShowProviderDashboard();
                if (_dashboardViewModel.Cards.Any(card => card.ProviderId == providerId))
                    _dashboardViewModel.SelectProvider(providerId);
                else
                    _dashboardViewModel.SelectWidgetProvider(providerId);
            }
        }

        private void SettingsButton_Click(object sender, RoutedEventArgs e)
        {
            Hide();
            if (Application.Current is App app)
                app.ShowSettings();
        }

        private void SyncProviderStripSelection(bool animate = false)
        {
            var selected = _dashboardViewModel.SelectedCard?.ProviderId;
            foreach (var pair in _providerStripItems)
            {
                bool isSelected = selected is ProviderId id && id == pair.Key;
                ApplyIconBrush(pair.Value.Icon, isSelected);
                double iconOpacity = isSelected ? 1 : 0.78;
                double indicatorOpacity = isSelected ? 1 : 0;
                if (animate)
                {
                    AnimateOpacity(pair.Value.Icon, iconOpacity, 140);
                    AnimateOpacity(pair.Value.Indicator, indicatorOpacity, 160);
                }
                else
                {
                    pair.Value.Icon.Opacity = iconOpacity;
                    pair.Value.Indicator.Opacity = indicatorOpacity;
                }
            }
        }

        private static void ApplyIconBrush(ProviderAvatar icon, bool isSelected)
            => icon.ForegroundBrush = GetSelectionBrush(isSelected);

        private static void AnimateOpacity(UIElement target, double to, int milliseconds)
        {
            if (Math.Abs(target.Opacity - to) <= 0.001)
                return;

            var storyboard = new Storyboard();
            var animation = new DoubleAnimation
            {
                From = target.Opacity,
                To = to,
                Duration = TimeSpan.FromMilliseconds(milliseconds),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                EnableDependentAnimation = true,
            };
            Storyboard.SetTarget(animation, target);
            Storyboard.SetTargetProperty(animation, "Opacity");
            storyboard.Children.Add(animation);
            storyboard.Begin();
        }

        private bool ProviderStripStillMatchesProviders()
        {
            var selected = _dashboardViewModel.SelectedCard;
            bool outsideDashboard = selected is not null
                && !_dashboardViewModel.Cards.Any(card => card.ProviderId == selected.ProviderId);
            if (_providerStripItems.Count != _dashboardViewModel.Cards.Count + (outsideDashboard ? 1 : 0))
                return false;

            foreach (var card in _dashboardViewModel.Cards)
            {
                if (!_providerStripItems.ContainsKey(card.ProviderId))
                    return false;
            }

            return selected is null || _providerStripItems.ContainsKey(selected.ProviderId);
        }

        private static Brush GetSelectionBrush(bool isSelected) => isSelected
            ? (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"]
            : (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];

        private AppWindow GetAppWindow()
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            return AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(hwnd));
        }

        private bool IsPointerOverWidget()
        {
            if (_widgetHandle == IntPtr.Zero)
                return false;
            if (!User32.GetCursorPos(out var point))
                return false;
            if (!User32.GetWindowRect(_widgetHandle, out var rect))
                return false;

            return point.x >= rect.left
                && point.x <= rect.right
                && point.y >= rect.top
                && point.y <= rect.bottom;
        }

        private sealed class FlyoutProviderStripItem
        {
            public FlyoutProviderStripItem(ProviderAvatar icon, Border indicator, FontIcon pin)
            {
                Icon = icon;
                Indicator = indicator;
                Pin = pin;
            }

            public ProviderAvatar Icon { get; }
            public Border Indicator { get; }
            public FontIcon Pin { get; }
        }
    }
}

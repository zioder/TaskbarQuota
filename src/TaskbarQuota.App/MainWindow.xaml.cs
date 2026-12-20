using System;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Graphics;
using TaskbarQuota.Diagnostics;
using TaskbarQuota.Interop;
using TaskbarQuota.Localization;
using TaskbarQuota.Taskbar;
using TaskbarQuota.Usage;
using TaskbarQuota.ViewModels;
using TaskbarQuota.Views;

namespace TaskbarQuota
{
    public sealed partial class MainWindow : Window
    {
        private const double LogicalWidth = 1120;
        private const double LogicalHeight = 820;

        private readonly DashboardViewModel _dashboardViewModel;
        private readonly MainWindowNavigationState _navigationState = new();
        private DashboardNavigationBinder? _navigationBinder;
        private bool _initialWindowSizeApplied;
        private bool _isRootLoaded;
        private bool _isRestoringNavigation;

        public MainWindow()
        {
            InitializeComponent();
            _dashboardViewModel = DashboardPage.SharedViewModel ?? new DashboardViewModel(DispatcherQueue);
            DashboardPage.SharedViewModel = _dashboardViewModel;
            ApplyFluentChrome();
            ThemeService.Register(Root);
            LocalizationService.RegisterFlowDirection(Root);
            LocalizationService.LanguageChanged += OnLanguageChanged;
            _navigationBinder = new DashboardNavigationBinder(Nav, ProvidersNavigationItem, _dashboardViewModel);
            Root.SizeChanged += (_, _) => UpdateResponsiveNavigation();
            Root.Loaded += OnRootLoaded;
            Nav.Loaded += (_, _) =>
            {
                UpdateSettingsNavLabel();
                _navigationBinder?.ReapplySelection();
            };
            // The window is discarded on close and rebuilt on the next tray open, so the binder has to let
            // go of the static settings event or every reopen leaks one.
            Closed += (_, _) =>
            {
                ThemeService.Unregister(Root);
                LocalizationService.UnregisterFlowDirection(Root);
                LocalizationService.LanguageChanged -= OnLanguageChanged;
                _navigationBinder?.Dispose();
                _navigationBinder = null;
            };
            UpdateResponsiveNavigation();
        }

        private void OnLanguageChanged(object? sender, EventArgs e)
            => DispatcherQueue.TryEnqueue(UpdateSettingsNavLabel);

        private void UpdateSettingsNavLabel()
        {
            if (Nav.SettingsItem is NavigationViewItem settingsItem)
                settingsItem.Content = Loc.Get("Common_Settings");
        }

        private void OnRootLoaded(object sender, RoutedEventArgs e)
        {
            Root.Loaded -= OnRootLoaded;
            _isRootLoaded = true;
            ApplyInitialWindowSize();
            if (_navigationState.IsHidden)
                return;

            NavigateToTarget(_navigationState.LastTarget, new SuppressNavigationTransitionInfo());
        }

        private void ApplyInitialWindowSize()
        {
            if (_initialWindowSizeApplied || Root.XamlRoot is null)
                return;

            _initialWindowSizeApplied = true;
            var size = WindowDpi.ToPhysicalSize(
                LogicalWidth,
                LogicalHeight,
                Root.XamlRoot.RasterizationScale);
            GetAppWindow().Resize(size);
        }

        private void ApplyFluentChrome()
        {
            // Desktop acrylic works on all supported targets; Mica can fail on some installs.
            SystemBackdrop = new DesktopAcrylicBackdrop();

            // Custom title bar.
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(AppTitleBar);

            var appWindow = GetAppWindow();
            appWindow.Title = "TaskbarQuota";
            appWindow.Closing += MainAppWindow_Closing;
            SetWindowIcon();
            if (appWindow.TitleBar is { } tb)
            {
                tb.ButtonBackgroundColor = Colors.Transparent;
                tb.ButtonInactiveBackgroundColor = Colors.Transparent;
            }
        }

        private void SetWindowIcon()
        {
            var icoPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "TaskBarQuota.ico");
            if (!System.IO.File.Exists(icoPath))
                return;

            try { GetAppWindow().SetIcon(icoPath); } catch { }

            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var small = User32.LoadImage(IntPtr.Zero, icoPath, User32.IMAGE_ICON, 32, 32, User32.LR_LOADFROMFILE | User32.LR_SHARED);
            var big = User32.LoadImage(IntPtr.Zero, icoPath, User32.IMAGE_ICON, 48, 48, User32.LR_LOADFROMFILE | User32.LR_SHARED);
            if (small != IntPtr.Zero) User32.SendMessage(hwnd, User32.WM_SETICON, User32.ICON_SMALL, small);
            if (big != IntPtr.Zero) User32.SendMessage(hwnd, User32.WM_SETICON, User32.ICON_BIG, big);
        }

        private void UpdateResponsiveNavigation()
        {
            if (Root.ActualWidth < 760)
            {
                Nav.PaneDisplayMode = NavigationViewPaneDisplayMode.LeftCompact;
                Nav.IsPaneOpen = false;
                Nav.OpenPaneLength = 180;
            }
            else
            {
                Nav.PaneDisplayMode = NavigationViewPaneDisplayMode.Left;
                Nav.IsPaneOpen = true;
                Nav.OpenPaneLength = 220;
            }
        }

        public void ShowFromTray() => ShowWindowCore(explicitTarget: null);

        public void ShowSettings() => ShowWindowCore(explicitTarget: MainWindowNavigationTarget.Settings);

        private void ShowWindowCore(MainWindowNavigationTarget? explicitTarget)
        {
            var target = _navigationState.BeginShow(explicitTarget);
            var appWindow = GetAppWindow();
            appWindow.IsShownInSwitchers = true;
            appWindow.Show();
            Activate();

            if (target is { } destination && _isRootLoaded)
                NavigateToTarget(destination, new SuppressNavigationTransitionInfo());
        }

        private void NavigateToTarget(
            MainWindowNavigationTarget target,
            NavigationTransitionInfo transition)
        {
            if (_isRestoringNavigation)
                return;

            _isRestoringNavigation = true;
            try
            {
                Type targetPageType;
                object? parameter = null;
                switch (target.Page)
                {
                    case MainWindowPage.Settings:
                        _navigationBinder?.SetProviderPageActive(false);
                        if (Nav.SettingsItem is not null)
                            Nav.SelectedItem = Nav.SettingsItem;
                        targetPageType = typeof(SettingsPage);
                        break;

                    case MainWindowPage.Dashboard:
                        _navigationBinder?.ActivateProvider(target.ProviderId);
                        targetPageType = typeof(DashboardPage);
                        parameter = false;
                        break;

                    default:
                        _navigationBinder?.SetProviderPageActive(false);
                        Nav.SelectedItem = CostNavigationItem;
                        targetPageType = typeof(CostPage);
                        break;
                }

                bool navigated = true;
                if (_navigationState.IsContentUnloaded || ContentFrame.Content?.GetType() != targetPageType)
                    navigated = ContentFrame.Navigate(targetPageType, parameter, transition);

                if (navigated)
                    _navigationState.RecordNavigation(target.Page, target.ProviderId);
            }
            catch (Exception ex)
            {
                Log.Error(ex, $"Failed to navigate main window to {target.Page}");
            }
            finally
            {
                _isRestoringNavigation = false;
            }
        }

        private void HideToTray(AppWindow appWindow)
        {
            appWindow.IsShownInSwitchers = false;
            appWindow.Hide();
            UnloadHiddenContent();
        }

        private void UnloadHiddenContent()
        {
            if (!_navigationState.IsContentUnloaded)
                SyncNavigationStateFromFrame();

            if (!_navigationState.BeginHide(shouldUnloadContent: _isRootLoaded))
                return;

            ContentFrame.Content = null;
            ContentFrame.BackStack.Clear();
            ContentFrame.ForwardStack.Clear();
            App.ScheduleMemoryTrimAfterHide();
        }

        private void SyncNavigationStateFromFrame()
        {
            switch (ContentFrame.Content)
            {
                case SettingsPage:
                    _navigationState.RecordNavigation(MainWindowPage.Settings);
                    break;
                case DashboardPage:
                    _navigationState.RecordNavigation(MainWindowPage.Dashboard, _dashboardViewModel.SelectedCard?.ProviderId);
                    break;
                case CostPage:
                    _navigationState.RecordNavigation(MainWindowPage.Cost);
                    break;
            }
        }

        private void MainAppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
        {
            if (App.IsQuitting)
                return;

            args.Cancel = true;
            if (TaskBarManager.TrayIconUnavailable)
            {
                App.Quit();
                return;
            }
            HideToTray(sender);
        }

        private AppWindow GetAppWindow()
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            return AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(hwnd));
        }

        private void Nav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
        {
            if (_isRestoringNavigation || _navigationBinder?.IsSyncing != false)
                return;

            var info = new EntranceNavigationTransitionInfo();
            if (args.IsSettingsSelected)
            {
                _navigationBinder?.SetProviderPageActive(false);
                if (ContentFrame.Navigate(typeof(SettingsPage), null, info))
                    _navigationState.RecordNavigation(MainWindowPage.Settings);
                return;
            }

            if (args.SelectedItemContainer is NavigationViewItem { Tag: "cost" })
            {
                _navigationBinder?.SetProviderPageActive(false);
                if (ContentFrame.Content?.GetType() != typeof(CostPage))
                {
                    if (ContentFrame.Navigate(typeof(CostPage), null, info))
                        _navigationState.RecordNavigation(MainWindowPage.Cost);
                }
                else
                {
                    _navigationState.RecordNavigation(MainWindowPage.Cost);
                }
                return;
            }

            _navigationBinder?.SetProviderPageActive(true);
            if (_navigationBinder?.SelectFromNavigation(args) == true)
            {
                var providerId = args.SelectedItemContainer is NavigationViewItem { Tag: ProviderId id }
                    ? id
                    : _dashboardViewModel.SelectedCard?.ProviderId;
                if (ContentFrame.Content?.GetType() != typeof(DashboardPage))
                {
                    if (ContentFrame.Navigate(typeof(DashboardPage), false, info))
                        _navigationState.RecordNavigation(MainWindowPage.Dashboard, providerId);
                }
                else
                {
                    _navigationState.RecordNavigation(MainWindowPage.Dashboard, providerId);
                }
            }
        }
    }
}

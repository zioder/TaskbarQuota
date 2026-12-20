using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using TaskbarQuota.Diagnostics;
using TaskbarQuota.Interop;
using TaskbarQuota.Localization;
using TaskbarQuota.Services;
using TaskbarQuota.Taskbar;

namespace TaskbarQuota
{
    public partial class App : Application
    {
        public static DispatcherQueue? Dispatcher { get; private set; }
        public static event Action? Quitting;
        public static bool IsQuitting { get; private set; }

        /// <summary>HWND of the main window, for interop that needs a window handle (e.g. the share sheet).
        /// Returns <see cref="IntPtr.Zero"/> when the main window isn't open.</summary>
        public static IntPtr MainWindowHandle =>
            ((App)Current)._mainWindow is { } w
                ? WinRT.Interop.WindowNative.GetWindowHandle(w)
                : IntPtr.Zero;
        internal const int TaskbarInitializationMaxAttempts = 20;
        private const int TaskbarInitializationInitialDelayMilliseconds = 1500;
        private const int TaskbarInitializationRetryDelayMilliseconds = 2500;

        private MainWindow? _mainWindow;
        private MemoryTrimmer? _memoryTrimmer;
        private Timer? _taskbarInitializationTimer;
        private int _taskbarInitializationAttempts;
        private int _taskbarInitializationQueued;

        public App()
        {
            InitializeComponent();
            if (string.Equals(Environment.GetEnvironmentVariable("TASKBARQUOTA_LAYOUT_TRACE"), "1", StringComparison.Ordinal))
                DebugSettings.LayoutCycleTracingLevel = LayoutCycleTracingLevel.High;
            UnhandledException += (_, e) =>
            {
                Log.Error(e.Exception, "Unhandled exception");
                e.Handled = true;
                if (e.Exception is LayoutCycleException)
                    TaskBarManager.RestartAfterLayoutFailure();
            };
        }

        protected override void OnLaunched(LaunchActivatedEventArgs args)
        {
            Dispatcher = DispatcherQueue.GetForCurrentThread();
            RegisterForWindowsRestart(IsWidgetStartup(args.Arguments, Environment.GetCommandLineArgs(), Program.InitialActivationKind));
            AppStorage.MigrateLegacyDataIfNeeded();
            LocalizationService.Initialize();
            StartupSettingsService.MigrateLegacyStartupEntryIfNeeded();

            Log.Information($"TaskbarQuota launching (language={LocalizationService.CurrentLanguage.Code}, preference={LocalizationService.SavedPreference})");
            Log.Information($"Launch arguments: activation='{args.Arguments}', commandLine='{string.Join(" ", Environment.GetCommandLineArgs())}'");

            UsageCoordinator.Instance.Start();
            QuotaAlertService.Instance.Start();
            _memoryTrimmer = new MemoryTrimmer();

            _ = Task.Run(() =>
            {
                ProviderInstallDetector.WarmCliCache();
                ProviderDiscoveryService.SyncInstalledProviderVisibility();
            });

            ScheduleTaskbarInitialization();

            var updateTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
            updateTimer.Tick += (_, _) =>
            {
                updateTimer.Stop();
                _ = UpdateAvailabilityService.Instance.CheckSilentlyAsync();
            };
            updateTimer.Start();

            if (!IsWidgetStartup(args.Arguments, Environment.GetCommandLineArgs(), Program.InitialActivationKind))
            {
                try
                {
                    ShowMainWindow();
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Failed to open main window on launch");
                }
            }

        }

        private static void RegisterForWindowsRestart(bool widgetStartup)
        {
            try
            {
                var result = Kernel32.RegisterApplicationRestart(
                    widgetStartup ? StartupSettingsService.StartupArgument : null,
                    ApplicationRestart.NoReboot);
                Log.Debug($"Registered Windows restart recovery: HRESULT 0x{result:X8}");
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Could not register Windows restart recovery");
            }
        }

        public void ShowMainWindow()
        {
            try
            {
                if (_mainWindow is null)
                {
                    _mainWindow = new MainWindow();
                    _mainWindow.Closed += (_, _) => _mainWindow = null;
                }
                _mainWindow.ShowFromTray();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Failed to show main window");
            }
        }

        /// <summary>Handles an activation that a second process redirected to this instance
        /// (Start menu, Microsoft Store "Open", another double-click). Surfaces the existing
        /// window instead of letting a duplicate widget appear.</summary>
        internal static void HandleRedirectedActivation(
            string? activationArguments,
            ExtendedActivationKind activationKind = ExtendedActivationKind.Launch)
        {
            if (!ShouldSurfaceWindowOnActivation(activationArguments, activationKind))
                return;

            var dispatcher = Dispatcher;
            if (dispatcher is null)
            {
                Log.Warning("Redirected activation arrived before the dispatcher was ready");
                return;
            }

            dispatcher.TryEnqueue(() => ((App)Current).ShowMainWindow());
        }

        /// <summary>A redirected startup-widget launch must stay in the tray, matching the
        /// behaviour of a cold start with the same argument.</summary>
        internal static bool ShouldSurfaceWindowOnActivation(
            string? activationArguments,
            ExtendedActivationKind activationKind = ExtendedActivationKind.Launch)
            => !IsWidgetStartup(activationArguments, activationKind: activationKind);

        private void ScheduleTaskbarInitialization()
        {
            _taskbarInitializationTimer?.Dispose();
            _taskbarInitializationAttempts = 0;
            _taskbarInitializationQueued = 0;
            _taskbarInitializationTimer = new Timer(
                _ =>
                {
                    var dispatcher = Dispatcher;
                    if (dispatcher is not null)
                    {
                        if (Interlocked.Exchange(ref _taskbarInitializationQueued, 1) != 0)
                            return;

                        if (dispatcher.TryEnqueue(InitializeTaskbarManager))
                            return;

                        Interlocked.Exchange(ref _taskbarInitializationQueued, 0);
                    }

                    var completedAttempts = Interlocked.Increment(ref _taskbarInitializationAttempts);
                    Log.Warning("Could not enqueue taskbar manager initialization");
                    if (!ShouldRetryTaskbarInitialization(completedAttempts))
                        StopTaskbarInitializationTimer();
                },
                null,
                TimeSpan.FromMilliseconds(TaskbarInitializationInitialDelayMilliseconds),
                TimeSpan.FromMilliseconds(TaskbarInitializationRetryDelayMilliseconds));
        }

        private void InitializeTaskbarManager()
        {
            var completedAttempts = Interlocked.Increment(ref _taskbarInitializationAttempts);

            try
            {
                var dispatcher = Dispatcher;
                if (dispatcher is null)
                {
                    Log.Warning("Taskbar manager initialization skipped because the dispatcher is unavailable");
                    if (!ShouldRetryTaskbarInitialization(completedAttempts))
                        StopTaskbarInitializationTimer();
                    return;
                }

                TaskBarManager.Initialize(dispatcher, ShowMainWindow);
                StopTaskbarInitializationTimer();
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Taskbar manager initialization failed");
                if (!ShouldRetryTaskbarInitialization(completedAttempts))
                    StopTaskbarInitializationTimer();
            }
            finally
            {
                Interlocked.Exchange(ref _taskbarInitializationQueued, 0);
            }
        }

        private void StopTaskbarInitializationTimer()
        {
            _taskbarInitializationTimer?.Dispose();
            _taskbarInitializationTimer = null;
            Interlocked.Exchange(ref _taskbarInitializationQueued, 0);
        }

        internal static void ScheduleMemoryTrimAfterHide()
            => ((App)Current)._memoryTrimmer?.ScheduleTrimAfterHide();

        public void ShowSettings()
        {
            if (_mainWindow is null)
            {
                _mainWindow = new MainWindow();
                _mainWindow.Closed += (_, _) => _mainWindow = null;
            }
            _mainWindow.ShowSettings();
        }

        public static void Quit()
        {
            IsQuitting = true;
            try { Kernel32.UnregisterApplicationRestart(); }
            catch (Exception ex) { Log.Warning(ex, "Could not unregister Windows restart recovery"); }
            Quitting?.Invoke();
            Current.Exit();
        }

        internal static bool ShouldRetryTaskbarInitialization(int completedAttempts)
            => completedAttempts < TaskbarInitializationMaxAttempts;

        internal static bool IsWidgetStartup(
            string? activationArguments,
            string[]? commandLineArguments = null,
            ExtendedActivationKind activationKind = ExtendedActivationKind.Launch)
        {
            if (activationKind == ExtendedActivationKind.StartupTask)
                return true;

            if (ContainsStartupArgument(activationArguments))
                return true;

            if (commandLineArguments is not null)
            {
                foreach (var argument in commandLineArguments)
                {
                    if (string.Equals(argument, StartupSettingsService.StartupArgument, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }

            return false;
        }

        private static bool ContainsStartupArgument(string? arguments)
            => !string.IsNullOrWhiteSpace(arguments)
            && arguments.Contains(StartupSettingsService.StartupArgument, StringComparison.OrdinalIgnoreCase);
    }
}

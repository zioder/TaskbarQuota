using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using H.NotifyIcon.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Windows.AppLifecycle;
using TaskbarQuota.Diagnostics;
using TaskbarQuota.Interop;
using TaskbarQuota.Localization;
using TaskbarQuota.Usage;
using TaskbarQuota.AgentActivity;
using TaskbarQuota.Services;

namespace TaskbarQuota.Taskbar
{
    /// <summary>
    /// Owns the tray icon and the active usage surface (taskbar widgets or floating window), and pushes
    /// coordinator state into that surface.
    /// </summary>
    internal static class TaskBarManager
    {
        private static TrayIconWithContextMenu? _trayIcon;
        private static DispatcherQueueController? _trayQueueController;
        private static PopupMenuItem? _openMenuItem;
        private static PopupMenuItem? _activityMenuItem;
        private static PopupMenuItem? _moveMenuItem;
        private static PopupMenuItem? _resetMenuItem;
        private static PopupMenuItem? _clickThroughMenuItem;
        private static PopupMenuItem? _starMenuItem;
        private static PopupMenuItem? _quitMenuItem;
        private static System.Drawing.Icon? _trayIconSource;
        internal static bool TrayIconUnavailable { get; private set; }
        private static readonly Dictionary<IntPtr, TaskBarWidget> Widgets = new();
        // Reused snapshot of Widgets.Values, so iterating it while a callback may mutate the dictionary
        // doesn't allocate. Nested passes use a second list so a re-entrant SnapshotWidgets (e.g. the 5 s
        // health tick refreshing layout while a usage publish applies state) cannot clear the list an outer
        // foreach is still walking — that mismatch was corrupting updates and could escalate into WinUI faults.
        private static readonly List<TaskBarWidget> _widgetBuffer = new();
        private static readonly List<TaskBarWidget> _widgetBufferNested = new();
        private static int _widgetSnapshotDepth;
        private static FloatingUsageWindow? _floatingWindow;
        private static FlyoutWindow? _flyout;
        private static DispatcherQueue? _dispatcher;
        private static Action? _showMainWindow;
        private static DispatcherTimer? _widgetHealthTimer;
        private static DispatcherTimer? _topologyRecoveryTimer;
        private static DispatcherTimer? _activityTimer;
        private static CancellationTokenSource? _activityCts;
        private static readonly TimeSpan ActiveActivityInterval = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan IdleActivityInterval = TimeSpan.FromSeconds(10);
        private static bool _initialized;
        private static bool _isReconcilingWidgets;
        private static bool _topologyRecoveryPending;
        private static bool _topologyForceReset;
        private static int _topologyRecoveryAttempts;
        private static string _topologyRecoveryReason = string.Empty;
        private const int MaxTopologyRecoveryAttempts = 12;
        private static readonly TopologyStabilityTracker TopologyStability = new();
        private static readonly Dictionary<IntPtr, int> MissingTaskbarObservations = new();
        private static readonly AdaptiveDisplayProviderState AdaptiveDisplayProviders = new();
        private static IReadOnlyList<DisplayIdentity> DisplayIdentities = [];
        private static IReadOnlyList<TaskbarWindowTarget> DisplayTargets = [];
        private static ProviderId? _lastLoggedWidgetApplyProvider;
        private static WidgetSurfaceMode _activeSurface = WidgetSurfaceMode.Taskbar;
        // Foreground hook: fires the instant Windows switches windows so the focus-follows-provider
        // widget reacts on the switch itself instead of waiting for the next 500 ms detect tick.
        private static ActiveApp.ForegroundWatcher? _foregroundWatcher;
        private static SessionTopologyWatcher? _sessionTopologyWatcher;
        // UI-thread watchdog (issue #70). A WinUI stowed exception can take down the dispatcher thread
        // while every background thread keeps running: the process looks alive in Task Manager, the widget
        // is gone, and nothing logs because UI-side logging died with the thread. The DispatcherTimer-based
        // health tick cannot detect this — it dies with the thread it monitors — so a plain thread-pool
        // timer heartbeats the queue from the outside instead.
        private static System.Threading.Timer? _uiWatchdogTimer;
        private static int _uiHeartbeat;
        private static long _uiHeartbeatObserved = -1;
        private static int _uiHeartbeatMisses;
        private static int _uiWatchdogStopping;
        private static int _uiWatchdogRestartRequested;
        private static int _layoutFailurePending;
        private static readonly RecoveryRestartBudget RecoveryBudget;
        private static readonly Stopwatch RecoveryHealthClock;
        private const int UiWatchdogMissLimit = 3;

        private static bool IsFloatingSurface => _activeSurface == WidgetSurfaceMode.Floating;

        static TaskBarManager()
        {
            // An explicit constructor prevents eager beforefieldinit from reading Program's
            // recovery attempt before startup has parsed it.
            RecoveryBudget = new(Program.RecoveryAttempt);
            RecoveryHealthClock = Stopwatch.StartNew();
        }

        /// <summary>
        /// Background heartbeat for the dispatcher thread (issue #70). Every 5 s a thread-pool timer
        /// enqueues a counter bump; if the counter stops advancing for three consecutive checks the UI
        /// thread is considered gone — most plausibly a WinUI stowed exception killed it while background
        /// threads kept running — and the failure is logged at ERROR level so post-mortems can pinpoint
        /// the moment it happened even though nothing on the UI side can log anymore.
        /// </summary>
        private static void StartUiWatchdog()
        {
            if (_uiWatchdogTimer is not null)
                return;

            Interlocked.Exchange(ref _uiWatchdogStopping, 0);
            Interlocked.Exchange(ref _uiHeartbeat, 0);
            Interlocked.Exchange(ref _uiHeartbeatObserved, -1);
            Interlocked.Exchange(ref _uiHeartbeatMisses, 0);
            _uiWatchdogTimer = new System.Threading.Timer(_ => UiWatchdogTick(),
                null,
                TimeSpan.FromSeconds(10),
                TimeSpan.FromSeconds(5));
        }

        private static void UiWatchdogTick()
        {
            if (Volatile.Read(ref _uiWatchdogStopping) != 0)
                return;

            try
            {
                if (Volatile.Read(ref _layoutFailurePending) != 0)
                {
                    TryRequestUiRestart("XAML layout cycle");
                    return;
                }
                try
                {
                    _dispatcher?.TryEnqueue(() => Interlocked.Increment(ref _uiHeartbeat));
                }
                catch (Exception ex)
                {
                    // Treat a queue/COM failure as a missed heartbeat and let the normal threshold logic
                    // decide whether the dispatcher is unrecoverable.
                    Log.Warning(ex, "UI watchdog could not enqueue heartbeat");
                }

                int current = Interlocked.CompareExchange(ref _uiHeartbeat, 0, 0);
                long observed = Interlocked.Read(ref _uiHeartbeatObserved);
                if (observed != current)
                {
                    Interlocked.Exchange(ref _uiHeartbeatObserved, current);
                    Interlocked.Exchange(ref _uiHeartbeatMisses, 0);
                    return;
                }

                // Same value as last check: either the queue is idle-closed (TryEnqueue returned false
                // forever) or the thread is gone. Three strikes ≈ 15 s of silence.
                int misses = Interlocked.Increment(ref _uiHeartbeatMisses);
                if (ShouldRestartUiWatchdog(
                    misses,
                    App.IsQuitting,
                    Volatile.Read(ref _uiWatchdogRestartRequested) != 0))
                {
                    Log.Error("UI thread stopped servicing heartbeats for ~15s; taskbar widget is dead until " +
                              "the app is restarted (likely WinUI stowed exception, issue #70). Requesting " +
                              "an automatic restart; background services are still running.");
                    TryRequestUiRestart("UI watchdog");
                }
            }
            catch (Exception ex)
            {
                // A closed DispatcherQueue or a failed restart request must not let the watchdog itself
                // become another unhandled thread-pool exception.
                Log.Warning(ex, "UI watchdog tick failed");
            }
        }

        internal static bool ShouldRestartUiWatchdog(int misses, bool isQuitting, bool restartRequested)
            => misses >= UiWatchdogMissLimit && !isQuitting && !restartRequested;

        private static void TryRequestUiRestart(string reason)
        {
            if (App.IsQuitting || Volatile.Read(ref _uiWatchdogStopping) != 0
                || Interlocked.CompareExchange(ref _uiWatchdogRestartRequested, 1, 0) != 0)
                return;
            if (!RequestUiRestart(reason))
                Interlocked.Exchange(ref _uiWatchdogRestartRequested, 0);
        }

        /// <summary>
        /// Best-effort recovery for a dead dispatcher. <see cref="AppInstance.Restart"/> needs a foreground
        /// window and will not return on success, so a tray-only widget with a wedged UI thread has to
        /// start a replacement that waits for this process to exit before registering its key.
        /// Returns true when the request was accepted or its retry budget was exhausted.
        /// </summary>
        private static bool RequestUiRestart(string recoveryReason)
        {
            if (!RecoveryBudget.TryGetNextAttempt(out int attempt))
            {
                Log.Error("Automatic UI recovery limit reached. Restart the application manually to try again.");
                // Leave the request guard set, so the watchdog cannot repeatedly spawn or log.
                return true;
            }
            using var predecessor = Process.GetCurrentProcess();
            var arguments = RecoveryStartup.CreateArguments(StartupSettingsService.StartupArgument,
                new RecoveryStartup.Context(Environment.ProcessId, predecessor.StartTime.ToUniversalTime().Ticks, attempt));
            try
            {
                var reason = AppInstance.Restart(arguments);
                Log.Error($"{recoveryReason}: AppInstance.Restart returned {reason}; falling back to a new process");
            }
            catch (Exception ex)
            {
                Log.Error(ex, $"{recoveryReason}: AppInstance.Restart threw; falling back to a new process");
            }

            if (!TrySpawnReplacementProcess(recoveryReason, arguments))
            {
                Log.Error($"{recoveryReason}: could not start a replacement process; the background watchdog will retry");
                return false;
            }

            Environment.Exit(1);
            return true;
        }

        private static bool TrySpawnReplacementProcess(string recoveryReason, string arguments)
        {
            var path = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                Log.Error("UI watchdog replacement path is missing");
                return false;
            }

            try
            {
                var started = Process.Start(new ProcessStartInfo
                {
                    FileName = path,
                    Arguments = arguments,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                });
                if (started is null)
                {
                    Log.Error("UI watchdog Process.Start returned null");
                    return false;
                }

                Log.Error($"{recoveryReason}: started replacement pid {started.Id}, waiting for predecessor pid {Environment.ProcessId}");
                started.Dispose();
                return true;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "UI watchdog Process.Start failed");
                return false;
            }
        }

        public static void Initialize(DispatcherQueue dispatcher, Action showMainWindow)
        {
            _dispatcher = dispatcher;
            _showMainWindow = showMainWindow;
            StartUiWatchdog();

            ApplySurfaceFromSettings();

            if (!_initialized)
            {
                UsageCoordinator.Instance.StateChanged += OnStateChanged;
                UsageCoordinator.Instance.ActiveProviderChanged += OnActiveProviderChanged;
                UsageCoordinator.Instance.ActiveToolPresenceChanged += OnActiveToolPresenceChanged;
                UsageCoordinator.Instance.ProviderWindowObserved += OnProviderWindowObserved;
                AgentActivityService.Instance.Changed += OnActivityChanged;
                UsageCoordinator.Instance.ProviderForegroundChanged += OnProviderForegroundChanged;
                // Lets the coordinator's focus tracker treat our flyout and an active widget drag as neutral
                // instead of as the user having left the provider app. Otherwise the opt-in hide-on-unfocus
                // path can hide the widget during the drag and restore its old position.
                UsageCoordinator.Instance.IsOwnUiEngaged = () =>
                    _flyout?.IsShown == true
                    || TaskBarWidget.IsAnyUserRepositioning
                    || _floatingWindow?.IsDragging == true;
                WidgetSettingsService.Changed += OnWidgetSettingsChanged;
                ProviderDisplayOrderService.Changed += OnWidgetSettingsChanged;
                LocalizationService.LanguageChanged += OnLanguageChanged;
                App.Quitting += OnQuitting;
                // Installed from the UI thread on purpose: WINEVENT_OUTOFCONTEXT callbacks arrive through
                // that thread's message pump, which this one has and background threads do not.
                _foregroundWatcher = new ActiveApp.ForegroundWatcher();
                _foregroundWatcher.ForegroundChanged += OnForegroundChanged;
                _foregroundWatcher.WindowMoveSizeEnded += OnWindowMoveSizeEnded;
                _foregroundWatcher.Start();
                try
                {
                    _sessionTopologyWatcher = new SessionTopologyWatcher();
                    _sessionTopologyWatcher.Changed += OnTopologyChanged;
                    _sessionTopologyWatcher.Start();
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Session/display recovery watcher could not be started; periodic health recovery remains active");
                    if (_sessionTopologyWatcher is { } topologyWatcher)
                    {
                        topologyWatcher.Changed -= OnTopologyChanged;
                        topologyWatcher.Dispose();
                        _sessionTopologyWatcher = null;
                    }
                }
                _initialized = true;
            }

            StartWidgetHealthTimer();
            ConfigureActivityTimer();
            OnActiveToolPresenceChanged(UsageCoordinator.Instance.IsActiveToolPresent);
            StartTrayIcon();
        }

        private static void ApplySurfaceFromSettings(bool allowEmptyActivityGrace = true)
        {
            var desired = WidgetSettingsService.CurrentSurface;
            if (desired == WidgetSurfaceMode.Floating)
            {
                DisposeAllTaskbarWidgets();
                EnsureFloatingWindow();
                _activeSurface = WidgetSurfaceMode.Floating;
                SyncFloatingState(allowEmptyActivityGrace);
            }
            else
            {
                DisposeFloatingWindow();
                _activeSurface = WidgetSurfaceMode.Taskbar;
                if (_topologyRecoveryPending)
                {
                    if (TryRecoverTaskbarTopology())
                        CompleteTopologyRecovery();
                }
                else
                {
                    EnsureWidgets();
                }
                SyncWidgetState(allowEmptyActivityGrace);
                ScheduleFloatingPrewarm();
            }
        }

        private static void EnsureFloatingWindow()
        {
            if (_floatingWindow is { IsAlive: true })
                return;

            try { _floatingWindow?.Close(); } catch { }
            _floatingWindow = null;

            try
            {
                var window = new FloatingUsageWindow();
                window.HydrateProvider = provider => HydrateResult(UsageCoordinator.Instance, provider);
                window.Clicked += provider => _dispatcher?.TryEnqueue(() => ToggleFlyout(window.Handle, provider));
                window.ActivityClicked += item => _dispatcher?.TryEnqueue(
                    () => ToggleActivityFlyout(window.Handle, item?.Id));
                _floatingWindow = window;
                window.Prewarm();
                PrewarmFlyout();
                Log.Information("Floating usage window created");
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Failed to create floating usage window");
                try { _floatingWindow?.Close(); } catch { }
                _floatingWindow = null;
            }
        }

        private static void DisposeFloatingWindow()
        {
            if (_floatingWindow is null)
                return;

            try { _floatingWindow.Close(); } catch (Exception ex) { Log.Warning(ex, "Failed to close floating usage window"); }
            _floatingWindow = null;
        }

        private static void DisposeAllTaskbarWidgets()
        {
            foreach (var widget in Widgets.Values.ToArray())
            {
                try { widget.Dispose(); } catch (Exception ex) { Log.Warning(ex, "Failed to dispose taskbar widget"); }
            }
            Widgets.Clear();
            TaskbarSpace.ResetAvailableWidth();
        }

        /// <summary>
        /// Pushes providers, activity, and visibility into the floating window.
        /// Returns false when the surface is unavailable or has nothing to show.
        /// </summary>
        private static bool SyncFloatingSurface(bool allowEmptyActivityGrace = true)
        {
            if (_floatingWindow is not { IsAlive: true })
                return false;

            var coordinator = UsageCoordinator.Instance;
            var providers = ProviderDisplayOrderService.Sort(coordinator.WidgetDisplayProviders);
            SyncFloatingActivity(allowEmptyActivityGrace);
            _floatingWindow.SetDisplayProviders(providers, coordinator.ActiveProvider);

            // Consult the content actually applied by the floating host. A transient empty scan may be
            // held for a short grace period; using the raw snapshot here hid the entire window anyway and
            // defeated that protection.
            if (!_floatingWindow.HasVisibleContent)
            {
                _floatingWindow.SetVisible(false);
                return false;
            }

            _floatingWindow.SetVisible(true);
            return true;
        }

        private static void SyncFloatingActivity(bool allowEmptyActivityGrace = true)
        {
            var sourceActivity = AgentActivityService.Instance.Snapshot;
            _floatingWindow?.SetActivitySnapshot(VisibleWidgetActivity(sourceActivity),
                allowEmptyGrace: allowEmptyActivityGrace && sourceActivity.Primary is null);
        }

        private static void SyncFloatingState(bool allowEmptyActivityGrace = true)
        {
            if (!SyncFloatingSurface(allowEmptyActivityGrace))
                return;

            var coordinator = UsageCoordinator.Instance;
            var providers = ProviderDisplayOrderService.Sort(coordinator.WidgetDisplayProviders);

            bool needsFetch = false;
            foreach (var provider in providers)
            {
                var toApply = HydrateResult(coordinator, provider);
                if (toApply is { } result)
                {
                    _floatingWindow!.ApplyResult(result, force: true);
                    LogWidgetApply(result.Id, "floating-sync");
                }

                if (toApply is null or { Ok: false })
                    needsFetch = true;
            }

            if (needsFetch)
                _ = coordinator.TickAsync(force: true);
        }

        /// <summary>
        /// True when the floating surface should be showing content but the window is hidden or gone.
        /// Used by the health timer so a transient hide does not become permanent.
        /// </summary>
        private static bool NeedsFloatingResync()
        {
            if (_floatingWindow is not { IsAlive: true })
                return true;

            var coordinator = UsageCoordinator.Instance;
            var providers = coordinator.WidgetDisplayProviders;
            bool shouldShow = providers.Count > 0 || _floatingWindow.HasVisibleContent;

            return shouldShow && !_floatingWindow.IsShown;
        }

        private static void StartActivityTimer()
        {
            if (_activityTimer != null || !WidgetSettingsService.EnableAgentActivityMonitoring)
                return;

            _activityCts = new CancellationTokenSource();
            var cancellationToken = _activityCts.Token;
            // Start fast so a transcript created just after launch is not held behind the ten-second idle
            // interval. The first completed timer refresh selects the normal active/idle cadence.
            _activityTimer = new DispatcherTimer { Interval = ActiveActivityInterval };
            _activityTimer.Tick += async (_, _) =>
            {
                await AgentActivityService.Instance.RefreshFromTranscriptsAsync(cancellationToken);
                if (_activityTimer is { } timer)
                    timer.Interval = AgentActivityService.Instance.Snapshot.HasLiveItems
                        ? ActiveActivityInterval
                        : IdleActivityInterval;
            };
            _activityTimer.Start();
            _ = AgentActivityService.Instance.RefreshFromTranscriptsAsync(cancellationToken);
        }

        private static void ConfigureActivityTimer()
        {
            if (WidgetSettingsService.EnableAgentActivityMonitoring)
            {
                StartActivityTimer();
                return;
            }

            _activityTimer?.Stop();
            _activityTimer = null;
            _activityCts?.Cancel();
            _activityCts?.Dispose();
            _activityCts = null;
            AgentActivityService.Instance.Clear();
        }

        private static void StartTrayIcon()
        {
            if (_trayQueueController is not null || TrayIconUnavailable)
                return;

            try
            {
                _trayQueueController = DispatcherQueueController.CreateOnDedicatedThread();
                bool clickThrough = WidgetSettingsService.FloatingClickThrough;
                if (!_trayQueueController.DispatcherQueue.TryEnqueue(() =>
                {
                    try
                    {
                        CreateTrayIcon(clickThrough);
                    }
                    catch (Exception ex)
                    {
                        _dispatcher?.TryEnqueue(() => OnTrayStartupFailed(ex));
                    }
                }))
                    throw new InvalidOperationException("Could not queue tray icon creation");
            }
            catch (Exception ex)
            {
                OnTrayStartupFailed(ex);
            }
        }

        private static void OnTrayStartupFailed(Exception exception)
        {
            Log.Warning(exception, "Tray icon creation failed; continuing without a tray icon");
            TrayIconUnavailable = true;
            StopTrayIcon();
            if (!App.IsQuitting)
                _showMainWindow?.Invoke();
        }

        private static void CreateTrayIcon(bool clickThrough)
        {
            _openMenuItem = new PopupMenuItem(Loc.Get("Tray_OpenApp"), (_, _) => _dispatcher?.TryEnqueue(() => _showMainWindow?.Invoke()));
            _activityMenuItem = new PopupMenuItem(Loc.Get("Tray_OpenActivity"), (_, _) => _dispatcher?.TryEnqueue(
                () => ToggleActivityFlyout(anchorHandle: null, selectedActivityId: null)));
            _moveMenuItem = new PopupMenuItem(Loc.Get("Tray_MoveWidget"), (_, _) => _dispatcher?.TryEnqueue(StartMoveActiveSurface));
            _resetMenuItem = new PopupMenuItem(Loc.Get("Tray_ResetPositions"), (_, _) => _dispatcher?.TryEnqueue(ResetActiveSurfacePositions));
            // Always reachable escape hatch: a click-through floating window cannot be right-clicked.
            _clickThroughMenuItem = new PopupMenuItem(
                Loc.Get("Tray_FloatingClickThrough"),
                (_, _) => _dispatcher?.TryEnqueue(
                    () => WidgetSettingsService.ApplyFloatingClickThrough(!WidgetSettingsService.FloatingClickThrough)))
            {
                Checked = clickThrough,
            };
            _starMenuItem = new PopupMenuItem(Loc.Get("Tray_StarGitHub"), (_, _) => _ = StarFromTrayAsync());
            _quitMenuItem = new PopupMenuItem(Loc.Get("Tray_Quit"), (_, _) => _dispatcher?.TryEnqueue(App.Quit));

            System.Drawing.Icon? icon = null;
            try
            {
                var icoPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "TaskBarQuota.ico");
                if (System.IO.File.Exists(icoPath))
                    icon = new System.Drawing.Icon(icoPath, 48, 48);
                else
                    icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
            }
            catch { }

            _trayIconSource = icon;
            _trayIcon = new TrayIconWithContextMenu
            {
                ContextMenu = new PopupMenu { Items = { _openMenuItem, _activityMenuItem, new PopupMenuSeparator(), _moveMenuItem, _resetMenuItem, _clickThroughMenuItem, new PopupMenuSeparator(), _starMenuItem, _quitMenuItem } },
                ToolTip = "TaskbarQuota",
                Icon = icon?.Handle ?? System.Drawing.SystemIcons.Application.Handle,
            };
            _trayIcon.MessageWindow.MouseEventReceived += (_, e) =>
            {
                if (e.MouseEvent is MouseEvent.IconLeftMouseUp or MouseEvent.IconLeftDoubleClick)
                    _dispatcher?.TryEnqueue(() => _showMainWindow?.Invoke());
            };
            // The library's derived Create starts its own thread without reporting startup failures.
            // Our queue pumps the tray menu on this thread and observes registration failures here.
            ((TrayIcon)_trayIcon).Create();
        }

        private static async Task StarFromTrayAsync()
        {
            try
            {
                if (GitHubStarService.IsMarkedStarred())
                {
                    _ = Windows.System.Launcher.LaunchUriAsync(GitHubStarService.RepoUri);
                    return;
                }

                var result = await GitHubStarService.StarAsync().ConfigureAwait(false);
                if (result != GitHubStarResult.Starred)
                    _ = Windows.System.Launcher.LaunchUriAsync(GitHubStarService.RepoUri);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Tray star action failed");
            }
        }

        private static void StopTrayIcon()
        {
            var controller = _trayQueueController;
            _trayQueueController = null;
            if (controller is null)
                return;

            try
            {
                controller.DispatcherQueue.TryEnqueue(DisposeTrayIcon);
                _ = controller.ShutdownQueueAsync();
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Could not stop the tray message loop");
            }
        }

        private static void DisposeTrayIcon()
        {
            try
            {
                _trayIcon?.TryRemove();
                _trayIcon?.Dispose();
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Could not dispose the tray icon");
            }
            finally
            {
                _trayIcon = null;
                _trayIconSource?.Dispose();
                _trayIconSource = null;
                _openMenuItem = null;
                _activityMenuItem = null;
                _moveMenuItem = null;
                _resetMenuItem = null;
                _clickThroughMenuItem = null;
                _starMenuItem = null;
                _quitMenuItem = null;
            }
        }

        private static void OnLanguageChanged(object? sender, EventArgs e)
        {
            _trayQueueController?.DispatcherQueue.TryEnqueue(() =>
            {
                if (_openMenuItem is not null) _openMenuItem.Text = Loc.Get("Tray_OpenApp");
                if (_activityMenuItem is not null) _activityMenuItem.Text = Loc.Get("Tray_OpenActivity");
                if (_moveMenuItem is not null) _moveMenuItem.Text = Loc.Get("Tray_MoveWidget");
                if (_resetMenuItem is not null) _resetMenuItem.Text = Loc.Get("Tray_ResetPositions");
                if (_clickThroughMenuItem is not null) _clickThroughMenuItem.Text = Loc.Get("Tray_FloatingClickThrough");
                if (_starMenuItem is not null) _starMenuItem.Text = Loc.Get("Tray_StarGitHub");
                if (_quitMenuItem is not null) _quitMenuItem.Text = Loc.Get("Tray_Quit");
            });
            _dispatcher?.TryEnqueue(() =>
            {
                if (IsFloatingSurface)
                    SyncFloatingState(allowEmptyActivityGrace: false);
                else
                    SyncWidgetState(allowEmptyActivityGrace: false);
            });
        }

        private static void StartMoveActiveSurface()
        {
            if (IsFloatingSurface)
            {
                _floatingWindow?.StartDragging();
                return;
            }

            PrimaryWidget()?.StartDragging();
        }

        private static void ResetActiveSurfacePositions()
        {
            if (IsFloatingSurface)
            {
                _floatingWindow?.ResetPosition();
                return;
            }

            foreach (var widget in Widgets.Values.ToArray())
                widget.UpdatePosition(resetManualPosition: true);
        }

        /// <summary>
        /// Five-second UI heartbeat for the active usage surface. On the taskbar path it ensures widgets exist,
        /// reconciles pin budget and topology recovery, then refreshes each tile's layout from a
        /// <see cref="TakeWidgetSnapshot"/> pass so geometry changes on a crowded bar can be picked up without
        /// allocating on every tick.
        /// </summary>
        private static void StartWidgetHealthTimer()
        {
            if (_widgetHealthTimer != null)
                return;

            _widgetHealthTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            _widgetHealthTimer.Tick += (_, _) =>
            {
                if (Volatile.Read(ref _layoutFailurePending) == 0
                    && RecoveryBudget.ReportHealthyTick(RecoveryHealthClock.Elapsed))
                {
                    Interlocked.Exchange(ref _uiWatchdogRestartRequested, 0);
                }
                if (IsFloatingSurface)
                {
                    bool recreated = false;
                    if (_floatingWindow is null || !_floatingWindow.IsAlive)
                    {
                        EnsureFloatingWindow();
                        recreated = true;
                    }

                    // Recreate is empty until hydrated. Also re-sync periodically so a hide from a
                    // transient empty provider set (or opacity stuck at 0 after settings thrash) cannot
                    // leave the HUD gone until the next process restart.
                    if (recreated || NeedsFloatingResync())
                        SyncFloatingState();
                    else
                        SyncFloatingActivity();

                    RefreshPinnedTiles();
                    Services.PinBudgetService.EnforceBudget();
                    return;
                }

                if (_topologyRecoveryPending)
                {
                    if (TryRecoverTaskbarTopology())
                        CompleteTopologyRecovery();
                }
                else
                {
                    EnsureWidgets();
                }
                RefreshPinnedTiles();
                // The free span is only known once a widget has measured it, so a set pinned before that
                // (or pinned when the bar was emptier) is reconciled here rather than rendering badly.
                // EnforceBudget observes every tick so its hysteresis can distinguish a stable overflow from
                // a transient geometry report.
                Services.PinBudgetService.EnforceBudget();
                // Re-run the tile-fit math against the gap the last position pass measured, so tiles that
                // were trimmed off a crowded taskbar come back once there is room for them again.
                // Iterated over the reused buffer rather than Widgets.Values.ToArray(), which allocated an
                // array every five seconds for the life of the process.
                var widgets = TakeWidgetSnapshot();
                try
                {
                    foreach (var widget in widgets)
                    {
                        if (!widget.IsAlive)
                            continue;

                        var sourceActivity = AgentActivityService.Instance.Snapshot;
                        widget.SetActivitySnapshot(ActivityForWidget(widget, sourceActivity),
                            allowEmptyGrace: sourceActivity.Primary is null);
                        widget.RefreshLayout();
                    }
                }
                finally
                {
                    ReleaseWidgetSnapshot();
                }
            };
            _widgetHealthTimer.Start();
        }

        private static void EnsureWidgets(IReadOnlyList<TaskbarWindowTarget>? confirmedTargets = null)
        {
            if (IsFloatingSurface)
                return;

            if (_isReconcilingWidgets)
                return;

            _isReconcilingWidgets = true;
            try
            {
                var targets = confirmedTargets;
                if (targets is null && !TaskbarWindowTarget.TryFindAll(out targets))
                {
                    Log.Warning("Could not enumerate Windows taskbars; keeping existing widgets until the next health check");
                    return;
                }
                RememberDisplayIdentities(targets);
                if (confirmedTargets is not null || TopologyStability.Observe(GetTopologySignature(targets)))
                    MigratePersistedDisplayKeys();
                var targetsByHandle = targets.ToDictionary(target => target.Handle);

                foreach (var pair in Widgets.ToArray())
                {
                    string? recreateReason = null;
                    if (!pair.Value.IsAlive)
                        recreateReason = "host window unavailable";
                    else if (!targetsByHandle.TryGetValue(pair.Key, out var target))
                    {
                        int misses = MissingTaskbarObservations.TryGetValue(pair.Key, out int previous)
                            ? previous + 1
                            : 1;
                        MissingTaskbarObservations[pair.Key] = misses;
                        if (ShouldRemoveMissingTaskbar(misses, hostAlive: true))
                            recreateReason = $"taskbar absent for {misses} consecutive scans";
                    }
                    else if (!pair.Value.IsHostContentReady)
                        recreateReason = "XAML host content unavailable";
                    else if (pair.Value.IsConfirmedTargetMismatch(target))
                        recreateReason = pair.Value.Edge != target.Edge
                            ? $"taskbar edge changed ({pair.Value.Edge}->{target.Edge})"
                            : $"display identity changed ({pair.Value.DisplayKey}->{target.DisplayKey})";

                    if (targetsByHandle.ContainsKey(pair.Key))
                        MissingTaskbarObservations.Remove(pair.Key);

                    if (recreateReason is null)
                    {
                        // A stable host can absorb per-monitor DPI changes in place. Recreating the complete
                        // XAML island on one anomalous reading caused mixed-DPI systems to enter a slow
                        // destroy/create loop whenever Explorer was rebuilding its display topology.
                        pair.Value.RefreshDpiFromWindows();
                        continue;
                    }

                    Widgets.Remove(pair.Key);
                    MissingTaskbarObservations.Remove(pair.Key);
                    Log.Warning($"Taskbar widget recreating: taskbar=0x{pair.Key.ToInt64():X}, reason={recreateReason}");
                    try { pair.Value.Dispose(); }
                    catch (Exception ex) { Log.Warning(ex, "Failed to dispose missing taskbar widget"); }
                }

                foreach (var target in targets)
                {
                    if (!Widgets.ContainsKey(target.Handle))
                        CreateWidget(target);
                }

                foreach (var handle in MissingTaskbarObservations.Keys.Where(handle => !Widgets.ContainsKey(handle)).ToArray())
                    MissingTaskbarObservations.Remove(handle);
            }
            finally
            {
                _isReconcilingWidgets = false;
            }
        }

        private static void CreateWidget(TaskbarWindowTarget target)
        {
            TaskBarWidget? widget = null;
            try
            {
                widget = new TaskBarWidget(target);
                widget.Initialize();
                widget.Destroying += (sender, _) =>
                {
                    if (sender is TaskBarWidget destroyedWidget)
                        _dispatcher?.TryEnqueue(DispatcherQueuePriority.High, () => OnWidgetDestroying(destroyedWidget));
                };
                widget.HydrateProvider = provider => HydrateResult(UsageCoordinator.Instance, provider);
                widget.Clicked += provider => _dispatcher?.TryEnqueue(() => ToggleFlyout(widget, provider));
                widget.ActivityClicked += item => _dispatcher?.TryEnqueue(
                    () => ToggleActivityFlyout(widget, item?.Id));
                Widgets[target.Handle] = widget;
                SyncWidgetState(widget);
                PrewarmFlyout();
                Log.Information($"Taskbar widget created: taskbar=0x{target.Handle.ToInt64():X}, primary={target.IsPrimary}, edge={target.Edge}");
            }
            catch (Exception ex)
            {
                try { widget?.Dispose(); } catch { }
                Log.Error(ex, $"Failed to create taskbar widget for taskbar=0x{target.Handle.ToInt64():X}");
            }
        }

        private static void OnWidgetDestroying(TaskBarWidget widget)
        {
            if (Widgets.TryGetValue(widget.TaskbarHandle, out var current) && ReferenceEquals(current, widget))
                Widgets.Remove(widget.TaskbarHandle);

            try { widget.Dispose(); }
            catch (Exception ex) { Log.Warning(ex, "Failed to dispose destroyed taskbar widget"); }
        }

        private static TaskBarWidget? PrimaryWidget()
            => Widgets.Values.FirstOrDefault(widget => widget.IsAlive && widget.IsPrimaryTaskbar)
                ?? Widgets.Values.FirstOrDefault(widget => widget.IsAlive);

        private static IReadOnlyList<ProviderId> ProvidersForWidget(
            TaskBarWidget widget,
            IReadOnlyList<ProviderId> providers)
        {
            var available = Widgets.Values
                .Where(candidate => candidate.IsAlive)
                .Select(candidate => candidate.DisplayKey)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            string primary = PrimaryWidget()?.DisplayKey ?? widget.DisplayKey;
            var mode = WidgetSettingsService.CurrentTaskbarPlacement;
            ProviderId? displayActive = mode == TaskbarPlacementMode.Adaptive
                ? AdaptiveProviderForDisplay(widget.DisplayKey)
                : null;
            if (mode == TaskbarPlacementMode.Adaptive)
            {
                // The per-display history is authoritative for unpinned content. Keeping every global
                // candidate here lets a provider's stale persisted destination briefly join the restored
                // provider during a move, rendering two unpinned tiles on one taskbar.
                providers = TaskbarContentRouter.AdaptiveCandidatesForDisplay(
                    providers,
                    displayActive,
                    WidgetSettingsService.IsProviderVisible,
                    WidgetSettingsService.IsProviderPinned);
            }

            // Route pins and the active provider before arranging the resulting tiles.
            return ProviderDisplayOrderService.Sort(TaskbarContentRouter.ProvidersForDisplay(
                providers,
                mode,
                ResolveDisplayKey(WidgetSettingsService.SelectedTaskbarDisplayKey) ?? string.Empty,
                widget.DisplayKey,
                primary,
                available,
                provider => displayActive == provider
                    ? widget.DisplayKey
                    : ResolveDisplayKey(WidgetSettingsService.GetAdaptiveProviderDisplay(provider)),
                WidgetSettingsService.IsProviderPinned,
                provider => ResolveDisplayKey(WidgetSettingsService.GetPinnedProviderDisplay(provider)),
                providers.Count));
        }

        private static ProviderId? ActiveProviderForWidget(
            TaskBarWidget widget,
            IReadOnlyList<ProviderId> providers,
            ProviderId? globalActive)
        {
            if (WidgetSettingsService.CurrentTaskbarPlacement != TaskbarPlacementMode.Adaptive)
                return globalActive;

            return AdaptiveProviderForDisplay(widget.DisplayKey)
                ?? (globalActive is { } active && providers.Contains(active) ? active : null);
        }

        private static ProviderId? AdaptiveProviderForDisplay(string displayKey)
            => AdaptiveDisplayProviders.GetProvider(
                displayKey,
                hwnd => User32.IsWindow(hwnd)
                    && string.Equals(
                        TaskbarWindowTarget.GetDisplayKeyForWindow(hwnd, DisplayTargets),
                        displayKey,
                        StringComparison.OrdinalIgnoreCase));

        internal static bool ShouldRemoveMissingTaskbar(int consecutiveMisses, bool hostAlive)
            => !hostAlive || consecutiveMisses >= 2;

        private static void RememberDisplayIdentities(IReadOnlyList<TaskbarWindowTarget> targets)
        {
            DisplayTargets = targets;
            var identities = new DisplayIdentity[targets.Count];
            for (int i = 0; i < targets.Count; i++)
                identities[i] = targets[i].ToIdentity();
            DisplayIdentities = identities;
        }

        private static string? ResolveDisplayKey(string? key)
        {
            if (string.IsNullOrWhiteSpace(key)
                || key == WidgetSettingsService.AllDisplaysPinDestination
                || DisplayIdentities.Count == 0)
            {
                return key;
            }

            return TaskbarWindowTarget.ResolvePersistedDisplayKey(key, DisplayIdentities);
        }

        private static void MigratePersistedDisplayKeys()
        {
            if (DisplayIdentities.Count == 0)
                return;

            if (WidgetSettingsService.CurrentTaskbarPlacement == TaskbarPlacementMode.SelectedDisplay
                && TaskbarWindowTarget.TryMigratePersistedKey(
                    WidgetSettingsService.SelectedTaskbarDisplayKey,
                    DisplayIdentities,
                    out string selected))
            {
                Log.Information(
                    $"Migrated selected taskbar display {WidgetSettingsService.SelectedTaskbarDisplayKey} -> {selected}");
                WidgetSettingsService.ApplyTaskbarPlacement(TaskbarPlacementMode.SelectedDisplay, selected);
            }

            foreach (ProviderId provider in Enum.GetValues<ProviderId>())
            {
                string? pinned = WidgetSettingsService.GetPinnedProviderDisplay(provider);
                if (pinned is null || pinned == WidgetSettingsService.AllDisplaysPinDestination)
                    continue;
                if (!TaskbarWindowTarget.TryMigratePersistedKey(pinned, DisplayIdentities, out string resolved))
                    continue;

                Log.Information($"Migrated pinned display for {provider}: {pinned} -> {resolved}");
                WidgetSettingsService.SetPinnedProviderDisplay(provider, resolved);
            }
        }

        private static void OnTopologyChanged(TopologyChange change)
            => _dispatcher?.TryEnqueue(() => ScheduleTopologyRecovery(change));

        // A handled layout cycle permanently stops WinUI's rendering clock on this UI thread.
        // Neither a XAML timer nor a new host on the same thread can repair it: recover the process.
        public static void RestartAfterLayoutFailure()
        {
            if (App.IsQuitting)
                return;
            Interlocked.Exchange(ref _layoutFailurePending, 1);
            StartUiWatchdog();
            Log.Error("XAML layout cycle left the render clock unusable; requesting process recovery.");
            try
            {
                var dispatcher = _dispatcher ?? App.Dispatcher;
                if (dispatcher?.TryEnqueue(() => TryRequestUiRestart("XAML layout cycle")) != true)
                    Log.Warning("Could not enqueue XAML recovery; the background watchdog will retry.");
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Could not enqueue XAML recovery; the background watchdog will retry.");
            }
        }

        private static void ScheduleTopologyRecovery(TopologyChange change)
        {
            _topologyRecoveryPending = true;
            _topologyForceReset |= change.RequiresHostReset;
            _topologyRecoveryAttempts = 0;
            _topologyRecoveryReason = change.Reason;
            TopologyStability.Reset();

            _topologyRecoveryTimer ??= CreateTopologyRecoveryTimer();
            ArmTopologyRecoveryTimer();
            Log.Information($"Taskbar topology recovery scheduled: reason={change.Reason}, resetHosts={change.RequiresHostReset}");
        }

        private static DispatcherTimer CreateTopologyRecoveryTimer()
        {
            var timer = new DispatcherTimer();
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                if (!_topologyRecoveryPending)
                    return;

                if (TryRecoverTaskbarTopology())
                {
                    CompleteTopologyRecovery();
                    return;
                }

                _topologyRecoveryAttempts++;
                if (_topologyRecoveryAttempts < MaxTopologyRecoveryAttempts)
                    ArmTopologyRecoveryTimer();
                else
                    Log.Warning($"Taskbar topology did not stabilize after {_topologyRecoveryAttempts} attempts; health checks will continue recovery ({_topologyRecoveryReason})");
            };
            return timer;
        }

        private static void ArmTopologyRecoveryTimer()
        {
            if (_topologyRecoveryTimer is not { } timer)
                return;

            timer.Stop();
            timer.Interval = SessionTopologyWatcher.RetryDelay(_topologyRecoveryAttempts);
            timer.Start();
        }

        private static bool TryRecoverTaskbarTopology()
        {
            if (IsFloatingSurface)
                return true;

            if (!TaskbarWindowTarget.TryFindAll(out var targets) || targets.Count == 0)
            {
                TopologyStability.Reset();
                return false;
            }

            if (!TopologyStability.Observe(GetTopologySignature(targets)))
                return false;

            if (_topologyForceReset)
            {
                Log.Information($"Rebuilding taskbar hosts after {_topologyRecoveryReason}");
                DisposeAllTaskbarWidgets();
                ResetFlyoutIfHidden(_topologyRecoveryReason, onlyIfStale: false);
                MissingTaskbarObservations.Clear();
                _topologyForceReset = false;
            }

            // Reconcile and migrate against the exact snapshot that passed the stability check.
            EnsureWidgets(targets);
            SyncWidgetState();

            return targets.All(target =>
                Widgets.TryGetValue(target.Handle, out var widget)
                && widget.IsAlive
                && widget.IsHostContentReady
                && string.Equals(widget.DisplayKey, target.DisplayKey, StringComparison.OrdinalIgnoreCase));
        }

        private static void CompleteTopologyRecovery()
        {
            string reason = _topologyRecoveryReason;
            bool forceReset = _topologyForceReset;
            _topologyRecoveryTimer?.Stop();
            _topologyRecoveryPending = false;
            _topologyForceReset = false;
            _topologyRecoveryAttempts = 0;
            TopologyStability.Reset();
            ResetFlyoutIfHidden(reason, onlyIfStale: !forceReset, rewarm: true);
            Log.Information($"Taskbar topology recovery completed ({reason})");
            _topologyRecoveryReason = string.Empty;
        }

        private static string GetTopologySignature(IReadOnlyList<TaskbarWindowTarget> targets)
            => string.Join("|", targets.Select(target =>
                $"{target.Handle.ToInt64():X}:{target.DisplayKey}:{target.GdiDeviceName}:{target.IsPrimary}:{target.Edge}"));

        private static AgentActivitySnapshot ActivityForWidget(
            TaskBarWidget widget,
            AgentActivitySnapshot snapshot)
        {
            snapshot = VisibleWidgetActivity(snapshot);
            var available = Widgets.Values
                .Where(candidate => candidate.IsAlive)
                .Select(candidate => candidate.DisplayKey)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            string primary = PrimaryWidget()?.DisplayKey ?? widget.DisplayKey;
            return TaskbarContentRouter.ActivityForDisplay(
                snapshot,
                WidgetSettingsService.CurrentTaskbarPlacement,
                ResolveDisplayKey(WidgetSettingsService.SelectedTaskbarDisplayKey) ?? string.Empty,
                widget.DisplayKey,
                primary,
                available,
                provider => ResolveDisplayKey(WidgetSettingsService.GetAdaptiveProviderDisplay(provider)),
                WidgetSettingsService.IsProviderPinned,
                provider => ResolveDisplayKey(WidgetSettingsService.GetPinnedProviderDisplay(provider)));
        }

        internal static AgentActivitySnapshot VisibleWidgetActivity(AgentActivitySnapshot snapshot)
        {
            bool IsVisible(AgentActivityItem item)
                => WidgetSettingsService.IsProviderVisible(item.Provider)
                    && !ProviderDiscoveryService.IsExplicitlyDisabled(item.Provider);

            // Widget visibility covers both quota tiles and activity. Keep the shared history intact
            // so hiding a provider on this surface doesn't discard its dashboard sessions.
            return new AgentActivitySnapshot(
                snapshot.Items.Where(IsVisible).ToArray(),
                snapshot.RunItems?.Where(IsVisible).ToArray());
        }

        private static void SyncWidgetState()
            => SyncWidgetState(allowEmptyActivityGrace: true);

        private static void SyncWidgetState(bool allowEmptyActivityGrace)
        {
            if (IsFloatingSurface)
            {
                SyncFloatingState(allowEmptyActivityGrace);
                return;
            }

            foreach (var widget in Widgets.Values.ToArray())
                SyncWidgetState(widget, allowEmptyActivityGrace);
        }

        private static void SyncWidgetState(TaskBarWidget widget, bool allowEmptyActivityGrace = true)
        {
            if (!widget.IsAlive)
                return;

            var coordinator = UsageCoordinator.Instance;
            var providers = ProvidersForWidget(widget, coordinator.WidgetDisplayProviders);
            var sourceActivity = AgentActivityService.Instance.Snapshot;
            var activity = ActivityForWidget(widget, sourceActivity);

            // A non-empty source filtered to empty by the selected-screen policy is intentional and must
            // hide immediately. Reserve the empty grace period for genuinely empty scanner snapshots.
            widget.SetActivitySnapshot(activity,
                allowEmptyGrace: allowEmptyActivityGrace && sourceActivity.Primary is null);
            // Keep outgoing tiles bound until the host fade completes. Clearing them first makes the
            // animation run over an empty window and turns a cross-screen handoff into a visible blink.
            if (providers.Count == 0)
            {
                widget.HideDisplayProviders(
                    ActiveProviderForWidget(widget, providers, coordinator.ActiveProvider),
                    keepActivityVisible: widget.HasVisibleActivity);
                return;
            }

            widget.SetDisplayProviders(
                providers,
                ActiveProviderForWidget(widget, providers, coordinator.ActiveProvider));
            widget.SetVisible(true);

            bool needsFetch = false;
            foreach (var provider in providers)
            {
                var toApply = HydrateResult(coordinator, provider);
                if (toApply is { } result)
                {
                    widget.ApplyResult(result, force: true);
                    LogWidgetApply(result.Id, "sync");
                }

                // Hydrating from a placeholder/failed snapshot leaves the tile showing a non-value while
                // the flyout fetches its own data. Kick a fetch so the widget resolves on its own (#21).
                if (toApply is null or { Ok: false })
                    needsFetch = true;
            }

            if (needsFetch)
                _ = coordinator.TickAsync(force: true);
        }

        /// <summary>
        /// Best snapshot available to seed a tile: the last active publish, then either cache tier, then a
        /// Pending placeholder. Null only when the provider is unknown to the usage service.
        /// </summary>
        private static UsageResult? HydrateResult(UsageCoordinator coordinator, ProviderId provider)
        {
            if (coordinator.Service.TryGetCached(provider, out var cached))
                return cached;
            // A failed refresh is cached deliberately. Prefer that current failure over LastState,
            // which may still contain the previous successful snapshot and would resurrect stale quota
            // values when the widget is recreated (especially after cookie/auth failures).
            if (coordinator.LastState is { } last && last.Id == provider)
                return last;
            if (coordinator.Service.TryGetLastSuccessfulLiveResult(provider, out var lastSuccess))
                return lastSuccess;
            if (coordinator.Service.Get(provider) is { } usageProvider)
                return UsageResult.Pending(provider, usageProvider, "Loading...");
            return null;
        }

        /// <summary>
        /// Keeps pinned (non-active) tiles fresh. The coordinator's tick only fetches the active provider,
        /// so a pinned tile would otherwise freeze on its boot snapshot. The fetch is cache-TTL gated, so
        /// on most ticks this is a cache hit.
        /// </summary>
        private static void RefreshPinnedTiles()
        {
            var coordinator = UsageCoordinator.Instance;
            IEnumerable<ProviderId> providers = coordinator.WidgetDisplayProviders;
            if (WidgetSettingsService.CurrentTaskbarPlacement == TaskbarPlacementMode.Adaptive)
                providers = providers.Concat(AdaptiveDisplayProviders.Providers).Distinct();

            foreach (var provider in providers)
            {
                // Disabled providers must not leak fetches through adaptive history either.
                if (provider != coordinator.ActiveProvider
                    && !ProviderDiscoveryService.IsExplicitlyDisabled(provider))
                    _ = coordinator.RefreshWidgetProviderAsync(provider);
            }
        }

        private static void ToggleFlyout(TaskBarWidget widget, ProviderId provider)
        {
            if (!widget.IsAlive) return;
            ToggleFlyout(widget.Handle, provider, widget.Edge);
        }

        private static void ToggleFlyout(IntPtr anchorHandle, ProviderId provider, TaskbarEdge? anchorEdge = null)
        {
            if (anchorHandle == IntPtr.Zero) return;
            FlyoutWindow? flyout = null;
            try
            {
                flyout = GetOrCreateFlyoutForAnchor(anchorHandle);
                flyout.ToggleAbove(anchorHandle, provider, anchorEdge);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Failed to toggle flyout");
                try { flyout?.Close(); } catch { }
                _flyout = null;
            }
        }

        private static void ToggleActivityFlyout(TaskBarWidget? sourceWidget, string? selectedActivityId)
        {
            if (sourceWidget is { IsAlive: true })
            {
                ToggleActivityFlyout(sourceWidget.ActivityHandle, selectedActivityId, sourceWidget.Edge);
                return;
            }

            ToggleActivityFlyout(anchorHandle: null, selectedActivityId);
        }

        private static void ToggleActivityFlyout(IntPtr? anchorHandle, string? selectedActivityId, TaskbarEdge? anchorEdge = null)
        {
            IntPtr handle;
            TaskbarEdge? resolvedEdge = anchorEdge;
            if (anchorHandle is { } h && h != IntPtr.Zero)
            {
                handle = h;
            }
            else if (IsFloatingSurface)
            {
                handle = _floatingWindow?.Handle ?? IntPtr.Zero;
            }
            else if (PrimaryWidget() is { IsAlive: true } primary)
            {
                handle = primary.ActivityHandle;
                resolvedEdge ??= primary.Edge;
            }
            else
            {
                handle = IntPtr.Zero;
            }

            if (handle == IntPtr.Zero)
            {
                Log.Warning("Cannot toggle agent activity: no usage surface is available");
                return;
            }

            FlyoutWindow? flyout = null;
            try
            {
                flyout = GetOrCreateFlyoutForAnchor(handle);
                flyout.ToggleActivityAbove(handle, selectedActivityId, resolvedEdge);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Failed to toggle agent activity flyout");
                try { flyout?.Close(); } catch { }
                _flyout = null;
            }
        }

        internal static bool ShouldRecreateFlyout(bool exists, bool isAlive, bool isShown, bool hasStaleDpi)
            => !exists || !isAlive || (!isShown && hasStaleDpi);

        private static FlyoutWindow GetOrCreateFlyoutForAnchor(IntPtr anchorHandle)
        {
            var existing = _flyout;
            bool exists = existing is not null;
            bool isAlive = existing?.IsAlive == true;
            bool isShown = existing?.IsShown == true;
            bool hasStaleDpi = exists && isAlive && !isShown && existing!.HasStaleDpi(anchorHandle);
            if (!ShouldRecreateFlyout(exists, isAlive, isShown, hasStaleDpi))
                return existing!;

            if (existing is not null)
            {
                Log.Information(isAlive
                    ? "Recreating hidden flyout window before open due to stale DPI"
                    : "Recreating flyout window because previous host is no longer alive");
                CloseFlyout();
            }

            var flyout = new FlyoutWindow();
            _flyout = flyout;
            return flyout;
        }

        private static void ResetFlyoutIfHidden(string reason, bool onlyIfStale, bool rewarm = false)
        {
            var existing = _flyout;
            if (existing is null || existing.IsShown)
                return;

            if (onlyIfStale && existing.IsAlive && !existing.HasStaleDpi())
                return;

            Log.Information($"Resetting hidden flyout window after {reason} (staleOnly={onlyIfStale})");
            CloseFlyout();
            if (rewarm && !App.IsQuitting)
                PrewarmFlyout();
        }

        private static void CloseFlyout()
        {
            var flyout = _flyout;
            _flyout = null;
            if (flyout is null)
                return;

            try { flyout.Close(); }
            catch (Exception ex) { Log.Warning(ex, "Failed to close flyout window"); }
        }

        private static void PrewarmFlyout()
        {
            _dispatcher?.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                if (App.IsQuitting)
                    return;

                FlyoutWindow? flyout = null;
                try
                {
                    if (_flyout is { IsAlive: false })
                        CloseFlyout();
                    flyout = _flyout ?? new FlyoutWindow();
                    _flyout = flyout;
                    flyout.Prewarm();
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Failed to prewarm flyout");
                    try { flyout?.Close(); } catch { }
                    _flyout = null;
                }
            });
        }

        private static void ScheduleFloatingPrewarm()
        {
            if (_dispatcher is null || IsFloatingSurface || WidgetSettingsService.CurrentSurface != WidgetSurfaceMode.Taskbar)
                return;

            _dispatcher.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                if (IsFloatingSurface || WidgetSettingsService.CurrentSurface != WidgetSurfaceMode.Taskbar)
                    return;

                try
                {
                    EnsureFloatingWindow();
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Failed to prewarm floating usage window");
                    try { _floatingWindow?.Close(); } catch { }
                    _floatingWindow = null;
                }
            });
        }

        private static void OnStateChanged(UsageResult result)
            => _dispatcher?.TryEnqueue(DispatcherQueuePriority.High, () => ApplyStateChanged(result));

        /// <summary>
        /// Applies a coordinator usage publish to every live taskbar widget (or the floating HUD). Walks widgets
        /// via <see cref="TakeWidgetSnapshot"/> so a callback cannot mutate <see cref="Widgets"/> under the
        /// loop, and pairs <see cref="ReleaseWidgetSnapshot"/> so a re-entrant publish during the pass cannot
        /// clear the list an outer iteration still owns.
        /// </summary>
        private static void ApplyStateChanged(UsageResult result)
        {
            var coordinator = UsageCoordinator.Instance;
            var allProviders = coordinator.WidgetDisplayProviders;
            var activity = AgentActivityService.Instance.Snapshot;
            bool isDisplayed = allProviders.Contains(result.Id);

            if (IsFloatingSurface)
            {
                if (!SyncFloatingSurface() || !isDisplayed)
                    return;

                _floatingWindow!.ApplyResult(result);
                LogWidgetApply(result.Id, "floating-state");
                return;
            }

            // Reused buffer: this runs on every usage publish, so a fresh array per publish was pure waste.
            var widgets = TakeWidgetSnapshot();
            try
            {
                foreach (var widget in widgets)
                {
                    if (!widget.IsAlive)
                        continue;

                    var providers = ProvidersForWidget(widget, allProviders);
                    var routedActivity = ActivityForWidget(widget, activity);
                    bool isDisplayedOnWidget = providers.Contains(result.Id);

                    // Reconcile the tile set first, so a provider that just became active already owns a slot
                    // before its result is routed. SetDisplayProviders is a cheap no-op when nothing changed.
                    widget.SetActivitySnapshot(routedActivity, allowEmptyGrace: activity.Primary is null);
                    // Keep the outgoing slots bound until their fade completes; the widget clears them in the
                    // completion callback, guarded so an interrupted hide cannot erase a returning provider.
                    if (providers.Count == 0)
                    {
                        widget.HideDisplayProviders(
                            ActiveProviderForWidget(widget, providers, coordinator.ActiveProvider),
                            keepActivityVisible: widget.HasVisibleActivity);
                        continue;
                    }

                    widget.SetDisplayProviders(
                        providers,
                        ActiveProviderForWidget(widget, providers, coordinator.ActiveProvider));
                    widget.SetVisible(true);
                    if (!isDisplayedOnWidget)
                        continue;

                    widget.ApplyResult(result);
                    LogWidgetApply(result.Id, "state");
                }
            }
            finally
            {
                ReleaseWidgetSnapshot();
            }
        }

        /// <summary>
        /// Refills a scratch widget list from the live dictionary. Callers iterate the returned list rather
        /// than the dictionary because a widget callback can remove an entry mid-loop. UI thread only; pair
        /// with <see cref="ReleaseWidgetSnapshot"/> in a finally block. Nested calls use
        /// <see cref="_widgetBufferNested"/> so an outer pass cannot be invalidated by an inner
        /// <see cref="TakeWidgetSnapshot"/>.
        /// </summary>
        internal static List<TaskBarWidget> TakeWidgetSnapshot()
        {
            int depth = ++_widgetSnapshotDepth;
            List<TaskBarWidget> buffer = depth switch
            {
                1 => _widgetBuffer,
                2 => _widgetBufferNested,
                _ => new List<TaskBarWidget>(Widgets.Count),
            };
            buffer.Clear();
            foreach (var widget in Widgets.Values)
                buffer.Add(widget);
            return buffer;
        }

        /// <summary>
        /// Pops one nesting level opened by <see cref="TakeWidgetSnapshot"/>. Call from a finally block after
        /// iterating the returned list so depth stays balanced even when widget callbacks re-enter snapshotting.
        /// </summary>
        internal static void ReleaseWidgetSnapshot()
        {
            if (_widgetSnapshotDepth > 0)
                _widgetSnapshotDepth--;
        }

        private static void LogWidgetApply(ProviderId provider, string source)
        {
            if (_lastLoggedWidgetApplyProvider == provider)
                return;

            _lastLoggedWidgetApplyProvider = provider;
            Log.Debug($"[synara] widget {source} applied provider={provider}");
        }

        // Foreground provider detection is strictly for quota context. Agent activity is refreshed by
        // its own desktop-app and terminal-command scans, even when another app has the focus.
        private static void OnActiveProviderChanged(ProviderId? _)
            => _dispatcher?.TryEnqueue(SyncWidgetState);

        /// <summary>
        /// Fired from the WinEvent hook the instant the foreground window changes. Relays to the
        /// coordinator so it can re-detect whether a provider is in front without waiting for the
        /// next 500 ms tick — this is what makes "switch away" hide the widget right away.
        /// </summary>
        private static void OnForegroundChanged(IntPtr _)
            => UsageCoordinator.Instance.NotifyForegroundChanged();

        private static void OnProviderWindowObserved(ProviderId provider, IntPtr hwnd)
        {
            string displayKey = TaskbarWindowTarget.GetDisplayKeyForWindow(hwnd, DisplayTargets);
            if (displayKey.Length == 0)
                return;

            _dispatcher?.TryEnqueue(() => RecordAdaptiveProviderDisplay(provider, displayKey, hwnd));
        }

        private static void OnWindowMoveSizeEnded(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || User32.GetForegroundWindow() != hwnd)
                return;
            if (AdaptiveDisplayProviders.GetProviderForWindow(hwnd) is not { } provider)
                return;

            string displayKey = TaskbarWindowTarget.GetDisplayKeyForWindow(hwnd, DisplayTargets);
            if (displayKey.Length != 0)
                RecordAdaptiveProviderDisplay(provider, displayKey, hwnd);
        }

        private static void RecordAdaptiveProviderDisplay(ProviderId provider, string displayKey, IntPtr hwnd)
        {
            bool activeChanged = AdaptiveDisplayProviders.Observe(provider, displayKey, hwnd);
            bool destinationChanged = WidgetSettingsService.SetAdaptiveProviderDisplay(provider, displayKey);
            if (!activeChanged && !destinationChanged)
                return;

            if (destinationChanged)
                Log.Information($"Adaptive placement: provider={provider}, display={displayKey}");
            if (!IsFloatingSurface
                && WidgetSettingsService.CurrentTaskbarPlacement == TaskbarPlacementMode.Adaptive)
            {
                SyncWidgetState();
            }
        }

        private static void OnActiveToolPresenceChanged(bool isPresent)
            => _dispatcher?.TryEnqueue(() => ApplyActiveToolPresenceChanged(isPresent));

        // Focus-follows-provider flip (opt-in setting): the tile set changes even though presence and the
        // active provider did not, so the widget has to be re-synced from the recomputed set.
        private static void OnProviderForegroundChanged(bool _)
            => _dispatcher?.TryEnqueue(SyncWidgetState);

        private static void ApplyActiveToolPresenceChanged(bool isPresent)
        {
            // Pinned tiles stay on the surface even when no AI tool is in the foreground; only the active
            // tile follows presence. SyncWidgetState recomputes the whole set and hydrates it.
            SyncWidgetState();
        }

        private static void OnActivityChanged(AgentActivitySnapshot _)
            => _dispatcher?.TryEnqueue(SyncWidgetState);

        private static void OnWidgetSettingsChanged(object? sender, EventArgs e)
        {
            _dispatcher?.TryEnqueue(() =>
            {
                bool clickThrough = WidgetSettingsService.FloatingClickThrough;
                _trayQueueController?.DispatcherQueue.TryEnqueue(() =>
                {
                    if (_clickThroughMenuItem is not null)
                        _clickThroughMenuItem.Checked = clickThrough;
                });
                ConfigureActivityTimer();
                // A policy change must clear activity held by a pending empty-scan grace period.
                if (WidgetSettingsService.CurrentSurface != _activeSurface)
                    ApplySurfaceFromSettings(allowEmptyActivityGrace: false);
                else
                    SyncWidgetState(allowEmptyActivityGrace: false);
            });
        }

        /// <summary>
        /// Tears down timers, watchers, tray UI, and widget/floating surfaces during application quit. Resets
        /// widget snapshot scratch buffers so a late timer tick cannot observe stale depth after shutdown.
        /// </summary>
        private static void OnQuitting()
        {
            UsageCoordinator.Instance.StateChanged -= OnStateChanged;
            UsageCoordinator.Instance.ActiveProviderChanged -= OnActiveProviderChanged;
            UsageCoordinator.Instance.ActiveToolPresenceChanged -= OnActiveToolPresenceChanged;
            UsageCoordinator.Instance.ProviderWindowObserved -= OnProviderWindowObserved;
            AgentActivityService.Instance.Changed -= OnActivityChanged;
            UsageCoordinator.Instance.ProviderForegroundChanged -= OnProviderForegroundChanged;
            UsageCoordinator.Instance.IsOwnUiEngaged = null;
            WidgetSettingsService.Changed -= OnWidgetSettingsChanged;
            ProviderDisplayOrderService.Changed -= OnWidgetSettingsChanged;
            LocalizationService.LanguageChanged -= OnLanguageChanged;
            _initialized = false;
            Interlocked.Exchange(ref _uiWatchdogStopping, 1);
            _uiWatchdogTimer?.Dispose();
            _uiWatchdogTimer = null;
            _widgetHealthTimer?.Stop();
            _widgetHealthTimer = null;
            _widgetSnapshotDepth = 0;
            _widgetBuffer.Clear();
            _widgetBufferNested.Clear();
            _topologyRecoveryTimer?.Stop();
            _topologyRecoveryTimer = null;
            _topologyRecoveryPending = false;
            _topologyForceReset = false;
            _topologyRecoveryAttempts = 0;
            _topologyRecoveryReason = string.Empty;
            TopologyStability.Reset();
            MissingTaskbarObservations.Clear();
            AdaptiveDisplayProviders.Clear();
            _activityTimer?.Stop();
            _activityTimer = null;
            _activityCts?.Cancel();
            _activityCts?.Dispose();
            _activityCts = null;
            if (_foregroundWatcher is { } watcher)
            {
                watcher.ForegroundChanged -= OnForegroundChanged;
                watcher.WindowMoveSizeEnded -= OnWindowMoveSizeEnded;
                watcher.Dispose();
                _foregroundWatcher = null;
            }
            if (_sessionTopologyWatcher is { } topologyWatcher)
            {
                topologyWatcher.Changed -= OnTopologyChanged;
                topologyWatcher.Dispose();
                _sessionTopologyWatcher = null;
            }
            StopTrayIcon();
            CloseFlyout();
            DisposeFloatingWindow();
            DisposeAllTaskbarWidgets();
            _showMainWindow = null;
        }
    }
}

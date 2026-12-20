using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using TaskbarQuota.Localization;
using TaskbarQuota.Usage;
using TaskbarQuota.Services;
using TaskbarQuota.Taskbar;
using TaskbarQuota.ViewModels;
using Windows.System;

namespace TaskbarQuota.Views
{
    public sealed partial class DashboardPage : Page
    {
        private readonly bool _ownsViewModel;
        private static bool _suppressWidgetEvents;
        private bool _useCompactLayout;
        private bool _heightReportQueued;
        private Storyboard? _selectionStoryboard;
        private TranslateTransform? _dashboardTranslate;
        private ProviderId? _lastAnimatedProvider;
        private string _pinHereDisplayKey = string.Empty;
        private bool _eventsAttached;

        public DashboardViewModel ViewModel { get; }
        public static DashboardViewModel? SharedViewModel { get; set; }

        /// <summary>The content panel; used by the main window scroll area.</summary>
        public FrameworkElement ContentPanel => DashboardContent;

        public static void SetSuppressWidgetEvents(bool suppress)
            => _suppressWidgetEvents = suppress;

        /// <summary>
        /// Gives the compact taskbar flyout a contextual pin target. The main dashboard leaves this empty,
        /// so its pin action preserves the provider's configured destination.
        /// </summary>
        public void SetPinHereDisplay(string? displayKey)
        {
            _pinHereDisplayKey = displayKey?.Trim() ?? string.Empty;
            UpdatePinPresentation(ViewModel.SelectedCard);
        }

        public DashboardPage()
        {
            ViewModel = SharedViewModel ?? new DashboardViewModel(DispatcherQueue);
            _ownsViewModel = SharedViewModel is null;
            InitializeComponent();
            _dashboardTranslate = new TranslateTransform();
            DashboardContent.RenderTransform = _dashboardTranslate;
            AttachEvents();
            Loaded += (_, _) =>
            {
                AttachEvents();
                _lastAnimatedProvider = ViewModel.SelectedCard?.ProviderId;
                ApplyLayoutState();
                UpdatePinPresentation(ViewModel.SelectedCard);
                QueueMeasuredHeightReport();
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => _ = ViewModel.LoadAsync());
            };
            Unloaded += (_, _) =>
            {
                DetachEvents();
                if (_ownsViewModel)
                    ViewModel.Dispose();
            };
        }

        private void AttachEvents()
        {
            if (_eventsAttached)
                return;

            _eventsAttached = true;
            ViewModel.ScrollToTopRequested += OnScrollToTopRequested;
            ViewModel.SelectedCardChanged += OnSelectedCardChanged;
            ViewModel.DetailContentWidthChanged += OnDetailContentWidthChanged;
            DashboardContent.SizeChanged += DashboardContent_SizeChanged;
            WidgetSettingsService.Changed += OnWidgetSettingsChanged;
            LocalizationService.LanguageChanged += OnWidgetSettingsChanged;
        }

        private void DetachEvents()
        {
            if (!_eventsAttached)
                return;

            _eventsAttached = false;
            _selectionStoryboard?.Stop();
            ViewModel.ScrollToTopRequested -= OnScrollToTopRequested;
            ViewModel.SelectedCardChanged -= OnSelectedCardChanged;
            ViewModel.DetailContentWidthChanged -= OnDetailContentWidthChanged;
            DashboardContent.SizeChanged -= DashboardContent_SizeChanged;
            WidgetSettingsService.Changed -= OnWidgetSettingsChanged;
            LocalizationService.LanguageChanged -= OnWidgetSettingsChanged;
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            AttachEvents();
            if (e.Parameter is bool compact)
            {
                _useCompactLayout = compact;
                ApplyLayoutState();
            }
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            DetachEvents();
            base.OnNavigatedFrom(e);
        }

        private void OnDetailContentWidthChanged(double width)
        {
            ApplyLayoutState();
            QueueMeasuredHeightReport();
        }

        private void ApplyLayoutState()
        {
            if (_useCompactLayout)
            {
                DashboardContent.HorizontalAlignment = HorizontalAlignment.Left;
                DashboardContent.Width = ViewModel.DetailContentWidth;
                MainScrollViewer.HorizontalContentAlignment = HorizontalAlignment.Left;
            }
            else
            {
                DashboardContent.ClearValue(FrameworkElement.WidthProperty);
                DashboardContent.HorizontalAlignment = HorizontalAlignment.Stretch;
                MainScrollViewer.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            }
        }

        private void DashboardContent_SizeChanged(object sender, SizeChangedEventArgs e)
            => QueueMeasuredHeightReport();

        private void OnWidgetSettingsChanged(object? sender, EventArgs e)
            => DispatcherQueue.TryEnqueue(() =>
            {
                if (IsLoaded)
                    UpdatePinPresentation(ViewModel.SelectedCard);
            });

        private void OnSelectedCardChanged(ProviderCardViewModel? card)
        {
            QueueMeasuredHeightReport();
            UpdatePinPresentation(card);
            if (card is null)
                return;

            if (_lastAnimatedProvider == card.ProviderId)
                return;

            bool shouldAnimate = _lastAnimatedProvider is not null;
            _lastAnimatedProvider = card.ProviderId;
            if (shouldAnimate)
                AnimateProviderSelection();
        }

        private void AnimateProviderSelection()
        {
            if (_dashboardTranslate is null)
                return;

            _selectionStoryboard?.Stop();
            DashboardContent.Opacity = 0.86;
            _dashboardTranslate.Y = 8;

            _selectionStoryboard = new Storyboard();
            _selectionStoryboard.Children.Add(CreateDoubleAnimation(DashboardContent, "Opacity", 1, 180));
            _selectionStoryboard.Children.Add(CreateDoubleAnimation(_dashboardTranslate, "Y", 0, 220));
            _selectionStoryboard.Begin();
        }

        private static DoubleAnimation CreateDoubleAnimation(
            DependencyObject target,
            string property,
            double to,
            int milliseconds)
        {
            var animation = new DoubleAnimation
            {
                To = to,
                Duration = TimeSpan.FromMilliseconds(milliseconds),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                EnableDependentAnimation = true,
            };
            Storyboard.SetTarget(animation, target);
            Storyboard.SetTargetProperty(animation, property);
            return animation;
        }

        private void QueueMeasuredHeightReport()
        {
            if (!_useCompactLayout || _heightReportQueued)
                return;

            _heightReportQueued = true;
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                _heightReportQueued = false;
                if (_useCompactLayout && DashboardContent.ActualHeight > 0)
                    ViewModel.ReportMeasuredDetailHeight(DashboardContent.ActualHeight);
            });
        }

        private void OnScrollToTopRequested()
        {
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                MainScrollViewer.ChangeView(null, 0, null);
            });
        }

        private void FixCredentials_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not HyperlinkButton button || button.Tag is not ProviderId id)
                return;

            var vm = CreateCredentialVm(id);
            var flyout = new Flyout { Placement = FlyoutPlacementMode.Bottom };

            var stack = new StackPanel { Spacing = 12, MaxWidth = 380 };
            TextBlock Caption(string text) => new()
            {
                Text = text,
                Opacity = 0.6,
                TextWrapping = TextWrapping.Wrap,
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            };

            if (vm.IsApiKey)
            {
                var pwd = new PasswordBox { Password = vm.ApiKey, MinWidth = 280, PlaceholderText = Loc.Get("Card_ApiKeyPlaceholder") };
                pwd.PasswordChanged += (_, _) => vm.ApiKey = pwd.Password;

                stack.Children.Add(new TextBlock { Text = Loc.Get("Card_ApiKey"), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
                stack.Children.Add(Caption(vm.ApiKeyHeader));
                stack.Children.Add(pwd);
            }
            else
            {
                bool isOpenCode = vm.Id is ProviderId.OpenCode or ProviderId.OpenCodeGo;
                var tb = new TextBox
                {
                    Text = vm.CookieHeader,
                    MinWidth = 280,
                    PlaceholderText = isOpenCode ? Loc.Get("Card_CookiePlaceholderOpenCode") : "name1=value1; name2=value2",
                    AcceptsReturn = isOpenCode,
                    TextWrapping = isOpenCode ? TextWrapping.Wrap : TextWrapping.NoWrap,
                    MaxHeight = isOpenCode ? 120 : double.PositiveInfinity,
                };
                tb.TextChanged += (_, _) => vm.CookieHeader = tb.Text;

                stack.Children.Add(new TextBlock { Text = Loc.Get("Card_CookieHeader"), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
                stack.Children.Add(Caption(Loc.Get("Card_CookieLeaveBlank")));
                stack.Children.Add(tb);

                if (isOpenCode)
                {
                    stack.Children.Add(new TextBlock
                    {
                        Text = "Chromium 127+ manual setup",
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    });
                    stack.Children.Add(Caption("Chrome, Edge, and Brave 127+ protect cookies with App-Bound Encryption, so TaskbarQuota may not be able to read them automatically."));
                    stack.Children.Add(Caption("1. Open opencode.ai in the browser where you are signed in. Press F12, choose Network, and reload the page."));
                    stack.Children.Add(Caption("2. Click an opencode.ai request, right-click it, then choose Copy → Copy as cURL."));
                    stack.Children.Add(Caption("3. Paste either the full copied cURL command or only the text after Cookie:. TaskbarQuota extracts the cookie automatically; it should include auth=... or __Host-auth=...."));

                    var workspace = new TextBox
                    {
                        Text = vm.WorkspaceId,
                        MinWidth = 280,
                        PlaceholderText = "wrk_... or workspace URL",
                        AcceptsReturn = false,
                    };
                    workspace.TextChanged += (_, _) => vm.WorkspaceId = workspace.Text;
                    stack.Children.Add(new TextBlock { Text = "Workspace ID (optional; usually auto-detected)", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
                    stack.Children.Add(Caption("Only fill this when detection fails or you have multiple workspaces. Copy the wrk_... part from the OpenCode workspace URL; a full workspace URL also works."));
                    stack.Children.Add(workspace);

                    stack.Children.Add(Caption(Loc.Get("Card_CookiePrivate")));
                }
            }

            var saveBtn = new Button { Content = Loc.Get("Card_SaveAndRefresh"), Style = (Style)Application.Current.Resources["AccentButtonStyle"], Margin = new Thickness(0, 4, 0, 0) };
            saveBtn.Click += (_, _) =>
            {
                vm.SaveCommand.Execute(null);
                flyout.Hide();
                ViewModel.RefreshCommand.Execute(null);
            };
            stack.Children.Add(saveBtn);

            var maxFlyoutHeight = Math.Min(600, Math.Max(120, (button.XamlRoot?.Size.Height ?? 800) - 40));
            flyout.Content = new ScrollViewer
            {
                Content = stack,
                MaxHeight = maxFlyoutHeight,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            };
            flyout.ShowAt(button);
        }

        private async void ConnectOAuth_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button button || button.Tag is not ProviderId id)
                return;

            await ConnectProviderAsync(button, id);
        }

        private async Task ConnectProviderAsync(Button button, ProviderId id)
        {
            button.IsEnabled = false;
            var original = button.Content;
            button.Content = Loc.Get("Card_WaitingForBrowser");
            try
            {
                if (id == ProviderId.Claude)
                    await LoginWithClaudeAsync(button);
                ViewModel.EnableAvailableProvider(id);
                ViewModel.RefreshCommand.Execute(null);
            }
            catch (System.Exception ex)
            {
                TaskbarQuota.Diagnostics.Log.Debug($"[oauth] login failed for {id}: {ex.Message}");
            }
            finally
            {
                button.Content = original;
                button.IsEnabled = true;
            }
        }

        private async Task LoginWithClaudeAsync(Button button)
        {
            var request = TaskbarQuota.Services.ClaudeOAuth.CreateLoginRequest();
            TaskbarQuota.Services.ClaudeOAuth.OpenLoginPage(request);

            button.Content = Loc.Get("Card_PasteCode");
            var code = await PromptForClaudeCodeAsync(button);
            if (string.IsNullOrWhiteSpace(code))
                throw new OperationCanceledException("Claude login cancelled.");

            button.Content = Loc.Get("Card_Connecting");
            await TaskbarQuota.Services.ClaudeOAuth.CompleteLoginAsync(request, code);
        }

        private async Task<string?> PromptForClaudeCodeAsync(FrameworkElement owner)
        {
            var input = new TextBox
            {
                AcceptsReturn = false,
                MinWidth = 360,
                PlaceholderText = Loc.Get("Card_ClaudeDialogPlaceholder"),
            };

            var panel = new StackPanel { Spacing = 10 };
            panel.Children.Add(new TextBlock
            {
                Text = Loc.Get("Card_ClaudeDialogPrompt"),
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 420,
            });
            panel.Children.Add(input);

            var dialog = new ContentDialog
            {
                Title = Loc.Get("Card_ClaudeDialogTitle"),
                Content = panel,
                PrimaryButtonText = Loc.Get("Common_Connect"),
                CloseButtonText = Loc.Get("Common_Cancel"),
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = owner.XamlRoot,
            };

            var result = await dialog.ShowAsync();
            return result == ContentDialogResult.Primary ? input.Text : null;
        }

        private async void OnboardingConnect_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button button || button.Tag is not string)
                return;

            await ConnectProviderAsync(button, ProviderId.Claude);
        }

        private void OnboardingOpenSettings_Click(object sender, RoutedEventArgs e)
        {
            Frame?.Navigate(typeof(SettingsPage), null, new EntranceNavigationTransitionInfo());
        }

        private void DismissOnboarding_Click(object sender, RoutedEventArgs e)
            => ViewModel.DismissOnboarding();

        private static ProviderCredentialViewModel CreateCredentialVm(ProviderId id) => id switch
        {
            ProviderId.Copilot => new ProviderCredentialViewModel(id, "GitHub Copilot",
                "Paste a GitHub token if `gh auth login` is not available.",
                CredentialKind.ApiKey, "GITHUB_TOKEN / GH_TOKEN"),
            ProviderId.Cursor => new ProviderCredentialViewModel(id, "Grok Build",
                "Paste a cursor.com Cookie header to override browser detection.",
                CredentialKind.Cookie),
            ProviderId.OpenCode => new ProviderCredentialViewModel(id, "OpenCode",
                "Paste an opencode.ai Cookie header and optionally enter a Workspace ID (wrk_...).",
                CredentialKind.Cookie),
            ProviderId.OpenCodeGo => new ProviderCredentialViewModel(id, "OpenCode Go",
                "Paste your OpenCode Go API key (OPENCODE_API_KEY). It is read automatically from the opencode CLI auth store when you are signed in.",
                CredentialKind.ApiKey, "OPENCODE_API_KEY"),
            ProviderId.Kimi => new ProviderCredentialViewModel(id, "Kimi Code",
                "Paste your Kimi Code API key (KIMI_CODE_API_KEY) to fetch Coding Plan usage without CLI login.",
                CredentialKind.ApiKey, "KIMI_CODE_API_KEY"),
            _ => throw new System.ArgumentException($"No credential fix for {id}", nameof(id)),
        };

        private void OpenHelp_Click(object sender, RoutedEventArgs e)
            => _ = Launcher.LaunchUriAsync(new Uri("https://github.com/robinebers/openusage"));

        private void OpenUsageDashboard_Click(object sender, RoutedEventArgs e)
        {
            if (EndpointUrlValidator.TryCreateSafeExternalUri(ViewModel.SelectedCard?.UsageDashboardUrl, out var uri))
                _ = Launcher.LaunchUriAsync(uri);
        }

        private async void ShareProvider_Click(object sender, RoutedEventArgs e)
        {
            // Hide the interactive chrome so the copied image reads as a clean provider share card.
            var hidden = new List<FrameworkElement>();
            if (HeaderActionsPanel.Visibility == Visibility.Visible)
            {
                HeaderActionsPanel.Visibility = Visibility.Collapsed;
                hidden.Add(HeaderActionsPanel);
            }
            if (ActionsPanel.Visibility == Visibility.Visible)
            {
                ActionsPanel.Visibility = Visibility.Collapsed;
                hidden.Add(ActionsPanel);
            }
            // Drop the transient status row ("Loading..." / "Detected via ...") so the image
            // ends with the usage history card.
            if (StatusRow.Visibility == Visibility.Visible)
            {
                StatusRow.Visibility = Visibility.Collapsed;
                hidden.Add(StatusRow);
            }

            bool copied = false;
            try
            {
                ShareBrandFooter.Visibility = Visibility.Visible;
                DashboardContent.UpdateLayout();
                copied = await ShareCardHelper.CopyElementToClipboardAsync(DashboardContent);
            }
            finally
            {
                ShareBrandFooter.Visibility = Visibility.Collapsed;
                foreach (var element in hidden)
                    element.Visibility = Visibility.Visible;
                DashboardContent.UpdateLayout();
            }

            if (copied)
                GitHubStarService.RecordShareCardCopied();

            ShareCardHelper.ShowTransientTip(
                ProviderShareTip,
                copied ? Loc.Get("Common_ImageCopied") : Loc.Get("Common_ImageCopyFailed"),
                ShareProviderButton);
        }

        private void WidgetRowVisibility_Click(object sender, RoutedEventArgs e)
        {
            if (_suppressWidgetEvents)
                return;
            if (sender is not ToggleButton toggle || toggle.Tag is not IWidgetRowToggle row)
                return;

            var desired = toggle.IsChecked == true;
            if (WidgetSettingsService.IsRowVisible(row.ProviderId, row.WidgetRowId) == desired)
                return;

            WidgetSettingsService.SetRowVisible(row.ProviderId, row.WidgetRowId, desired);
        }

        private void ProviderWidgetToggle_Click(object sender, RoutedEventArgs e)
        {
            if (_suppressWidgetEvents)
                return;
            if (sender is not ToggleButton toggle || toggle.Tag is not ProviderCardViewModel card)
                return;

            ProviderDiscoveryService.SetWidgetVisibilityPreference(card.ProviderId, toggle.IsChecked == true);
            card.IsProviderWidgetVisible = WidgetSettingsService.IsProviderVisible(card.ProviderId);
            // Hiding a provider from the widget also drops its pin, so keep the pin button in step.
            card.IsProviderPinned = WidgetSettingsService.IsProviderPinned(card.ProviderId);
            ProviderPinToggle.IsChecked = card.IsProviderPinned;
            ProviderPinToggle.IsEnabled = card.IsProviderPinToggleEnabled;
            UpdatePinPresentation(card);
        }

        private void ProviderPinToggle_Click(object sender, RoutedEventArgs e)
        {
            if (_suppressWidgetEvents)
                return;
            if (sender is not ToggleButton toggle || toggle.Tag is not ProviderCardViewModel card)
                return;

            bool wantPinned = toggle.IsChecked == true;
            bool pinHere = _pinHereDisplayKey.Length > 0
                && WidgetSettingsService.CurrentSurface == WidgetSurfaceMode.Taskbar
                && WidgetSettingsService.CurrentTaskbarPlacement == TaskbarPlacementMode.Adaptive;
            string? prospectiveDisplay = pinHere
                ? _pinHereDisplayKey
                : WidgetSettingsService.GetPinnedProviderDisplay(card.ProviderId);
            if (wantPinned && !Services.PinBudgetService.CanPin(card.ProviderId, prospectiveDisplay, out var reason))
            {
                // Over budget: refuse rather than silently unpinning something the user still wants, and
                // show why plus what to change — a toggle that springs back with no explanation reads as
                // a broken button.
                toggle.IsChecked = false;
                PinBlockedTip.Target = toggle;
                PinBlockedTip.Subtitle = reason;
                PinBlockedTip.IsOpen = true;
                return;
            }

            PinBlockedTip.IsOpen = false;

            if (wantPinned)
                ProviderDiscoveryService.SetWidgetVisibilityPreference(card.ProviderId, true);

            if (wantPinned && pinHere)
            {
                WidgetSettingsService.SetPinnedProviderDisplay(card.ProviderId, _pinHereDisplayKey);
            }
            WidgetSettingsService.SetProviderPinned(card.ProviderId, wantPinned);
            card.IsProviderPinned = WidgetSettingsService.IsProviderPinned(card.ProviderId);
            card.IsProviderWidgetVisible = WidgetSettingsService.IsProviderVisible(card.ProviderId);
            UpdatePinPresentation(card);
        }

        private void UpdatePinPresentation(ProviderCardViewModel? card)
        {
            if (card is null || ProviderPinText is null || ProviderPinToggle is null)
                return;

            bool canPinHere = !card.IsProviderPinned
                && _pinHereDisplayKey.Length > 0
                && WidgetSettingsService.CurrentSurface == WidgetSurfaceMode.Taskbar
                && WidgetSettingsService.CurrentTaskbarPlacement == TaskbarPlacementMode.Adaptive;
            ProviderPinText.Text = canPinHere ? Loc.Get("Dashboard_PinHere") : card.ProviderPinToggleText;

            TaskbarWindowTarget.TryFindAll(out var pinDisplays);
            string? fixedDisplay = WidgetSettingsService.GetPinnedProviderDisplay(card.ProviderId);
            string tooltip = card.IsProviderPinned && fixedDisplay is not null
                ? Loc.Format("Dashboard_PinnedToDisplay", TaskbarWindowTarget.GetDisplayLabel(fixedDisplay, pinDisplays))
                : canPinHere
                    ? Loc.Format("Dashboard_PinProviderToDisplay", card.DisplayName, TaskbarWindowTarget.GetDisplayLabel(_pinHereDisplayKey, pinDisplays))
                    : Loc.Get("Dashboard_PinTooltipDefault");
            ToolTipService.SetToolTip(ProviderPinToggle, tooltip);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ProviderPinToggle, tooltip);
        }

        private void OpenSetupUrl_Click(object sender, RoutedEventArgs e)
        {
            ProviderId? providerId = sender switch
            {
                HyperlinkButton { Tag: ProviderId id } => id,
                Button { Tag: ProviderId id } => id,
                _ => null,
            };

            if (providerId is not { } resolvedId)
                return;

            var url = ProviderSetupInfo.SetupUrl(resolvedId);
            if (EndpointUrlValidator.TryCreateSafeExternalUri(url, out var uri))
                _ = Launcher.LaunchUriAsync(uri);
        }
    }
}

using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using TaskbarQuota.Browser;
using TaskbarQuota.Diagnostics;
using TaskbarQuota.Helpers;
using TaskbarQuota.Services;
using TaskbarQuota.Taskbar;
using TaskbarQuota.Usage;
using TaskbarQuota.ViewModels;

namespace TaskbarQuota.Views
{
    public sealed partial class SettingsPage : Page
    {
        public SettingsViewModel ViewModel { get; } = new();
        private bool _isInitializing;
        private bool _updatingStartupToggle;
        // Suppresses the Toggled handlers while a row's toggles are synced programmatically.
        private bool _suppressProviderToggleEvents;
        private bool _suppressGeminiConfigEvents;
        private bool _suppressProviderMuteEvents;
        private bool _suppressTaskbarPlacementEvents;
        private bool _suppressSurfaceEvents;
        private Slider? _floatingOpacitySlider;
        private Slider? _floatingWindowOpacitySlider;
        // Per-provider controls, so changing one updates only its own row instead of rebuilding the list.
        private readonly Dictionary<ProviderId, ProviderToggleRow> _providerRows = new();
        private readonly Dictionary<ProviderId, CheckBox> _providerMuteControls = new();
        private readonly List<PinOption> _pinOptions = new();
        private IReadOnlyList<DisplayIdentity> _pinDisplayIdentities = [];

        private sealed record TaskbarPlacementOption(
            string Label,
            TaskbarPlacementMode Mode,
            string DisplayKey = "");

        private sealed record PinOption(
            string Label,
            bool IsPinned,
            string DisplayKey = "",
            bool MatchesAnyDestination = false);

        private sealed class ProviderToggleRow
        {
            public TextBlock? Status;
            public ToggleSwitch? Dashboard;
            public ToggleSwitch? Widget;
            public ComboBox? Pin;
        }

        public SettingsPage()
        {
            _isInitializing = true;
            InitializeComponent();
            InitializeProviderOrder();
            BuildFloatingOpacitySlider();
            BuildFloatingWindowOpacitySlider();
            ThemeCombo.SelectedIndex = ThemeService.Current switch
            {
                ElementTheme.Light => 1,
                ElementTheme.Dark => 2,
                _ => 0,
            };
            WidgetSurfaceCombo.SelectedIndex = WidgetSettingsService.CurrentSurface == WidgetSurfaceMode.Floating ? 1 : 0;
            BuildTaskbarPlacementOptions();
            BuildPinOptions();
            int opacityPercent = (int)System.Math.Round(WidgetSettingsService.FloatingOpacity * 100);
            if (_floatingOpacitySlider is { } slider)
                slider.Value = opacityPercent;
            FloatingOpacityLabel.Text = $"{opacityPercent}%";
            FloatingWindowOpacityLabel.Text = $"{(int)System.Math.Round(WidgetSettingsService.FloatingWindowOpacity * 100)}%";
            FloatingClickThroughToggle.IsOn = WidgetSettingsService.FloatingClickThrough;
            SetFloatingCardsEnabled(WidgetSettingsService.CurrentSurface == WidgetSurfaceMode.Floating);
            TaskbarPlacementCard.IsEnabled = WidgetSettingsService.CurrentSurface == WidgetSurfaceMode.Taskbar;
            // The tray menu can toggle click-through while this page is open.
            Loaded += (_, _) => WidgetSettingsService.Changed += OnWidgetSettingsChanged;
            Unloaded += (_, _) => WidgetSettingsService.Changed -= OnWidgetSettingsChanged;
            WidgetModeCombo.SelectedIndex = WidgetSettingsService.Current switch
            {
                WidgetDisplayMode.PercentagesOnly => 1,
                WidgetDisplayMode.BarsAndPercentages => 2,
                _ => 0,
            };
            PercentageModeCombo.SelectedIndex = WidgetSettingsService.CurrentPercentageMode == PercentageDisplayMode.Remaining ? 1 : 0;
            UsageBarColorModeCombo.SelectedIndex = WidgetSettingsService.CurrentUsageBarColorMode == UsageBarColorMode.QuotaLevel ? 0 : 1;
            StartupToggle.IsEnabled = false;
            ApplyQuotaAlertSettingsToControls();
            AutoHideUnavailableToggle.IsOn = WidgetSettingsService.AutoHideUnavailable;
            HideWhenUnfocusedToggle.IsOn = WidgetSettingsService.HideWhenProviderUnfocused;
            ColoredIconsToggle.IsOn = !WidgetSettingsService.MonochromeProviderIcons;
            ViewModel.ReloadProviders();
            RebuildProviderSettings();
            RebuildMutedProviderSettings();
            RebuildIconColorSettings();
            RefreshProviderOrder();
            VersionLabel.Text = $"Version {AppVersion.GetDisplayLabel()}";
            if (GitHubStarService.IsMarkedStarred())
                ShowStarred();
            Loaded += async (_, _) =>
            {
                GitHubStarService.Changed -= OnStarStateChanged;
                GitHubStarService.Changed += OnStarStateChanged;
                _ = RefreshStarStateAsync();
                ProviderDiscoveryService.Changed -= OnProviderDiscoveryChanged;
                ProviderDiscoveryService.Changed += OnProviderDiscoveryChanged;
                await RefreshStartupToggleAsync();
                Log.Information(
                    $"Settings page loaded (surface={WidgetSettingsService.CurrentSurface}, layout={WidgetSettingsService.Current})");
                ViewModel.ReloadProviders();
                BuildTaskbarPlacementOptions();
                BuildPinOptions();
                RebuildProviderSettings();
                RebuildMutedProviderSettings();
                RebuildIconColorSettings();
                RefreshProviderOrder();
            };
            Unloaded += (_, _) => ProviderDiscoveryService.Changed -= OnProviderDiscoveryChanged;
            Unloaded += (_, _) => GitHubStarService.Changed -= OnStarStateChanged;
            _isInitializing = false;
        }

        private void OnProviderDiscoveryChanged(ProviderId id)
            => DispatcherQueue.TryEnqueue(() =>
            {
                string status = ViewModel.RefreshProviderStatus(id);
                if (_providerRows.TryGetValue(id, out var row) && row.Status is { } text)
                    text.Text = status;
            });

        private void RebuildProviderSettings()
        {
            ProviderSettingsPanel.Children.Clear();
            _providerRows.Clear();
            foreach (var item in ViewModel.Providers)
            {
                var card = new CommunityToolkit.WinUI.Controls.SettingsCard
                {
                    Margin = new Thickness(0, 0, 0, 4),
                };

                var header = new StackPanel { Spacing = 2 };
                header.Children.Add(new TextBlock
                {
                    Text = item.DisplayName,
                    Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
                });
                var statusText = new TextBlock
                {
                    Text = item.StatusText,
                    Opacity = 0.65,
                    Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                };
                header.Children.Add(statusText);
                card.Header = header;

                var toggles = new ProviderToggleRow { Status = statusText };
                _providerRows[item.Id] = toggles;

                var content = new StackPanel { Spacing = 8, MinWidth = 180 };
                content.Children.Add(CreateProviderToggleRow("Dashboard", item, ProviderToggleKind.Dashboard, toggles));
                content.Children.Add(CreateProviderToggleRow("Widget", item, ProviderToggleKind.Widget, toggles));
                content.Children.Add(CreateProviderPinRow(item, toggles));
                card.Content = content;

                ProviderSettingsPanel.Children.Add(card);

                if (item.Id == ProviderId.Gemini)
                    ProviderSettingsPanel.Children.Add(BuildGeminiSessionExpander(item));
            }
        }

        private CommunityToolkit.WinUI.Controls.SettingsExpander BuildGeminiSessionExpander(ProviderSettingItemViewModel item)
        {
            var expander = new CommunityToolkit.WinUI.Controls.SettingsExpander
            {
                Header = "Gemini Firefox session",
                Description = "Authorize reading gemini.google.com cookies in memory from a selected Firefox profile and Google login slot.",
                Margin = new Thickness(0, 0, 0, 8),
                IsExpanded = item.IsDashboardVisible || GeminiWebSettingsService.IsAuthorized,
            };

            var authToggle = new ToggleSwitch
            {
                IsOn = GeminiWebSettingsService.IsAuthorized,
                OnContent = "Authorized",
                OffContent = "Off",
            };
            AutomationProperties.SetName(authToggle, "Authorize Firefox session reuse for Gemini");
            expander.Content = authToggle;

            var profileCombo = new ComboBox
            {
                MinWidth = 240,
                MaxWidth = 360,
                PlaceholderText = "Select a Firefox profile",
            };
            AutomationProperties.SetName(profileCombo, "Gemini Firefox profile");

            var rescanButton = new Button { Content = "Rescan" };
            AutomationProperties.SetName(rescanButton, "Rescan Firefox profiles");

            void PopulateProfiles()
            {
                _suppressGeminiConfigEvents = true;
                try
                {
                    profileCombo.Items.Clear();
                    var savedId = GeminiWebSettingsService.ProfileId;
                    var profiles = CookieExtractor.EnumerateFirefoxProfileInfos();
                    int selectedIndex = -1;

                    foreach (var profile in profiles)
                    {
                        var label = profile.HasCookiesDb
                            ? profile.DisplayName
                            : $"{profile.DisplayName} (no cookies DB)";
                        profileCombo.Items.Add(new ComboBoxItem { Content = label, Tag = profile.Id });
                        if (!string.IsNullOrEmpty(savedId)
                            && (string.Equals(profile.Id, savedId, System.StringComparison.OrdinalIgnoreCase)
                                || string.Equals(profile.ProfilePath, savedId, System.StringComparison.OrdinalIgnoreCase)))
                        {
                            selectedIndex = profileCombo.Items.Count - 1;
                        }
                    }

                    if (selectedIndex < 0 && !string.IsNullOrEmpty(savedId))
                    {
                        profileCombo.Items.Add(new ComboBoxItem
                        {
                            Content = $"{savedId} (not found)",
                            Tag = savedId,
                        });
                        selectedIndex = profileCombo.Items.Count - 1;
                    }

                    if (profileCombo.Items.Count == 0)
                    {
                        profileCombo.PlaceholderText = "No Firefox profiles detected";
                    }
                    else
                    {
                        profileCombo.PlaceholderText = "Select a Firefox profile";
                    }

                    profileCombo.SelectedIndex = selectedIndex;
                }
                finally
                {
                    _suppressGeminiConfigEvents = false;
                }
            }

            PopulateProfiles();

            var profileRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            profileRow.Children.Add(profileCombo);
            profileRow.Children.Add(rescanButton);

            var profileCard = new CommunityToolkit.WinUI.Controls.SettingsCard
            {
                Header = "Firefox profile",
                Description = "Choose the Firefox profile signed in to gemini.google.com/usage.",
                Content = profileRow,
            };

            var accountCombo = new ComboBox { MinWidth = 220 };
            AutomationProperties.SetName(accountCombo, "Gemini Google account slot");
            for (int slot = GeminiWebSettingsService.MinAccountIndex; slot <= GeminiWebSettingsService.MaxAccountIndex; slot++)
            {
                accountCombo.Items.Add(new ComboBoxItem
                {
                    Content = GeminiWebSettingsService.AccountSlotDisplayName(slot),
                    Tag = slot,
                });
            }
            accountCombo.SelectedIndex = System.Math.Clamp(
                GeminiWebSettingsService.AccountIndex,
                GeminiWebSettingsService.MinAccountIndex,
                GeminiWebSettingsService.MaxAccountIndex);

            var accountCard = new CommunityToolkit.WinUI.Controls.SettingsCard
            {
                Header = "Google account slot",
                Description = "Maps to Firefox's Google web sign-in slot (/u/0 through /u/3), not a fixed user ID. TaskbarQuota never switches slots automatically.",
                Content = accountCombo,
            };

            var resetStatus = new TextBlock
            {
                Opacity = 0.7,
                VerticalAlignment = VerticalAlignment.Center,
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Visibility = Visibility.Collapsed,
            };
            var resetButton = new Button { Content = "Reset account state" };
            AutomationProperties.SetName(resetButton, "Reset Gemini account state and clear cached baseline");

            var resetRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            resetRow.Children.Add(resetStatus);
            resetRow.Children.Add(resetButton);

            var resetCard = new CommunityToolkit.WinUI.Controls.SettingsCard
            {
                Header = "Reconfirm account state",
                Description = "Clear cached Gemini snapshots and alert baselines after switching accounts inside Firefox. Cookies are never saved to disk.",
                Content = resetRow,
            };

            void SyncGeminiStatusAndRow()
            {
                string status = ViewModel.RefreshProviderStatus(ProviderId.Gemini);
                if (_providerRows.TryGetValue(ProviderId.Gemini, out var row) && row.Status is { } text)
                    text.Text = status;
                item.IsDashboardVisible = WidgetSettingsService.IsProviderDashboardVisible(ProviderId.Gemini);
                item.IsWidgetVisible = WidgetSettingsService.IsProviderVisible(ProviderId.Gemini);
                item.IsPinned = WidgetSettingsService.IsProviderPinned(ProviderId.Gemini);
                RefreshProviderRow(item);
            }

            void UpdateSaveFailureNotice()
            {
                if (GeminiWebSettingsService.LastSaveFailed)
                {
                    resetStatus.Text = "Failed to save settings to disk. Try again.";
                    resetStatus.Visibility = Visibility.Visible;
                }
                else
                {
                    resetStatus.Visibility = Visibility.Collapsed;
                }
            }

            authToggle.Toggled += (_, _) =>
            {
                if (_isInitializing || _suppressGeminiConfigEvents)
                    return;

                bool authorized = authToggle.IsOn;
                GeminiWebSettingsService.SetAuthorized(authorized);
                if (authorized
                    && GeminiWebSettingsService.IsConfiguredAndAuthorized
                    && !item.IsDashboardVisible
                    && !ProviderDiscoveryService.IsExplicitlyDisabled(ProviderId.Gemini))
                {
                    ViewModel.ApplyDashboardVisibility(item, true);
                }

                UpdateSaveFailureNotice();
                SyncGeminiStatusAndRow();
            };

            profileCombo.SelectionChanged += (_, _) =>
            {
                if (_isInitializing || _suppressGeminiConfigEvents)
                    return;
                if (profileCombo.SelectedItem is not ComboBoxItem { Tag: string selectedId })
                    return;

                GeminiWebSettingsService.SetProfileId(selectedId);
                if (GeminiWebSettingsService.IsConfiguredAndAuthorized
                    && !item.IsDashboardVisible
                    && !ProviderDiscoveryService.IsExplicitlyDisabled(ProviderId.Gemini))
                {
                    ViewModel.ApplyDashboardVisibility(item, true);
                }

                UpdateSaveFailureNotice();
                SyncGeminiStatusAndRow();
            };

            rescanButton.Click += (_, _) => PopulateProfiles();

            accountCombo.SelectionChanged += (_, _) =>
            {
                if (_isInitializing || _suppressGeminiConfigEvents)
                    return;
                if (accountCombo.SelectedItem is not ComboBoxItem { Tag: int slot })
                    return;

                GeminiWebSettingsService.SetAccountIndex(slot);
                UpdateSaveFailureNotice();
                SyncGeminiStatusAndRow();
            };

            resetButton.Click += (_, _) =>
            {
                GeminiWebSettingsService.ResetAccountState();
                resetStatus.Text = "State reset";
                resetStatus.Visibility = Visibility.Visible;
                SyncGeminiStatusAndRow();
            };

            expander.Items.Add(profileCard);
            expander.Items.Add(accountCard);
            expander.Items.Add(resetCard);
            return expander;
        }

        private void RebuildMutedProviderSettings()
        {
            MutedProvidersPanel.Children.Clear();
            _providerMuteControls.Clear();
            var settings = QuotaAlertSettingsService.Current;
            foreach (var item in ViewModel.Providers)
            {
                var checkBox = new CheckBox
                {
                    Content = item.DisplayName,
                    IsChecked = settings.IsProviderMuted(item.Id),
                    Tag = item,
                };
                AutomationProperties.SetName(checkBox, $"Mute notifications for {item.DisplayName}");
                checkBox.Checked += OnProviderMuteChanged;
                checkBox.Unchecked += OnProviderMuteChanged;
                _providerMuteControls[item.Id] = checkBox;
                MutedProvidersPanel.Children.Add(checkBox);
            }
        }

        private enum ProviderToggleKind { Dashboard, Widget }

        private FrameworkElement CreateProviderToggleRow(
            string label,
            ProviderSettingItemViewModel item,
            ProviderToggleKind kind,
            ProviderToggleRow toggles)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(new TextBlock
            {
                Text = label,
                Width = 72,
                VerticalAlignment = VerticalAlignment.Center,
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            });

            var toggle = new ToggleSwitch
            {
                IsOn = kind switch
                {
                    ProviderToggleKind.Dashboard => item.IsDashboardVisible,
                    _ => item.IsWidgetVisible,
                },
                Tag = item,
            };
            switch (kind)
            {
                case ProviderToggleKind.Dashboard: toggles.Dashboard = toggle; break;
                default: toggles.Widget = toggle; break;
            }
            toggle.Toggled += kind switch
            {
                ProviderToggleKind.Dashboard => OnProviderDashboardToggled,
                _ => OnProviderWidgetToggled,
            };
            row.Children.Add(toggle);
            return row;
        }

        private FrameworkElement CreateProviderPinRow(
            ProviderSettingItemViewModel item,
            ProviderToggleRow toggles)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(new TextBlock
            {
                Text = "Pin",
                Width = 72,
                VerticalAlignment = VerticalAlignment.Center,
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            });

            var combo = new ComboBox
            {
                MinWidth = 150,
                Tag = item,
                IsEnabled = item.IsWidgetVisible,
            };
            foreach (var option in _pinOptions)
            {
                combo.Items.Add(new ComboBoxItem { Content = option.Label, Tag = option });
                if (PinOptionMatches(item.Id, option))
                    combo.SelectedIndex = combo.Items.Count - 1;
            }
            if (combo.SelectedIndex < 0)
                combo.SelectedIndex = 0;

            combo.SelectionChanged += OnProviderPinChanged;
            toggles.Pin = combo;
            row.Children.Add(combo);
            return row;
        }

        // Syncs one provider's controls to its current state in place. Enabling/disabling a provider and
        // pinning both affect sibling controls, and a whole-list rebuild would flash the page.
        private void RefreshProviderRow(ProviderSettingItemViewModel item)
        {
            if (!_providerRows.TryGetValue(item.Id, out var row))
                return;

            _suppressProviderToggleEvents = true;
            try
            {
                if (row.Dashboard is { } dashboard) dashboard.IsOn = item.IsDashboardVisible;
                if (row.Widget is { } widget) widget.IsOn = item.IsWidgetVisible;
                if (row.Pin is { } pin)
                {
                    pin.IsEnabled = item.IsWidgetVisible;
                    for (int i = 0; i < pin.Items.Count; i++)
                    {
                        if (pin.Items[i] is ComboBoxItem { Tag: PinOption option }
                            && PinOptionMatches(item.Id, option))
                        {
                            pin.SelectedIndex = i;
                            break;
                        }
                    }
                }
            }
            finally
            {
                _suppressProviderToggleEvents = false;
            }
        }

        private void OnAutoHideUnavailableToggled(object sender, RoutedEventArgs e)
        {
            if (_isInitializing)
                return;

            WidgetSettingsService.ApplyAutoHideUnavailable(AutoHideUnavailableToggle.IsOn);
        }

        private void OnHideWhenUnfocusedToggled(object sender, RoutedEventArgs e)
        {
            if (_isInitializing)
                return;

            WidgetSettingsService.ApplyHideWhenProviderUnfocused(HideWhenUnfocusedToggle.IsOn);
        }

        private void OnColoredIconsToggled(object sender, RoutedEventArgs e)
        {
            IconColorsExpander.IsEnabled = ColoredIconsToggle.IsOn;
            if (_isInitializing)
                return;

            WidgetSettingsService.ApplyMonochromeProviderIcons(!ColoredIconsToggle.IsOn);
        }

        private void RebuildIconColorSettings()
        {
            IconColorsExpander.IsEnabled = ColoredIconsToggle.IsOn;
            IconColorsExpander.Items.Clear();
            foreach (var item in ViewModel.Providers)
                IconColorsExpander.Items.Add(BuildIconColorCard(item));
        }

        private static Windows.UI.Color ParseIconColor(string? hex)
        {
            if (hex is null || !WidgetSettingsService.TryNormalizeHexColor(hex, out var normalized))
                return Microsoft.UI.Colors.White;

            int rgb = int.Parse(normalized.Substring(1), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture);
            return Windows.UI.Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
        }

        private static string ToHex(Windows.UI.Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

        private CommunityToolkit.WinUI.Controls.SettingsCard BuildIconColorCard(ProviderSettingItemViewModel item)
        {
            // Providers with no configured color draw with the theme foreground (white on a dark taskbar).
            // The swatch mirrors that so it never misrepresents what the widget shows.
            Brush SwatchBrush() => WidgetSettingsService.GetConfiguredProviderIconColorHex(item.Id) is { } hex
                ? new SolidColorBrush(ParseIconColor(hex))
                : (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"];

            var swatch = new Border
            {
                Width = 20,
                Height = 20,
                CornerRadius = new CornerRadius(4),
                Background = SwatchBrush(),
                BorderBrush = (Brush)Application.Current.Resources["ControlStrokeColorDefaultBrush"],
                BorderThickness = new Thickness(1),
            };

            var picker = new ColorPicker
            {
                IsAlphaEnabled = false,
                IsHexInputVisible = true,
                IsMoreButtonVisible = true,
                Color = ParseIconColor(WidgetSettingsService.GetConfiguredProviderIconColorHex(item.Id)),
            };
            // Only a color the user actually picked is saved. Providers without a color start the picker
            // at white as a placeholder, and saving that would turn "theme foreground" into a fixed white.
            bool userChanged = false;
            bool settingColor = false;
            picker.ColorChanged += (_, args) =>
            {
                swatch.Background = new SolidColorBrush(args.NewColor);
                if (!settingColor)
                    userChanged = true;
            };

            var resetButton = new Button { Content = "Reset to default", HorizontalAlignment = HorizontalAlignment.Left };
            AutomationProperties.SetName(resetButton, $"Reset {item.DisplayName} icon color");

            var flyoutContent = new StackPanel { Spacing = 8 };
            flyoutContent.Children.Add(picker);
            flyoutContent.Children.Add(resetButton);
            var flyout = new Flyout { Content = flyoutContent };

            // Persist once on close rather than on every drag tick, which would rewrite the settings file
            // and re-render every widget continuously.
            flyout.Closed += (_, _) =>
            {
                if (userChanged)
                {
                    string hex = ToHex(picker.Color);
                    if (WidgetSettingsService.GetConfiguredProviderIconColorHex(item.Id) != hex)
                        WidgetSettingsService.SetProviderIconColor(item.Id, hex);
                }
                userChanged = false;
                swatch.Background = SwatchBrush();
            };
            resetButton.Click += (_, _) =>
            {
                WidgetSettingsService.ResetProviderIconColor(item.Id);
                settingColor = true;
                try
                {
                    picker.Color = ParseIconColor(WidgetSettingsService.GetConfiguredProviderIconColorHex(item.Id));
                }
                finally
                {
                    settingColor = false;
                }
                // Hide() raises Closed; the reset must not be overwritten by a save there.
                userChanged = false;
                swatch.Background = SwatchBrush();
                flyout.Hide();
            };

            var swatchButton = new Button { Content = swatch, Flyout = flyout, Padding = new Thickness(8, 6, 8, 6) };
            AutomationProperties.SetName(swatchButton, $"{item.DisplayName} icon color");
            AutomationProperties.SetAutomationId(swatchButton, $"IconColor_{item.Id}");

            return new CommunityToolkit.WinUI.Controls.SettingsCard
            {
                Header = item.DisplayName,
                Content = swatchButton,
            };
        }

        private void OnProviderDashboardToggled(object sender, RoutedEventArgs e)
        {
            if (_isInitializing || _suppressProviderToggleEvents)
                return;
            if (sender is not ToggleSwitch toggle || toggle.Tag is not ProviderSettingItemViewModel item)
                return;

            ViewModel.ApplyDashboardVisibility(item, toggle.IsOn);
            // Enabling/disabling a provider also flips widget visibility (and with it the pin).
            RefreshProviderRow(item);
        }

        private void OnProviderWidgetToggled(object sender, RoutedEventArgs e)
        {
            if (_isInitializing || _suppressProviderToggleEvents)
                return;
            if (sender is not ToggleSwitch toggle || toggle.Tag is not ProviderSettingItemViewModel item)
                return;

            ViewModel.ApplyWidgetVisibility(item, toggle.IsOn);
            // Widget visibility gates whether Pinned can be toggled at all.
            RefreshProviderRow(item);
        }

        private void OnProviderPinChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isInitializing || _suppressProviderToggleEvents)
                return;
            if (sender is not ComboBox
                {
                    Tag: ProviderSettingItemViewModel item,
                    SelectedItem: ComboBoxItem { Tag: PinOption option },
                })
            {
                return;
            }

            string? prospectiveDisplay = option.MatchesAnyDestination
                ? WidgetSettingsService.GetPinnedProviderDisplay(item.Id)
                : string.IsNullOrWhiteSpace(option.DisplayKey) ? null : option.DisplayKey;
            if (option.IsPinned && !PinBudgetService.CanPin(item.Id, prospectiveDisplay, out var reason))
            {
                PinBlockedBar.Message = reason;
                PinBlockedBar.IsOpen = true;
                RefreshProviderRow(item);
                return;
            }

            PinBlockedBar.IsOpen = false;
            ViewModel.ApplyPinned(item, option.IsPinned);
            // The normal-mode "Pinned" option has no destination semantics and must preserve the saved
            // adaptive destination. In adaptive mode, an empty destination deliberately means follow app.
            if (option.IsPinned && !option.MatchesAnyDestination)
                WidgetSettingsService.SetPinnedProviderDisplay(item.Id, option.DisplayKey);
            RefreshProviderRow(item);
        }

        private void OnThemeChanged(object sender, SelectionChangedEventArgs e)
        {
            if (ThemeCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag)
            {
                var theme = tag switch
                {
                    "Light" => ElementTheme.Light,
                    "Dark" => ElementTheme.Dark,
                    _ => ElementTheme.Default,
                };
                ThemeService.Apply(theme);
            }
        }

        private void OnWidgetSurfaceChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isInitializing || _suppressSurfaceEvents)
                return;

            if (WidgetSurfaceCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag)
            {
                var mode = tag == "Floating"
                    ? WidgetSurfaceMode.Floating
                    : WidgetSurfaceMode.Taskbar;
                WidgetSettingsService.ApplySurface(mode);
                SetFloatingCardsEnabled(mode == WidgetSurfaceMode.Floating);
                TaskbarPlacementCard.IsEnabled = mode == WidgetSurfaceMode.Taskbar;
            }
        }

        private void RefreshProviderPinOptions()
        {
            _suppressProviderToggleEvents = true;
            try
            {
                foreach (var item in ViewModel.Providers)
                {
                    if (!_providerRows.TryGetValue(item.Id, out var row) || row.Pin is not { } pin)
                        continue;

                    pin.Items.Clear();
                    pin.SelectedIndex = -1;
                    foreach (var option in _pinOptions)
                    {
                        pin.Items.Add(new ComboBoxItem { Content = option.Label, Tag = option });
                        if (PinOptionMatches(item.Id, option))
                            pin.SelectedIndex = pin.Items.Count - 1;
                    }

                    if (pin.SelectedIndex < 0)
                        pin.SelectedIndex = 0;
                    pin.IsEnabled = item.IsWidgetVisible;
                }
            }
            finally
            {
                _suppressProviderToggleEvents = false;
            }
        }

        private void BuildTaskbarPlacementOptions()
        {
            _suppressTaskbarPlacementEvents = true;
            try
            {
                TaskbarPlacementCombo.Items.Clear();
                AddTaskbarPlacementOption(new("All screens", TaskbarPlacementMode.AllDisplays));

                var seen = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
                IReadOnlyList<TaskbarWindowTarget> targets = System.Array.Empty<TaskbarWindowTarget>();
                if (TaskbarWindowTarget.TryFindAll(out var found))
                    targets = found;

                var identities = new List<DisplayIdentity>(targets.Count);
                foreach (var target in targets)
                    identities.Add(target.ToIdentity());

                string selectedKey = WidgetSettingsService.SelectedTaskbarDisplayKey;
                // The manager owns persistence after topology settles; this scan is only for labels.
                if (WidgetSettingsService.CurrentTaskbarPlacement == TaskbarPlacementMode.SelectedDisplay)
                {
                    selectedKey = TaskbarWindowTarget.ResolvePersistedDisplayKey(selectedKey, identities);
                }

                for (int i = 0; i < targets.Count; i++)
                {
                    var target = targets[i];
                    if (!seen.Add(target.DisplayKey))
                        continue;

                    AddTaskbarPlacementOption(new(
                        TaskbarWindowTarget.FormatScreenLabel(i + 1, target.IsPrimary),
                        TaskbarPlacementMode.SelectedDisplay,
                        target.DisplayKey));
                }

                AddTaskbarPlacementOption(new("Adaptive (follow each agent)", TaskbarPlacementMode.Adaptive));

                for (int i = 0; i < TaskbarPlacementCombo.Items.Count; i++)
                {
                    if (TaskbarPlacementCombo.Items[i] is not ComboBoxItem { Tag: TaskbarPlacementOption option })
                        continue;
                    if (option.Mode != WidgetSettingsService.CurrentTaskbarPlacement)
                        continue;
                    if (option.Mode == TaskbarPlacementMode.SelectedDisplay
                        && !string.Equals(
                            option.DisplayKey,
                            selectedKey,
                            System.StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    TaskbarPlacementCombo.SelectedIndex = i;
                    break;
                }
            }
            finally
            {
                _suppressTaskbarPlacementEvents = false;
            }
        }

        private void BuildPinOptions()
        {
            _pinOptions.Clear();
            _pinDisplayIdentities = [];
            _pinOptions.Add(new("Not pinned", false));

            if (WidgetSettingsService.CurrentTaskbarPlacement != TaskbarPlacementMode.Adaptive)
            {
                _pinOptions.Add(new("Pinned", true, MatchesAnyDestination: true));
                return;
            }

            if (!TaskbarWindowTarget.TryFindAll(out var targets))
            {
                _pinOptions.Add(new("Pinned", true, MatchesAnyDestination: true));
                return;
            }

            var displays = TaskbarWindowTarget.OrderForDisplay(
                targets
                    .GroupBy(target => target.DisplayKey, System.StringComparer.OrdinalIgnoreCase)
                    .Select(group => group.First()));
            if (displays.Count < 2)
            {
                _pinOptions.Add(new("Pinned", true, MatchesAnyDestination: true));
                return;
            }

            var identities = displays.Select(target => target.ToIdentity()).ToList();
            _pinDisplayIdentities = identities;
            _pinOptions.Add(new("Pinned — follow app", true));
            _pinOptions.Add(new(
                "Pinned — all screens",
                true,
                WidgetSettingsService.AllDisplaysPinDestination));

            for (int i = 0; i < displays.Count; i++)
            {
                var target = displays[i];
                string screenName = TaskbarWindowTarget.FormatScreenLabel(i + 1, target.IsPrimary);
                _pinOptions.Add(new($"Pinned — {screenName}", true, target.DisplayKey));
            }

            var known = displays.Select(target => target.DisplayKey)
                .ToHashSet(System.StringComparer.OrdinalIgnoreCase);
            foreach (ProviderId provider in System.Enum.GetValues<ProviderId>())
            {
                string? saved = WidgetSettingsService.GetPinnedProviderDisplay(provider);
                if (saved is null || saved == WidgetSettingsService.AllDisplaysPinDestination)
                    continue;

                string resolved = TaskbarWindowTarget.ResolvePersistedDisplayKey(saved, identities);
                if (!known.Add(resolved))
                    continue;

                _pinOptions.Add(new("Pinned — previously chosen screen (unavailable)", true, saved));
            }
        }

        private bool PinOptionMatches(ProviderId provider, PinOption option)
        {
            bool pinned = WidgetSettingsService.IsProviderPinned(provider);
            if (pinned != option.IsPinned)
                return false;
            if (!pinned)
                return true;
            if (option.MatchesAnyDestination)
                return true;

            string selected = WidgetSettingsService.GetPinnedProviderDisplay(provider) ?? string.Empty;
            selected = TaskbarWindowTarget.ResolvePersistedDisplayKey(selected, _pinDisplayIdentities);
            return string.Equals(selected, option.DisplayKey, System.StringComparison.OrdinalIgnoreCase);
        }

        private void AddTaskbarPlacementOption(TaskbarPlacementOption option)
            => TaskbarPlacementCombo.Items.Add(new ComboBoxItem
            {
                Content = option.Label,
                Tag = option,
            });

        private void OnTaskbarPlacementChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isInitializing || _suppressTaskbarPlacementEvents)
                return;
            if (TaskbarPlacementCombo.SelectedItem is not ComboBoxItem { Tag: TaskbarPlacementOption option })
                return;

            WidgetSettingsService.ApplyTaskbarPlacement(option.Mode, option.DisplayKey);
            BuildPinOptions();
            RefreshProviderPinOptions();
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
            slider.Maximum = 100;
            slider.Minimum = 35;
            slider.Value = System.Math.Clamp(
                System.Math.Round(WidgetSettingsService.FloatingOpacity * 100),
                35,
                100);
            AutomationProperties.SetName(slider, "Floating acrylic strength");
            AutomationProperties.SetAutomationId(slider, "SettingsFloatingOpacitySlider");
            slider.ValueChanged += OnFloatingOpacityChanged;

            FloatingOpacitySliderHost.Children.Clear();
            FloatingOpacitySliderHost.Children.Add(slider);
            _floatingOpacitySlider = slider;
        }

        private void OnFloatingOpacityChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
        {
            if (_isInitializing)
                return;

            int percent = (int)System.Math.Round(e.NewValue);
            FloatingOpacityLabel.Text = $"{percent}%";
            WidgetSettingsService.ApplyFloatingOpacity(percent / 100d);
        }

        private void SetFloatingCardsEnabled(bool floating)
        {
            FloatingOpacityCard.IsEnabled = floating;
            FloatingWindowOpacityCard.IsEnabled = floating;
            FloatingClickThroughCard.IsEnabled = floating;
        }

        private void BuildFloatingWindowOpacitySlider()
        {
            if (_floatingWindowOpacitySlider is not null)
                return;

            int min = (int)System.Math.Round(WidgetSettingsService.FloatingWindowOpacityMin * 100);
            var slider = new Slider
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Center,
                StepFrequency = 5,
            };
            slider.Maximum = 100;
            slider.Minimum = min;
            slider.Value = System.Math.Clamp(
                System.Math.Round(WidgetSettingsService.FloatingWindowOpacity * 100),
                min,
                100);
            AutomationProperties.SetName(slider, "Floating window opacity");
            AutomationProperties.SetAutomationId(slider, "SettingsFloatingWindowOpacitySlider");
            slider.ValueChanged += OnFloatingWindowOpacityChanged;

            FloatingWindowOpacitySliderHost.Children.Clear();
            FloatingWindowOpacitySliderHost.Children.Add(slider);
            _floatingWindowOpacitySlider = slider;
        }

        private void OnFloatingWindowOpacityChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
        {
            if (_isInitializing)
                return;

            int percent = (int)System.Math.Round(e.NewValue);
            FloatingWindowOpacityLabel.Text = $"{percent}%";
            WidgetSettingsService.ApplyFloatingWindowOpacity(percent / 100d);
        }

        private async System.Threading.Tasks.Task RefreshStarStateAsync()
        {
            if (GitHubStarService.IsMarkedStarred())
                return;
            // Picks up a star given outside the app; stays silent when gh is unavailable.
            if (await GitHubStarService.IsStarredAsync() == true)
                ShowStarred();
        }

        private void OnStarStateChanged() =>
            _ = DispatcherQueue.TryEnqueue(() =>
            {
                if (GitHubStarService.IsMarkedStarred())
                    ShowStarred();
            });

        private async void StarButton_Click(object sender, RoutedEventArgs e)
        {
            if (GitHubStarService.IsMarkedStarred())
            {
                _ = Windows.System.Launcher.LaunchUriAsync(GitHubStarService.RepoUri);
                return;
            }

            StarButton.IsEnabled = false;
            StarButtonText.Text = "Starring...";
            var result = await GitHubStarService.StarAsync();
            StarButton.IsEnabled = true;

            if (result == GitHubStarResult.Starred)
            {
                ShowStarred();
                return;
            }

            // No signed-in gh CLI: let the user star from the repo page instead.
            StarButtonText.Text = "Star on GitHub";
            _ = Windows.System.Launcher.LaunchUriAsync(GitHubStarService.RepoUri);
        }

        private void ShowStarred()
        {
            StarCard.Header = "Thanks for the star!";
            StarCard.Description = "You starred TaskbarQuota on GitHub.";
            StarButtonIcon.Glyph = "";
            StarButtonText.Text = "View on GitHub";
            StarButton.Style = (Style)Application.Current.Resources["DefaultButtonStyle"];
        }

        private void OnFloatingClickThroughToggled(object sender, RoutedEventArgs e)
        {
            if (_isInitializing)
                return;

            WidgetSettingsService.ApplyFloatingClickThrough(FloatingClickThroughToggle.IsOn);
        }

        private void OnWidgetSettingsChanged(object? sender, System.EventArgs e)
            => DispatcherQueue.TryEnqueue(() =>
            {
                // Writing back the current value re-applies the same setting, which the Apply* methods
                // ignore — no feedback loop with the slider/toggle change handlers.
                if (FloatingClickThroughToggle.IsOn != WidgetSettingsService.FloatingClickThrough)
                    FloatingClickThroughToggle.IsOn = WidgetSettingsService.FloatingClickThrough;

                // The floating HUD's wheel gestures change these while the page may be open.
                SyncSlider(_floatingOpacitySlider, FloatingOpacityLabel, WidgetSettingsService.FloatingOpacity);
                SyncSlider(_floatingWindowOpacitySlider, FloatingWindowOpacityLabel, WidgetSettingsService.FloatingWindowOpacity);

                // Right-clicking the HUD or the flyout's surface button can switch surfaces while open.
                SyncSurface(WidgetSettingsService.CurrentSurface);
            });

        private void SyncSurface(WidgetSurfaceMode surface)
        {
            bool floating = surface == WidgetSurfaceMode.Floating;
            int index = floating ? 1 : 0;
            if (WidgetSurfaceCombo.SelectedIndex != index)
            {
                _suppressSurfaceEvents = true;
                try
                {
                    WidgetSurfaceCombo.SelectedIndex = index;
                }
                finally
                {
                    _suppressSurfaceEvents = false;
                }
            }

            SetFloatingCardsEnabled(floating);
            TaskbarPlacementCard.IsEnabled = !floating;
        }

        private static void SyncSlider(Slider? slider, TextBlock label, double value)
        {
            int percent = (int)System.Math.Round(value * 100);
            if (slider is not null && (int)System.Math.Round(slider.Value) != percent)
                slider.Value = percent;
            label.Text = $"{percent}%";
        }

        private void OnWidgetModeChanged(object sender, SelectionChangedEventArgs e)
        {
            if (WidgetModeCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag)
            {
                var mode = tag switch
                {
                    "PercentagesOnly" => WidgetDisplayMode.PercentagesOnly,
                    "BarsAndPercentages" => WidgetDisplayMode.BarsAndPercentages,
                    _ => WidgetDisplayMode.BarsOnly,
                };
                WidgetSettingsService.Apply(mode);
            }
        }

        private async void OnStartupToggled(object sender, RoutedEventArgs e)
        {
            if (_isInitializing || _updatingStartupToggle)
                return;

            _updatingStartupToggle = true;
            StartupToggle.IsEnabled = false;
            try
            {
                await StartupSettingsService.ApplyAsync(StartupToggle.IsOn);
                await RefreshStartupToggleAsync();
            }
            catch (System.Exception ex)
            {
                Log.Warning(ex, "Could not change startup registration");
                await RefreshStartupToggleAsync();
            }
            finally
            {
                _updatingStartupToggle = false;
                StartupToggle.IsEnabled = true;
            }
        }

        private async System.Threading.Tasks.Task RefreshStartupToggleAsync()
        {
            _updatingStartupToggle = true;
            StartupToggle.IsEnabled = false;
            try
            {
                var status = await StartupSettingsService.ReadStatusAsync();
                StartupToggle.IsOn = status.IsEnabled;
                var guidance = new List<string>();
                if (status.DisabledByUser)
                    guidance.Add("Windows disabled this startup app. Re-enable TaskbarQuota in Windows Settings > Apps > Startup.");
                if (status.HasOlderInstallerStartup)
                    guidance.Add("An older TaskbarQuota installation also starts with Windows. Disable its startup entry or uninstall the older installation to avoid two widgets.");
                StartupHelpText.Text = string.Join(" ", guidance);
                StartupHelpText.Visibility = guidance.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            }
            catch (System.Exception ex)
            {
                Log.Warning(ex, "Could not read startup registration");
                StartupToggle.IsOn = false;
                StartupHelpText.Visibility = Visibility.Collapsed;
            }
            finally
            {
                _updatingStartupToggle = false;
                StartupToggle.IsEnabled = true;
            }
        }

        private void OnUsageBarColorModeChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isInitializing)
                return;

            if (UsageBarColorModeCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag)
                WidgetSettingsService.Apply(tag == "QuotaLevel" ? UsageBarColorMode.QuotaLevel : UsageBarColorMode.UsageForecast);
        }

        private void OnPercentageModeChanged(object sender, SelectionChangedEventArgs e)
        {
            if (PercentageModeCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag)
            {
                var mode = tag == "Remaining"
                    ? PercentageDisplayMode.Remaining
                    : PercentageDisplayMode.Consumed;
                WidgetSettingsService.Apply(mode);
            }
        }

        private void OnQuotaAlertsToggled(object sender, RoutedEventArgs e)
        {
            if (_isInitializing)
                return;

            QuotaAlertSettingsService.SetEnabled(QuotaAlertsToggle.IsOn);
        }

        private void OnQuotaReplenishmentToggled(object sender, RoutedEventArgs e)
        {
            if (_isInitializing)
                return;

            QuotaAlertSettingsService.SetReplenishmentEnabled(QuotaReplenishmentToggle.IsOn);
            ApplyQuotaAlertSettingsToControls();
        }

        private void OnProviderMuteChanged(object sender, RoutedEventArgs e)
        {
            if (_isInitializing || _suppressProviderMuteEvents
                || sender is not CheckBox { Tag: ProviderSettingItemViewModel item } checkBox)
                return;

            QuotaAlertSettingsService.SetProviderMuted(item.Id, checkBox.IsChecked == true);
        }

        private void OnCrossSessionReplenishmentToggled(object sender, RoutedEventArgs e)
        {
            if (_isInitializing)
                return;

            QuotaAlertSettingsService.SetCrossSessionReplenishmentEnabled(CrossSessionReplenishmentToggle.IsOn);
        }

        private void OnWarningThresholdChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
        {
            if (_isInitializing || double.IsNaN(args.NewValue))
                return;

            QuotaAlertSettingsService.SetWarningThreshold(args.NewValue);
            ApplyQuotaAlertSettingsToControls();
        }

        private void OnCriticalThresholdChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
        {
            if (_isInitializing || double.IsNaN(args.NewValue))
                return;

            QuotaAlertSettingsService.SetCriticalThreshold(args.NewValue);
            ApplyQuotaAlertSettingsToControls();
        }

        private void OnAlertCooldownChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
        {
            if (_isInitializing || double.IsNaN(args.NewValue))
                return;

            QuotaAlertSettingsService.SetCooldownMinutes(args.NewValue);
            ApplyQuotaAlertSettingsToControls();
        }

        private void ApplyQuotaAlertSettingsToControls()
        {
            var settings = QuotaAlertSettingsService.Current;
            var wasInitializing = _isInitializing;
            _isInitializing = true;
            try
            {
                QuotaAlertsToggle.IsOn = settings.Enabled;
                QuotaReplenishmentToggle.IsOn = settings.ReplenishmentEnabled;
                CrossSessionReplenishmentToggle.IsOn = settings.CrossSessionReplenishmentEnabled;
                CrossSessionReplenishmentToggle.IsEnabled = settings.ReplenishmentEnabled;
                WarningThresholdBox.Value = settings.WarningThreshold;
                CriticalThresholdBox.Value = settings.CriticalThreshold;
                AlertCooldownBox.Value = settings.CooldownMinutes;

                _suppressProviderMuteEvents = true;
                try
                {
                    foreach (var item in _providerMuteControls)
                        item.Value.IsChecked = settings.IsProviderMuted(item.Key);
                }
                finally
                {
                    _suppressProviderMuteEvents = false;
                }
            }
            finally
            {
                _isInitializing = wasInitializing;
            }
        }
    }
}

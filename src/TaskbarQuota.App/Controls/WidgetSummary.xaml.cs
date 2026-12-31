using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;
using TaskbarQuota.ActiveApp;
using TaskbarQuota.AgentActivity;
using TaskbarQuota.Localization;
using TaskbarQuota.Services;
using TaskbarQuota.Usage;
using TaskbarQuota.Usage.Providers;

namespace TaskbarQuota.Controls
{
    public enum DisplayMode { Default, Compact }

    public sealed partial class WidgetSummary : UserControl
    {
        private const int MaxRowsPerGroup = 2;
        private const int MinLabelColumnWidth = 0;
        private const int MinResetColumnWidth = 0;
        private const int ValueColumnWidth = 34;
        private const int ValueColumnWidthPercentagesOnly = 24;
        private const int WidgetFontSize = 11;
        private const int BarHeight = 6;
        private const int SingleRowBarHeight = 8;
        private const int BarWidthBarsOnly = 54;
        private const int BarWidthBarsAndPercentages = 46;
        private const int BarColumnWidthBarsOnly = 54;
        private const int BarColumnWidthBarsAndPercentages = 46;
        private const int IconHostSizeBars = 30;
        private const int IconHostSizeBarsCompact = 24;
        private const int IconHostSizePercentagesOnly = 26;
        private const int IconHostSizePercentagesOnlyCompact = 22;
        private const double IconGlyphSize = 20;
        private const double HostBadgeSizeNormal = 13;
        private const double HostBadgeSizeCompact = 12;
        private const double RowLabelGlyphSize = 12;
        private const double RowLabelGlyphReserve = 18;
        private const double GlyphViewportSize = 100;
        private const double NormalizedGlyphExtent = 88;
        private const double StaleOpacity = 0.55;
        private const int PanelColumnSpacing = 5;
        private const int PanelColumnSpacingCompact = 3;
        private const int SlideMilliseconds = 300;
        // Slack the width math reserves on top of the measured columns, so a rounding difference between
        // the analytic total and what the Grid actually arranges can never clip the last column.
        private const int WidthSlack = 2;
        private const double DefaultVerticalColumnWidth = 48;
        private const double MinVerticalColumnWidth = 36;
        private const double MaxVerticalColumnWidth = 120;
        private const int VerticalHeightSlack = 4;
        private const double VerticalLabelFontSize = 9.5;
        private const double VerticalValueFontSize = 10.5;
        private const double VerticalResetFontSize = 8.5;
        private const double VerticalBarHeight = 4;
        private const double VerticalBarHeightBarsOnly = 5;
        private const double VerticalGlyphSize = 10;
        private const double VerticalMeterHeightNormal = 32;
        private const double VerticalMeterHeightCompact = 28;
        private const double VerticalMeterHeightUltraCompact = 24;

        /// <summary>Placeholder shown before any usage has been applied. Shared and never mutated, so a
        /// tile that renders on every usage publish does not allocate a list per pass.</summary>
        private static readonly List<WidgetUsageRow> PlaceholderRows = [new("Usage", 0, "--")];

        public event Action<ProviderId>? Clicked;
        public event Action<DisplayMode>? DisplayModeChanged;
        public event Action<int>? DesiredHostWidthChanged;

        public bool SuppressNextClick { get; set; }

        private bool _useApplicationChromeColors;

        /// <summary>
        /// When true, tile colors follow the app theme (floating window chrome) instead of the system
        /// taskbar light/dark palette used by the injected taskbar island.
        /// </summary>
        public bool UseApplicationChromeColors
        {
            get => _useApplicationChromeColors;
            set
            {
                if (_useApplicationChromeColors == value)
                    return;
                _useApplicationChromeColors = value;
                // Re-color if the flag flips after construction (tiles already rendered).
                if (_hasRevealed || _lastResult is not null || _renderedRows.Count > 0)
                {
                    ApplyTaskbarForeground();
                    if (_lastResult is { } result)
                        Apply(result, force: true);
                    else
                        RenderRows();
                }
            }
        }

        /// <summary>
        /// Skips the cross-fade on the next render. Set when a tile is taking over another provider as part
        /// of a re-order: the movement is being conveyed by <see cref="AnimateSlide"/>, and fading the
        /// content at the same time turns a clean shift into a flicker.
        /// </summary>
        public bool SuppressNextTransition { get; set; }

        /// <summary>
        /// The width (logical px) this tile last asked its host for. The taskbar host sums this across the
        /// tiles it shows to size the multi-provider widget and to decide how many tiles actually fit.
        /// </summary>
        public int DesiredLogicalWidth { get; private set; }

        private bool _isVerticalLayout;
        private double _verticalColumnWidth = DefaultVerticalColumnWidth;

        /// <summary>
        /// Renders the tile as an upright vertical column (logo on top, stacked usage metrics below)
        /// for left/right taskbars instead of the horizontal bottom/top bar layout.
        /// </summary>
        public bool IsVerticalLayout
        {
            get => _isVerticalLayout;
            set
            {
                if (_isVerticalLayout == value)
                    return;
                _isVerticalLayout = value;
                _slideStoryboard = null;
                _slideAnimation = null;
                RenderRows();
            }
        }

        /// <summary>Logical width of the vertical taskbar column this tile fills when <see cref="IsVerticalLayout"/> is true.</summary>
        public double VerticalColumnWidth
        {
            get => _verticalColumnWidth;
            set
            {
                double clamped = Math.Clamp(value, MinVerticalColumnWidth, MaxVerticalColumnWidth);
                if (Math.Abs(_verticalColumnWidth - clamped) < 0.5)
                    return;
                _verticalColumnWidth = clamped;
                if (_isVerticalLayout)
                    RenderRows();
            }
        }

        private readonly List<RenderedRow> _renderedRows = new();
        private List<WidgetUsageRow> _rows = new();
        private List<WidgetUsageRow>? _rowsWithoutCodexResetCredits;
        private int? _alternateResetWidth;
        internal bool HasCodexResetCredits => _rowsWithoutCodexResetCredits is not null;
        internal bool HideCodexResetCredits { get; private set; }
        private bool _forcePercentagesOnly;
        private UsageResult? _lastResult;
        private ProviderId? _lastAppliedProvider;
        private AgentActivityStatus? _agentStatus;
        private AgentActivitySnapshot _lastActivitySnapshot = new(Array.Empty<AgentActivityItem>());
        private string? _lastRenderSignature;
        private bool _hasRevealed;
        private bool _isActiveToolVisible = true;
        // Storyboards and their animations are allocated on first use and re-aimed afterwards; all three
        // run on ordinary usage publishes, so rebuilding them per pass was continuous garbage.
        private Storyboard? _visibilityStoryboard;
        private DoubleAnimation? _visibilityOpacity;
        private DoubleAnimation? _visibilityOffset;
        private Storyboard? _softRefreshStoryboard;
        private DoubleAnimation? _softRefreshAnimation;
        private Storyboard? _slideStoryboard;
        private DoubleAnimation? _slideAnimation;

        /// <summary>
        /// Returns the display name for the constrained taskbar widget.
        /// Providers with long brand names (e.g. "GitHub Copilot") expose a short DisplayName ("Copilot")
        /// so the tray widget stays compact; the app dashboard maps the short name back to the full brand
        /// name via <see cref="PlanDisplayNames.ForPageHeader"/>.
        /// </summary>
        private static string WidgetDisplayName(string fullName)
            => string.IsNullOrEmpty(fullName) ? fullName
            : fullName switch
            {
                "GitHub Copilot" => "Copilot",
                _ => fullName,
            };

        public int RowCount => CurrentRows().Count;

        /// <summary>
        /// The width this tile WOULD take, without rendering it.
        ///
        /// The host sums this across its tiles to size the widget host window. Rendering to read the width
        /// made the tile visibly flash — every re-render restarts the refresh animation, and the host
        /// re-runs this on every usage publish — so the column widths, which are a pure function of the
        /// rows and the display mode, are computed directly instead.
        /// </summary>
        public int MeasureDesiredWidth()
            => MeasureForRows(
                CurrentRows(),
                _forcePercentagesOnly ? WidgetDisplayMode.PercentagesOnly : WidgetSettingsService.Current,
                WidgetSettingsService.CurrentDensity);

        internal int MeasureDesiredWidth(bool hideCodexResetCredits)
            => hideCodexResetCredits == HideCodexResetCredits ? DesiredLogicalWidth
                : _alternateResetWidth ??= MeasureForRows(
                    CurrentRows(hideCodexResetCredits),
                    _forcePercentagesOnly ? WidgetDisplayMode.PercentagesOnly : WidgetSettingsService.Current,
                    WidgetSettingsService.CurrentDensity);

        private int MeasureForRows(
            IReadOnlyList<WidgetUsageRow> rows,
            WidgetDisplayMode mode,
            WidgetDensityMode density)
            => _isVerticalLayout
                ? CalculateVerticalDesiredHeight(rows, mode, density, _verticalColumnWidth)
                : CalculateDesiredWidth(rows, mode, density);

        internal void SetHideCodexResetCredits(bool hide)
        {
            if (HideCodexResetCredits == hide)
                return;
            HideCodexResetCredits = hide;
            RenderRows();
        }

        public HorizontalAlignment ElementsAlignment
        {
            get => Panel.HorizontalAlignment;
            set => Panel.HorizontalAlignment = value;
        }

        public WidgetSummary()
        {
            InitializeComponent();
            ApplyTaskbarForeground();
            RenderRows();
            WidgetSettingsService.Changed += OnWidgetSettingsChanged;
            LocalizationService.LanguageChanged += OnWidgetSettingsChanged;
            // App light/dark on the floating HUD changes ActualTheme; re-color so text never stays
            // white-on-light or dark-on-dark after a theme switch.
            ActualThemeChanged += (_, _) =>
            {
                if (UseApplicationChromeColors)
                {
                    ApplyTaskbarForeground();
                    SetBars();
                }
            };
            Tapped += (_, _) =>
            {
                if (SuppressNextClick)
                {
                    SuppressNextClick = false;
                    return;
                }
                // Read the rendered result at click time: pooled tiles can change providers.
                if (_lastResult is { } result)
                    Clicked?.Invoke(result.Id);
            };
            Unloaded += (_, _) =>
            {
                WidgetSettingsService.Changed -= OnWidgetSettingsChanged;
                LocalizationService.LanguageChanged -= OnWidgetSettingsChanged;
                StopAnimations();
            };
        }

        private void ApplyTaskbarForeground()
        {
            // Never pull theme brushes from Application.Current.Resources for the floating window:
            // those resolve against Application.RequestedTheme (often system-dark) while the window
            // RequestedTheme is Light — white text on a light card. Use ActualTheme + solid colors.
            bool light = UseApplicationChromeColors
                ? ThemeService.IsLightChrome(this)
                : Interop.SystemInfos.IsSystemLightThemeUsed() == true;

            Foreground = new SolidColorBrush(light ? Color.FromArgb(255, 28, 28, 28) : Colors.White);
            HostBadgeBox.Background = new SolidColorBrush(light ? Colors.White : Color.FromArgb(255, 32, 32, 32));
            HostBadgeGlyph.Fill = Foreground;
            ActivityDot.Stroke = HostBadgeBox.Background;
            var track = new SolidColorBrush(light ? Color.FromArgb(90, 28, 28, 28) : Color.FromArgb(110, 255, 255, 255));

            foreach (var row in _renderedRows)
            {
                row.Track.Background = track;
                var rowFg = Foreground;
                row.Value.Foreground = rowFg;
                if (row.Label is TextBlock labelBlock)
                    labelBlock.Foreground = rowFg;
                else if (row.Label is Panel labelPanel)
                {
                    foreach (var child in labelPanel.Children)
                    {
                        if (child is TextBlock tb)
                            tb.Foreground = rowFg;
                        else if (child is Viewbox vb && vb.Child is Canvas canvas)
                        {
                            foreach (var canvasChild in canvas.Children)
                            {
                                if (canvasChild is Path path)
                                    path.Fill = rowFg;
                            }
                        }
                    }
                }
                else if (row.Label is Viewbox labelVb && labelVb.Child is Canvas labelCanvas)
                {
                    foreach (var canvasChild in labelCanvas.Children)
                    {
                        if (canvasChild is Path path)
                            path.Fill = rowFg;
                    }
                }
                if (row.Reset is { } resetBlock)
                    resetBlock.Foreground = ResetBrush(row.Source.ResetDescription ?? "");
            }
            UpdateBadgeFill();
        }

        public void Apply(UsageResult result, bool force = false)
        {
            if (!WidgetSettingsService.IsProviderVisible(result.Id))
            {
                SetActiveToolVisible(false);
                return;
            }

            var signature = BuildRenderSignature(result);
            if (!force && _lastRenderSignature == signature)
                return;

            var isFirstReveal = !_hasRevealed;
            var providerChanged = _lastAppliedProvider != result.Id;
            _rowsWithoutCodexResetCredits = null;
            if (providerChanged)
                HideCodexResetCredits = false;
            _lastAppliedProvider = result.Id;
            UpdateActivityStatus();
            _lastRenderSignature = signature;
            _lastResult = result;
            ApplyTaskbarForeground();
            // Values restored from the previous session render dimmed until a live fetch confirms them,
            // so a boot-time snapshot never reads as current data (issue #21).
            Panel.Opacity = RestingPanelOpacity;

            var widgetName = WidgetDisplayName(result.DisplayName);
            BadgeText.Text = Abbrev(widgetName);

            var glyph = TaskbarQuota.ViewModels.Ui.Glyph(result.Id);
            if (glyph != null)
            {
                SetNormalizedGlyph(BadgeGlyph, glyph, BadgeGlyph.Fill as Brush ?? Foreground);
                BadgeGlyphBox.Visibility = Visibility.Visible;
                BadgeText.Visibility = Visibility.Collapsed;
            }
            else
            {
                BadgeGlyphBox.Visibility = Visibility.Collapsed;
                BadgeText.Visibility = Visibility.Visible;
            }

            ApplySourceBadge(result);

            _forcePercentagesOnly = false;
            if (result.IsPending && result.Fetch is null)
            {
                // No fetch has completed yet (first paint after boot). Show a neutral placeholder rather
                // than the failure rendering — a full red bar with "!" reads as invalid data (issue #21).
                _rows = new()
                {
                    new WidgetUsageRow(CompactLabel(result.Provider?.SessionLabel ?? "Usage"), 0, "--", HasBar: false),
                    new WidgetUsageRow(CompactLabel(result.Provider?.WeeklyLabel ?? "Usage"), 0, "--", HasBar: false),
                };
                RenderRows();
                AnimateRender(isFirstReveal, providerSwitch: providerChanged);
                ToolTipService.SetToolTip(this, $"{widgetName}: {result.Error ?? Loc.Get("Common_Loading")}");
                return;
            }

            if (!result.Ok || result.Fetch is null)
            {
                // Claude needs an interactive OAuth login — say so instead of a red blank bar.
                if (result.Id is ProviderId.Claude && result.ErrorKind == ProviderErrorKind.AuthRequired)
                {
                    _rows = new() { new WidgetUsageRow(Loc.Get("Widget_Login"), 0, Loc.Get("Widget_Required"), HasBar: false) };
                    RenderRows();
                    AnimateRender(isFirstReveal, providerSwitch: providerChanged);
                    var loginSourceText = result.Source.IsKnown ? $" {result.Source.ShortViaText}" : "";
                    ToolTipService.SetToolTip(this, $"{widgetName}{loginSourceText}: {Loc.Get("Widget_LoginRequired")}");
                    return;
                }

                // OpenCode auth failures are not quota data. Render a neutral cookie status instead of
                // the generic warning bar, which can be mistaken for a stale usage value.
                if (result.Id is ProviderId.OpenCode or ProviderId.OpenCodeGo
                    && result.ErrorKind == ProviderErrorKind.AuthRequired)
                {
                    bool isGo = result.Id == ProviderId.OpenCodeGo;
                    _rows = new() { new WidgetUsageRow(isGo ? Loc.Get("Card_ApiKey") : Loc.Get("Widget_Cookies"), 0, Loc.Get("Widget_Needed"), HasBar: false) };
                    RenderRows();
                    AnimateRender(isFirstReveal, providerSwitch: providerChanged);
                    var opencodeSourceText = result.Source.IsKnown ? $" {result.Source.ShortViaText}" : "";
                    ToolTipService.SetToolTip(this,
                        $"{widgetName}{opencodeSourceText}: {result.Error ?? (isGo ? Loc.Get("Setup_NotInstalledOpenCodeGo") : Loc.Get("Setup_NotInstalledOpenCode"))}");
                    return;
                }

                _rows = new()
                {
                    new WidgetUsageRow(CompactLabel(result.Provider?.SessionLabel ?? Loc.Get("Card_Usage")), 0, "--"),
                    new WidgetUsageRow(CompactLabel(result.Provider?.WeeklyLabel ?? Loc.Get("Card_Usage")), 100, "!"),
                };
                RenderRows();
                AnimateRender(isFirstReveal, providerSwitch: providerChanged);
                var sourceText = result.Source.IsKnown ? $" {result.Source.ShortViaText}" : "";
                ToolTipService.SetToolTip(this, $"{widgetName}{sourceText}: {result.Error ?? Loc.Get("Common_Unavailable")}" +
                    WidgetUsageHistoryTooltipLine(result.History));
                return;
            }

            var usage = result.Fetch.Usage;
            if (result.Id == ProviderId.OpenCode)
            {
                ApplyZenDisplay(result, usage, providerChanged);
                return;
            }
            if (result.Id == ProviderId.Cline)
            {
                ApplyClineCreditsDisplay(result, usage, providerChanged);
                return;
            }
            if (result.Id == ProviderId.Antigravity)
            {
                ApplyAntigravityDisplay(result, usage, providerChanged);
                return;
            }
            if (result.Id is ProviderId.Copilot or ProviderId.Grok && usage.Cost is { Label: "Credits" } credits)
            {
                ApplyCreditsDisplay(result, usage, credits, providerChanged);
                return;
            }

            _rows = BuildRows(result, usage);
            _rowsWithoutCodexResetCredits = WithoutCodexResetCredits(_rows);
            if (_rows.Count == 0)
            {
                SetActiveToolVisible(false);
                return;
            }
            RenderRows();
            SetBars();
            AnimateRender(isFirstReveal, providerSwitch: providerChanged);

            var plan = FormatPlanLabel(result.Id, widgetName, usage.LoginMethod);
            var costTooltip = WidgetCostTooltipLine(result.Id, usage.Cost);
            var tooltipLines = _rows
                .Where(row => !(result.Id == ProviderId.Codex && row.Label == "Credits" && !string.IsNullOrEmpty(costTooltip)))
                .Select(FormatTooltipLine);
            if (result.Id == ProviderId.Zai && usage.Pricing is { } pricing)
                costTooltip += $"\n{pricing.Display}";
            var historyTooltip = WidgetUsageHistoryTooltipLine(usage.UsageHistory);
            var resetCreditsTooltip = WidgetResetCreditsTooltipLine(usage.ResetCredits);
            var staleTooltip = StaleTooltipLine(result);
            ToolTipService.SetToolTip(this,
                string.IsNullOrEmpty(plan)
                    ? $"{WidgetTooltipTitle(widgetName, result.Source)}\n{string.Join("\n", tooltipLines)}{costTooltip}{historyTooltip}{resetCreditsTooltip}{staleTooltip}"
                    : $"{WidgetTooltipTitle(widgetName, result.Source)} · {plan}\n{string.Join("\n", tooltipLines)}{costTooltip}{historyTooltip}{resetCreditsTooltip}{staleTooltip}");
        }

        /// <summary>Colors this provider glyph from its own independently-discovered agent tasks.</summary>
        public void SetAgentActivity(AgentActivitySnapshot snapshot)
        {
            _lastActivitySnapshot = snapshot;
            UpdateActivityStatus();
        }

        private void UpdateActivityStatus()
        {
            var activity = _lastAppliedProvider is { } provider
                ? _lastActivitySnapshot.TrackedItems
                    .Where(item => AreActivityProvidersEquivalent(item.Provider, provider))
                    .OrderByDescending(item => item.IsLive)
                    .ThenByDescending(item => ActivityStatusPriority(item.Status))
                    .ThenByDescending(item => item.UpdatedAt)
                    .FirstOrDefault()
                : null;
            _agentStatus = activity?.Status;
            UpdateBadgeFill();
        }

        private static bool AreActivityProvidersEquivalent(ProviderId left, ProviderId right)
            => left == right
                || left is ProviderId.Cline or ProviderId.ClinePass
                    && right is ProviderId.Cline or ProviderId.ClinePass
                || left is ProviderId.OpenCode or ProviderId.OpenCodeGo
                    && right is ProviderId.OpenCode or ProviderId.OpenCodeGo;

        private static int ActivityStatusPriority(AgentActivityStatus status) => status switch
        {
            AgentActivityStatus.Working => 5,
            AgentActivityStatus.Waiting => 4,
            AgentActivityStatus.Idle => 3,
            AgentActivityStatus.Failed => 2,
            AgentActivityStatus.Completed => 1,
            _ => 0,
        };

        private void UpdateBadgeFill()
        {
            // Monochrome icons keep the original behavior: the glyph itself carries the activity color.
            if (WidgetSettingsService.MonochromeProviderIcons)
            {
                BadgeGlyph.Fill = AgentActivityVisuals.StatusBrush(_agentStatus, Foreground);
                ActivityDot.Visibility = Visibility.Collapsed;
                return;
            }

            // Colored icons: the glyph always keeps its provider color and activity moves to a corner dot,
            // otherwise the status gradient would hide the color that tells providers apart.
            Brush providerBrush = Foreground;
            if (_lastAppliedProvider is { } provider
                && WidgetSettingsService.GetProviderIconColorHex(provider) is { } hex
                && TryParseHexColor(hex, out var color))
            {
                providerBrush = new SolidColorBrush(color);
            }

            BadgeGlyph.Fill = providerBrush;
            if (_agentStatus is { } status)
            {
                ActivityDot.Fill = AgentActivityVisuals.StatusBrush(status, Foreground);
                ActivityDot.Visibility = Visibility.Visible;
            }
            else
            {
                ActivityDot.Visibility = Visibility.Collapsed;
            }
        }

        private static bool TryParseHexColor(string hex, out Color color)
        {
            color = default;
            if (hex.Length != 7 || hex[0] != '#'
                || !int.TryParse(hex.AsSpan(1), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out int rgb))
            {
                return false;
            }

            color = Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
            return true;
        }

        /// <summary>
        /// Badge the provider glyph with its active source (browser, host app, terminal, desktop app).
        /// Synara/T3 Code keep their host marks; other sources use a small generic source mark.
        /// </summary>
        private void ApplySourceBadge(UsageResult result)
        {
            var id = result.Id;
            var host = UsageCoordinator.Instance.ActiveSynaraHost;
            if (host is { } h
                && h.Provider == id
                && UsageCoordinator.Instance.ActiveProvider == id)
            {
                var isT3Code = h.Host == ActiveApp.HostApp.T3Code;
                var glyphPath = isT3Code ? ProviderGlyphs.T3Code : ProviderGlyphs.Synara;
                SetSourceBadge(glyphPath, BuildSynaraTooltip(h, isT3Code));
                return;
            }

            var source = result.Source;
            if (!source.IsKnown || UsageCoordinator.Instance.ActiveProvider != id)
            {
                HostBadgeBox.Visibility = Visibility.Collapsed;
                ToolTipService.SetToolTip(HostBadgeBox, null);
                return;
            }

            var sourceGlyph = source.Kind switch
            {
                ProviderSourceKind.Browser => ProviderGlyphs.Browser,
                ProviderSourceKind.Cli => ProviderGlyphs.Terminal,
                ProviderSourceKind.DesktopApp => ProviderGlyphs.Desktop,
                _ => null,
            };

            if (sourceGlyph is null)
            {
                HostBadgeBox.Visibility = Visibility.Collapsed;
                ToolTipService.SetToolTip(HostBadgeBox, null);
                return;
            }

            SetSourceBadge(sourceGlyph, $"{result.DisplayName} {source.ShortViaText}");
        }

        private void SetSourceBadge(string glyphPath, string tooltip)
        {
            if (ViewModels.Ui.ParseFreshGeometry(glyphPath) is { } hostGlyph)
                SetNormalizedGlyph(HostBadgeGlyph, hostGlyph, Foreground);
            HostBadgeBox.Visibility = Visibility.Visible;
            ToolTipService.SetToolTip(HostBadgeBox, tooltip);
        }

        private static string BuildSynaraTooltip(SynaraStateReader.SynaraSelection host, bool isT3Code)
        {
            var hostName = isT3Code ? "T3 Code" : "Synara";
            var tip = host.Model is { Length: > 0 } model ? $"{hostName} · {model}" : hostName;
            if (host.ThreadTitle is { Length: > 0 } title)
                tip += $"\n{title}";
            return tip;
        }

        private static string WidgetTooltipTitle(string widgetName, ProviderSource source)
            => source.IsKnown ? $"{widgetName} {source.ShortViaText}" : widgetName;

        public void SetActiveToolVisible(bool isVisible)
        {
            // If we already believe we are visible but the root was left at Opacity 0 (interrupted
            // hide/reveal, first-paint race, or a settings thrash), force a re-show instead of no-op.
            if (_isActiveToolVisible == isVisible)
            {
                if (isVisible && Root.Opacity < 0.05)
                    AnimateVisibility(toOpacity: 1, toOffset: 0, milliseconds: 200);
                return;
            }

            _isActiveToolVisible = isVisible;
            IsHitTestVisible = isVisible;
            if (isVisible)
            {
                Visibility = Visibility.Visible;
                if (!_hasRevealed)
                {
                    if (_lastResult is { } pending)
                        Apply(pending, force: true);
                    return;
                }

                AnimateVisibility(toOpacity: 1, toOffset: 0, milliseconds: 300);
                return;
            }

            AnimateVisibility(toOpacity: 0, toOffset: 6, milliseconds: 460);
        }

        private static List<WidgetUsageRow> BuildRows(UsageResult result, UsageSnapshot usage)
        {
            if (result.Id == ProviderId.Antigravity)
                return BuildAntigravityRows(usage);

            if (result.Id == ProviderId.Codex)
            {
                var rows = BuildBaseRows(result, usage);
                // Codex credits (raw balance, or used/limit when the API reports a real cap). Lets org/
                // Business plans surface credits in the widget — the only meter they have. See issue #12.
                if (usage.Cost is { Label: "Credits" } codexCredits && ShouldShowCodexCredits(usage, codexCredits))
                {
                    if (codexCredits.IsUncapped)
                    {
                        rows.Add(new WidgetUsageRow(
                            "Credits",
                            0,
                            FormatCreditCount(codexCredits.Amount),
                            "No cap",
                            HasBar: false));
                    }
                    else if (codexCredits.Limit is { } creditLimit && creditLimit > 0)
                    {
                        double creditUsed = Math.Max(0, creditLimit - codexCredits.Amount);
                        rows.Add(new WidgetUsageRow(
                            "Credits",
                            WidgetSettingsService.DisplayPercent(Math.Clamp(creditUsed / creditLimit * 100, 0, 100)),
                            $"{FormatCreditCount(creditUsed)}/{FormatCreditCount(creditLimit)}"));
                    }
                    else
                    {
                        rows.Add(new WidgetUsageRow("Credits", 0, FormatCreditCount(codexCredits.Amount), HasBar: false));
                    }
                }
                if (usage.ResetCredits is { AvailableCount: > 0 } resetCredits && WidgetSettingsService.IsRowVisible(result.Id, WidgetSettingsService.RowResetCredits))
                {
                    string? expiresIn = ResetTimeFormatter.FormatCountdown(resetCredits.EarliestExpiresAt);
                    rows.Add(new WidgetUsageRow(
                        "Resets",
                        0,
                        resetCredits.AvailableCount.ToString("N0", CultureInfo.InvariantCulture) + (resetCredits.IsCached ? "*" : string.Empty),
                        expiresIn,
                        HasBar: false, IsCodexResetCredit: true));
                }

                if (WidgetSettingsService.IsRowVisible(result.Id, WidgetSettingsService.RowExtra))
                {
                    rows.AddRange(usage.ExtraRateWindows.Select(w => WindowRow(w.Title, w.Window)));
                }
                return rows;
            }

            if (result.Id is ProviderId.Claude or ProviderId.Zai)
            {
                var rows = BuildBaseRows(result, usage);
                if (result.Id == ProviderId.Claude &&
                    usage.ResetCredits is { AvailableCount: > 0 } resetCredits &&
                    WidgetSettingsService.IsRowVisible(result.Id, WidgetSettingsService.RowResetCredits))
                {
                    string? expiresIn = FormatResetGrantCountdown(resetCredits.EarliestExpiresAt);
                    rows.Add(new WidgetUsageRow(
                        "Resets",
                        0,
                        resetCredits.AvailableCount.ToString("N0", CultureInfo.InvariantCulture),
                        expiresIn,
                        HasBar: false));
                }

                if (WidgetSettingsService.IsRowVisible(result.Id, WidgetSettingsService.RowExtra))
                {
                    rows.AddRange(usage.ExtraRateWindows.Select(w => WindowRow(w.Title, w.Window)));
                }
                return rows;
            }

            if (result.Id == ProviderId.Cursor)
                return BuildCursorRows(result, usage);

            if (usage.ExtraRateWindows.Count > 0)
            {
                if (WidgetSettingsService.IsRowVisible(result.Id, WidgetSettingsService.RowExtra))
                {
                    return usage.ExtraRateWindows
                        .Select(w => WindowRow(w.Title, w.Window))
                        .ToList();
                }
                return new List<WidgetUsageRow>();
            }

            return BuildBaseRows(result, usage);
        }

        private static List<WidgetUsageRow>? WithoutCodexResetCredits(List<WidgetUsageRow> rows)
            => rows.Exists(row => row.IsCodexResetCredit)
                ? rows.FindAll(row => !row.IsCodexResetCredit)
                : null;

        internal static IReadOnlyList<(string Label, bool HasGlyph)> BuildRowSummaryForTesting(
            UsageResult result,
            UsageSnapshot usage)
            => BuildRows(result, usage).Select(row => (row.Label, row.GlyphData is not null)).ToList();

        internal static IReadOnlyList<string> BuildRowLabelsForTesting(UsageResult result, UsageSnapshot usage,
            bool hideCodexResetCredits = false)
        {
            var rows = BuildRows(result, usage);
            return ((hideCodexResetCredits ? WithoutCodexResetCredits(rows) : null) ?? rows)
                .Select(row => row.Label).ToList();
        }

        internal static IReadOnlyList<string> BuildRowDisplayLabelsForTesting(UsageResult result, UsageSnapshot usage,
            bool hideCodexResetCredits = false)
        {
            var rows = BuildRows(result, usage);
            return ((hideCodexResetCredits ? WithoutCodexResetCredits(rows) : null) ?? rows)
                .Select(LocalizedRowLabel).ToList();
        }

        private static string? FormatResetGrantCountdown(DateTimeOffset? resetAt)
        {
            if (resetAt is not DateTimeOffset date) return null;
            var remaining = date - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero) return "now";
            int hours = (int)remaining.TotalHours;
            int minutes = remaining.Minutes;
            if (hours >= 24)
            {
                int days = hours / 24;
                int remainingHours = hours % 24;
                return remainingHours == 0 ? $"{days}d" : $"{days}d {remainingHours}h";
            }
            if (hours > 0) return minutes == 0 ? $"{hours}h" : $"{hours}h {minutes}m";
            return $"{minutes}m";
        }

        private static WidgetUsageRow WindowRow(string label, RateWindow window, string? glyphData = null)
        {
            bool included = window.IsIncluded;
            var (pace, paceTip, paceTick) = PaceFor(window, DateTimeOffset.UtcNow);
            return new WidgetUsageRow(
                CompactLabel(label),
                included ? WidgetSettingsService.DisplayPercent(window.UsedPercent) : 0,
                included ? WidgetSettingsService.FormatDisplayPercent(window.UsedPercent) : Loc.Get("Card_NotIncluded"),
                included ? window.ResetDescription : null,
                HasBar: included,
                GlyphData: glyphData,
                Pace: pace,
                PaceTip: paceTip,
                PaceTickPercent: paceTick,
                WindowMinutes: window.WindowMinutes,
                CanonicalLabel: label);
        }

        private static string WindowDisplayValue(RateWindow window)
            => window.IsIncluded
                ? WidgetSettingsService.FormatDisplayPercent(window.UsedPercent)
                : Loc.Get("Card_NotIncluded");

        /// <summary>Rows assumed for a provider whose usage has not been fetched yet.</summary>
        public const int AssumedRowCount = 2;

        /// <summary>
        /// How many rows this provider's tile would render. Used to price a provider against the pin
        /// budget before its tile exists, so the dashboard can tell a "short" provider from a "long" one.
        ///
        /// Mirrors the provider dispatch in <see cref="Apply"/> — the specialised displays build their own
        /// row sets rather than going through <see cref="BuildRows"/>, so both have to be consulted. Keep
        /// the two in step when a provider grows a new display path.
        /// </summary>
        public static int CountRenderedRows(UsageResult result)
        {
            if (!result.Ok || result.Fetch is not { } fetch)
                return AssumedRowCount;

            var usage = fetch.Usage;
            int count = result.Id switch
            {
                ProviderId.OpenCode =>
                    (WidgetSettingsService.IsRowVisible(result.Id, WidgetSettingsService.RowUsage) ? 1 : 0)
                    + (WidgetSettingsService.IsRowVisible(result.Id, WidgetSettingsService.RowBalance) ? 1 : 0),
                ProviderId.Cline => 1,
                ProviderId.Antigravity => CountAntigravityRows(usage),
                ProviderId.Copilot or ProviderId.Grok when usage.Cost is { Label: "Credits" } =>
                    CountCreditRows(result.Id, usage),
                _ => BuildRows(result, usage).Count,
            };

            return Math.Max(1, count);
        }

        private static int CountAntigravityRows(UsageSnapshot usage)
            => BuildAntigravityRows(usage).Count;

        private static List<WidgetUsageRow> BuildAntigravityRows(UsageSnapshot usage)
        {
            var rows = new List<WidgetUsageRow>();
            bool hasNonGeminiRows =
                (usage.Secondary != null && WidgetSettingsService.IsRowVisible(ProviderId.Antigravity, WidgetSettingsService.RowSecondary))
                || (usage.Monthly != null && WidgetSettingsService.IsRowVisible(ProviderId.Antigravity, WidgetSettingsService.RowMonthly));
            // Only prefix Gemini rows with the Gemini glyph when Other rows are also displayed.
            string? geminiGlyph = hasNonGeminiRows ? ProviderGlyphs.Gemini : null;

            // Keep short-window (5h) above Weekly to match Codex and Gemini taskbar ordering.
            if (usage.ModelSpecific != null && WidgetSettingsService.IsRowVisible(ProviderId.Antigravity, WidgetSettingsService.RowModelSpecific))
            {
                rows.Add(WindowRow("5h", usage.ModelSpecific, geminiGlyph));
            }
            if (usage.HasPrimaryWindow && WidgetSettingsService.IsRowVisible(ProviderId.Antigravity, WidgetSettingsService.RowPrimary))
            {
                rows.Add(WindowRow("Weekly", usage.Primary, geminiGlyph));
            }
            if (usage.Monthly != null && WidgetSettingsService.IsRowVisible(ProviderId.Antigravity, WidgetSettingsService.RowMonthly))
            {
                rows.Add(WindowRow("5h", usage.Monthly, ProviderGlyphs.GeminiBarred));
            }
            if (usage.Secondary != null && WidgetSettingsService.IsRowVisible(ProviderId.Antigravity, WidgetSettingsService.RowSecondary))
            {
                rows.Add(WindowRow("Weekly", usage.Secondary, ProviderGlyphs.GeminiBarred));
            }
            if (WidgetSettingsService.IsRowVisible(ProviderId.Antigravity, WidgetSettingsService.RowExtra))
            {
                foreach (var extra in usage.ExtraRateWindows)
                {
                    rows.Add(WindowRow(extra.Title, extra.Window, geminiGlyph));
                }
            }
            return rows;
        }

        private static int CountCreditRows(ProviderId id, UsageSnapshot usage)
            => (WidgetSettingsService.IsRowVisible(id, WidgetSettingsService.RowCredits) ? 1 : 0)
            + (usage.AdditionalUsage is { Enabled: true }
                && WidgetSettingsService.IsRowVisible(id, WidgetSettingsService.RowAdditionalUsage) ? 1 : 0);

        private static bool ShouldShowCodexCredits(UsageSnapshot usage, CostSnapshot credits)
        {
            if (WidgetSettingsService.TryGetRowVisibilityOverride(ProviderId.Codex, WidgetSettingsService.RowCredits, out bool userVisible))
                return userVisible;

            return credits.IsUncapped || credits.Amount > 0 || !IsNormalCodexPlan(usage.LoginMethod);
        }

        private static bool IsNormalCodexPlan(string? plan)
        {
            var normalized = (plan ?? string.Empty).Trim().ToLowerInvariant();
            return normalized is "free" or "plus"
                || normalized.StartsWith("pro", StringComparison.Ordinal);
        }

        private static List<WidgetUsageRow> BuildBaseRows(UsageResult result, UsageSnapshot usage)
        {
            var rows = new List<WidgetUsageRow>();
            // Skip the primary bar when the provider reported no session window (Codex org/Business):
            // otherwise the widget shows a bogus "Session 0%". Honor the window's Label override so
            // Claude Enterprise reads "Spend limit" instead of "Session".
            bool hasSession = usage.HasPrimaryWindow
                || (result.Id == ProviderId.Zai && usage.Cost is { Label: "Credits" });
            if (hasSession && WidgetSettingsService.IsRowVisible(result.Id, WidgetSettingsService.RowPrimary))
            {
                var primaryLabel = usage.Primary.Label ?? result.Provider?.SessionLabel ?? "Usage";
                if (!usage.Primary.IsIncluded)
                {
                    rows.Add(WindowRow(primaryLabel, usage.Primary));
                }
                else
                {
                    // Spend-limit meter (Claude Enterprise): show the money value "$9.27/$100.00" instead of a
                    // bare percent so it matches Codex's "used/limit credits". The bar still tracks used %.
                    string primaryValue = usage.Primary.ShowCostValue && usage.Cost is { } spend
                        ? FormatSpendValue(spend)
                        : WidgetSettingsService.FormatDisplayPercent(usage.Primary.UsedPercent);
                    var (primaryPace, primaryPaceTip, primaryPaceTick) = PaceFor(usage.Primary, DateTimeOffset.UtcNow);
                    rows.Add(new WidgetUsageRow(
                        CompactLabel(primaryLabel),
                        WidgetSettingsService.DisplayPercent(usage.Primary.UsedPercent),
                        primaryValue,
                        usage.Primary.ResetDescription,
                        Pace: primaryPace,
                        PaceTip: primaryPaceTip,
                        PaceTickPercent: primaryPaceTick,
                        WindowMinutes: usage.Primary.WindowMinutes,
                        CanonicalLabel: primaryLabel));
                }
            }
            if (usage.Secondary != null && WidgetSettingsService.IsRowVisible(result.Id, WidgetSettingsService.RowSecondary))
            {
                var secondaryLabel = result.Provider?.WeeklyLabel ?? "Usage";
                rows.Add(WindowRow(secondaryLabel, usage.Secondary));
            }
            if (usage.ModelSpecific != null && WidgetSettingsService.IsRowVisible(result.Id, WidgetSettingsService.RowModelSpecific))
            {
                rows.Add(WindowRow(usage.ModelSpecific.Label ?? ModelSpecificLabel(result.Id), usage.ModelSpecific));
            }
            if (usage.Monthly != null && WidgetSettingsService.IsRowVisible(result.Id, WidgetSettingsService.RowMonthly))
            {
                rows.Add(WindowRow("Monthly", usage.Monthly));
            }

            return rows;
        }

        /// <summary>
        /// Cursor widget rows: plan meters plus each named extra (e.g. Grok Bot) with per-row visibility.
        /// </summary>
        private static List<WidgetUsageRow> BuildCursorRows(UsageResult result, UsageSnapshot usage)
        {
            var rows = new List<WidgetUsageRow>();

            if (usage.Secondary != null && WidgetSettingsService.IsRowVisible(result.Id, WidgetSettingsService.RowSecondary))
                rows.Add(WindowRow(result.Provider?.WeeklyLabel ?? "Build Models", usage.Secondary));

            if (usage.ModelSpecific != null && WidgetSettingsService.IsRowVisible(result.Id, WidgetSettingsService.RowModelSpecific))
                rows.Add(WindowRow(ModelSpecificLabel(result.Id), usage.ModelSpecific));

            if (WidgetSettingsService.IsRowVisible(result.Id, WidgetSettingsService.RowPrimary))
                rows.Add(WindowRow(result.Provider?.SessionLabel ?? "Total usage", usage.Primary));

            foreach (var extra in usage.ExtraRateWindows)
            {
                var rowId = WidgetSettingsService.RowIdForNamedExtra(result.Id, extra);
                if (WidgetSettingsService.IsRowVisible(result.Id, rowId))
                    rows.Add(WindowRow(extra.Title, extra.Window));
            }

            return rows;
        }

        private void ApplyZenDisplay(UsageResult result, UsageSnapshot usage, bool providerChanged = false)
        {
            _forcePercentagesOnly = true;
            var balanceText = usage.Secondary?.ResetDescription;
            var rows = new List<WidgetUsageRow>();
            if (WidgetSettingsService.IsRowVisible(ProviderId.OpenCode, WidgetSettingsService.RowUsage))
            {
                rows.Add(new WidgetUsageRow("Usage", 0, usage.Cost?.Display ?? "--", HasBar: false));
            }
            if (WidgetSettingsService.IsRowVisible(ProviderId.OpenCode, WidgetSettingsService.RowBalance))
            {
                rows.Add(new WidgetUsageRow("Balance", 0, balanceText != null ? "$" + balanceText.Split(' ')[0] : "--", HasBar: false));
            }
            _rows = rows;
            if (_rows.Count == 0)
            {
                SetActiveToolVisible(false);
                return;
            }
            RenderRows();
            AnimateRender(!_hasRevealed, providerSwitch: providerChanged);

            ToolTipService.SetToolTip(this,
                $"{WidgetTooltipTitle(result.DisplayName, result.Source)} · {usage.LoginMethod}\n" +
                $"{Loc.Get("Widget_Usage")}: {usage.Cost?.Display ?? "--"}\n" +
                $"{Loc.Get("Widget_Balance")}: {(balanceText != null ? "$" + balanceText.Split(' ')[0] : "--")}" +
                WidgetUsageHistoryTooltipLine(usage.UsageHistory) +
                StaleTooltipLine(result));
        }

        /// <summary>
        /// Cline usage-billing: pay-as-you-go credit balance, laid out like the OpenCode Zen block.
        /// The 5h/weekly/monthly percent windows don't apply here (that's ClinePass), so we show the
        /// remaining balance as a single tight row. Label is "Balance" (not "Credits") to avoid the
        /// oversized credit-meter value column that would push the amount to the far edge.
        /// </summary>
        private void ApplyClineCreditsDisplay(UsageResult result, UsageSnapshot usage, bool providerChanged = false)
        {
            _forcePercentagesOnly = true;
            _rows = new List<WidgetUsageRow>
            {
                new WidgetUsageRow("Balance", 0, usage.Cost?.Display ?? "--", HasBar: false),
            };
            RenderRows();
            AnimateRender(!_hasRevealed, providerSwitch: providerChanged);

            ToolTipService.SetToolTip(this,
                $"{WidgetTooltipTitle(result.DisplayName, result.Source)} · {usage.LoginMethod}\n" +
                $"{Loc.Get("Widget_CreditBalance")}: {usage.Cost?.Display ?? "--"}" +
                WidgetUsageHistoryTooltipLine(usage.UsageHistory) +
                StaleTooltipLine(result));
        }

        private void ApplyCreditsDisplay(UsageResult result, UsageSnapshot usage, CostSnapshot credits, bool providerChanged = false)
        {
            double limit = credits.Limit ?? 0;
            double remaining = credits.Amount;
            double used = Math.Max(0, limit - remaining);
            double usedPercent = limit <= 0 ? 0 : Math.Clamp(used / limit * 100, 0, 100);
            string value = $"{FormatCreditCount(used)}/{FormatCreditCount(limit)}";

            var widgetName = WidgetDisplayName(result.DisplayName);
            var rows = new List<WidgetUsageRow>();
            if (WidgetSettingsService.IsRowVisible(result.Id, WidgetSettingsService.RowCredits))
            {
                rows.Add(new WidgetUsageRow(
                    "Credits",
                    usedPercent,
                    value,
                    usage.Primary.ResetDescription));
            }

            if (usage.AdditionalUsage is { Enabled: true } additional && WidgetSettingsService.IsRowVisible(result.Id, WidgetSettingsService.RowAdditionalUsage))
            {
                double spendPercent = additional.BudgetUsd is > 0
                    ? Math.Clamp(additional.SpentUsd / additional.BudgetUsd.Value * 100, 0, 100)
                    : 0;
                rows.Add(new WidgetUsageRow(
                    "Add'l usage",
                    spendPercent,
                    additional.SpendText,
                    additional.StatusText,
                    HasBar: false));
            }

            _rows = rows;
            if (_rows.Count == 0)
            {
                SetActiveToolVisible(false);
                return;
            }
            RenderRows();
            SetBars();
            AnimateRender(!_hasRevealed, providerSwitch: providerChanged);

            var plan = FormatPlanLabel(result.Id, widgetName, usage.LoginMethod);
            var creditsLine = $"{Loc.Get("Dashboard_Credits")}: {value} ({Loc.Format("Card_CreditsRemaining", FormatCreditCount(remaining))})";
            var tooltip = string.IsNullOrEmpty(plan)
                ? $"{WidgetTooltipTitle(widgetName, result.Source)}\n{creditsLine}"
                : $"{WidgetTooltipTitle(widgetName, result.Source)} · {plan}\n{creditsLine}";
            if (usage.AdditionalUsage is { Enabled: true } addl)
                tooltip += $"\n{Loc.Get("Dashboard_AdditionalUsage")}: {addl.StatusText} ({addl.SpendText})";
            if (usage.Primary.ResetDescription is { } resetDesc)
                tooltip += $"\n{Loc.Format("Card_ResetsIn", resetDesc)}";
            if (usage.Pricing is { } pricingState)
                tooltip += $"\n{pricingState.Display}";
            tooltip += WidgetUsageHistoryTooltipLine(usage.UsageHistory);
            tooltip += StaleTooltipLine(result);
            ToolTipService.SetToolTip(this, tooltip);
        }

        /// <summary>
        /// Width reserve for a "used/limit" credits value, so the column doesn't twitch as the used side
        /// grows. Sized from the tile's OWN limit — the used side can never be wider than the limit — rather
        /// than from a fixed worst case: reserving room for "10,000/10,000" on a plan whose limit is 300
        /// padded the tile by tens of pixels of permanent dead space, which on a crowded taskbar was enough
        /// to cost the provider its tile entirely.
        /// </summary>
        internal static string CreditValueSample(string value)
        {
            int slash = value.IndexOf('/');
            if (slash <= 0 || slash == value.Length - 1)
                return value;

            var limit = value[(slash + 1)..];
            return new string('0', limit.Length) + "/" + limit;
        }

        private static string FormatCreditCount(double value)
            => value.ToString(value % 1 == 0 ? "N0" : "N1", CultureInfo.InvariantCulture);

        /// <summary>Compact "used / limit" money string for a spend-limit meter, e.g. "$9.27/$100".
        /// Space-free to fit the widget's narrow value column.</summary>
        private static string FormatSpendValue(CostSnapshot cost)
        {
            string Money(double v)
            {
                string n = v.ToString(v % 1 == 0 ? "N0" : "N2", CultureInfo.InvariantCulture);
                return string.Equals(cost.Currency, "USD", StringComparison.OrdinalIgnoreCase) ? $"${n}" : $"{n} {cost.Currency}";
            }
            return cost.Limit is { } limit ? $"{Money(cost.Amount)}/{Money(limit)}" : Money(cost.Amount);
        }

        private static string WidgetCostTooltipLine(ProviderId id, CostSnapshot? cost)
        {
            if (cost is null)
                return string.Empty;

            if (id == ProviderId.Codex && cost.Label == "Credits")
            {
                if (cost.IsUncapped)
                    return $"\n{Loc.Get("Widget_Credits")}: {Loc.Format("Widget_CreditsUsedNoCap", FormatCreditCount(cost.Amount))}";

                if (cost.Amount <= 0)
                    return string.Empty;

                return $"\n{Loc.Get("Dashboard_Credits")}: {Loc.Format("Card_CreditsRemaining", FormatCreditCount(cost.Amount))}";
            }

            return $"\n{LocalizeWidgetLabel(cost.Label)}: {cost.Display}";
        }

        internal static string WidgetUsageHistoryTooltipLine(UsageHistory? history)
        {
            if (history?.Today is not { } today || today.Tokens == 0 && today.EstimatedCostUsd is null)
                return string.Empty;

            var tokens = FormatHistoryTokens(today.Tokens);
            if (today.EstimatedCostUsd is not { } cost)
                return "\n" + Loc.Format("Widget_TodayNoCost", tokens);

            var estimateMarker = today.EstimateComplete ? string.Empty : "*";
            return "\n" + Loc.Format("Widget_TodayEstimated", $"{cost:F2}", estimateMarker, tokens);
        }

        private static string FormatHistoryTokens(ulong tokens)
        {
            if (tokens >= 1_000_000_000) return Loc.Format("History_TokensFormatted", $"{tokens / 1_000_000_000d:0.#}B");
            if (tokens >= 1_000_000) return Loc.Format("History_TokensFormatted", $"{tokens / 1_000_000d:0.#}M");
            if (tokens >= 1_000) return Loc.Format("History_TokensFormatted", $"{tokens / 1_000d:0.#}K");
            return Loc.Format("History_TokensFormatted", $"{tokens:N0}");
        }

        private static string WidgetResetCreditsTooltipLine(ResetCreditsSnapshot? resetCredits)
        {
            if (resetCredits is null)
                return string.Empty;

            var lines = new List<string>
            {
                Loc.Format("Widget_ResetCreditsHeader", resetCredits.AvailableCount.ToString("N0", CultureInfo.InvariantCulture)),
            };
            if (resetCredits.CachedAt is { } cachedAt)
                lines.Add(Loc.Format("Widget_ResetCreditsCached", $"{cachedAt.ToLocalTime():g}"));

            int shown = 0;
            for (int i = 0; i < resetCredits.Credits.Count && shown < 3; i++)
            {
                var credit = resetCredits.Credits[i];
                string granted = FormatLocalDateTime(credit.GrantedAt);
                string expires = FormatLocalDateTime(credit.ExpiresAt);
                lines.Add(Loc.Format("Widget_ResetCreditLine", shown + 1, granted, expires));
                shown++;
            }

            if (resetCredits.Credits.Count > shown)
                lines.Add(Loc.Format("Widget_MoreResetCredits", resetCredits.Credits.Count - shown));

            return "\n" + string.Join("\n", lines);
        }

        private void ApplyAntigravityDisplay(UsageResult result, UsageSnapshot usage, bool providerChanged = false)
        {
            _rows = BuildAntigravityRows(usage);
            if (_rows.Count == 0)
            {
                SetActiveToolVisible(false);
                return;
            }
            RenderRows();
            AnimateRender(!_hasRevealed, providerSwitch: providerChanged);

            var plan = FormatPlanLabel(ProviderId.Antigravity, "Antigravity", usage.LoginMethod);
            var title = WidgetTooltipTitle("Antigravity", result.Source);
            // Header and body are built separately because `cond ? a : b + c` binds the concatenation to
            // the false branch only — inlining these dropped the whole body whenever plan was empty.
            var header = string.IsNullOrEmpty(plan) ? $"{title}\n" : $"{title} · {plan}\n";
            var body = BuildAntigravityQuotaTooltip(usage,
                WidgetSettingsService.IsRowVisible(ProviderId.Antigravity, WidgetSettingsService.RowExtra));
            ToolTipService.SetToolTip(
                this,
                header + body + WidgetUsageHistoryTooltipLine(usage.UsageHistory) + StaleTooltipLine(result));
        }

        internal static string BuildAntigravityTooltipBody(UsageSnapshot usage)
            => BuildAntigravityQuotaTooltip(
                usage,
                WidgetSettingsService.IsRowVisible(ProviderId.Antigravity, WidgetSettingsService.RowExtra));

        internal static string BuildAntigravityQuotaTooltip(UsageSnapshot usage, bool showExtras)
        {
            var lines = new List<string>();
            string weekly = Loc.Get("Widget_Weekly");
            string other = Loc.Get("Widget_Other");
            if (usage.ModelSpecific is { } model)
                lines.Add(FormatWindow("Gemini 5h", model));
            if (usage.HasPrimaryWindow)
                lines.Add(FormatWindow($"Gemini {weekly}", usage.Primary));
            if (usage.Monthly is { } monthly)
                lines.Add(FormatWindow($"{other} 5h", monthly));
            if (usage.Secondary is { } secondary)
                lines.Add(FormatWindow($"{other} {weekly}", secondary));
            if (showExtras)
            {
                foreach (var extra in usage.ExtraRateWindows)
                    lines.Add(FormatWindow(extra.Title, extra.Window));
            }

            return string.Join("\n", lines);

            static string FormatWindow(string title, RateWindow window)
                => $"{title}: {WindowDisplayValue(window)}" +
                   (window.IsIncluded && window.ResetDescription is { } reset
                       ? " " + Loc.Format("Widget_ResetsParenthetical", reset)
                       : "");
        }

        private void OnWidgetSettingsChanged(object? sender, EventArgs e)
        {
            // Discovery raises Changed from fetch threads; an exception here would also skip later subscribers.
            if (!DispatcherQueue.HasThreadAccess)
            {
                DispatcherQueue.TryEnqueue(() => OnWidgetSettingsChanged(sender, e));
                return;
            }

            if (_lastResult is { } result)
                Apply(result, force: true);
            else
                RenderRows();
        }

        /// <summary>
        /// Slides this tile into its new position from <paramref name="fromOffsetX"/> logical px away.
        ///
        /// The tiles occupy fixed slots and providers are re-assigned between them, so a re-order is really
        /// a content swap. Starting each tile at the offset where its provider used to sit and easing that
        /// back to zero turns the swap into what the eye expects: the existing tiles travel sideways and
        /// the newcomer arrives from the edge.
        /// </summary>
        public void AnimateSlide(double fromOffsetX)
        {
            // Storyboard Stop/retarget/Begin against a tile whose visual tree was just torn down (widget
            // recreate, DPI change) raises XAML exceptions that can escalate to stowed exceptions and kill
            // the dispatcher thread — issue #70's silent widget death. A cosmetic slide is never worth the
            // UI thread: degrade to no animation and let the next layout pass retry.
            try
            {
                _slideStoryboard?.Stop();

                // The RESTING value is written before starting, and the animation supplies the offset through
                // its From. Storyboard.Stop reverts a property to its local value, so a slide interrupted by the
                // next layout pass — which happens constantly, the layout is recomputed on every usage publish —
                // lands at zero instead of stranding the tile at the offset it started from.
                if (_isVerticalLayout)
                    RootTranslate.Y = 0;
                else
                    RootTranslate.X = 0;

                // Storyboard and animation are built once and re-aimed, not rebuilt. These run on every layout
                // pass across every tile, and a fresh Storyboard + DoubleAnimation + CubicEase per pass was
                // steady garbage for the life of the process.
                if (_slideStoryboard is null)
                {
                    _slideAnimation = CreateDoubleAnimation(RootTranslate, _isVerticalLayout ? "Y" : "X", fromOffsetX, 0, SlideMilliseconds);
                    _slideStoryboard = new Storyboard();
                    _slideStoryboard.Children.Add(_slideAnimation);
                }

                _slideAnimation!.From = fromOffsetX;
                _slideStoryboard.Begin();
            }
            catch (Exception ex)
            {
                // A storyboard that failed against a torn-down visual must not be reused. Otherwise every
                // later health/layout pass hits the same invalid target and the tile can remain stranded at
                // its in-flight offset forever.
                _slideStoryboard = null;
                _slideAnimation = null;
                try
                {
                    if (_isVerticalLayout)
                        RootTranslate.Y = 0;
                    else
                        RootTranslate.X = 0;
                }
                catch { }
                TaskbarQuota.Diagnostics.Log.Warning(ex, "[widget] slide animation skipped");
            }
        }

        /// <summary>
        /// Whether a render that skips the cross-fade still has to put the tile on screen outright.
        ///
        /// True exactly when this is the tile's first render: the root ships at Opacity 0, and the reveal is
        /// the only thing that raises it. Provider seeding happens before the layout pass marks the slot
        /// visible, so consulting the pre-layout visibility flag here can leave the tile permanently
        /// transparent. The synchronous layout pass still collapses any slot that should not be shown.
        /// </summary>
        internal static bool ShouldRevealWithoutTransition(bool isFirstReveal)
            => isFirstReveal;

        private void AnimateRender(bool isFirstReveal, bool providerSwitch = false)
        {
            if (SuppressNextTransition)
            {
                SuppressNextTransition = false;
                Panel.Opacity = RestingPanelOpacity;

                // Suppressing the cross-fade must not swallow the first reveal. Root ships at Opacity 0 and
                // only the reveal raises it, so a tile seeded from the boot snapshot (which suppresses the
                // transition) used to stay fully transparent for the life of the process: measured, laid
                // out, Visible, and painting nothing. Show it outright instead — skipping the fade is the
                // whole point of the suppression, showing it is not.
                if (ShouldRevealWithoutTransition(isFirstReveal))
                {
                    Root.Opacity = 1;
                    RootTranslate.Y = 0;
                }

                _hasRevealed = true;
                return;
            }

            _hasRevealed = true;

            if (isFirstReveal)
                AnimateFirstReveal();
            else if (providerSwitch)
                AnimateProviderSwitch();
            else
                AnimateSoftRefresh();
        }

        // A provider switch rebuilds every row and usually resizes the host, so a hard content swap
        // reads as the whole widget flashing. Cross-fade the new content in (from fully hidden, not the
        // soft-refresh's partial dim) so the switch feels like a transition rather than a redraw.
        private void AnimateProviderSwitch()
        {
            Panel.Opacity = 0;
            AnimatePanelOpacity(from: 0, to: RestingPanelOpacity, milliseconds: 200);
        }

        private void AnimateFirstReveal()
        {
            Root.Opacity = 0;
            RootTranslate.Y = 4;

            AnimateVisibility(toOpacity: _isActiveToolVisible ? 1 : 0, toOffset: _isActiveToolVisible ? 0 : 4, milliseconds: 260);
        }

        private void AnimateSoftRefresh()
        {
            // A refresh replaces the row elements in-place. Dimming the entire panel here made every
            // quota poll flash, especially when providers publish a stale snapshot followed by a live
            // result a moment later. Keep the resting opacity stable; first reveal and provider switches
            // still use their dedicated transitions.
            Panel.Opacity = RestingPanelOpacity;
        }

        /// <summary>
        /// Runs the shared Panel.Opacity storyboard. Both callers fire on ordinary usage publishes, so the
        /// storyboard is built once and re-aimed rather than reallocated per refresh.
        /// </summary>
        private void AnimatePanelOpacity(double from, double to, int milliseconds)
        {
            try
            {
                _softRefreshStoryboard?.Stop();
                if (_softRefreshStoryboard is null)
                {
                    _softRefreshAnimation = CreateDoubleAnimation(Panel, "Opacity", from, to, milliseconds);
                    _softRefreshStoryboard = new Storyboard();
                    _softRefreshStoryboard.Children.Add(_softRefreshAnimation);
                }

                _softRefreshAnimation!.From = from;
                _softRefreshAnimation.To = to;
                _softRefreshAnimation.Duration = new Duration(TimeSpan.FromMilliseconds(milliseconds));
                _softRefreshStoryboard.Begin();
            }
            catch (Exception ex)
            {
                _softRefreshStoryboard = null;
                _softRefreshAnimation = null;
                try { Panel.Opacity = to; } catch { }
                TaskbarQuota.Diagnostics.Log.Warning(ex, "[widget] panel animation skipped");
            }
        }

        /// <summary>
        /// The opacity the panel must settle at for the result currently shown. A DoubleAnimation's final
        /// To value becomes the property's resting value, so every animation that touches Panel.Opacity has
        /// to end here or it animates away the stale-snapshot dimming applied in Apply (#21).
        /// </summary>
        private double RestingPanelOpacity => _lastResult?.IsStale == true ? StaleOpacity : 1.0;

        private void AnimateVisibility(double toOpacity, double toOffset, int milliseconds)
        {
            try
            {
                double fromOpacity = Root.Opacity;
                double fromOffset = RootTranslate.Y;

                _visibilityStoryboard?.Stop();
                // Same rule as AnimateSlide: park the local values at the destination and let the animation
                // supply the start through From, so an interrupted transition can never leave a tile stuck
                // invisible or offset.
                Root.Opacity = toOpacity;
                RootTranslate.Y = toOffset;

                if (_visibilityStoryboard is null)
                {
                    _visibilityOpacity = CreateDoubleAnimation(Root, "Opacity", fromOpacity, toOpacity, milliseconds);
                    _visibilityOffset = CreateDoubleAnimation(RootTranslate, "Y", fromOffset, toOffset, milliseconds);
                    _visibilityStoryboard = new Storyboard();
                    _visibilityStoryboard.Children.Add(_visibilityOpacity);
                    _visibilityStoryboard.Children.Add(_visibilityOffset);
                }

                var duration = new Duration(TimeSpan.FromMilliseconds(milliseconds));
                _visibilityOpacity!.From = fromOpacity;
                _visibilityOpacity.To = toOpacity;
                _visibilityOpacity.Duration = duration;
                _visibilityOffset!.From = fromOffset;
                _visibilityOffset.To = toOffset;
                _visibilityOffset.Duration = duration;
                _visibilityStoryboard.Begin();
            }
            catch (Exception ex)
            {
                _visibilityStoryboard = null;
                _visibilityOpacity = null;
                _visibilityOffset = null;
                try { Root.Opacity = toOpacity; } catch { }
                try { RootTranslate.Y = toOffset; } catch { }
                TaskbarQuota.Diagnostics.Log.Warning(ex, "[widget] visibility animation skipped");
            }
        }

        /// <summary>
        /// Stops in-flight storyboards before the visual tree is destroyed. A storyboard whose target is
        /// already gone is a common source of stowed exception 0xc000027b (issue #70).
        /// </summary>
        internal void StopAnimations()
        {
            StopStoryboard(ref _slideStoryboard);
            _slideAnimation = null;
            StopStoryboard(ref _visibilityStoryboard);
            _visibilityOpacity = null;
            _visibilityOffset = null;
            StopStoryboard(ref _softRefreshStoryboard);
            _softRefreshAnimation = null;
        }

        private static void StopStoryboard(ref Storyboard? storyboard)
        {
            try { storyboard?.Stop(); }
            catch { }
            storyboard = null;
        }

        private static DoubleAnimation CreateDoubleAnimation(
            DependencyObject target,
            string property,
            double from,
            double to,
            int milliseconds)
        {
            var animation = new DoubleAnimation
            {
                From = from,
                To = to,
                Duration = new Duration(TimeSpan.FromMilliseconds(milliseconds)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut },
                EnableDependentAnimation = true,
            };
            Storyboard.SetTarget(animation, target);
            Storyboard.SetTargetProperty(animation, property);
            return animation;
        }

        private void RenderRows()
        {
            _alternateResetWidth = null;
            var mode = _forcePercentagesOnly ? WidgetDisplayMode.PercentagesOnly : WidgetSettingsService.Current;
            var density = WidgetSettingsService.CurrentDensity;

            ClearDynamicContent();
            var rows = CurrentRows();

            if (_isVerticalLayout)
            {
                RenderVerticalRows(rows, mode, density);
                ApplyTaskbarForeground();
                SetBars();
                DesiredLogicalWidth = CalculateVerticalDesiredHeight(rows, mode, density, _verticalColumnWidth);
                DesiredHostWidthChanged?.Invoke(DesiredLogicalWidth);
                return;
            }

            ConfigureStaticColumns(mode, density);

            bool showBars = mode is WidgetDisplayMode.BarsOnly or WidgetDisplayMode.BarsAndPercentages;
            bool showPercentages = mode is WidgetDisplayMode.PercentagesOnly or WidgetDisplayMode.BarsAndPercentages;
            double barWidth = mode == WidgetDisplayMode.BarsAndPercentages
                ? BarWidthBarsAndPercentages
                : BarWidthBarsOnly;

            int groups = (rows.Count + MaxRowsPerGroup - 1) / MaxRowsPerGroup;
            for (int group = 0; group < groups; group++)
            {
                int groupStart = group * MaxRowsPerGroup;
                int groupCount = Math.Min(MaxRowsPerGroup, rows.Count - groupStart);
                // Only a tile that holds ONE row overall gets the full-height treatment (the Grok/Copilot
                // credits meter). A trailing lone row in a multi-group tile stays on the top line, level
                // with the first row of the group beside it — centring it there just reads as misaligned.
                bool isSingleRowGroup = rows.Count == 1 && groupCount == 1;
                var layout = CalculateLayoutMetrics(rows, mode, density, group);
                int firstColumn = AppendGroupColumns(mode, density, layout);
                for (int r = 0; r < groupCount; r++)
                {
                    AddRow(
                        rows[groupStart + r],
                        mode,
                        density,
                        isSingleRowGroup ? 0 : r,
                        firstColumn,
                        layout.IncludeLabelColumn,
                        layout.IncludeResetColumn,
                        showBars,
                        showPercentages,
                        barWidth,
                        isSingleRowGroup);
                }
            }

            ApplyTaskbarForeground();
            SetBars();
            DesiredLogicalWidth = CalculateDesiredWidth(rows, mode, density);
            DesiredHostWidthChanged?.Invoke(DesiredLogicalWidth);
        }

        private void ClearDynamicContent()
        {
            _renderedRows.Clear();
            for (int i = Panel.Children.Count - 1; i >= 0; i--)
            {
                if (Panel.Children[i] != BadgeHost)
                    Panel.Children.RemoveAt(i);
            }

            while (Panel.ColumnDefinitions.Count > 1)
                Panel.ColumnDefinitions.RemoveAt(1);
        }

        private static bool IsCompactDensity(WidgetDensityMode density)
            => density is WidgetDensityMode.Compact or WidgetDensityMode.UltraCompact;

        private static int ColumnSpacingFor(WidgetDensityMode density)
            => IsCompactDensity(density) ? PanelColumnSpacingCompact : PanelColumnSpacing;

        private static Thickness RootPaddingFor(WidgetDensityMode density)
            => IsCompactDensity(density) ? new Thickness(2, 3, 2, 3) : new Thickness(4, 3, 4, 3);

        private static int IconHostSizeFor(WidgetDisplayMode mode, WidgetDensityMode density)
            => (mode == WidgetDisplayMode.PercentagesOnly, IsCompactDensity(density)) switch
            {
                (true, true) => IconHostSizePercentagesOnlyCompact,
                (true, false) => IconHostSizePercentagesOnly,
                (false, true) => IconHostSizeBarsCompact,
                (false, false) => IconHostSizeBars,
            };

        private void ConfigureStaticColumns(WidgetDisplayMode mode, WidgetDensityMode density)
        {
            bool compact = IsCompactDensity(density);
            Root.Padding = RootPaddingFor(density);
            Panel.ColumnSpacing = ColumnSpacingFor(density);
            Panel.RowSpacing = 3;
            Panel.RowDefinitions[0].Height = new GridLength(17);
            Panel.RowDefinitions[1].Height = new GridLength(17);
            int iconSize = IconHostSizeFor(mode, density);
            double hostBadgeSize = compact ? HostBadgeSizeCompact : HostBadgeSizeNormal;
            IconColumn.Width = new GridLength(iconSize);
            BadgeHost.Width = iconSize;
            BadgeHost.Height = iconSize;
            BadgeHost.Margin = new Thickness(0);
            BadgeGlyphBox.Width = IconGlyphSize;
            BadgeGlyphBox.Height = IconGlyphSize;
            HostBadgeBox.Width = hostBadgeSize;
            HostBadgeBox.Height = hostBadgeSize;
            HostBadgeBox.CornerRadius = new CornerRadius(hostBadgeSize / 2.0);
            Grid.SetRow(BadgeHost, 0);
            Grid.SetRowSpan(BadgeHost, 2);
            Grid.SetColumn(BadgeHost, 0);
        }

        private static (double HorizontalPad, double VerticalPad, int BadgeSize, double GlyphSize, double BadgeGap, double RowSpacing) VerticalChromeFor(WidgetDensityMode density)
            => density switch
            {
                WidgetDensityMode.UltraCompact => (4, 5, 22, 16, 4, 4),
                WidgetDensityMode.Compact => (4, 6, 24, 18, 5, 5),
                _ => (4, 7, 24, 18, 6, 6),
            };

        private void RenderVerticalRows(
            IReadOnlyList<WidgetUsageRow> rows,
            WidgetDisplayMode mode,
            WidgetDensityMode density)
        {
            var (hPad, vPad, badgeSize, glyphSize, badgeGap, rowSpacing) = VerticalChromeFor(density);
            double innerWidth = Math.Max(28, _verticalColumnWidth - (hPad * 2));

            Root.Padding = new Thickness(hPad, vPad, hPad, vPad);
            Panel.ColumnSpacing = 0;
            Panel.RowSpacing = 0;
            Panel.RowDefinitions[0].Height = GridLength.Auto;
            Panel.RowDefinitions[1].Height = GridLength.Auto;
            IconColumn.Width = new GridLength(innerWidth);

            double hostBadgeSize = HostBadgeSizeCompact;
            BadgeHost.Width = badgeSize;
            BadgeHost.Height = badgeSize;
            BadgeHost.Margin = new Thickness(0, 0, 0, badgeGap);
            BadgeGlyphBox.Width = glyphSize;
            BadgeGlyphBox.Height = glyphSize;
            HostBadgeBox.Width = hostBadgeSize;
            HostBadgeBox.Height = hostBadgeSize;
            HostBadgeBox.CornerRadius = new CornerRadius(hostBadgeSize / 2.0);
            Grid.SetRow(BadgeHost, 0);
            Grid.SetRowSpan(BadgeHost, 1);
            Grid.SetColumn(BadgeHost, 0);

            if (ShouldUseVerticalBarMeters(rows, mode))
            {
                var metersGrid = BuildVerticalBarMetersGrid(rows, density, innerWidth);
                Grid.SetRow(metersGrid, 1);
                Grid.SetRowSpan(metersGrid, 1);
                Grid.SetColumn(metersGrid, 0);
                Panel.Children.Add(metersGrid);
                return;
            }

            bool showBars = mode is WidgetDisplayMode.BarsOnly or WidgetDisplayMode.BarsAndPercentages;
            bool showPercentages = mode is WidgetDisplayMode.PercentagesOnly or WidgetDisplayMode.BarsAndPercentages;
            bool showReset = density != WidgetDensityMode.UltraCompact;
            double barHeight = mode == WidgetDisplayMode.BarsOnly ? VerticalBarHeightBarsOnly : VerticalBarHeight;
            double barWidth = Math.Max(20, innerWidth - 2);

            var rowsStack = new StackPanel
            {
                Orientation = Orientation.Vertical,
                Spacing = rowSpacing,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };

            foreach (var usageRow in rows)
            {
                var block = BuildVerticalRowBlock(
                    usageRow, mode, density, innerWidth, barWidth, barHeight,
                    showBars, showPercentages, showReset);
                rowsStack.Children.Add(block);
            }

            Grid.SetRow(rowsStack, 1);
            Grid.SetRowSpan(rowsStack, 1);
            Grid.SetColumn(rowsStack, 0);
            Panel.Children.Add(rowsStack);
        }

        private StackPanel BuildVerticalRowBlock(
            WidgetUsageRow usageRow,
            WidgetDisplayMode mode,
            WidgetDensityMode density,
            double innerWidth,
            double barWidth,
            double barHeight,
            bool showBars,
            bool showPercentages,
            bool showReset)
        {
            var block = new StackPanel
            {
                Orientation = Orientation.Vertical,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Spacing = 0,
            };

            string labelText = VerticalLabelText(usageRow, density);
            bool hasLabelText = !string.IsNullOrEmpty(labelText);
            bool hasGlyph = usageRow.GlyphData is not null;
            bool showLabel = hasLabelText || hasGlyph;
            bool showValue = showPercentages || !usageRow.HasBar;

            FrameworkElement? labelElement = null;
            if (showLabel)
            {
                if (hasGlyph)
                {
                    var icon = CreateNormalizedGlyph(
                        usageRow.GlyphData!,
                        VerticalGlyphSize,
                        Foreground,
                        hasLabelText ? new Thickness(0, 0, 2, 0) : new Thickness(0));
                    if (hasLabelText)
                    {
                        var labelBlock = CreateVerticalText(labelText, 0.72, TextAlignment.Left, VerticalLabelFontSize);
                        labelElement = new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            HorizontalAlignment = HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center,
                            Children = { icon, labelBlock },
                        };
                    }
                    else
                    {
                        labelElement = icon;
                    }
                }
                else
                {
                    labelElement = CreateVerticalText(labelText, 0.72, TextAlignment.Center, VerticalLabelFontSize);
                }
            }

            var valueBlock = CreateVerticalText(
                usageRow.Value,
                0.96,
                TextAlignment.Center,
                VerticalValueFontSize,
                Microsoft.UI.Text.FontWeights.SemiBold);
            valueBlock.Foreground = Foreground;

            bool inlineHeader = showLabel && showValue
                && VerticalFitsInline(labelText, hasGlyph, usageRow.Value, innerWidth);

            bool hasHeader = false;
            if (inlineHeader && labelElement is not null)
            {
                hasHeader = true;
                if (labelElement is TextBlock lt)
                {
                    lt.TextAlignment = TextAlignment.Left;
                    lt.HorizontalAlignment = HorizontalAlignment.Left;
                }
                else if (labelElement is StackPanel lp)
                {
                    lp.HorizontalAlignment = HorizontalAlignment.Left;
                }

                valueBlock.TextAlignment = TextAlignment.Right;
                valueBlock.HorizontalAlignment = HorizontalAlignment.Right;

                var headerGrid = new Grid
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    ColumnSpacing = 1,
                };
                headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                Grid.SetColumn(labelElement, 0);
                Grid.SetColumn(valueBlock, 1);
                headerGrid.Children.Add(labelElement);
                headerGrid.Children.Add(valueBlock);
                block.Children.Add(headerGrid);
            }
            else
            {
                if (showLabel && labelElement is not null)
                {
                    hasHeader = true;
                    labelElement.HorizontalAlignment = HorizontalAlignment.Center;
                    block.Children.Add(labelElement);
                }

                if (showValue)
                {
                    hasHeader = true;
                    valueBlock.Margin = showLabel ? new Thickness(0, 1, 0, 0) : new Thickness(0);
                    block.Children.Add(valueBlock);
                }
            }

            var track = new Border { CornerRadius = new CornerRadius(barHeight / 2.0), Opacity = 0.28 };
            var bar = new Border
            {
                Background = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"],
                CornerRadius = new CornerRadius(barHeight / 2.0),
                HorizontalAlignment = HorizontalAlignment.Left,
                Width = 0,
            };
            if (showBars && usageRow.HasBar)
            {
                var barHost = new Grid
                {
                    Width = barWidth,
                    Height = barHeight,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = hasHeader ? new Thickness(0, 3, 0, 0) : new Thickness(0),
                };
                barHost.Children.Add(track);
                barHost.Children.Add(bar);
                if (usageRow.PaceTickPercent is { } tickPercent)
                {
                    const double tickWidth = 1.5;
                    double tickLeft = Math.Clamp(tickPercent, 0, 100) / 100d * barWidth - tickWidth / 2;
                    barHost.Children.Add(new Border
                    {
                        Width = tickWidth,
                        HorizontalAlignment = HorizontalAlignment.Left,
                        Margin = new Thickness(Math.Clamp(tickLeft, 0, Math.Max(0, barWidth - tickWidth)), 0, 0, 0),
                        Background = Foreground,
                        Opacity = 0.9,
                        IsHitTestVisible = false,
                    });
                }
                block.Children.Add(barHost);
            }

            TextBlock? resetBlock = null;
            if (showReset && !string.IsNullOrWhiteSpace(usageRow.ResetDescription))
            {
                string resetText = CompactResetDescription(LocalizeResetDescription(usageRow.ResetDescription)!);
                resetBlock = CreateVerticalText(resetText, 0.85, TextAlignment.Center, VerticalResetFontSize);
                resetBlock.Foreground = ResetBrush(usageRow.ResetDescription);
                resetBlock.Margin = new Thickness(0, 2.5, 0, 0);
                block.Children.Add(resetBlock);
            }

            _renderedRows.Add(new RenderedRow(usageRow, track, bar, barWidth, labelElement, valueBlock, resetBlock));
            return block;
        }

        private static TextBlock CreateVerticalText(
            string text,
            double opacity,
            TextAlignment alignment,
            double fontSize,
            Windows.UI.Text.FontWeight? weight = null) => new()
        {
            Text = text,
            FontFamily = new FontFamily("Segoe UI Variable Text"),
            FontSize = fontSize,
            FontWeight = weight ?? Microsoft.UI.Text.FontWeights.Normal,
            TextLineBounds = TextLineBounds.Tight,
            Opacity = opacity,
            TextAlignment = alignment,
            TextTrimming = TextTrimming.CharacterEllipsis,
            HorizontalAlignment = alignment switch
            {
                TextAlignment.Right => HorizontalAlignment.Right,
                TextAlignment.Left => HorizontalAlignment.Left,
                _ => HorizontalAlignment.Stretch,
            },
            VerticalAlignment = VerticalAlignment.Center,
        };

        internal static string VerticalLabelText(string label, WidgetDensityMode density, int? windowMinutes = null)
            => VerticalLabelText(label, density, windowMinutes, label);

        private static string VerticalLabelText(WidgetUsageRow row, WidgetDensityMode density)
            => VerticalLabelText(row.Label, density, row.WindowMinutes, LocalizedRowLabel(row));

        private static string VerticalLabelText(string label, WidgetDensityMode density, int? windowMinutes, string displayLabel)
        {
            if (density == WidgetDensityMode.UltraCompact)
            {
                return label switch
                {
                    "Session" or "5-hour" or "5h" or "Weekly" => string.Empty,
                    _ => ShortVerticalLabel(label, windowMinutes, displayLabel),
                };
            }

            return ShortVerticalLabel(label, windowMinutes, displayLabel);
        }

        private static string ShortVerticalLabel(string label, int? windowMinutes, string displayLabel) => label switch
        {
            "5-hour" or "5h" => "5h",
            "Weekly" => "7d",
            "Session" => FormatWindowDurationLabel(windowMinutes) ?? "5h",
            "Monthly" => "Mo",
            "Add'l usage" => "Extra",
            "Auto+Composer" => "Auto",
            "Spark Session" => "Spark",
            "Gemini Flash" => "Flash",
            "Gemini Pro" => "Pro",
            "Spend limit" => "Spend",
            _ => displayLabel,
        };

        /// <summary>Pure width check for whether a vertical row's label and value fit side-by-side in one line.</summary>
        internal static bool VerticalFitsInline(string labelText, bool hasGlyph, string valueText, double innerWidth)
        {
            if (string.IsNullOrEmpty(labelText) && !hasGlyph)
                return false;
            if (string.IsNullOrEmpty(valueText))
                return false;

            double labelW = EstimateCompactTextWidth(labelText, VerticalLabelFontSize)
                + (hasGlyph ? VerticalGlyphSize + (string.IsNullOrEmpty(labelText) ? 0 : 2) : 0);
            double valueW = EstimateCompactTextWidth(valueText, VerticalValueFontSize);
            return labelW + valueW + 2 <= innerWidth;
        }

        private static double EstimateCompactTextWidth(string text, double fontSize)
        {
            if (string.IsNullOrEmpty(text))
                return 0;

            double units = 0;
            foreach (char ch in text)
            {
                units += ch switch
                {
                    'i' or 'l' or 'I' or '1' or '.' or ':' or ',' or '\'' or '!' => 0.36,
                    '%' or 'W' or 'M' or 'm' or 'w' or '$' => 0.80,
                    '/' or '-' or '+' => 0.45,
                    ' ' => 0.28,
                    _ => 0.56,
                };
            }

            return units * fontSize;
        }

        internal static bool ShouldUseVerticalBarMeters(
            IReadOnlyList<WidgetUsageRow> rows,
            WidgetDisplayMode mode)
        {
            if (mode != WidgetDisplayMode.BarsOnly || rows.Count is < 1 or > 3)
                return false;
            for (int i = 0; i < rows.Count; i++)
            {
                if (!rows[i].HasBar)
                    return false;
            }
            return true;
        }

        private static double VerticalMeterHeightFor(WidgetDensityMode density) => density switch
        {
            WidgetDensityMode.UltraCompact => VerticalMeterHeightUltraCompact,
            WidgetDensityMode.Compact => VerticalMeterHeightCompact,
            _ => VerticalMeterHeightNormal,
        };

        private Grid BuildVerticalBarMetersGrid(
            IReadOnlyList<WidgetUsageRow> rows,
            WidgetDensityMode density,
            double innerWidth)
        {
            double meterHeight = VerticalMeterHeightFor(density);
            double barThickness = rows.Count switch
            {
                1 => 8,
                2 => 7,
                _ => 5,
            };
            bool showReset = density != WidgetDensityMode.UltraCompact && rows.Count <= 2;

            var grid = new Grid
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                ColumnSpacing = rows.Count == 3 ? 2 : 4,
            };

            for (int i = 0; i < rows.Count; i++)
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var usageRow = rows[i];
                var columnStack = new StackPanel
                {
                    Orientation = Orientation.Vertical,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    Spacing = 0,
                };

                string labelText = VerticalLabelText(usageRow, density);
                FrameworkElement? labelElement = null;
                if (usageRow.GlyphData is not null && !string.IsNullOrEmpty(labelText))
                {
                    // Preserve model-group glyph identity (e.g. Antigravity Claude/Gemini Pro/Flash)
                    // alongside its duration label so distinct groups do not collapse to identical "5h" headers.
                    var header = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        Spacing = 2,
                        Margin = new Thickness(0, 0, 0, 2.5),
                    };
                    var icon = CreateNormalizedGlyph(usageRow.GlyphData, 8.5, Foreground, new Thickness(0));
                    var lt = CreateVerticalText(labelText, 0.72, TextAlignment.Center, 8);
                    header.Children.Add(icon);
                    header.Children.Add(lt);
                    labelElement = header;
                    columnStack.Children.Add(header);
                }
                else if (usageRow.GlyphData is not null)
                {
                    var icon = CreateNormalizedGlyph(usageRow.GlyphData, 9, Foreground, new Thickness(0, 0, 0, 2.5));
                    icon.HorizontalAlignment = HorizontalAlignment.Center;
                    labelElement = icon;
                    columnStack.Children.Add(icon);
                }
                else if (!string.IsNullOrEmpty(labelText))
                {
                    var lt = CreateVerticalText(labelText, 0.72, TextAlignment.Center, 8.5);
                    lt.Margin = new Thickness(0, 0, 0, 2.5);
                    labelElement = lt;
                    columnStack.Children.Add(lt);
                }

                var track = new Border
                {
                    CornerRadius = new CornerRadius(barThickness / 2.0),
                    Opacity = 0.28,
                };
                var bar = new Border
                {
                    Background = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"],
                    CornerRadius = new CornerRadius(barThickness / 2.0),
                    VerticalAlignment = VerticalAlignment.Bottom,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    Height = 0,
                };

                var meterHost = new Grid
                {
                    Width = barThickness,
                    Height = meterHeight,
                    HorizontalAlignment = HorizontalAlignment.Center,
                };
                meterHost.Children.Add(track);
                meterHost.Children.Add(bar);

                if (usageRow.PaceTickPercent is { } tickPercent)
                {
                    const double tickHeight = 1.5;
                    double tickBottom = Math.Clamp(tickPercent, 0, 100) / 100d * meterHeight - tickHeight / 2;
                    meterHost.Children.Add(new Border
                    {
                        Height = tickHeight,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        VerticalAlignment = VerticalAlignment.Bottom,
                        Margin = new Thickness(0, 0, 0, Math.Clamp(tickBottom, 0, Math.Max(0, meterHeight - tickHeight))),
                        Background = Foreground,
                        Opacity = 0.9,
                        IsHitTestVisible = false,
                    });
                }

                columnStack.Children.Add(meterHost);

                TextBlock? resetBlock = null;
                if (showReset && !string.IsNullOrWhiteSpace(usageRow.ResetDescription))
                {
                    string resetText = CompactResetDescription(LocalizeResetDescription(usageRow.ResetDescription)!);
                    resetBlock = CreateVerticalText(resetText, 0.85, TextAlignment.Center, 8);
                    resetBlock.Foreground = ResetBrush(usageRow.ResetDescription);
                    resetBlock.Margin = new Thickness(0, 2.5, 0, 0);
                    columnStack.Children.Add(resetBlock);
                }

                var hiddenValue = CreateVerticalText(usageRow.Value, 0, TextAlignment.Center, VerticalValueFontSize);
                _renderedRows.Add(new RenderedRow(usageRow, track, bar, meterHeight, labelElement, hiddenValue, resetBlock, IsVerticalBar: true));

                Grid.SetColumn(columnStack, i);
                grid.Children.Add(columnStack);
            }

            return grid;
        }

        internal static int CalculateVerticalDesiredHeight(
            IReadOnlyList<WidgetUsageRow> rows,
            WidgetDisplayMode mode,
            WidgetDensityMode density,
            double columnWidth)
        {
            var (hPad, vPad, badgeSize, _, badgeGap, rowSpacing) = VerticalChromeFor(density);
            double innerWidth = Math.Max(28, columnWidth - (hPad * 2));

            if (ShouldUseVerticalBarMeters(rows, mode))
            {
                double meterHeight = VerticalMeterHeightFor(density);
                bool anyLabel = false;
                bool anyReset = false;
                bool allowReset = density != WidgetDensityMode.UltraCompact && rows.Count <= 2;
                for (int i = 0; i < rows.Count; i++)
                {
                    if (!string.IsNullOrEmpty(VerticalLabelText(rows[i], density))
                        || rows[i].GlyphData is not null)
                        anyLabel = true;
                    if (allowReset && !string.IsNullOrWhiteSpace(rows[i].ResetDescription))
                        anyReset = true;
                }

                double meterTotal = (vPad * 2) + badgeSize + badgeGap + meterHeight
                    + (anyLabel ? 12.5 : 0)
                    + (anyReset ? 11.5 : 0);
                return (int)Math.Ceiling(meterTotal + VerticalHeightSlack);
            }
            bool showBars = mode is WidgetDisplayMode.BarsOnly or WidgetDisplayMode.BarsAndPercentages;
            bool showPercentages = mode is WidgetDisplayMode.PercentagesOnly or WidgetDisplayMode.BarsAndPercentages;
            bool showReset = density != WidgetDensityMode.UltraCompact;
            double barHeight = mode == WidgetDisplayMode.BarsOnly ? VerticalBarHeightBarsOnly : VerticalBarHeight;

            double total = (vPad * 2) + badgeSize + badgeGap;
            for (int i = 0; i < rows.Count; i++)
            {
                if (i > 0)
                    total += rowSpacing;

                var row = rows[i];
                string labelText = VerticalLabelText(row, density);
                bool hasGlyph = row.GlyphData is not null;
                bool showLabel = !string.IsNullOrEmpty(labelText) || hasGlyph;
                bool showValue = showPercentages || !row.HasBar;
                bool inline = showLabel && showValue && VerticalFitsInline(labelText, hasGlyph, row.Value, innerWidth);

                bool hasHeader = false;
                if (inline)
                {
                    hasHeader = true;
                    total += 12;
                }
                else
                {
                    if (showLabel)
                    {
                        hasHeader = true;
                        total += 11;
                    }
                    if (showValue)
                    {
                        hasHeader = true;
                        total += (showLabel ? 1 : 0) + 12;
                    }
                }

                if (showBars && row.HasBar)
                    total += (hasHeader ? 3 : 0) + barHeight;

                if (showReset && !string.IsNullOrWhiteSpace(row.ResetDescription))
                    total += 2.5 + 10;
            }

            return (int)Math.Ceiling(total + VerticalHeightSlack);
        }

        private int AppendGroupColumns(WidgetDisplayMode mode, WidgetDensityMode density, WidgetLayoutMetrics layout)
        {
            int firstColumn = Panel.ColumnDefinitions.Count;
            switch (mode)
            {
                case WidgetDisplayMode.PercentagesOnly:
                    if (layout.IncludeLabelColumn)
                        Panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(layout.LabelWidth) });
                    if (IsCompactDensity(density))
                    {
                        Panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(layout.ValueWidth) });
                        if (layout.IncludeResetColumn)
                            Panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(layout.ResetWidth) });
                    }
                    else
                    {
                        if (layout.IncludeResetColumn)
                            Panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(layout.ResetWidth) });
                        Panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(layout.ValueWidth) });
                    }
                    break;
                case WidgetDisplayMode.BarsAndPercentages:
                    if (layout.IncludeLabelColumn)
                        Panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(layout.LabelWidth) });
                    if (layout.IncludeResetColumn)
                        Panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(layout.ResetWidth) });
                    Panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(layout.BarColumnWidth) });
                    Panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(layout.ValueWidth) });
                    break;
                default:
                    if (layout.IncludeLabelColumn)
                        Panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(layout.LabelWidth) });
                    if (layout.IncludeResetColumn)
                        Panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(layout.ResetWidth) });
                    Panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(layout.BarColumnWidth) });
                    break;
            }

            return firstColumn;
        }

        /// <summary>The rows this tile draws — everything the user enabled, or the placeholder until the
        /// first result lands. Never copies: the measure and render paths both run on every usage publish.
        /// </summary>
        private List<WidgetUsageRow> CurrentRows() => CurrentRows(HideCodexResetCredits);

        private List<WidgetUsageRow> CurrentRows(bool hideCodexResetCredits)
            => hideCodexResetCredits && _rowsWithoutCodexResetCredits is { } compact ? compact
                : _rows.Count > 0 ? _rows : PlaceholderRows;

        /// <summary>
        /// Total width of the tile for a given row set: the icon column, then per two-row group its active
        /// label/reset/bar/value columns, plus inter-column spacing and root padding. Mirrors exactly what
        /// <see cref="ConfigureStaticColumns"/> and <see cref="AppendGroupColumns"/> build, so a measured
        /// candidate and the rendered result can never disagree.
        /// </summary>
        private int CalculateDesiredWidth(
            IReadOnlyList<WidgetUsageRow> rows,
            WidgetDisplayMode mode,
            WidgetDensityMode density)
        {
            double total = IconHostSizeFor(mode, density);
            int columnCount = 1;
            int groups = (rows.Count + MaxRowsPerGroup - 1) / MaxRowsPerGroup;

            for (int group = 0; group < groups; group++)
            {
                var layout = CalculateLayoutMetrics(rows, mode, density, group);
                if (layout.IncludeLabelColumn)
                {
                    total += layout.LabelWidth;
                    columnCount++;
                }
                if (layout.IncludeResetColumn)
                {
                    total += layout.ResetWidth;
                    columnCount++;
                }

                switch (mode)
                {
                    case WidgetDisplayMode.PercentagesOnly:
                        total += layout.ValueWidth;
                        columnCount++;
                        break;
                    case WidgetDisplayMode.BarsAndPercentages:
                        total += layout.BarColumnWidth + layout.ValueWidth;
                        columnCount += 2;
                        break;
                    default:
                        total += layout.BarColumnWidth;
                        columnCount++;
                        break;
                }
            }

            var rootPadding = RootPaddingFor(density);
            double padding = rootPadding.Left + rootPadding.Right + WidthSlack;
            return (int)Math.Ceiling(total + (Math.Max(0, columnCount - 1) * ColumnSpacingFor(density)) + padding);
        }

        private static WidgetLayoutMetrics CalculateLayoutMetrics(
            IReadOnlyList<WidgetUsageRow> rows,
            WidgetDisplayMode mode,
            WidgetDensityMode density,
            int group)
        {
            bool compact = IsCompactDensity(density);
            int start = group * MaxRowsPerGroup;
            int count = Math.Min(MaxRowsPerGroup, rows.Count - start);
            // Single-row groups (e.g. the Grok/Copilot credits meter) render one point larger, so
            // measure at that size — otherwise the label ("Credits") is sized too narrow and clips.
            bool isSingleRowGroup = rows.Count == 1 && count == 1;
            int labelFont = isSingleRowGroup ? WidgetFontSize + 1 : WidgetFontSize;
            double widestLabel = 0;
            double widestReset = 0;
            bool anyLabelOrGlyph = false;
            for (int i = 0; i < count; i++)
            {
                var row = rows[start + i];
                var labelText = BaseLabelText(row, mode, density);
                bool hasText = !string.IsNullOrEmpty(labelText);
                bool hasGlyph = row.GlyphData != null;
                anyLabelOrGlyph |= hasText || hasGlyph;
                double iconWidth = hasGlyph ? (hasText ? RowLabelGlyphReserve : RowLabelGlyphSize) : 0;
                double textWidth = hasText ? MeasureTextWidth(labelText, labelFont) : 0;
                widestLabel = Math.Max(widestLabel, textWidth + iconWidth);
                var resetText = FormatResetText(row, density);
                if (!string.IsNullOrEmpty(resetText))
                    widestReset = Math.Max(widestReset, MeasureTextWidth(resetText, labelFont));
            }

            double widestValue = 0;
            for (int i = 0; i < count; i++)
            {
                var row = rows[start + i];
                widestValue = Math.Max(widestValue, MeasureTextWidth(row.Value, labelFont));
                if (row.Label == "Credits")
                    widestValue = Math.Max(widestValue, MeasureTextWidth(CreditValueSample(row.Value), labelFont));
                // Reserve room for a large dollar balance so amounts like "$1,000.00" aren't clipped.
                if (row.Label == "Balance")
                    widestValue = Math.Max(widestValue, MeasureTextWidth("$1,000.00", labelFont));
            }

            // A group of text-only rows (e.g. Claude's lone "Resets" count beside Session/Weekly) has no
            // bar to draw, so don't reserve the bar column or the bar-sized value minimum — otherwise the
            // tile carries a wide empty gap after the value.
            bool groupHasBar = false;
            for (int i = 0; i < count; i++)
                groupHasBar |= rows[start + i].HasBar;

            bool includeLabelColumn = density != WidgetDensityMode.UltraCompact || anyLabelOrGlyph;
            bool includeResetColumn = !compact || widestReset > 0;

            double valueWidth = mode == WidgetDisplayMode.PercentagesOnly && compact
                ? Math.Max(ValueColumnWidthPercentagesOnly, widestValue + 2)
                : groupHasBar || mode == WidgetDisplayMode.PercentagesOnly
                    ? Math.Max(ValueColumnWidth, widestValue + 4)
                    : widestValue + 4;
            double barWidth = mode switch
            {
                WidgetDisplayMode.BarsAndPercentages => groupHasBar ? BarColumnWidthBarsAndPercentages : 0,
                WidgetDisplayMode.BarsOnly => groupHasBar ? BarColumnWidthBarsOnly : valueWidth,
                _ => 0,
            };

            double labelPad = compact ? 2 : 3;
            return new WidgetLayoutMetrics(
                includeLabelColumn ? Math.Max(MinLabelColumnWidth, widestLabel + labelPad) : 0,
                includeResetColumn ? (widestReset == 0 ? MinResetColumnWidth : widestReset + 2) : 0,
                valueWidth,
                barWidth,
                includeLabelColumn,
                includeResetColumn);
        }

        private void AddRow(
            WidgetUsageRow usageRow,
            WidgetDisplayMode mode,
            WidgetDensityMode density,
            int row,
            int firstColumn,
            bool includeLabelColumn,
            bool includeResetColumn,
            bool showBars,
            bool showPercentages,
            double barWidth,
            bool isSingleRowGroup)
        {
            bool compact = IsCompactDensity(density);
            int rowSpan = isSingleRowGroup ? MaxRowsPerGroup : 1;
            int textSize = isSingleRowGroup ? WidgetFontSize + 1 : WidgetFontSize;
            bool compactTextOnlyValue = !usageRow.HasBar && mode != WidgetDisplayMode.PercentagesOnly;
            var valueAlignment = mode == WidgetDisplayMode.PercentagesOnly && compact
                ? TextAlignment.Right
                : compactTextOnlyValue ? TextAlignment.Left : TextAlignment.Center;
            var value = CreateText(
                usageRow.Value,
                mode == WidgetDisplayMode.PercentagesOnly && compact ? 0.95 : 0.86,
                valueAlignment,
                textSize);
            value.Foreground = Foreground;
            TextBlock? reset = includeResetColumn ? CreateResetText(usageRow, mode, density, textSize) : null;

            FrameworkElement? label = null;
            if (includeLabelColumn)
            {
                var labelString = BaseLabelText(usageRow, mode, density);
                if (usageRow.GlyphData != null)
                {
                    bool hasText = !string.IsNullOrEmpty(labelString);
                    var icon = CreateNormalizedGlyph(
                        usageRow.GlyphData,
                        RowLabelGlyphSize,
                        Foreground,
                        hasText ? new Thickness(0, 0, 4, 0) : new Thickness(0));
                    if (hasText)
                    {
                        var labelText = CreateLabelText(usageRow, mode, density, textSize);
                        label = new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            HorizontalAlignment = HorizontalAlignment.Left,
                            VerticalAlignment = VerticalAlignment.Center,
                            Children = { icon, labelText },
                        };
                    }
                    else
                    {
                        label = icon;
                    }
                }
                else
                {
                    label = CreateLabelText(usageRow, mode, density, textSize);
                }
            }

            var track = new Border { CornerRadius = new CornerRadius(2), Opacity = 0.28 };
            var bar = new Border
            {
                Background = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"],
                CornerRadius = new CornerRadius(2),
                HorizontalAlignment = HorizontalAlignment.Left,
                Width = 0,
            };
            var barHost = new Grid
            {
                Width = barWidth,
                Height = isSingleRowGroup ? SingleRowBarHeight : BarHeight,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            barHost.Children.Add(track);
            barHost.Children.Add(bar);
            if (usageRow.HasBar && usageRow.PaceTickPercent is { } tickPercent)
            {
                // Even-pace marker inside the existing bar footprint: no extra width or height.
                const double tickWidth = 1.5;
                double tickLeft = Math.Clamp(tickPercent, 0, 100) / 100d * barWidth - tickWidth / 2;
                barHost.Children.Add(new Border
                {
                    Width = tickWidth,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Margin = new Thickness(Math.Clamp(tickLeft, 0, Math.Max(0, barWidth - tickWidth)), 0, 0, 0),
                    Background = Foreground,
                    Opacity = 0.9,
                    IsHitTestVisible = false,
                });
            }

            int col = firstColumn;
            switch (mode)
            {
                case WidgetDisplayMode.PercentagesOnly:
                    if (includeLabelColumn && label != null)
                        AddToPanel(label, row, col++, rowSpan);
                    if (compact)
                    {
                        AddToPanel(value, row, col++, rowSpan);
                        if (includeResetColumn && reset != null)
                            AddToPanel(reset, row, col++, rowSpan);
                    }
                    else
                    {
                        if (includeResetColumn && reset != null)
                            AddToPanel(reset, row, col++, rowSpan);
                        AddToPanel(value, row, col++, rowSpan);
                    }
                    break;

                case WidgetDisplayMode.BarsAndPercentages:
                    value.Visibility = showPercentages ? Visibility.Visible : Visibility.Collapsed;
                    if (includeLabelColumn && label != null)
                        AddToPanel(label, row, col++, rowSpan);
                    if (includeResetColumn && reset != null)
                        AddToPanel(reset, row, col++, rowSpan);
                    if (usageRow.HasBar)
                    {
                        barHost.Visibility = showBars ? Visibility.Visible : Visibility.Collapsed;
                        AddToPanel(barHost, row, col++, rowSpan);
                        AddToPanel(value, row, col++, rowSpan);
                    }
                    else
                    {
                        Grid.SetColumnSpan(value, 2);
                        AddToPanel(value, row, col, rowSpan);
                    }
                    break;

                default:
                    if (includeLabelColumn && label != null)
                        AddToPanel(label, row, col++, rowSpan);
                    if (includeResetColumn && reset != null)
                        AddToPanel(reset, row, col++, rowSpan);
                    if (usageRow.HasBar)
                    {
                        barHost.Visibility = showBars ? Visibility.Visible : Visibility.Collapsed;
                        AddToPanel(barHost, row, col++, rowSpan);
                    }
                    else
                    {
                        AddToPanel(value, row, col++, rowSpan);
                    }
                    break;
            }

            _renderedRows.Add(new RenderedRow(usageRow, track, bar, barWidth, label, value, reset));
        }

        private static FrameworkElement CreateNormalizedGlyph(
            string glyphData,
            double size,
            Brush foreground,
            Thickness margin)
        {
            var path = new Path
            {
                Data = ViewModels.Ui.ParseFreshGeometry(glyphData),
                Fill = foreground,
            };
            SetNormalizedGlyphTransform(path);

            var canvas = new Canvas { Width = GlyphViewportSize, Height = GlyphViewportSize };
            canvas.Children.Add(path);

            return new Viewbox
            {
                Width = size,
                Height = size,
                Child = canvas,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = margin,
            };
        }

        private static void SetNormalizedGlyph(Path path, Geometry glyph, Brush foreground)
        {
            path.Data = glyph;
            path.Fill = foreground;
            SetNormalizedGlyphTransform(path);
        }

        private static void SetNormalizedGlyphTransform(Path path)
        {
            var bounds = path.Data?.Bounds ?? Rect.Empty;
            if (bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0)
            {
                path.RenderTransform = null;
                return;
            }

            double scale = NormalizedGlyphExtent / Math.Max(bounds.Width, bounds.Height);
            path.RenderTransform = new CompositeTransform
            {
                ScaleX = scale,
                ScaleY = scale,
                TranslateX = (GlyphViewportSize / 2) - ((bounds.X + bounds.Width / 2) * scale),
                TranslateY = (GlyphViewportSize / 2) - ((bounds.Y + bounds.Height / 2) * scale),
            };
        }

        private static TextBlock CreateText(string text, double opacity, TextAlignment alignment, int fontSize = WidgetFontSize) => new()
        {
            Text = text,
            FontFamily = new FontFamily("Segoe UI Variable Text"),
            FontSize = fontSize,
            FontWeight = Microsoft.UI.Text.FontWeights.Normal,
            TextLineBounds = TextLineBounds.Tight,
            Opacity = opacity,
            TextAlignment = alignment,
            TextTrimming = TextTrimming.CharacterEllipsis,
            HorizontalAlignment = alignment switch
            {
                TextAlignment.Center => HorizontalAlignment.Stretch,
                TextAlignment.Right => HorizontalAlignment.Right,
                _ => HorizontalAlignment.Left,
            },
            VerticalAlignment = VerticalAlignment.Center,
        };

        private FrameworkElement CreateLabelText(
            WidgetUsageRow row,
            WidgetDisplayMode mode,
            WidgetDensityMode density,
            int fontSize = WidgetFontSize)
        {
            var baseLabel = CreateText(BaseLabelText(row, mode, density), 0.78, TextAlignment.Left, fontSize);
            baseLabel.TextTrimming = TextTrimming.None;
            // Explicit brush: inheritance is unreliable once Application theme resources disagree
            // with the floating window's light/dark chrome.
            baseLabel.Foreground = Foreground;
            return baseLabel;
        }

        private TextBlock CreateResetText(
            WidgetUsageRow row,
            WidgetDisplayMode mode,
            WidgetDensityMode density,
            int fontSize = WidgetFontSize)
        {
            var text = FormatResetText(row, density);
            if (string.IsNullOrEmpty(text))
                return CreateText("", 0.9, TextAlignment.Left, fontSize);

            double opacity = mode == WidgetDisplayMode.PercentagesOnly && IsCompactDensity(density) ? 0.85 : 0.9;
            var reset = CreateText(text, opacity, TextAlignment.Left, fontSize);
            reset.Foreground = ResetBrush(row.ResetDescription!);
            reset.TextTrimming = TextTrimming.None;
            return reset;
        }

        private void AddToPanel(FrameworkElement element, int row, int column, int rowSpan = 1)
        {
            Grid.SetRow(element, row);
            Grid.SetRowSpan(element, rowSpan);
            Grid.SetColumn(element, column);
            Panel.Children.Add(element);
        }


        private void SetBars()
        {
            foreach (var row in _renderedRows)
                SetBar(row.Bar, row.Source.Percent, row.BarWidth, row.Source.Pace, row.IsVerticalBar);
        }

        private void SetBar(FrameworkElement bar, double percent, double maxLength, PaceSeverity? pace = null, bool isVertical = false)
        {
            double filled = Math.Clamp(percent, 0, 100) * (maxLength / 100d);
            if (isVertical)
                bar.Height = filled;
            else
                bar.Width = filled;
            if (bar is not Border border)
                return;

            bool emphasized = WidgetSettingsService.CurrentPercentageMode == PercentageDisplayMode.Remaining
                ? percent <= 25
                : percent >= 75;
            border.Background = UsageBarBrush(percent, pace);
            border.Opacity = emphasized || (WidgetSettingsService.CurrentUsageBarColorMode == UsageBarColorMode.UsageForecast
                && pace is PaceSeverity.RunningOut or PaceSeverity.Spent) ? 0.95 : 0.78;
        }

        private Brush UsageBarBrush(double displayPercent, PaceSeverity? pace = null)
        {
            bool light = UseApplicationChromeColors
                ? ThemeService.IsLightChrome(this)
                : Interop.SystemInfos.IsSystemLightThemeUsed() == true;
            string key = WidgetSettingsService.GetUsageBarBrushResourceKey(displayPercent, pace);
            if (key == "SystemFillColorCriticalBrush")
                return new SolidColorBrush(light ? Color.FromArgb(255, 196, 43, 28) : Color.FromArgb(255, 255, 99, 71));
            if (key == "SystemFillColorCautionBrush")
                return new SolidColorBrush(light ? Color.FromArgb(255, 157, 93, 0) : Color.FromArgb(255, 255, 185, 0));
            return new SolidColorBrush(light ? Color.FromArgb(255, 0, 103, 192) : Color.FromArgb(255, 96, 205, 255));
        }

        private static string Abbrev(string name)
            => string.IsNullOrEmpty(name) ? "?" : name.Substring(0, 1).ToUpperInvariant();

        /// <summary>Names the age of restored or failure-fallback values, and why they aren't live; empty when live.</summary>
        private static string StaleTooltipLine(UsageResult result)
            => result.IsStale && result.Fetch is { } fetch
                ? $"\nLast updated {(result.LastConfirmedAt ?? fetch.FetchedAt).ToLocalTime():t} — {result.StaleReason ?? "refreshing…"}"
                : string.Empty;

        internal static string BuildRenderSignature(UsageResult result)
        {
            var parts = new List<string>
            {
                result.Id.ToString(),
                result.DisplayName,
                result.Error ?? string.Empty,
                result.IsPending ? "pending" : "settled",
                result.IsStale ? "stale" : "live",
                result.StaleReason ?? string.Empty,
                result.IsStale ? result.LastConfirmedAt?.ToString("O", CultureInfo.InvariantCulture) ?? string.Empty : string.Empty,
                result.Source.Kind.ToString(),
                result.Source.DisplayName,
            };

            if (result.Fetch is not { } fetch)
            {
                parts.Add(WidgetUsageHistoryTooltipLine(result.History));
                return string.Join("|", parts);
            }

            var usage = fetch.Usage;
            parts.Add(fetch.SourceLabel);
            parts.Add(usage.LoginMethod ?? string.Empty);
            parts.Add(usage.Email ?? string.Empty);
            parts.Add(usage.Cost?.Display ?? string.Empty);
            parts.Add(usage.Pricing?.Display ?? string.Empty);
            if (usage.AdditionalUsage is { Enabled: true } additional)
            {
                parts.Add(additional.SpentUsd.ToString(CultureInfo.InvariantCulture));
                parts.Add(additional.BudgetUsd?.ToString(CultureInfo.InvariantCulture) ?? string.Empty);
                parts.Add(additional.IsCredits ? "credits" : "usd");
            }
            if (usage.ResetCredits is { } resetCredits)
            {
                parts.Add(resetCredits.AvailableCount.ToString(CultureInfo.InvariantCulture));
                parts.Add(resetCredits.CachedAt?.ToString("O", CultureInfo.InvariantCulture) ?? string.Empty);
                foreach (var credit in resetCredits.Credits)
                {
                    parts.Add(credit.Status);
                    parts.Add(credit.GrantedAt?.ToString("O", CultureInfo.InvariantCulture) ?? string.Empty);
                    parts.Add(credit.ExpiresAt?.ToString("O", CultureInfo.InvariantCulture) ?? string.Empty);
                }
            }
            AppendRateWindow(parts, usage.Primary);
            AppendRateWindow(parts, usage.Secondary);
            AppendRateWindow(parts, usage.ModelSpecific);
            AppendRateWindow(parts, usage.Monthly);
            foreach (var extra in usage.ExtraRateWindows)
            {
                parts.Add(extra.Id);
                parts.Add(extra.Title);
                AppendRateWindow(parts, extra.Window);
            }

            return string.Join("|", parts);
        }

        private static void AppendRateWindow(List<string> parts, RateWindow? window)
        {
            if (window is null)
            {
                parts.Add("null");
                return;
            }

            parts.Add(window.UsedPercent.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture));
            parts.Add(window.WindowMinutes?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty);
            parts.Add(window.IsIncluded ? "included" : "not-included");
            parts.Add(window.ResetDescription ?? string.Empty);
        }

        private static string FormatPlanLabel(ProviderId id, string displayName, string? loginMethod)
            => PlanDisplayNames.ForTitle(id, displayName, loginMethod);

        private static string FormatTooltipLine(WidgetUsageRow row)
            => row.PaceTip is { Length: > 0 } pace
                ? $"{FormatTooltipBase(row)}\n   {pace}"
                : FormatTooltipBase(row);

        private static string FormatTooltipBase(WidgetUsageRow row)
        {
            string label = LocalizeWidgetLabel(row.CanonicalLabel ?? row.Label);
            if (string.IsNullOrWhiteSpace(row.ResetDescription))
                return $"{label}: {row.Value}";

            if (row.Label == "Credits" && string.Equals(row.ResetDescription, "No cap", StringComparison.Ordinal))
                return $"{label}: {Loc.Format("Widget_CreditsUsedNoCap", row.Value)}";

            if (row.Label == "Resets")
            {
                string expiry = row.ResetDescription == "now"
                    ? Loc.Get("Widget_OldestExpiresNow")
                    : Loc.Format("Widget_OldestExpiresIn", row.ResetDescription);
                return $"{label}: {row.Value} - {expiry}";
            }

            string reset = row.ResetDescription == "now"
                ? Loc.Get("Card_ResetsNow")
                : Loc.Format("Card_ResetsIn", row.ResetDescription);
            return $"{label}: {row.Value} - {reset}";
        }

        internal static string BaseLabelText(
            string label,
            WidgetDisplayMode mode,
            WidgetDensityMode density,
            int? windowMinutes = null)
            => BaseLabelText(label, mode, density, windowMinutes, label);

        private static string BaseLabelText(
            string label,
            WidgetDisplayMode mode,
            WidgetDensityMode density,
            int? windowMinutes,
            string displayLabel)
        {
            return density switch
            {
                WidgetDensityMode.Normal => mode == WidgetDisplayMode.PercentagesOnly ? displayLabel + ":" : displayLabel,
                WidgetDensityMode.Compact => CompactWindowLabel(label, windowMinutes, displayLabel),
                WidgetDensityMode.UltraCompact => label switch
                {
                    "Session" or "5-hour" or "5h" or "Weekly" => string.Empty,
                    _ => displayLabel,
                },
                _ => displayLabel,
            };
        }

        private static string CompactWindowLabel(string label, int? windowMinutes, string displayLabel) => label switch
        {
            "5-hour" or "5h" => "5h",
            "Weekly" => "7d",
            "Session" => FormatWindowDurationLabel(windowMinutes) ?? displayLabel,
            _ => displayLabel,
        };

        private static string? FormatWindowDurationLabel(int? windowMinutes)
        {
            if (windowMinutes is not > 0)
                return null;
            if (windowMinutes % 1440 == 0)
                return $"{windowMinutes / 1440}d";
            if (windowMinutes % 60 == 0)
                return $"{windowMinutes / 60}h";
            return null;
        }

        private static string BaseLabelText(WidgetUsageRow row, WidgetDisplayMode mode, WidgetDensityMode density)
            => BaseLabelText(row.Label, mode, density, row.WindowMinutes, LocalizedRowLabel(row));

        private static string LocalizedRowLabel(WidgetUsageRow row)
        {
            string canonical = row.CanonicalLabel ?? row.Label;
            string translated = LocalizeWidgetLabel(canonical);
            return translated == canonical ? row.Label : CompactLocalizedWorkspaceLabel(row.Label, translated);
        }

        private static string CompactLocalizedWorkspaceLabel(string compact, string translated)
        {
            int separator = compact.LastIndexOf(" · ", StringComparison.Ordinal);
            int translatedSeparator = translated.LastIndexOf(" · ", StringComparison.Ordinal);
            return separator < 0 || translatedSeparator < 0
                ? translated
                : compact[..separator] + translated[translatedSeparator..];
        }

        private static string? WidgetLabelKey(string label) => label switch
        {
            "Session" => "Widget_Session",
            "Weekly" => "Widget_Weekly",
            "Monthly" => "Widget_Monthly",
            "Daily" => "Widget_Daily",
            "Rolling" => "Widget_Rolling",
            "Chat" => "Widget_Chat",
            "Credits" => "Widget_Credits",
            "Resets" => "Widget_Resets",
            "Usage" => "Widget_Usage",
            "Balance" => "Widget_Balance",
            "Model" => "Widget_Model",
            "API Usage" => "Widget_ApiUsage",
            "Completions" => "Widget_Completions",
            "Total usage" => "Widget_TotalUsage",
            "Build Models" => "Widget_BuildModels",
            "Spend limit" => "Widget_SpendLimit",
            "Add'l usage" => "Widget_AddlUsage",
            _ => null,
        };

        /// <summary>
        /// Maps the widget's canonical row labels (which providers and settings logic key off) to the
        /// selected UI language for display. Unknown or brand-specific labels pass through unchanged;
        /// compound window titles such as "Spark Weekly" only localize their trailing window word.
        /// </summary>
        internal static string LocalizeWidgetLabel(string label)
        {
            if (string.IsNullOrEmpty(label))
                return label;

            if (WidgetLabelKey(label) is { } key)
                return Loc.Get(key);

            int workspaceSeparator = label.LastIndexOf(" · ", StringComparison.Ordinal);
            if (workspaceSeparator > 0 && WidgetLabelKey(label[(workspaceSeparator + 3)..]) is { } windowKey)
                return label[..(workspaceSeparator + 3)] + Loc.Get(windowKey);

            const string sessionSuffix = " Session";
            if (label.EndsWith(sessionSuffix, StringComparison.Ordinal) && label.Length > sessionSuffix.Length)
                return label[..^sessionSuffix.Length] + " " + Loc.Get("Widget_Session");

            const string weeklySuffix = " Weekly";
            if (label.EndsWith(weeklySuffix, StringComparison.Ordinal) && label.Length > weeklySuffix.Length)
                return label[..^weeklySuffix.Length] + " " + Loc.Get("Widget_Weekly");

            return label;
        }

        internal static string LocalizeWidgetLabelForTesting(string label) => LocalizeWidgetLabel(label);

        internal static string FormatResetText(string? resetDescription, WidgetDensityMode density)
        {
            if (string.IsNullOrWhiteSpace(resetDescription))
                return string.Empty;

            var compact = CompactResetDescription(resetDescription);
            return IsCompactDensity(density) ? compact : $"({compact})";
        }

        private static string FormatResetText(WidgetUsageRow row, WidgetDensityMode density)
            => FormatResetText(LocalizeResetDescription(row.ResetDescription), density);

        private static string? LocalizeResetDescription(string? resetDescription)
            => string.Equals(resetDescription, "No cap", StringComparison.Ordinal)
                ? Loc.Get("Widget_NoCap")
                : resetDescription;

        private static double MeasureTextWidth(string text, int fontSize = WidgetFontSize)
        {
            var textBlock = new TextBlock
            {
                Text = text,
                FontFamily = new FontFamily("Segoe UI Variable Text"),
                FontSize = fontSize,
                FontWeight = Microsoft.UI.Text.FontWeights.Normal,
            };
            textBlock.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return Math.Ceiling(textBlock.DesiredSize.Width);
        }

        private static string CompactResetDescription(string resetDescription)
            => resetDescription == "now" ? "now" : resetDescription.Replace(" ", "", StringComparison.Ordinal);

        private static string FormatLocalDateTime(DateTimeOffset? timestamp)
        {
            if (timestamp is not DateTimeOffset value)
                return "unknown";

            var local = value.ToLocalTime();
            return $"{local:MMM d h:mm tt}";
        }

        private Brush ResetBrush(string resetDescription)
        {
            // The taskbar and floating HUD can have different themes. Follow the same
            // palette decision as the rest of this tile instead of app theme resources.
            bool light = UseApplicationChromeColors
                ? ThemeService.IsLightChrome(this)
                : Interop.SystemInfos.IsSystemLightThemeUsed() == true;
            return TryParseResetMinutes(resetDescription) switch
            {
                // Urgent / soon: accent blue, darker on light chrome for contrast.
                <= 30 => new SolidColorBrush(light
                    ? Color.FromArgb(255, 0, 90, 158)
                    : Color.FromArgb(255, 96, 205, 255)),
                <= 120 => new SolidColorBrush(light
                    ? Color.FromArgb(255, 0, 103, 192)
                    : Color.FromArgb(255, 80, 180, 255)),
                // Normal reset countdown: muted primary, never pure theme secondary.
                _ => new SolidColorBrush(light
                    ? Color.FromArgb(210, 28, 28, 28)
                    : Color.FromArgb(210, 255, 255, 255)),
            };
        }

        private static int? TryParseResetMinutes(string resetDescription)
        {
            if (resetDescription == "now")
                return 0;

            int total = 0;
            foreach (var part in resetDescription.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (part.Length < 2 || !int.TryParse(part[..^1], out int value))
                    return null;

                total += part[^1] switch
                {
                    'd' => value * 24 * 60,
                    'h' => value * 60,
                    'm' => value,
                    _ => 0,
                };
            }

            return total;
        }

        private static string ModelSpecificLabel(ProviderId id) => id switch
        {
            ProviderId.Cursor => "API Usage",
            ProviderId.Copilot => "Completions",
            _ => "Model",
        };

        private static string CompactLabel(string label)
        {
            label = label.Trim();
            return label switch
            {
                "Total usage" => "Total",
                "Build Models" => "Build",
                "Auto + Composer Usage" => "Build",
                "API Usage" => "API",
                "Session" => "Session",
                "Spark Session" => "Spark Session",
                _ when label.Contains("claude", StringComparison.OrdinalIgnoreCase) => "Claude",
                _ when label.Contains("gemini", StringComparison.OrdinalIgnoreCase) && label.Contains("flash", StringComparison.OrdinalIgnoreCase) => "Gemini Flash",
                _ when label.Contains("gemini", StringComparison.OrdinalIgnoreCase) && label.Contains("pro", StringComparison.OrdinalIgnoreCase) => "Gemini Pro",
                _ when label.Contains("github copilot", StringComparison.OrdinalIgnoreCase) => "Copilot",
                _ => label.Length > 12 ? label[..12] : label,
            };
        }

        public void RaiseDisplayMode(DisplayMode mode) => DisplayModeChanged?.Invoke(mode);

        internal sealed record WidgetUsageRow(
            string Label,
            double Percent,
            string Value,
            string? ResetDescription = null,
            bool HasBar = true,
            string? GlyphData = null,
            PaceSeverity? Pace = null,
            string? PaceTip = null,
            double? PaceTickPercent = null,
            bool IsCodexResetCredit = false,
            int? WindowMinutes = null,
            string? CanonicalLabel = null);

        /// <summary>Pace verdict for a window. Forecast mode marks even pace on the track whenever it can be
        /// calculated; the detail text lives in the tooltip so the tile never grows.</summary>
        internal static (PaceSeverity? Severity, string? Tip, double? Tick) PaceFor(RateWindow window, DateTimeOffset now)
        {
            if (!window.IsIncluded)
                return (null, null, null);
            var pace = QuotaPacing.Evaluate(window, now, isSessionWindow: window.WindowMinutes is <= 360);
            if (pace.Severity == PaceSeverity.Untracked)
                return (null, null, null);
            double? tick = WidgetSettingsService.CurrentUsageBarColorMode == UsageBarColorMode.UsageForecast
                && pace.IdealPacePercent is { } ideal
                ? WidgetSettingsService.DisplayPercent(ideal)
                : null;
            return (pace.Severity, QuotaPacing.Tooltip(pace, now), tick);
        }

        private sealed record RenderedRow(
            WidgetUsageRow Source,
            Border Track,
            Border Bar,
            double BarWidth,
            FrameworkElement? Label,
            TextBlock Value,
            TextBlock? Reset = null,
            bool IsVerticalBar = false);

        private sealed record WidgetLayoutMetrics(
            double LabelWidth,
            double ResetWidth,
            double ValueWidth,
            double BarColumnWidth,
            bool IncludeLabelColumn,
            bool IncludeResetColumn);
    }
}

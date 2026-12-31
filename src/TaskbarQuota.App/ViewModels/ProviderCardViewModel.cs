using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using TaskbarQuota.Localization;
using TaskbarQuota.Usage;

namespace TaskbarQuota.ViewModels
{
    public interface IWidgetRowToggle
    {
        ProviderId ProviderId { get; }
        string WidgetRowId { get; }
        bool IsWidgetVisible { get; }
        bool IsWidgetToggleEnabled { get; }
        string WidgetToggleName { get; }
    }

    /// <summary>A single usage bar (session / weekly / model) for the card template.</summary>
    public sealed class BarViewModel : IWidgetRowToggle
    {
        public ProviderId ProviderId { get; }
        public string WidgetRowId { get; }
        public string Label { get; }
        public double Percent { get; }
        public string PercentText { get; }
        public Visibility BarVisibility { get; }
        public string ResetText { get; }
        public Visibility ResetVisibility { get; }
        public Brush BarBrush { get; }
        public Brush PercentForeground { get; }
        public bool IsWidgetVisible { get; internal set; }
        public bool IsWidgetToggleEnabled { get; internal set; }
        public string WidgetToggleName => Loc.Format("Dashboard_ShowItemInWidget", Label);

        /// <summary>Even-pace tick position on the bar, in the same (used/remaining) terms as <see cref="Percent"/>.</summary>
        public GridLength TickBeforeWidth { get; }
        public GridLength TickAfterWidth { get; }
        public Visibility TickVisibility { get; }
        public Brush TickBrush { get; }
        /// <summary>Short forecast status shown beside the reset time; the full projection is in <see cref="PaceTooltip"/>.</summary>
        public string PaceText { get; }
        public string PaceTooltip { get; }
        public Visibility PaceVisibility { get; }

        public BarViewModel(ProviderId providerId, string widgetRowId, string label, RateWindow w)
        {
            bool included = w.IsIncluded;
            double displayPercent = included ? WidgetSettingsService.DisplayPercent(w.UsedPercent) : 0;
            ProviderId = providerId;
            WidgetRowId = widgetRowId;
            Label = label;
            Percent = included ? displayPercent : 0;
            PercentText = included ? WidgetSettingsService.FormatDisplayPercent(w.UsedPercent) : Loc.Get("Card_NotIncluded");
            BarVisibility = included ? Visibility.Visible : Visibility.Collapsed;
            ResetText = included && w.ResetDescription is { } r ? Loc.Format("Card_ResetsIn", r) : string.Empty;
            ResetVisibility = included && w.ResetDescription is not null ? Visibility.Visible : Visibility.Collapsed;
            var now = DateTimeOffset.UtcNow;
            var pace = included
                ? QuotaPacing.Evaluate(w, now, isSessionWindow: w.WindowMinutes is <= 360)
                : QuotaPacing.Evaluate(new RateWindow(0), now);
            BarBrush = Ui.UsageBarBrush(displayPercent, pace.Severity);

            bool hasTick = included
                && WidgetSettingsService.CurrentUsageBarColorMode == UsageBarColorMode.UsageForecast
                && pace.IdealPacePercent is not null;
            double tick = hasTick ? Math.Clamp(WidgetSettingsService.DisplayPercent(pace.IdealPacePercent!.Value), 0, 100) : 0;
            TickVisibility = hasTick ? Visibility.Visible : Visibility.Collapsed;
            TickBeforeWidth = new GridLength(tick, GridUnitType.Star);
            TickAfterWidth = new GridLength(100 - tick, GridUnitType.Star);
            TickBrush = Ui.Res("TextFillColorPrimaryBrush");
            var paceText = included ? QuotaPacing.CardText(pace, now) : null;
            PaceText = paceText ?? string.Empty;
            PaceTooltip = included ? QuotaPacing.Tooltip(pace, now) ?? string.Empty : string.Empty;
            PaceVisibility = paceText is null ? Visibility.Collapsed : Visibility.Visible;
            PercentForeground = Ui.UsageBrush(displayPercent);
            IsWidgetVisible = WidgetSettingsService.IsRowVisible(providerId, widgetRowId);
            IsWidgetToggleEnabled = WidgetSettingsService.IsProviderVisible(providerId);
        }

        public BarViewModel(ProviderId providerId, NamedRateWindow w)
            : this(providerId, WidgetSettingsService.RowIdForNamedExtra(providerId, w), w.Title, w.Window) { }

        internal void RefreshVisibility()
        {
            IsWidgetVisible = WidgetSettingsService.IsRowVisible(ProviderId, WidgetRowId);
            IsWidgetToggleEnabled = WidgetSettingsService.IsProviderVisible(ProviderId);
        }
    }

    public sealed class TextMetricViewModel : IWidgetRowToggle
    {
        public ProviderId ProviderId { get; }
        public string WidgetRowId { get; }
        public string Label { get; }
        public string Value { get; }
        public double MutedOpacity { get; }
        public bool IsWidgetVisible { get; internal set; }
        public bool IsWidgetToggleEnabled { get; internal set; }
        public string WidgetToggleName => Loc.Format("Dashboard_ShowItemInWidget", Label);

        public TextMetricViewModel(ProviderId providerId, string widgetRowId, string label, string value, bool muted = false)
        {
            ProviderId = providerId;
            WidgetRowId = widgetRowId;
            Label = label;
            Value = value;
            MutedOpacity = muted ? 0.55 : 1.0;
            IsWidgetVisible = WidgetSettingsService.IsRowVisible(providerId, widgetRowId);
            IsWidgetToggleEnabled = WidgetSettingsService.IsProviderVisible(providerId);
        }

        internal void RefreshVisibility()
        {
            IsWidgetVisible = WidgetSettingsService.IsRowVisible(ProviderId, WidgetRowId);
            IsWidgetToggleEnabled = WidgetSettingsService.IsProviderVisible(ProviderId);
        }
    }

    public sealed class WidgetRowToggleViewModel : IWidgetRowToggle
    {
        public ProviderId ProviderId { get; }
        public string WidgetRowId { get; }
        public string Label { get; }
        public bool IsWidgetVisible { get; internal set; }
        public bool IsWidgetToggleEnabled { get; internal set; }
        public string WidgetToggleName => Loc.Format("Dashboard_ShowItemInWidget", Label);

        public WidgetRowToggleViewModel(ProviderId providerId, WidgetRowOption option)
        {
            ProviderId = providerId;
            WidgetRowId = option.Id;
            Label = option.Label;
            IsWidgetVisible = WidgetSettingsService.IsRowVisible(providerId, option.Id);
            IsWidgetToggleEnabled = WidgetSettingsService.IsProviderVisible(providerId);
        }

        internal void RefreshVisibility()
        {
            IsWidgetVisible = WidgetSettingsService.IsRowVisible(ProviderId, WidgetRowId);
            IsWidgetToggleEnabled = WidgetSettingsService.IsProviderVisible(ProviderId);
        }
    }

    public sealed class ResetCreditViewModel
    {
        public string TokenTitle { get; }
        public string ExpiresText { get; }

        public ResetCreditViewModel(int index, ResetCreditGrant credit)
        {
            TokenTitle = Loc.Format("Card_ResetIndex", index);
            ExpiresText = FormatNullableLocalDateTime(credit.ExpiresAt);
        }

        private static string FormatNullableLocalDateTime(DateTimeOffset? timestamp)
            => timestamp is { } value ? FormatLocalDateTime(value) : Loc.Get("Common_Unknown");

        private static string FormatLocalDateTime(DateTimeOffset timestamp)
        {
            var local = timestamp.ToLocalTime();
            return $"{local:MMM d, yyyy h:mm tt}";
        }
    }

    /// <summary>Everything the dashboard card template binds to, computed once from a fetch result.</summary>
    public sealed class ProviderCardViewModel
    {
        public string DisplayName { get; }
        public string Initial { get; }
        public bool IsActive { get; }

        public string Plan { get; }
        public Visibility PlanVisibility { get; }
        public string PageTitle { get; }
        public string PageTitleAccent { get; }
        public Visibility PageTitleAccentVisibility { get; }
        public Visibility ActiveVisibility { get; }

        public string Error { get; }
        public Visibility ErrorVisibility { get; }
        public Visibility ContentVisibility { get; }

        public bool IsFixable { get; }
        public Visibility FixVisibility { get; }
        public ProviderId ProviderId { get; }

        public string Email { get; }
        public Visibility EmailVisibility { get; }

        public string CostText { get; }
        public Visibility CostVisibility { get; }
        public string CreditLeftText { get; }
        public string CreditLimitText { get; }
        public double CreditPercent { get; }
        public Brush CreditBrush { get; }
        public Visibility CreditVisibility { get; }
        public double CreditOpacity { get; }
        public string PricingText { get; }
        public Brush PricingBrush { get; }
        public Visibility PricingVisibility { get; }

        public string SourceText { get; }
        public Visibility SourceVisibility { get; }
        public bool IsProviderWidgetVisible { get; internal set; }
        public string ProviderWidgetToggleName { get; }
        public string ProviderWidgetToggleText => IsProviderWidgetVisible ? Loc.Get("Card_Widget") : Loc.Get("Card_Ignored");
        public Visibility ProviderWidgetToggleVisibility => IsSetupRequired ? Visibility.Collapsed : Visibility.Visible;
        public bool IsProviderPinned { get; internal set; }
        public string ProviderPinToggleName { get; }
        public string ProviderPinToggleText => IsProviderPinned ? Loc.Get("Card_Pinned") : Loc.Get("Card_Pin");
        /// <summary>Pinning only makes sense for a provider the widget is allowed to draw at all.</summary>
        public bool IsProviderPinToggleEnabled => IsProviderWidgetVisible;
        public Visibility ProviderPinToggleVisibility => ProviderWidgetToggleVisibility;
        public Visibility WidgetOptionsVisibility => IsSetupRequired ? Visibility.Collapsed : ContentVisibility;

        public IReadOnlyList<BarViewModel> Bars { get; }
        public Visibility BarsVisibility { get; }
        public IReadOnlyList<TextMetricViewModel> TextMetrics { get; }
        public Visibility TextMetricsVisibility { get; }
        public WidgetRowToggleViewModel CreditWidgetToggle { get; }
        public WidgetRowToggleViewModel AdditionalUsageWidgetToggle { get; }
        public WidgetRowToggleViewModel ResetCreditsWidgetToggle { get; }

        public string AdditionalUsageStatusText { get; }
        public string AdditionalUsageSpendText { get; }
        public Visibility AdditionalUsageVisibility { get; }
        public double AdditionalUsageOpacity { get; }

        public string ResetCreditsCountText { get; }
        public string ResetCreditsGrantedText { get; }
        public string ResetCreditsExpiresText { get; }
        public IReadOnlyList<ResetCreditViewModel> ResetCreditItems { get; }
        public Visibility ResetCreditsVisibility { get; }
        public double ResetCreditsOpacity { get; }

        public Brush AvatarBrush { get; }
        public Brush AvatarForeground { get; }
        public Brush CardBorderBrush { get; }
        public Thickness CardBorderThickness { get; }

        public string UsageDashboardUrl { get; }

        public bool HasModelBreakdown { get; }
        public string ModelBreakdownSourceNote { get; }
        public IReadOnlyList<ModelUsageItemViewModel> ModelItems { get; }
        public ProviderUsageHistoryViewModel UsageHistoryDetails { get; }

        public bool IsSetupRequired { get; }
        public Visibility SetupRequiredVisibility { get; }
        public bool IsOAuthLoginRequired { get; }
        public Visibility OAuthLoginVisibility { get; }
        public string OAuthLoginText { get; }
        public string OAuthLoginDescription { get; }
        public string SetupHint { get; }
        public string SetupTitle { get; }
        public string? SetupUrl { get; }
        public Visibility SetupUrlVisibility { get; }
        public bool IsCompactSetupCard { get; }
        public double SuggestedDetailWidth { get; }
        public double SuggestedDetailHeight { get; }

        public ProviderCardViewModel(UsageResult r, bool isActive, UsageHistory? usageHistoryOverride = null)
        {
            DisplayName = r.DisplayName;
            Initial = string.IsNullOrEmpty(DisplayName) ? "?" : DisplayName[..1].ToUpperInvariant();
            IsActive = isActive;
            ActiveVisibility = isActive ? Visibility.Visible : Visibility.Collapsed;
            ProviderId = r.Id;
            IsProviderWidgetVisible = WidgetSettingsService.IsProviderVisible(r.Id);
            ProviderWidgetToggleName = Loc.Format("Dashboard_ShowItemInWidget", DisplayName);
            IsProviderPinned = WidgetSettingsService.IsProviderPinned(r.Id);
            ProviderPinToggleName = Loc.Format("Dashboard_PinProviderInWidget", DisplayName);

            var bars = new List<BarViewModel>();
            var textMetrics = new List<TextMetricViewModel>();
            var resetCreditItems = new List<ResetCreditViewModel>();
            AdditionalUsageStatusText = string.Empty;
            AdditionalUsageSpendText = string.Empty;
            AdditionalUsageVisibility = Visibility.Collapsed;
            AdditionalUsageOpacity = 1.0;
            ResetCreditsCountText = string.Empty;
            ResetCreditsGrantedText = string.Empty;
            ResetCreditsExpiresText = string.Empty;
            ResetCreditsVisibility = Visibility.Collapsed;
            ResetCreditsOpacity = 1.0;
            CreditLeftText = string.Empty;
            CreditLimitText = string.Empty;
            CreditPercent = 0;
            CreditBrush = Ui.ConsumedUsageBrush(0);
            CreditOpacity = 1.0;
            PricingText = string.Empty;
            PricingBrush = Ui.Res("TextFillColorSecondaryBrush");
            PricingVisibility = Visibility.Collapsed;
            var creditWidgetRow = r.Id == ProviderId.Zai
                ? new WidgetRowOption(WidgetSettingsService.RowPrimary, Loc.Get("Card_Session"))
                : new WidgetRowOption(WidgetSettingsService.RowCredits, Loc.Get("Dashboard_Credits"));
            CreditWidgetToggle = new WidgetRowToggleViewModel(r.Id, creditWidgetRow);
            AdditionalUsageWidgetToggle = new WidgetRowToggleViewModel(r.Id, new WidgetRowOption(WidgetSettingsService.RowAdditionalUsage, Loc.Get("Dashboard_AdditionalUsage")));
            ResetCreditsWidgetToggle = new WidgetRowToggleViewModel(r.Id, new WidgetRowOption(WidgetSettingsService.RowResetCredits, Loc.Get("Dashboard_ResetCredits")));
            if (r.Ok && r.Fetch is { } f)
            {
                var u = f.Usage;
                if (r.Id == ProviderId.Zai && u.Pricing is { } pricing)
                {
                    PricingText = pricing.Display;
                    PricingBrush = Ui.Res(pricing.Period == "PEAK"
                        ? "SystemFillColorCautionBrush"
                        : "AccentFillColorSecondaryBrush");
                    PricingVisibility = Visibility.Visible;
                }
                if (r.Id == ProviderId.OpenCode)
                {
                    var usageVal = u.Cost != null ? u.Cost.Display : "—";
                    var balanceText = u.Secondary?.ResetDescription;
                    var balanceVal = balanceText != null
                        ? "$" + balanceText.Split(' ')[0]
                        : "—";
                    textMetrics.Add(new TextMetricViewModel(r.Id, WidgetSettingsService.RowUsage, Loc.Get("Card_Usage"), usageVal));
                    textMetrics.Add(new TextMetricViewModel(r.Id, WidgetSettingsService.RowBalance, Loc.Get("Card_Balance"), balanceVal));
                    CostText = string.Empty;
                }
                else if (r.Id == ProviderId.Antigravity)
                {
                    foreach (var (rowId, label, window) in BuildAntigravityBarSpecs(u))
                    {
                        bars.Add(new BarViewModel(r.Id, rowId, label, window));
                    }
                    CostText = u.Cost != null ? $"{u.Cost.Label}: {u.Cost.Display}" : string.Empty;
                }
                else
                {
                    bool creditsOnly = r.Id is ProviderId.Copilot or ProviderId.Grok && u.Cost is { Label: "Credits" };
                    if (!creditsOnly)
                    {
                        if (u.HasPrimaryWindow)
                        {
                            var primaryLabel = u.Primary.Label ?? r.Provider?.SessionLabel ?? Loc.Get("Card_Session");
                            bars.Add(new BarViewModel(r.Id, WidgetSettingsService.RowPrimary, primaryLabel, u.Primary));
                        }
                        if (u.Secondary != null)
                        {
                            var secondaryLabel = u.Secondary.Label ?? r.Provider?.WeeklyLabel ?? Loc.Get("Card_Weekly");
                            bars.Add(new BarViewModel(r.Id, WidgetSettingsService.RowSecondary, secondaryLabel, u.Secondary));
                        }
                        if (u.ModelSpecific != null) bars.Add(new BarViewModel(r.Id, WidgetSettingsService.RowModelSpecific, u.ModelSpecific.Label ?? ModelSpecificLabel(r.Id), u.ModelSpecific));
                        if (u.Monthly != null) bars.Add(new BarViewModel(r.Id, WidgetSettingsService.RowMonthly, Loc.Get("Card_Monthly"), u.Monthly));
                        foreach (var extra in u.ExtraRateWindows) bars.Add(new BarViewModel(r.Id, extra));
                    }

                    if (u.Cost is { Label: "Credits" } credits)
                    {
                        var remaining = credits.Amount;
                        if (credits.IsUncapped)
                        {
                            CreditPercent = 0;
                            CreditLeftText = $"{FormatCount(credits.Amount)} Credits used";
                            CreditLimitText = FormatUncappedCreditDetail(credits.ResetsAt, u.Primary.ResetDescription);
                        }
                        else if (credits.Limit is { } limit && limit > 0)
                        {
                            var used = System.Math.Max(0, limit - remaining);
                            CreditPercent = System.Math.Clamp(used / limit * 100, 0, 100);
                            CreditLeftText = Loc.Format("Card_CreditsUsedOfLimit", FormatCount(used), FormatCount(limit));
                            CreditLimitText = FormatCreditReset(credits.ResetsAt, u.Primary.ResetDescription);
                        }
                        else
                        {
                            // No cap reported (e.g. Codex Business/Enterprise): show the raw balance
                            // on its own instead of a fabricated "N / N".
                            CreditPercent = 0;
                            CreditLeftText = Loc.Format("Card_CreditsCount", FormatCount(remaining));
                            CreditLimitText = FormatCreditReset(credits.ResetsAt, u.Primary.ResetDescription);
                        }
                        CreditBrush = Ui.ConsumedUsageBrush(CreditPercent);
                        CreditOpacity = r.Id == ProviderId.Codex && !credits.IsUncapped && remaining <= 0 ? 0.55 : 1.0;
                        CostText = string.Empty;
                    }
                    else
                    {
                        CostText = u.Cost != null ? $"{u.Cost.Label}: {u.Cost.Display}" : string.Empty;
                    }

                    if (r.Id is ProviderId.Copilot or ProviderId.Grok && u.AdditionalUsage is { } additional)
                    {
                        bool muted = !additional.Enabled;
                        AdditionalUsageStatusText = additional.StatusText;
                        AdditionalUsageSpendText = additional.SpendText;
                        AdditionalUsageVisibility = Visibility.Visible;
                        AdditionalUsageOpacity = muted ? 0.55 : 1.0;
                    }

                    if (u.ResetCredits is { } resetCredits)
                    {
                        ResetCreditsCountText = FormatAvailableResetCredits(resetCredits.AvailableCount)
                            + (resetCredits.IsCached ? " " + Loc.Get("Card_LastKnown") : string.Empty);
                        ResetCreditsGrantedText = FormatResetCreditTimes(resetCredits.Credits, static c => c.GrantedAt);
                        ResetCreditsExpiresText = FormatResetCreditTimes(resetCredits.Credits, static c => c.ExpiresAt);
                        for (int i = 0; i < resetCredits.Credits.Count; i++)
                            resetCreditItems.Add(new ResetCreditViewModel(i + 1, resetCredits.Credits[i]));
                        ResetCreditsVisibility = Visibility.Visible;
                        ResetCreditsOpacity = resetCredits.IsCached ? 0.7 : resetCredits.AvailableCount > 0 ? 1.0 : 0.55;
                    }
                }

                Plan = PlanDisplayNames.ForTitle(r.Id, r.DisplayName, u.LoginMethod);
                Email = u.Email ?? string.Empty;
                SourceText = r.Source.IsKnown ? r.Source.SourceText : Loc.Format("Card_ViaSource", f.SourceLabel);
                Error = string.Empty;
            }
            else
            {
                Plan = string.Empty; Email = string.Empty; CostText = string.Empty;
                CreditLeftText = string.Empty; CreditLimitText = string.Empty;
                SourceText = r.Source.IsKnown ? r.Source.SourceText : string.Empty;
                Error = r.Error ?? Loc.Get("Common_Unavailable");
            }
            Bars = bars;
            BarsVisibility = bars.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            TextMetrics = textMetrics;
            TextMetricsVisibility = textMetrics.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            ResetCreditItems = resetCreditItems;

            var usageHistory = r.History ?? usageHistoryOverride;
            UsageHistoryDetails = ProviderUsageHistoryViewModel.From(usageHistory);

            var modelList = new List<ModelUsageItemViewModel>();
            string sourceNote = string.Empty;
                    if (usageHistory is { } history
                        && (history.Today?.ModelBreakdown ?? history.Last30Days?.ModelBreakdown) is { } breakdown)
            {
                sourceNote = breakdown.SourceNote;
                ulong maxTokens = 0;
                foreach (var entry in breakdown.Models)
                {
                    if (entry.TotalTokens > maxTokens) maxTokens = entry.TotalTokens;
                }
                foreach (var entry in breakdown.Models)
                {
                    modelList.Add(new ModelUsageItemViewModel(entry, maxTokens));
                }
            }
            ModelItems = modelList;
            ModelBreakdownSourceNote = sourceNote;
            HasModelBreakdown = ShouldShowModelBreakdown(r.Id, modelList.Count);

            bool ok = r.Ok;
            IsFixable = !ok && r.Id is ProviderId.Copilot or ProviderId.Cursor or ProviderId.OpenCode or ProviderId.OpenCodeGo;
            FixVisibility = IsFixable ? Visibility.Visible : Visibility.Collapsed;
            PlanVisibility = string.IsNullOrEmpty(Plan) ? Visibility.Collapsed : Visibility.Visible;

            var loginForHeader = r.Ok && r.Fetch is { } fetch ? fetch.Usage.LoginMethod : null;
            (PageTitle, PageTitleAccent) = PlanDisplayNames.ForPageHeader(r.Id, DisplayName, loginForHeader);
            PageTitleAccentVisibility = string.IsNullOrEmpty(PageTitleAccent)
                ? Visibility.Collapsed
                : Visibility.Visible;
            EmailVisibility = string.IsNullOrEmpty(Email) ? Visibility.Collapsed : Visibility.Visible;
            CostVisibility = string.IsNullOrEmpty(CostText) ? Visibility.Collapsed : Visibility.Visible;
            CreditVisibility = string.IsNullOrEmpty(CreditLeftText) ? Visibility.Collapsed : Visibility.Visible;
            SourceVisibility = string.IsNullOrEmpty(SourceText) ? Visibility.Collapsed : Visibility.Visible;
            IsSetupRequired = !ok && r.ErrorKind == ProviderErrorKind.NotInstalled;
            IsOAuthLoginRequired = !ok && r.ErrorKind == ProviderErrorKind.AuthRequired
                && r.Id is ProviderId.Claude;
            OAuthLoginVisibility = IsOAuthLoginRequired ? Visibility.Visible : Visibility.Collapsed;
            OAuthLoginText = Loc.Get("Card_LoginWithClaude");
            OAuthLoginDescription = r.Id switch
            {
                ProviderId.Claude => Loc.Get("Card_OAuthClaudeDesc"),
                _ => Loc.Get("Card_OAuthGenericDesc"),
            };
            ErrorVisibility = ok || IsSetupRequired || IsOAuthLoginRequired ? Visibility.Collapsed : Visibility.Visible;
            ContentVisibility = ok ? Visibility.Visible : Visibility.Collapsed;

            AvatarBrush = isActive ? Ui.Accent : new SolidColorBrush(Color.FromArgb(40, 128, 128, 128));
            AvatarForeground = isActive ? new SolidColorBrush(Colors.White) : Ui.Res("TextFillColorPrimaryBrush");
            CardBorderBrush = isActive ? Ui.Accent : Ui.Res("CardStrokeColorDefaultBrush");
            CardBorderThickness = new Thickness(isActive ? 1.5 : 1);

            UsageDashboardUrl = ResolveLinkUrl(r, u => u.UsageDashboardUrl, DefaultUsageDashboardUrl);
            SetupHint = IsSetupRequired ? ProviderSetupInfo.Hint(r.Id) : string.Empty;
            SetupTitle = Loc.Get("Settings_Provider_StatusNotSetUp");
            SetupUrl = IsSetupRequired ? ProviderSetupInfo.SetupUrl(r.Id) : null;
            SetupUrlVisibility = string.IsNullOrEmpty(SetupUrl) ? Visibility.Collapsed : Visibility.Visible;
            IsCompactSetupCard = IsSetupRequired;
            SetupRequiredVisibility = IsSetupRequired ? Visibility.Visible : Visibility.Collapsed;
            SuggestedDetailWidth = DashboardLayoutMetrics.EstimateDetailWidth(this);
            SuggestedDetailHeight = DashboardLayoutMetrics.EstimateDetailHeight(this);
        }

        internal void RefreshVisibility()
        {
            IsProviderWidgetVisible = WidgetSettingsService.IsProviderVisible(ProviderId);
            IsProviderPinned = WidgetSettingsService.IsProviderPinned(ProviderId);
            foreach (var bar in Bars) bar.RefreshVisibility();
            foreach (var metric in TextMetrics) metric.RefreshVisibility();
            CreditWidgetToggle.RefreshVisibility();
            AdditionalUsageWidgetToggle.RefreshVisibility();
            ResetCreditsWidgetToggle.RefreshVisibility();
        }

        private static string ResolveLinkUrl(
            UsageResult r,
            Func<UsageSnapshot, string?> fromSnapshot,
            Func<ProviderId, string> fallback)
        {
            if (r.Ok && r.Fetch is { } f)
            {
                var url = fromSnapshot(f.Usage);
                if (EndpointUrlValidator.TryCreateSafeExternalUri(url, out var uri))
                    return uri.AbsoluteUri;
            }
            return fallback(r.Id);
        }

        private static string DefaultUsageDashboardUrl(ProviderId id) => id switch
        {
            ProviderId.Codex => "https://chatgpt.com/codex/settings/usage",
            ProviderId.Claude => "https://claude.ai/new#settings/usage",
            ProviderId.Cursor => "https://cursor.com/dashboard/spending",
            ProviderId.OpenCode or ProviderId.OpenCodeGo => "https://opencode.ai",
            ProviderId.Copilot => "https://github.com/settings/billing/ai_usage",
            ProviderId.Antigravity => "https://aistudio.google.com/usage",
            ProviderId.Grok => "https://grok.com/?_s=usage",
            ProviderId.Devin => "https://app.devin.ai",
            ProviderId.Cline => "https://app.cline.bot/dashboard/credits",
            ProviderId.ClinePass => "https://app.cline.bot/dashboard/subscription",
            ProviderId.Zai => "https://z.ai/manage-apikey/coding-plan/personal/my-plan",
            ProviderId.Kimi => "https://www.kimi.com/code/console",
            _ => string.Empty,
        };

        private static string FormatCount(double value)
            => value.ToString(value % 1 == 0 ? "N0" : "N2", CultureInfo.CurrentCulture);

        private static string FormatCreditReset(DateTimeOffset? resetsAt, string? resetCountdown)
        {
            if (resetsAt is DateTimeOffset reset)
            {
                var local = reset.ToLocalTime();
                return Loc.Format("Card_ResetsAt", $"{local:MMM d}", $"{local:h:mm tt}");
            }

            return resetCountdown is { Length: > 0 } countdown ? Loc.Format("Card_ResetsIn", countdown) : string.Empty;
        }

        private static string FormatUncappedCreditDetail(DateTimeOffset? resetsAt, string? resetCountdown)
        {
            var reset = FormatCreditReset(resetsAt, resetCountdown);
            return reset.Length > 0 ? $"No cap · {reset}" : "No cap";
        }

        private static string FormatAvailableResetCredits(int count)
            => count == 1 ? Loc.Get("Card_AvailableOne") : Loc.Format("Card_AvailableMany", count.ToString("N0", CultureInfo.CurrentCulture));

        private static string FormatResetCreditTimes(IReadOnlyList<ResetCreditGrant> credits, Func<ResetCreditGrant, DateTimeOffset?> selector)
        {
            var values = new List<string>();
            int datedCount = 0;
            foreach (var credit in credits)
            {
                if (selector(credit) is not DateTimeOffset timestamp)
                    continue;

                datedCount++;
                if (values.Count < 3)
                    values.Add(FormatLocalDateTime(timestamp));
            }

            if (values.Count == 0)
                return "—";
            if (datedCount > values.Count)
                values.Add(Loc.Format("Card_MoreCount", datedCount - values.Count));
            return string.Join("; ", values);
        }

        private static string FormatLocalDateTime(DateTimeOffset timestamp)
        {
            var local = timestamp.ToLocalTime();
            return $"{local:MMM d h:mm tt}";
        }

        private static string ModelSpecificLabel(ProviderId id) => id switch
        {
            ProviderId.Cursor => Loc.Get("Card_ApiUsage"),
            ProviderId.Copilot => Loc.Get("Card_Completions"),
            _ => Loc.Get("Card_Model"),
        };

        internal static IReadOnlyList<(string WidgetRowId, string Label, RateWindow Window)> BuildAntigravityBarSpecs(UsageSnapshot u)
        {
            var specs = new List<(string, string, RateWindow)>();
            // Keep short-window (5h) above Weekly to match Codex and the taskbar/tooltip ordering.
            if (u.ModelSpecific != null) specs.Add((WidgetSettingsService.RowModelSpecific, "Gemini 5h", u.ModelSpecific));
            if (u.HasPrimaryWindow) specs.Add((WidgetSettingsService.RowPrimary, "Gemini Weekly", u.Primary));
            if (u.Monthly != null) specs.Add((WidgetSettingsService.RowMonthly, "Other 5h", u.Monthly));
            if (u.Secondary != null) specs.Add((WidgetSettingsService.RowSecondary, "Other Weekly", u.Secondary));
            foreach (var extra in u.ExtraRateWindows)
            {
                specs.Add((WidgetSettingsService.RowIdForNamedExtra(ProviderId.Antigravity, extra), extra.Title, extra.Window));
            }
            return specs;
        }

        internal static bool ShouldShowModelBreakdown(ProviderId providerId, int modelCount)
            => providerId != ProviderId.Codex && modelCount > 0;
    }

    /// <summary>Small helpers for resolving theme brushes from code (keeps templates converter-free).</summary>
    internal static class Ui
    {
        public static Brush Res(string key)
        {
            if (Application.Current.Resources.TryGetValue(key, out var resource) && resource is Brush brush)
                return brush;
            return new SolidColorBrush(Color.FromArgb(255, 128, 128, 128));
        }
        public static Brush Accent => Res("AccentFillColorDefaultBrush");

        /// <summary>Usage color for a display percent (already converted by <see cref="WidgetSettingsService.DisplayPercent"/>).</summary>
        public static Brush UsageBrush(double displayPercent)
            => CopyBrush(Res(WidgetSettingsService.GetUsageBrushResourceKeyForDisplayPercent(displayPercent)));

        /// <summary>Usage color from raw consumed percent, honoring percentage display mode.</summary>
        public static Brush UsageBrushFromUsed(double usedPercent)
            => CopyBrush(Res(WidgetSettingsService.GetUsageBrushResourceKey(usedPercent)));

        public static Brush UsageBarBrush(double displayPercent, PaceSeverity? pace)
            => CopyBrush(Res(WidgetSettingsService.GetUsageBarBrushResourceKey(displayPercent, pace)));

        /// <summary>Consumed-meter color (credits), always using consumed thresholds.</summary>
        public static Brush ConsumedUsageBrush(double consumedPercent)
            => CopyBrush(Res(WidgetSettingsService.GetConsumedUsageBrushResourceKey(consumedPercent)));

        private static Brush CopyBrush(Brush brush)
            => brush is SolidColorBrush solid
                ? new SolidColorBrush(solid.Color)
                : brush;

        /// <summary>
        /// Parse a provider's logo path into a fresh Geometry. A Geometry can have only one parent,
        /// so callers that render provider glyphs must build a new instance per element — never share.
        /// Returns null if unavailable.
        /// </summary>
        public static Microsoft.UI.Xaml.Media.Geometry? Glyph(ProviderId id)
        {
            if (!ProviderGlyphs.Data.TryGetValue(id, out var data) || string.IsNullOrWhiteSpace(data))
                return null;
            try
            {
                return ParseFreshGeometry(data);
            }
            catch { return null; }
        }

        /// <summary>Parse provider path markup into geometry (same format as ProviderGlyphs / XamlBindingHelper).</summary>
        internal static Microsoft.UI.Xaml.Media.Geometry? ParseFreshGeometry(string pathData)
        {
            if (string.IsNullOrWhiteSpace(pathData))
                return null;
            try
            {
                return (Microsoft.UI.Xaml.Media.Geometry)Microsoft.UI.Xaml.Markup.XamlBindingHelper
                    .ConvertValue(typeof(Microsoft.UI.Xaml.Media.Geometry), pathData);
            }
            catch { return null; }
        }
    }
}

using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using TaskbarQuota.AgentActivity;
using TaskbarQuota.Controls;
using TaskbarQuota.Localization;
using TaskbarQuota.Services;
using TaskbarQuota.Usage;

namespace TaskbarQuota.Tests;

[Collection(WidgetRowSettingsCollection.Name)]
public sealed class LocalizationTests : IDisposable
{
    private static readonly Regex PlaceholderRegex = new(@"\{(\d+)\}", RegexOptions.Compiled);

    private static string LanguagePreferencePath =>
        Path.Combine(AppStorage.AppDataDirectory, "language.txt");

    public LocalizationTests()
    {
        ResetState();
    }

    public void Dispose()
    {
        ResetState();
    }

    private static void ResetState()
    {
        if (File.Exists(LanguagePreferencePath))
            File.Delete(LanguagePreferencePath);
        LocalizationService.SetLanguageForTesting(SupportedLanguages.DefaultCode, systemLanguagesOverride: null);
    }

    [Fact]
    public void Catalog_contains_all_87_supported_languages_and_excludes_hebrew()
    {
        Assert.Equal(87, SupportedLanguages.All.Count);
        Assert.Equal(
            SupportedLanguages.All.Count,
            SupportedLanguages.All.Select(l => l.Code).Distinct(StringComparer.OrdinalIgnoreCase).Count());

        Assert.DoesNotContain(
            SupportedLanguages.All,
            l => l.Code.StartsWith("he", StringComparison.OrdinalIgnoreCase)
                 || l.Code.Equals("iw", StringComparison.OrdinalIgnoreCase)
                 || l.EnglishName.Contains("Hebrew", StringComparison.OrdinalIgnoreCase));

        var embeddedResourceNames = typeof(LocalizationService).Assembly.GetManifestResourceNames();
        Assert.DoesNotContain(
            embeddedResourceNames,
            name => name.Contains(".he-", StringComparison.OrdinalIgnoreCase)
                    || name.Contains(".he_", StringComparison.OrdinalIgnoreCase)
                    || name.Contains(".iw", StringComparison.OrdinalIgnoreCase));

        Assert.Null(SupportedLanguages.ResolveTag("he-IL"));
        Assert.Null(SupportedLanguages.ResolveTag("he"));
        Assert.Null(SupportedLanguages.ResolveTag("iw-IL"));
        Assert.Equal("en-US", SupportedLanguages.ResolvePreferred(["he-IL", "he"]).Code);
    }

    [Fact]
    public void Every_supported_language_has_a_complete_embedded_resw_with_matching_placeholders()
    {
        var master = LocalizationService.LoadCatalogForTesting(SupportedLanguages.DefaultCode);
        Assert.True(master.Count >= 350, $"Expected comprehensive master catalog, got {master.Count} entries.");

        var expectedPlaceholders = master.ToDictionary(
            kvp => kvp.Key,
            kvp => PlaceholderRegex.Matches(kvp.Value).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal));

        var errors = new List<string>();
        foreach (var lang in SupportedLanguages.All)
        {
            var catalog = LocalizationService.LoadCatalogForTesting(lang.Code);
            if (catalog.Count == 0)
            {
                errors.Add($"{lang.Code}: embedded catalog failed to load or is empty.");
                continue;
            }

            foreach (var key in master.Keys)
            {
                if (!catalog.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value))
                {
                    errors.Add($"{lang.Code}: missing or empty key '{key}'.");
                    continue;
                }

                var actualPlaceholders = PlaceholderRegex.Matches(value)
                    .Select(m => m.Groups[1].Value)
                    .ToHashSet(StringComparer.Ordinal);
                if (!actualPlaceholders.SetEquals(expectedPlaceholders[key]))
                {
                    errors.Add(
                        $"{lang.Code}/{key}: placeholder mismatch " +
                        $"(expected {{{string.Join(",", expectedPlaceholders[key].OrderBy(x => x))}}}, " +
                        $"got {{{string.Join(",", actualPlaceholders.OrderBy(x => x))}}}).");
                }
            }

            foreach (var extra in catalog.Keys.Except(master.Keys))
                errors.Add($"{lang.Code}: unexpected extra key '{extra}'.");
        }

        Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors.Take(25)));
    }

    [Theory]
    [InlineData("fr-FR")]
    [InlineData("ja-JP")]
    [InlineData("zh-CN")]
    [InlineData("zh-TW")]
    [InlineData("hi-IN")]
    [InlineData("ar-SA")]
    [InlineData("es-ES")]
    [InlineData("de-DE")]
    [InlineData("ko-KR")]
    [InlineData("pt-BR")]
    [InlineData("ru-RU")]
    [InlineData("ta-IN")]
    [InlineData("bn-IN")]
    [InlineData("ur-PK")]
    [InlineData("fa-IR")]
    public void Major_languages_provide_localized_core_ui_strings(string localeCode)
    {
        var en = LocalizationService.LoadCatalogForTesting("en-US");
        var localized = LocalizationService.LoadCatalogForTesting(localeCode);

        Assert.NotEqual(en["Common_Settings"], localized["Common_Settings"]);
        Assert.NotEqual(en["Common_Refresh"], localized["Common_Refresh"]);
        Assert.NotEqual(en["Nav_Providers"], localized["Nav_Providers"]);
    }

    [Theory]
    [InlineData("en-US", "en-US")]
    [InlineData("en-GB", "en-US")]
    [InlineData("fr-FR", "fr-FR")]
    [InlineData("fr-CA", "fr-CA")]
    [InlineData("fr-BE", "fr-FR")]
    [InlineData("ja-JP", "ja-JP")]
    [InlineData("ja", "ja-JP")]
    [InlineData("zh-CN", "zh-CN")]
    [InlineData("zh-Hans-SG", "zh-CN")]
    [InlineData("zh-TW", "zh-TW")]
    [InlineData("zh-Hant-HK", "zh-TW")]
    [InlineData("zh-HK", "zh-TW")]
    [InlineData("hi-IN", "hi-IN")]
    [InlineData("es-ES", "es-ES")]
    [InlineData("es-MX", "es-MX")]
    [InlineData("es-AR", "es-ES")]
    [InlineData("pt-BR", "pt-BR")]
    [InlineData("pt-PT", "pt-PT")]
    [InlineData("ar-EG", "ar-SA")]
    [InlineData("nb-NO", "nb-NO")]
    [InlineData("no", "nb-NO")]
    [InlineData("nn-NO", "nn-NO")]
    [InlineData("tl-PH", "fil-PH")]
    [InlineData("sr-Latn-ME", "sr-Latn-RS")]
    [InlineData("sr-Cyrl-BA", "sr-Cyrl-RS")]
    [InlineData("ca-ES-valencia", "ca-ES-valencia")]
    public void ResolveTag_maps_exact_regional_and_script_tags_accurately(string inputTag, string expectedCode)
    {
        var resolved = SupportedLanguages.ResolveTag(inputTag);
        Assert.NotNull(resolved);
        Assert.Equal(expectedCode, resolved!.Code);
    }

    [Fact]
    public void System_language_detection_picks_first_supported_language_and_falls_back_to_english()
    {
        LocalizationService.SetLanguageForTesting(
            LocalizationService.SystemDefaultPreference,
            () => ["he-IL", "zz-ZZ", "ja-JP", "en-US"]);

        Assert.True(LocalizationService.IsUsingSystemLanguage);
        Assert.Equal("ja-JP", LocalizationService.CurrentLanguage.Code);
        Assert.Equal("ja-JP", LocalizationService.DetectSystemLanguage().Code);

        LocalizationService.SetLanguageForTesting(
            LocalizationService.SystemDefaultPreference,
            () => ["he-IL", "xx-YY"]);

        Assert.Equal("en-US", LocalizationService.CurrentLanguage.Code);

        LocalizationService.SetLanguageForTesting(
            LocalizationService.SystemDefaultPreference,
            Array.Empty<string>);

        Assert.Equal("en-US", LocalizationService.CurrentLanguage.Code);
    }

    [Fact]
    public void SetLanguage_persists_preference_and_restores_across_reload()
    {
        LocalizationService.SetLanguageForTesting(
            LocalizationService.SystemDefaultPreference,
            () => ["de-DE"]);
        Assert.Equal("de-DE", LocalizationService.CurrentLanguage.Code);

        LocalizationService.SetLanguage("fr-FR");
        Assert.Equal("fr-FR", LocalizationService.SavedPreference);
        Assert.False(LocalizationService.IsUsingSystemLanguage);
        Assert.Equal("fr-FR", LocalizationService.CurrentLanguage.Code);
        Assert.True(File.Exists(LanguagePreferencePath));
        Assert.Equal("fr-FR", File.ReadAllText(LanguagePreferencePath).Trim());

        LocalizationService.ReloadFromDiskForTesting(() => ["de-DE"]);
        Assert.Equal("fr-FR", LocalizationService.SavedPreference);
        Assert.Equal("fr-FR", LocalizationService.CurrentLanguage.Code);

        LocalizationService.SetLanguage(LocalizationService.SystemDefaultPreference);
        Assert.True(LocalizationService.IsUsingSystemLanguage);
        Assert.Equal("de-DE", LocalizationService.CurrentLanguage.Code);
        Assert.Equal(LocalizationService.SystemDefaultPreference, File.ReadAllText(LanguagePreferencePath).Trim());
    }

    [Fact]
    public void Corrupt_or_unsupported_saved_preference_falls_back_to_system_default()
    {
        File.WriteAllText(LanguagePreferencePath, "he-IL");
        LocalizationService.ReloadFromDiskForTesting(() => ["zh-CN"]);

        Assert.True(LocalizationService.IsUsingSystemLanguage);
        Assert.Equal("zh-CN", LocalizationService.CurrentLanguage.Code);
    }

    [Theory]
    [InlineData("ar-SA", true)]
    [InlineData("fa-IR", true)]
    [InlineData("ug-CN", true)]
    [InlineData("ur-PK", true)]
    [InlineData("en-US", false)]
    [InlineData("fr-FR", false)]
    [InlineData("ja-JP", false)]
    [InlineData("zh-CN", false)]
    [InlineData("hi-IN", false)]
    public void FlowDirection_reflects_rtl_and_ltr_languages(string localeCode, bool expectedRtl)
    {
        LocalizationService.SetLanguageForTesting(localeCode);

        Assert.Equal(expectedRtl, LocalizationService.CurrentLanguage.IsRightToLeft);
        Assert.Equal(
            expectedRtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight,
            LocalizationService.CurrentFlowDirection);
    }

    [Fact]
    public void Live_language_switching_raises_event_and_updates_dynamic_formatted_outputs()
    {
        int changeCount = 0;
        void OnChanged(object? sender, EventArgs e) => changeCount++;

        LocalizationService.LanguageChanged += OnChanged;
        try
        {
            LocalizationService.SetLanguage("en-US");
            int afterEnglish = changeCount;
            var now = DateTimeOffset.UtcNow;
            string enSettings = Loc.Get("Common_Settings");
            string enWaiting = ProviderInstallDetector.WaitingMessage(ProviderId.Claude);
            string enWorking = new AgentActivityItem(
                "t1", ProviderId.Claude, "Claude", "title", AgentActivityStatus.Working, now, now).StatusText;

            // Selecting the same preference again should not fire a redundant notification.
            LocalizationService.SetLanguage("en-US");
            Assert.Equal(afterEnglish, changeCount);

            LocalizationService.SetLanguage("fr-FR");
            Assert.Equal(afterEnglish + 1, changeCount);

            string frSettings = Loc.Get("Common_Settings");
            string frWaiting = ProviderInstallDetector.WaitingMessage(ProviderId.Claude);
            string frWorking = new AgentActivityItem(
                "t1", ProviderId.Claude, "Claude", "title", AgentActivityStatus.Working, now, now).StatusText;

            Assert.NotEqual(enSettings, frSettings);
            Assert.NotEqual(enWaiting, frWaiting);
            Assert.NotEqual(enWorking, frWorking);

            var key = new QuotaWindowKey(ProviderId.Claude, "primary");
            var alert = QuotaAlertNotification.FromReplenishments(
                "Claude",
                [
                    new QuotaReplenishmentEvent(
                        new QuotaWindowObservation(key, Loc.Get("Card_Session"), 100, 300, null, 1, now),
                        new QuotaWindowObservation(key, Loc.Get("Card_Session"), 0, 300, null, 2, now),
                        QuotaReplenishmentKind.FullReplenishment)
                ]);
            Assert.Equal(Loc.Get("Alert_FullBody"), alert.Body);

            var spent = QuotaPacing.CardText(new PaceProjection(PaceSeverity.Spent, 100, 50, null, 50), DateTimeOffset.UtcNow);
            Assert.Equal(Loc.Get("Pace_LimitReached"), spent);
        }
        finally
        {
            LocalizationService.LanguageChanged -= OnChanged;
        }
    }

    [Fact]
    public void Loc_get_and_format_handle_unknown_keys_safely()
    {
        Assert.Equal(string.Empty, Loc.Get(string.Empty));
        Assert.Equal("NonExistent_Localization_Key", Loc.Get("NonExistent_Localization_Key"));
        Assert.Equal("NonExistent_Localization_Key", Loc.Format("NonExistent_Localization_Key", 42));
    }

    [Fact]
    public void Widget_labels_resolve_in_every_supported_language()
    {
        var mappedLabels = new (string Label, string Key)[]
        {
            ("Session", "Widget_Session"),
            ("Weekly", "Widget_Weekly"),
            ("Monthly", "Widget_Monthly"),
            ("Daily", "Widget_Daily"),
            ("Rolling", "Widget_Rolling"),
            ("Chat", "Widget_Chat"),
            ("Credits", "Widget_Credits"),
            ("Resets", "Widget_Resets"),
            ("Usage", "Widget_Usage"),
            ("Balance", "Widget_Balance"),
            ("Model", "Widget_Model"),
            ("API Usage", "Widget_ApiUsage"),
            ("Completions", "Widget_Completions"),
            ("Total usage", "Widget_TotalUsage"),
            ("Build Models", "Widget_BuildModels"),
            ("Spend limit", "Widget_SpendLimit"),
            ("Add'l usage", "Widget_AddlUsage"),
        };

        foreach (var lang in SupportedLanguages.All)
        {
            LocalizationService.SetLanguageForTesting(lang.Code);
            var catalog = LocalizationService.LoadCatalogForTesting(lang.Code);
            foreach (var (label, key) in mappedLabels)
            {
                Assert.True(catalog.TryGetValue(key, out var expected) && !string.IsNullOrWhiteSpace(expected),
                    $"{lang.Code}: missing widget label key {key}");
                Assert.Equal(expected, WidgetSummary.LocalizeWidgetLabelForTesting(label));
            }
        }
    }

    [Fact]
    public void Codex_widget_labels_follow_simplified_chinese_language_selection()
    {
        LocalizationService.SetLanguageForTesting("zh-CN");
        WidgetSettingsService.ResetRowVisibilityForTesting();
        try
        {
            var result = UsageResult.Success(ProviderId.Codex, new CodexLabelTestProvider(), new ProviderFetchResult(
                new UsageSnapshot(new RateWindow(10))
                {
                    Secondary = new RateWindow(20),
                    LoginMethod = "Plus",
                    Cost = new CostSnapshot(250, "credits", "Credits").WithLimit(1000),
                    ResetCredits = new ResetCreditsSnapshot(2,
                    [
                        new ResetCreditGrant("available", DateTimeOffset.Parse("2026-06-12T03:43:26Z"), DateTimeOffset.Parse("2026-07-12T03:43:26Z")),
                    ]),
                },
                "oauth"));

            var displayLabels = WidgetSummary.BuildRowDisplayLabelsForTesting(result, result.Fetch!.Usage);

            Assert.Equal(new[] { "会话", "每周", "额度", "重置" }, displayLabels);
            Assert.Equal("Spark 每周", WidgetSummary.LocalizeWidgetLabelForTesting("Spark Weekly"));
            Assert.Equal("未知标签", WidgetSummary.LocalizeWidgetLabelForTesting("未知标签"));
        }
        finally
        {
            WidgetSettingsService.ResetRowVisibilityForTesting();
        }
    }

    [Fact]
    public void Widget_rows_localize_before_using_the_english_abbreviation()
    {
        LocalizationService.SetLanguageForTesting("zh-CN");
        WidgetSettingsService.ResetRowVisibilityForTesting();
        try
        {
            var usage = new UsageSnapshot(new RateWindow(10, label: "API Usage")) { Secondary = new RateWindow(20) };
            var provider = new CodexLabelTestProvider();
            var result = UsageResult.Success(ProviderId.Codex, provider, new ProviderFetchResult(usage, "oauth"));

            Assert.Equal("API", WidgetSummary.BuildRowLabelsForTesting(result, usage)[0]);
            Assert.Equal(Loc.Get("Widget_ApiUsage"), WidgetSummary.BuildRowDisplayLabelsForTesting(result, usage)[0]);
        }
        finally
        {
            WidgetSettingsService.ResetRowVisibilityForTesting();
        }
    }

    [Fact]
    public void Widget_auxiliary_tooltip_strings_follow_simplified_chinese_language_selection()
    {
        LocalizationService.SetLanguageForTesting("zh-CN");

        Assert.Equal("无上限", Loc.Get("Widget_NoCap"));
        Assert.Equal("已用 250（无上限）", Loc.Format("Widget_CreditsUsedNoCap", "250"));
        Assert.Equal("额度余额", Loc.Get("Widget_CreditBalance"));
        Assert.Equal("其他", Loc.Get("Widget_Other"));
        Assert.Equal("（2h 后重置）", Loc.Format("Widget_ResetsParenthetical", "2h"));
        Assert.Equal("用量", Loc.Get("Widget_Usage"));
        Assert.Equal("余额", Loc.Get("Widget_Balance"));

        var usage = new UsageSnapshot(new RateWindow(25))
        {
            HasPrimaryWindow = true,
            ModelSpecific = new RateWindow(50, 300, DateTimeOffset.UtcNow.AddHours(2), "2h"),
            Monthly = new RateWindow(10, 300),
            Secondary = new RateWindow(20, 10080),
        };
        var lines = WidgetSummary.BuildAntigravityQuotaTooltip(usage, false).Split('\n');
        Assert.Contains("Gemini 5h: 50% （2h 后重置）", lines);
        Assert.Contains("Gemini 每周: 25%", lines);
        Assert.Contains("其他 5h: 10%", lines);
        Assert.Contains("其他 每周: 20%", lines);
    }

    private sealed class CodexLabelTestProvider : IUsageProvider
    {
        public ProviderId Id => ProviderId.Codex;
        public string DisplayName => "Codex";
        public string SessionLabel => "Session";
        public string WeeklyLabel => "Weekly";
        public BillingKind Billing => BillingKind.Subscription;

        public Task<ProviderFetchResult> FetchUsageAsync(CancellationToken ct = default)
            => throw new NotSupportedException();
    }
}

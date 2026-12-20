using System;
using System.Collections.Generic;
using System.Linq;

namespace TaskbarQuota.Localization;

public sealed record SupportedLanguage(
    string Code,
    string NativeName,
    string EnglishName,
    bool IsRightToLeft = false)
{
    public string PickerDisplayName =>
        string.Equals(NativeName, EnglishName, StringComparison.OrdinalIgnoreCase)
            ? NativeName
            : $"{NativeName} — {EnglishName}";
}

/// <summary>
/// Catalog of all 87 supported UI languages (matching Windows 11 display languages, excluding Hebrew)
/// and BCP-47 tag resolution for automatic Windows display-language detection.
/// </summary>
public static class SupportedLanguages
{
    public const string DefaultCode = "en-US";

    public static IReadOnlyList<SupportedLanguage> All { get; } =
    [
        new("en-US", "English", "English"),
        new("af-ZA", "Afrikaans", "Afrikaans"),
        new("am-ET", "አማርኛ", "Amharic"),
        new("ar-SA", "العربية", "Arabic", IsRightToLeft: true),
        new("as-IN", "অসমীয়া", "Assamese"),
        new("az-Latn-AZ", "Azərbaycan", "Azerbaijani"),
        new("be-BY", "Беларуская", "Belarusian"),
        new("bg-BG", "Български", "Bulgarian"),
        new("bn-IN", "বাংলা", "Bangla"),
        new("bs-Latn-BA", "Bosanski", "Bosnian"),
        new("ca-ES", "Català", "Catalan"),
        new("ca-ES-valencia", "Valencià", "Valencian"),
        new("chr-Cher-US", "ᏣᎳᎩ", "Cherokee"),
        new("cs-CZ", "Čeština", "Czech"),
        new("cy-GB", "Cymraeg", "Welsh"),
        new("da-DK", "Dansk", "Danish"),
        new("de-DE", "Deutsch", "German"),
        new("el-GR", "Ελληνικά", "Greek"),
        new("es-ES", "Español (España)", "Spanish (Spain)"),
        new("es-MX", "Español (México)", "Spanish (Mexico)"),
        new("et-EE", "Eesti", "Estonian"),
        new("eu-ES", "Euskara", "Basque"),
        new("fa-IR", "فارسی", "Persian", IsRightToLeft: true),
        new("fi-FI", "Suomi", "Finnish"),
        new("fil-PH", "Filipino", "Filipino"),
        new("fr-FR", "Français (France)", "French (France)"),
        new("fr-CA", "Français (Canada)", "French (Canada)"),
        new("ga-IE", "Gaeilge", "Irish"),
        new("gd-GB", "Gàidhlig", "Scottish Gaelic"),
        new("gl-ES", "Galego", "Galician"),
        new("gu-IN", "ગુજરાતી", "Gujarati"),
        new("hi-IN", "हिन्दी", "Hindi"),
        new("hr-HR", "Hrvatski", "Croatian"),
        new("hu-HU", "Magyar", "Hungarian"),
        new("hy-AM", "Հայերեն", "Armenian"),
        new("id-ID", "Bahasa Indonesia", "Indonesian"),
        new("is-IS", "Íslenska", "Icelandic"),
        new("it-IT", "Italiano", "Italian"),
        new("ja-JP", "日本語", "Japanese"),
        new("ka-GE", "ქართული", "Georgian"),
        new("kk-KZ", "Қазақ тілі", "Kazakh"),
        new("km-KH", "ខ្មែរ", "Khmer"),
        new("kn-IN", "ಕನ್ನಡ", "Kannada"),
        new("ko-KR", "한국어", "Korean"),
        new("kok-IN", "कोंकणी", "Konkani"),
        new("ky-KG", "Кыргызча", "Kyrgyz"),
        new("lb-LU", "Lëtzebuergesch", "Luxembourgish"),
        new("lo-LA", "ລາວ", "Lao"),
        new("lt-LT", "Lietuvių", "Lithuanian"),
        new("lv-LV", "Latviešu", "Latvian"),
        new("mi-NZ", "Māori", "Maori"),
        new("mk-MK", "Македонски", "Macedonian"),
        new("ml-IN", "മലയാളം", "Malayalam"),
        new("mr-IN", "मराठी", "Marathi"),
        new("ms-MY", "Bahasa Melayu", "Malay"),
        new("mt-MT", "Malti", "Maltese"),
        new("nb-NO", "Norsk bokmål", "Norwegian Bokmål"),
        new("ne-NP", "नेपाली", "Nepali"),
        new("nl-NL", "Nederlands", "Dutch"),
        new("nn-NO", "Norsk nynorsk", "Norwegian Nynorsk"),
        new("or-IN", "ଓଡ଼ିଆ", "Odia"),
        new("pa-IN", "ਪੰਜਾਬੀ", "Punjabi"),
        new("pl-PL", "Polski", "Polish"),
        new("pt-BR", "Português (Brasil)", "Portuguese (Brazil)"),
        new("pt-PT", "Português (Portugal)", "Portuguese (Portugal)"),
        new("quz-PE", "Runasimi", "Quechua"),
        new("ro-RO", "Română", "Romanian"),
        new("ru-RU", "Русский", "Russian"),
        new("si-LK", "සිංහල", "Sinhala"),
        new("sk-SK", "Slovenčina", "Slovak"),
        new("sl-SI", "Slovenščina", "Slovenian"),
        new("sq-AL", "Shqip", "Albanian"),
        new("sr-Cyrl-RS", "Српски (ћирилица)", "Serbian (Cyrillic)"),
        new("sr-Latn-RS", "Srpski (latinica)", "Serbian (Latin)"),
        new("sv-SE", "Svenska", "Swedish"),
        new("ta-IN", "தமிழ்", "Tamil"),
        new("te-IN", "తెలుగు", "Telugu"),
        new("th-TH", "ไทย", "Thai"),
        new("tr-TR", "Türkçe", "Turkish"),
        new("tt-RU", "Татар", "Tatar"),
        new("ug-CN", "ئۇيغۇرچە", "Uyghur", IsRightToLeft: true),
        new("uk-UA", "Українська", "Ukrainian"),
        new("ur-PK", "اردو", "Urdu", IsRightToLeft: true),
        new("uz-Latn-UZ", "Oʻzbek", "Uzbek"),
        new("vi-VN", "Tiếng Việt", "Vietnamese"),
        new("zh-CN", "简体中文", "Chinese (Simplified)"),
        new("zh-TW", "繁體中文", "Chinese (Traditional)"),
    ];

    public static SupportedLanguage Default => All[0];

    private static readonly Dictionary<string, SupportedLanguage> ByExactCode =
        All.ToDictionary(l => l.Code, StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<string, SupportedLanguage> ByPrimarySubtag = BuildPrimaryMap();

    private static Dictionary<string, SupportedLanguage> BuildPrimaryMap()
    {
        var map = new Dictionary<string, SupportedLanguage>(StringComparer.OrdinalIgnoreCase);
        foreach (var lang in All)
        {
            var dash = lang.Code.IndexOf('-');
            var primary = dash > 0 ? lang.Code[..dash] : lang.Code;
            map.TryAdd(primary, lang);
        }

        // Legacy/alias ISO-639 codes that Windows or .NET may emit.
        map["no"] = ByExactCode["nb-NO"];
        map["in"] = ByExactCode["id-ID"];
        map["tl"] = ByExactCode["fil-PH"];
        map["qu"] = ByExactCode["quz-PE"];
        return map;
    }

    public static SupportedLanguage? FindByCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return null;

        var normalized = code.Trim().Replace('_', '-');
        return ByExactCode.TryGetValue(normalized, out var exact) ? exact : null;
    }

    /// <summary>
    /// Maps a Windows/BCP-47 language tag (e.g. "zh-Hans-CN", "zh-HK", "fr-CA", "es-MX", "sr-Latn-RS", "hi-IN", "en-GB")
    /// to one of the supported languages, or null when unsupported.
    /// </summary>
    public static SupportedLanguage? ResolveTag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag))
            return null;

        var normalized = tag.Trim().Replace('_', '-');
        if (ByExactCode.TryGetValue(normalized, out var exact))
            return exact;

        var parts = normalized.Split('-', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return null;

        var primary = parts[0].ToLowerInvariant();

        if (primary == "zh")
        {
            foreach (var part in parts.Skip(1))
            {
                if (part.Equals("Hant", StringComparison.OrdinalIgnoreCase)
                    || part.Equals("TW", StringComparison.OrdinalIgnoreCase)
                    || part.Equals("HK", StringComparison.OrdinalIgnoreCase)
                    || part.Equals("MO", StringComparison.OrdinalIgnoreCase)
                    || part.Equals("CHT", StringComparison.OrdinalIgnoreCase))
                {
                    return ByExactCode["zh-TW"];
                }

                if (part.Equals("Hans", StringComparison.OrdinalIgnoreCase)
                    || part.Equals("CN", StringComparison.OrdinalIgnoreCase)
                    || part.Equals("SG", StringComparison.OrdinalIgnoreCase)
                    || part.Equals("CHS", StringComparison.OrdinalIgnoreCase))
                {
                    return ByExactCode["zh-CN"];
                }
            }

            return ByExactCode["zh-CN"];
        }

        if (primary == "pt")
        {
            return parts.Skip(1).Any(p => p.Equals("PT", StringComparison.OrdinalIgnoreCase))
                ? ByExactCode["pt-PT"]
                : ByExactCode["pt-BR"];
        }

        if (primary == "es")
        {
            return parts.Skip(1).Any(p =>
                p.Equals("MX", StringComparison.OrdinalIgnoreCase)
                || p.Equals("419", StringComparison.OrdinalIgnoreCase))
                ? ByExactCode["es-MX"]
                : ByExactCode["es-ES"];
        }

        if (primary == "fr")
        {
            return parts.Skip(1).Any(p => p.Equals("CA", StringComparison.OrdinalIgnoreCase))
                ? ByExactCode["fr-CA"]
                : ByExactCode["fr-FR"];
        }

        if (primary == "ca")
        {
            return parts.Skip(1).Any(p => p.Equals("valencia", StringComparison.OrdinalIgnoreCase))
                ? ByExactCode["ca-ES-valencia"]
                : ByExactCode["ca-ES"];
        }

        if (primary == "sr")
        {
            return parts.Skip(1).Any(p => p.Equals("Latn", StringComparison.OrdinalIgnoreCase))
                ? ByExactCode["sr-Latn-RS"]
                : ByExactCode["sr-Cyrl-RS"];
        }

        return ByPrimarySubtag.TryGetValue(primary, out var byPrimary) ? byPrimary : null;
    }

    /// <summary>
    /// Walks an ordered list of preferred BCP-47 tags (such as Windows' preferred UI languages)
    /// and returns the first supported match, falling back to English (en-US).
    /// </summary>
    public static SupportedLanguage ResolvePreferred(IEnumerable<string>? preferredTags)
    {
        if (preferredTags is not null)
        {
            foreach (var tag in preferredTags)
            {
                if (ResolveTag(tag) is { } match)
                    return match;
            }
        }

        return Default;
    }
}

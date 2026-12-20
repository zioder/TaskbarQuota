using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Xml.Linq;
using Microsoft.UI.Xaml;
using TaskbarQuota.Diagnostics;

namespace TaskbarQuota.Localization;

/// <summary>
/// Runtime localization service backed by standard WinUI Strings/&lt;locale&gt;/Resources.resw catalogs.
/// Defaults to the Windows display language (with BCP-47 fallback to English), supports explicit user
/// selection persisted in %LOCALAPPDATA%\TaskbarQuota\language.txt, and supports instant live switching
/// including FlowDirection for RTL languages.
/// </summary>
public static class LocalizationService
{
    public const string SystemDefaultPreference = "auto";

    private static readonly object Gate = new();
    private static readonly Assembly ResourceAssembly = typeof(LocalizationService).Assembly;
    private static readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, string>> CatalogCache =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly List<WeakReference<FrameworkElement>> FlowRoots = new();

    private static volatile bool _initialized;
    private static volatile string _savedPreference = SystemDefaultPreference;
    private static volatile SupportedLanguage _currentLanguage = SupportedLanguages.Default;
    private static volatile IReadOnlyDictionary<string, string> _activeCatalog = new Dictionary<string, string>();
    private static volatile IReadOnlyDictionary<string, string>? _fallbackCatalog;
    private static Func<IReadOnlyList<string>>? _systemLanguagesOverrideForTesting;

    public static event EventHandler? LanguageChanged;

    public static string SavedPreference
    {
        get
        {
            EnsureInitialized();
            return _savedPreference;
        }
    }

    public static bool IsUsingSystemLanguage =>
        string.Equals(SavedPreference, SystemDefaultPreference, StringComparison.OrdinalIgnoreCase);

    public static SupportedLanguage CurrentLanguage
    {
        get
        {
            EnsureInitialized();
            return _currentLanguage;
        }
    }

    public static CultureInfo ActiveCulture
    {
        get
        {
            EnsureInitialized();
            try
            {
                return CultureInfo.GetCultureInfo(_currentLanguage.Code);
            }
            catch (CultureNotFoundException)
            {
                return CultureInfo.InvariantCulture;
            }
        }
    }

    public static FlowDirection CurrentFlowDirection =>
        CurrentLanguage.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;

    private static string PreferencePath =>
        Path.Combine(AppStorage.AppDataDirectory, "language.txt");

    public static void Initialize()
    {
        lock (Gate)
        {
            if (_initialized)
                return;

            _fallbackCatalog ??= LoadCatalog(SupportedLanguages.DefaultCode);
            _savedPreference = ReadSavedPreference();
            ApplyResolvedLanguageUnlocked(ResolvePreferenceUnlocked(_savedPreference), raiseEvents: false);
            _initialized = true;
        }
    }

    public static SupportedLanguage DetectSystemLanguage()
    {
        var preferred = GetSystemPreferredLanguages();
        return SupportedLanguages.ResolvePreferred(preferred);
    }

    public static IReadOnlyList<string> GetSystemPreferredLanguages()
    {
        if (_systemLanguagesOverrideForTesting is { } testProvider)
            return testProvider();

        var tags = new List<string>(4);
        try
        {
            var winLanguages = Windows.System.UserProfile.GlobalizationPreferences.Languages;
            if (winLanguages is not null)
            {
                foreach (var lang in winLanguages)
                {
                    if (!string.IsNullOrWhiteSpace(lang))
                        tags.Add(lang);
                }
            }
        }
        catch
        {
            // Fall through to .NET UI cultures when WinRT GlobalizationPreferences is unavailable.
        }

        if (!string.IsNullOrWhiteSpace(CultureInfo.CurrentUICulture.Name))
            tags.Add(CultureInfo.CurrentUICulture.Name);
        if (!string.IsNullOrWhiteSpace(CultureInfo.InstalledUICulture.Name))
            tags.Add(CultureInfo.InstalledUICulture.Name);

        return tags;
    }

    /// <summary>
    /// Selects a UI language by code (e.g. "zh-CN", "fr-FR") or "auto"/null for Windows system default.
    /// Persists the preference and notifies all open windows and controls immediately.
    /// </summary>
    public static void SetLanguage(string? preference)
    {
        bool changed;
        lock (Gate)
        {
            EnsureInitializedUnlocked();
            string normalized = NormalizePreference(preference);
            var resolved = ResolvePreferenceUnlocked(normalized);
            bool prefChanged = !string.Equals(_savedPreference, normalized, StringComparison.OrdinalIgnoreCase);
            bool langChanged = !string.Equals(_currentLanguage.Code, resolved.Code, StringComparison.OrdinalIgnoreCase);

            _savedPreference = normalized;
            WriteSavedPreference(normalized);
            changed = prefChanged || langChanged;

            if (langChanged)
                ApplyResolvedLanguageUnlocked(resolved, raiseEvents: false);
        }

        if (changed)
            NotifyLanguageChanged();
    }

    public static string Get(string key)
    {
        if (string.IsNullOrEmpty(key))
            return string.Empty;

        EnsureInitialized();

        if (_activeCatalog.TryGetValue(key, out var value) && !string.IsNullOrEmpty(value))
            return value;

        if (_fallbackCatalog is not null
            && _fallbackCatalog.TryGetValue(key, out var fallback)
            && !string.IsNullOrEmpty(fallback))
        {
            return fallback;
        }

        return key;
    }

    public static string Format(string key, params object?[] args)
    {
        var template = Get(key);
        if (args.Length == 0)
            return template;

        try
        {
            return string.Format(ActiveCulture, template, args);
        }
        catch (FormatException)
        {
            if (_fallbackCatalog is not null
                && _fallbackCatalog.TryGetValue(key, out var fallback)
                && !string.IsNullOrEmpty(fallback))
            {
                try
                {
                    return string.Format(CultureInfo.InvariantCulture, fallback, args);
                }
                catch (FormatException)
                {
                }
            }

            return template;
        }
    }

    public static void RegisterFlowDirection(FrameworkElement root)
    {
        var direction = CurrentFlowDirection;
        lock (Gate)
        {
            PruneFlowRootsUnlocked();
            for (int i = 0; i < FlowRoots.Count; i++)
            {
                if (FlowRoots[i].TryGetTarget(out var existing) && ReferenceEquals(existing, root))
                {
                    root.FlowDirection = direction;
                    return;
                }
            }

            FlowRoots.Add(new WeakReference<FrameworkElement>(root));
            root.FlowDirection = direction;
        }
    }

    public static void UnregisterFlowDirection(FrameworkElement root)
    {
        lock (Gate)
        {
            FlowRoots.RemoveAll(wr =>
                !wr.TryGetTarget(out var target) || ReferenceEquals(target, root));
        }
    }

    internal static IReadOnlyDictionary<string, string> LoadCatalogForTesting(string code)
        => LoadCatalog(code);

    internal static void SetLanguageForTesting(string? preference, Func<IReadOnlyList<string>>? systemLanguagesOverride = null)
    {
        lock (Gate)
        {
            _systemLanguagesOverrideForTesting = systemLanguagesOverride;
            _fallbackCatalog ??= LoadCatalog(SupportedLanguages.DefaultCode);
            _savedPreference = NormalizePreference(preference);
            var resolved = ResolvePreferenceUnlocked(_savedPreference);
            ApplyResolvedLanguageUnlocked(resolved, raiseEvents: false);
            _initialized = true;
        }
    }

    internal static void ReloadFromDiskForTesting(Func<IReadOnlyList<string>>? systemLanguagesOverride = null)
    {
        lock (Gate)
        {
            _systemLanguagesOverrideForTesting = systemLanguagesOverride;
            _fallbackCatalog ??= LoadCatalog(SupportedLanguages.DefaultCode);
            _savedPreference = ReadSavedPreference();
            var resolved = ResolvePreferenceUnlocked(_savedPreference);
            ApplyResolvedLanguageUnlocked(resolved, raiseEvents: false);
            _initialized = true;
        }
    }

    private static void EnsureInitialized()
    {
        if (_initialized)
            return;

        Initialize();
    }

    private static void EnsureInitializedUnlocked()
    {
        if (_initialized)
            return;

        _fallbackCatalog ??= LoadCatalog(SupportedLanguages.DefaultCode);
        _savedPreference = ReadSavedPreference();
        ApplyResolvedLanguageUnlocked(ResolvePreferenceUnlocked(_savedPreference), raiseEvents: false);
        _initialized = true;
    }

    private static string NormalizePreference(string? preference)
    {
        if (string.IsNullOrWhiteSpace(preference)
            || string.Equals(preference.Trim(), SystemDefaultPreference, StringComparison.OrdinalIgnoreCase))
        {
            return SystemDefaultPreference;
        }

        return SupportedLanguages.ResolveTag(preference)?.Code ?? SystemDefaultPreference;
    }

    private static SupportedLanguage ResolvePreferenceUnlocked(string preference)
    {
        if (string.Equals(preference, SystemDefaultPreference, StringComparison.OrdinalIgnoreCase))
            return DetectSystemLanguage();

        return SupportedLanguages.FindByCode(preference)
            ?? SupportedLanguages.ResolveTag(preference)
            ?? SupportedLanguages.Default;
    }

    private static void ApplyResolvedLanguageUnlocked(SupportedLanguage language, bool raiseEvents)
    {
        _currentLanguage = language;
        _activeCatalog = LoadCatalog(language.Code);
        try
        {
            var culture = CultureInfo.GetCultureInfo(language.Code);
            CultureInfo.DefaultThreadCurrentUICulture = culture;
        }
        catch (CultureNotFoundException)
        {
        }

        if (raiseEvents)
            NotifyLanguageChanged();
    }

    private static void NotifyLanguageChanged()
    {
        ApplyFlowDirectionToRoots();
        Loc.RefreshAll();
        LanguageChanged?.Invoke(null, EventArgs.Empty);
    }

    private static void ApplyFlowDirectionToRoots()
    {
        var direction = CurrentFlowDirection;
        List<FrameworkElement> targets;
        lock (Gate)
        {
            PruneFlowRootsUnlocked();
            targets = new List<FrameworkElement>(FlowRoots.Count);
            foreach (var wr in FlowRoots)
            {
                if (wr.TryGetTarget(out var root))
                    targets.Add(root);
            }
        }

        foreach (var root in targets)
        {
            var dq = root.DispatcherQueue;
            if (dq is null || dq.HasThreadAccess)
            {
                root.FlowDirection = direction;
            }
            else
            {
                dq.TryEnqueue(() => root.FlowDirection = direction);
            }
        }
    }

    private static void PruneFlowRootsUnlocked()
    {
        FlowRoots.RemoveAll(wr => !wr.TryGetTarget(out _));
    }

    private static IReadOnlyDictionary<string, string> LoadCatalog(string code)
    {
        return CatalogCache.GetOrAdd(code, static localeCode =>
        {
            using var stream = OpenResourceStream(localeCode);
            if (stream is null)
            {
                Log.Warning($"Localization catalog not found for locale '{localeCode}'");
                return new Dictionary<string, string>(StringComparer.Ordinal);
            }

            try
            {
                return ParseResw(stream);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, $"Failed to parse localization catalog for locale '{localeCode}'");
                return new Dictionary<string, string>(StringComparer.Ordinal);
            }
        });
    }

    private static Stream? OpenResourceStream(string localeCode)
    {
        string exactName = $"TaskbarQuota.Strings.{localeCode}.Resources.resw";
        var stream = ResourceAssembly.GetManifestResourceStream(exactName);
        if (stream is not null)
            return stream;

        string underscoreName = $"TaskbarQuota.Strings.{localeCode.Replace('-', '_')}.Resources.resw";
        stream = ResourceAssembly.GetManifestResourceStream(underscoreName);
        if (stream is not null)
            return stream;

        foreach (var name in ResourceAssembly.GetManifestResourceNames())
        {
            if (name.Equals(exactName, StringComparison.OrdinalIgnoreCase)
                || name.Equals(underscoreName, StringComparison.OrdinalIgnoreCase))
            {
                return ResourceAssembly.GetManifestResourceStream(name);
            }
        }

        return null;
    }

    internal static Dictionary<string, string> ParseResw(Stream stream)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var doc = XDocument.Load(stream);
        if (doc.Root is null)
            return result;

        foreach (var data in doc.Root.Elements("data"))
        {
            var name = data.Attribute("name")?.Value;
            if (string.IsNullOrWhiteSpace(name))
                continue;

            var value = data.Element("value")?.Value;
            if (value is not null)
                result[name] = value;
        }

        return result;
    }

    private static string ReadSavedPreference()
    {
        try
        {
            if (!File.Exists(PreferencePath))
                return SystemDefaultPreference;

            var raw = File.ReadAllText(PreferencePath).Trim();
            return NormalizePreference(raw);
        }
        catch
        {
            return SystemDefaultPreference;
        }
    }

    private static void WriteSavedPreference(string preference)
    {
        try
        {
            Directory.CreateDirectory(AppStorage.AppDataDirectory);
            File.WriteAllText(PreferencePath, preference);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to persist language preference");
        }
    }
}

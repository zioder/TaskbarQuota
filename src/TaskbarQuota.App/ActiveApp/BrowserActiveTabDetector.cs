using System;
using System.Collections.Generic;
using global::Interop.UIAutomationClient;
using TaskbarQuota.Usage;

namespace TaskbarQuota.ActiveApp
{
    internal sealed class BrowserActiveTabDetector
    {
        private static readonly HashSet<string> BrowserProcesses = new(StringComparer.OrdinalIgnoreCase)
        {
            "chrome",
            "msedge",
            "arc",
            "firefox",
            "zen",
            "brave",
            "brave-browser",
            "vivaldi",
            "opera",
            "opera gx",
            "operagx",
            "chromium",
        };

        private static readonly string[] AddressNameHints =
        [
            "address",
            "search",
            "adresse",
            "url",
        ];

        private static readonly TimeSpan CacheTtl = TimeSpan.FromMilliseconds(350);
        private static readonly TimeSpan MissCacheTtl = TimeSpan.FromSeconds(5);

        private readonly object _cacheGate = new();
        private readonly object _automationGate = new();
        private IUIAutomation? _automation;
        private IntPtr _cachedHwnd;
        private string? _cachedUrl;
        private DateTime _cachedAtUtc = DateTime.MinValue;
        private string? _cachedWindowTitle;
        private IUIAutomationElement? _addressField;
        private IntPtr _addressHwnd;

        internal static bool IsBrowserProcessName(string? processName)
            => !string.IsNullOrWhiteSpace(processName)
            && BrowserProcesses.Contains(NormalizeProcessName(processName));

        internal ProviderId? DetectProvider(IntPtr hwnd, string? processName, string? windowTitle = null)
            => Detect(hwnd, processName, windowTitle)?.Provider;

        /// <summary>
        /// Resolves a browser provider from the short-lived URL cache only. This path is used by
        /// foreground hooks and must never start a UI Automation scan.
        /// </summary>
        internal ProviderId? DetectCachedProvider(IntPtr hwnd, string? processName)
        {
            if (!IsBrowserProcessName(processName) || hwnd == IntPtr.Zero)
                return null;

            lock (_cacheGate)
            {
                if (hwnd != _cachedHwnd || DateTime.UtcNow - _cachedAtUtc >= CacheTtl)
                    return null;

                return TryResolveProviderFromUrl(_cachedUrl);
            }
        }

        internal BrowserProviderDetection? Detect(IntPtr hwnd, string? processName, string? windowTitle = null)
        {
            if (!IsBrowserProcessName(processName))
                return null;

            var url = TryReadActiveTabUrl(hwnd, windowTitle);
            var provider = TryResolveProviderFromUrl(url)
                ?? (string.IsNullOrWhiteSpace(url)
                    ? TryResolveProviderFromUrl(FirefoxSessionStoreReader.TryReadSelectedTabUrl(processName))
                    : null)
                ?? TryResolveProviderFromTitle(windowTitle);

            return provider is { } p
                ? new BrowserProviderDetection(p, ResolveBrowserSource(processName))
                : null;
        }

        internal string? TryReadActiveTabUrl(IntPtr hwnd, string? windowTitle = null)
        {
            if (hwnd == IntPtr.Zero)
                return null;

            lock (_cacheGate)
            {
                var now = DateTime.UtcNow;
                var effectiveTtl = _cachedUrl is null ? MissCacheTtl : CacheTtl;
                if (hwnd == _cachedHwnd
                    && windowTitle == _cachedWindowTitle
                    && now - _cachedAtUtc < effectiveTtl)
                    return _cachedUrl;
            }

            var url = TryReadActiveTabUrlCore(hwnd);
            lock (_cacheGate)
            {
                _cachedHwnd = hwnd;
                _cachedUrl = url;
                _cachedWindowTitle = windowTitle;
                _cachedAtUtc = DateTime.UtcNow;
            }
            return url;
        }

        internal static ProviderId? TryResolveProviderFromUrl(string? rawUrl)
        {
            if (string.IsNullOrWhiteSpace(rawUrl))
                return null;

            var normalized = NormalizeUrl(rawUrl);
            if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri))
                return null;

            if (uri.Scheme is not ("http" or "https"))
                return null;

            var host = uri.Host.ToLowerInvariant();
            if (host == "claude.ai" || host.EndsWith(".claude.ai", StringComparison.Ordinal))
                return ProviderId.Claude;

            return null;
        }

        internal static ProviderId? TryResolveProviderFromTitle(string? windowTitle)
        {
            if (string.IsNullOrWhiteSpace(windowTitle))
                return null;

            var title = windowTitle.ToLowerInvariant();
            if (title.Contains("claude", StringComparison.Ordinal))
                return ProviderId.Claude;

            return null;
        }

        internal static ProviderSource ResolveBrowserSource(string? processName)
        {
            var normalized = string.IsNullOrWhiteSpace(processName)
                ? string.Empty
                : NormalizeProcessName(processName);
            var name = normalized.ToLowerInvariant() switch
            {
                "chrome" or "chromium" => "Chrome",
                "msedge" => "Edge",
                "firefox" => "Firefox",
                "zen" => "Zen",
                "brave" or "brave-browser" => "Brave",
                "arc" => "Arc",
                "vivaldi" => "Vivaldi",
                "opera" or "opera gx" or "operagx" => "Opera",
                _ => "browser",
            };
            return new ProviderSource(ProviderSourceKind.Browser, name, "browser");
        }

        private string? TryReadActiveTabUrlCore(IntPtr hwnd)
        {
            lock (_automationGate)
            {
                IUIAutomationElement? root = null;
                try
                {
                    _automation ??= new CUIAutomation();
                    if (_addressHwnd == hwnd && _addressField is not null)
                    {
                        var value = TryReadValue(_addressField);
                        if (!string.IsNullOrWhiteSpace(value) && LooksLikeUrl(value))
                            return value;
                        ReleaseCom(_addressField);
                        _addressField = null;
                    }

                    ReleaseCom(_addressField);
                    _addressField = null;
                    _addressHwnd = hwnd;
                    root = _automation.ElementFromHandle(hwnd);
                    if (root is null)
                        return null;

                    if (TryFindUrlInEdits(root) is { } editUrl)
                        return editUrl;
                }
                catch (Exception ex)
                {
                    Diagnostics.Log.Debug($"[browser] URL UIA read failed: {ex.Message}");
                }
                finally
                {
                    ReleaseCom(root);
                }

                return null;
            }
        }

        private string? TryFindUrlInEdits(IUIAutomationElement root)
        {
            var automation = _automation;
            if (automation is null)
                return null;

            IUIAutomationCondition? editCond = null;
            IUIAutomationElementArray? edits = null;
            try
            {
                try
                {
                    editCond = automation.CreatePropertyCondition(
                        UIA_PropertyIds.UIA_ControlTypePropertyId,
                        UIA_ControlTypeIds.UIA_EditControlTypeId);
                    edits = root.FindAll(TreeScope.TreeScope_Descendants, editCond);
                }
                catch { return null; }

                if (edits is null)
                    return null;

                int count = edits.Length;
                for (int i = 0; i < count; i++)
                {
                    IUIAutomationElement? el = null;
                    bool retained = false;
                    try
                    {
                        try { el = edits.GetElement(i); }
                        catch { continue; }
                        if (el is null)
                            continue;

                        string name;
                        try { name = el.CurrentName ?? string.Empty; }
                        catch { continue; }

                        string? value = TryReadValue(el);
                        if (string.IsNullOrWhiteSpace(value))
                            continue;

                        if (LooksLikeUrl(value) && LooksLikeAddressField(name, value))
                        {
                            ReleaseCom(_addressField);
                            _addressField = el;
                            retained = true;
                            return value;
                        }
                    }
                    finally
                    {
                        if (!retained)
                            ReleaseCom(el);
                    }
                }

                return null;
            }
            finally
            {
                ReleaseCom(edits);
                ReleaseCom(editCond);
            }
        }

        private static bool LooksLikeAddressField(string name, string value)
        {
            var n = name.Trim().ToLowerInvariant();
            foreach (var hint in AddressNameHints)
                if (n.Contains(hint, StringComparison.Ordinal))
                    return true;

            return LooksLikeSupportedChatUrl(value);
        }

        private static string? TryReadValue(IUIAutomationElement el)
        {
            object? raw = null;
            try
            {
                raw = el.GetCurrentPattern(UIA_PatternIds.UIA_ValuePatternId);
                if (raw is IUIAutomationValuePattern valuePattern)
                    return valuePattern.CurrentValue;
            }
            catch { }
            finally
            {
                ReleaseCom(raw);
            }

            try { return el.CurrentName; }
            catch { return null; }
        }

        private static void ReleaseCom(object? obj)
        {
            if (obj is null)
                return;
            try
            {
                if (System.Runtime.InteropServices.Marshal.IsComObject(obj))
                    System.Runtime.InteropServices.Marshal.ReleaseComObject(obj);
            }
            catch { }
        }

        private static bool LooksLikeSupportedChatUrl(string value)
            => TryResolveProviderFromUrl(value) != null;

        private static bool LooksLikeUrl(string value)
        {
            var trimmed = value.Trim();
            return trimmed.Contains('.', StringComparison.Ordinal)
                || trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        }

        private static string NormalizeUrl(string rawUrl)
        {
            var trimmed = rawUrl.Trim();
            if (!trimmed.Contains("://", StringComparison.Ordinal))
                trimmed = "https://" + trimmed;
            return trimmed;
        }

        private static string NormalizeProcessName(string processName)
            => processName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? processName[..^4]
                : processName;
    }

    internal sealed record BrowserProviderDetection(ProviderId Provider, ProviderSource Source);
}

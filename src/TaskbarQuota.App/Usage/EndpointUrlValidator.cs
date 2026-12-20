using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace TaskbarQuota.Usage
{
    /// <summary>
    /// Validates provider API base URLs (before sending credentials) and external URLs
    /// (before launching them with the OS shell or browser).
    /// </summary>
    internal static class EndpointUrlValidator
    {
        internal static readonly string[] CodexAllowedHosts =
        [
            "chatgpt.com",
            "openai.com",
        ];

        internal static readonly string[] DevinAllowedHosts =
        [
            "codeium.com",
            "windsurf.com",
            "devin.ai",
            "cognition.ai",
        ];

        internal static readonly string[] ZaiAllowedHosts =
        [
            "z.ai",
            "bigmodel.cn",
        ];

        internal static readonly string[] GitHubDownloadAllowedHosts =
        [
            "github.com",
            "githubusercontent.com",
        ];

        /// <summary>
        /// Validates a custom provider API base URL from config/env/storage.
        /// Requires an absolute https:// URL on the default port with no userinfo,
        /// no query/fragment injection, no backslashes or control characters,
        /// and a hostname matching the provider's allowlist.
        /// </summary>
        internal static bool TryValidateProviderBaseUrl(
            string? rawUrl,
            IReadOnlyList<string> allowedDomains,
            out string validatedUrl)
        {
            validatedUrl = string.Empty;
            if (string.IsNullOrWhiteSpace(rawUrl))
                return false;

            var trimmed = rawUrl.Trim().TrimEnd('/');
            if (trimmed.Length == 0)
                return false;

            if (!trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                return false;

            if (ContainsUnsafeRawChars(trimmed))
                return false;

            if (trimmed.Contains('?') || trimmed.Contains('#') || trimmed.Contains('\\'))
                return false;

            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
                return false;

            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                return false;

            if (!string.IsNullOrEmpty(uri.UserInfo))
                return false;

            if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
                return false;

            if (!uri.IsDefaultPort)
                return false;

            if (uri.IsUnc || string.IsNullOrWhiteSpace(uri.Host))
                return false;

            if (!IsAllowedHost(uri.Host, allowedDomains))
                return false;

            validatedUrl = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
            return validatedUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Resolves a candidate provider API base URL against an allowlist, returning
        /// <paramref name="defaultUrl"/> and logging a warning if the candidate is non-empty
        /// and fails validation.
        /// </summary>
        internal static string ResolveProviderBaseUrl(
            string? candidate,
            string defaultUrl,
            IReadOnlyList<string> allowedDomains,
            string providerName)
        {
            if (string.IsNullOrWhiteSpace(candidate))
                return defaultUrl;

            if (TryValidateProviderBaseUrl(candidate, allowedDomains, out var validated))
                return validated;

            Diagnostics.Log.Warning($"Rejected untrusted {providerName} endpoint URL; falling back to default.");
            return defaultUrl;
        }

        /// <summary>
        /// Validates an external URL string before launching it in the browser/shell.
        /// Requires an absolute https:// URI with no userinfo, non-empty host, and no control characters.
        /// Query strings and fragments are permitted for dashboard links.
        /// </summary>
        internal static bool TryCreateSafeExternalUri(
            string? rawUrl,
            [NotNullWhen(true)] out Uri? uri)
        {
            uri = null;
            if (string.IsNullOrWhiteSpace(rawUrl))
                return false;

            var trimmed = rawUrl.Trim();
            if (!trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                return false;

            if (ContainsUnsafeRawChars(trimmed) || trimmed.Contains('\\'))
                return false;

            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed))
                return false;

            if (!IsSafeExternalUri(parsed))
                return false;

            uri = parsed;
            return true;
        }

        /// <summary>
        /// Returns true when <paramref name="uri"/> is an absolute https:// URI safe to launch.
        /// </summary>
        internal static bool IsSafeExternalUri([NotNullWhen(true)] Uri? uri)
        {
            if (uri is null || !uri.IsAbsoluteUri)
                return false;

            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                return false;

            if (!string.IsNullOrEmpty(uri.UserInfo))
                return false;

            if (uri.IsUnc || string.IsNullOrWhiteSpace(uri.Host))
                return false;

            if (ContainsUnsafeRawChars(uri.OriginalString))
                return false;

            return true;
        }

        /// <summary>
        /// Returns true when <paramref name="host"/> exactly matches or is a dot-separated
        /// subdomain of one of <paramref name="allowedDomains"/>.
        /// </summary>
        internal static bool IsAllowedHost(string? host, IReadOnlyList<string> allowedDomains)
        {
            if (string.IsNullOrWhiteSpace(host) || allowedDomains is null || allowedDomains.Count == 0)
                return false;

            var normalized = host.Trim().TrimEnd('.');
            if (normalized.Length == 0 || normalized.Contains(".."))
                return false;

            foreach (var rawDomain in allowedDomains)
            {
                if (string.IsNullOrWhiteSpace(rawDomain))
                    continue;

                var domain = rawDomain.Trim().TrimEnd('.');
                if (string.Equals(normalized, domain, StringComparison.OrdinalIgnoreCase))
                    return true;

                if (normalized.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        private static bool ContainsUnsafeRawChars(string value)
        {
            foreach (var ch in value)
            {
                if (char.IsControl(ch) || char.IsWhiteSpace(ch))
                    return true;
            }

            return false;
        }
    }
}

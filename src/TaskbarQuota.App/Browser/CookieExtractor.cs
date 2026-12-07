using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TaskbarQuota.Diagnostics;

namespace TaskbarQuota.Browser
{
    /// <summary>
    /// Extracts cookies for a domain from Chromium-based browsers (Edge, Chrome, Brave) and
    /// Firefox-based browsers (Firefox, Zen, Waterfox, LibreWolf, Floorp) on Windows.
    ///
    /// Chromium: cookie DB is SQLite; values are AES-256-GCM encrypted with a key stored in
    /// "Local State" and protected by DPAPI. Chrome 127+ App-Bound Encryption breaks user-level
    /// DPAPI decryption — Edge is the reliable path on Windows.
    ///
    /// Firefox: cookie DB is SQLite (cookies.sqlite); values are stored in plaintext.
    ///
    /// A manual cookie-header fallback covers the rest.
    /// </summary>
    public static class CookieExtractor
    {
        private sealed record Browser(string Name, string UserDataDir);
        private sealed record FirefoxBrowser(string Name, string ProfilesDir);

        /// <summary>Non-secret metadata for a discovered Firefox profile directory.</summary>
        internal sealed record FirefoxProfileInfo(
            string Id,
            string DisplayName,
            string ProfilePath,
            bool HasCookiesDb);

        /// <summary>
        /// Cookies collected from one browser profile. Keeping profiles separate is important:
        /// combining cookies from different browsers can create a request made from a stale or
        /// mixed session when one Chromium profile cannot be decrypted.
        /// </summary>
        internal sealed record CookieSource(
            string BrowserName,
            string ProfileName,
            IReadOnlyList<(string Name, string Value)> Cookies)
        {
            public string Header => string.Join("; ", Cookies.Select(cookie => $"{cookie.Name}={cookie.Value}"));
        }

        private static IEnumerable<Browser> ChromiumBrowsers()
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            yield return new Browser("Cursor", Path.Combine(roaming, "Cursor"));
            // Edge first — it generally still decrypts with the user DPAPI key.
            yield return new Browser("Edge", Path.Combine(local, "Microsoft", "Edge", "User Data"));
            yield return new Browser("Chrome", Path.Combine(local, "Google", "Chrome", "User Data"));
            yield return new Browser("Brave", Path.Combine(local, "BraveSoftware", "Brave-Browser", "User Data"));
        }

        private static IEnumerable<FirefoxBrowser> FirefoxBrowsers()
        {
            string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            yield return new FirefoxBrowser("Zen", Path.Combine(roaming, "zen"));
            yield return new FirefoxBrowser("Firefox", Path.Combine(roaming, "Mozilla", "Firefox"));
            yield return new FirefoxBrowser("Waterfox", Path.Combine(roaming, "Waterfox"));
            yield return new FirefoxBrowser("LibreWolf", Path.Combine(roaming, "LibreWolf"));
            yield return new FirefoxBrowser("Floorp", Path.Combine(roaming, "Floorp"));
        }

        /// <summary>Returns a "name=value; name2=value2" Cookie header for the domain, or null if none found.</summary>
        public static string? GetCookieHeader(string domain)
        {
            var jar = new Dictionary<string, string>();

            foreach (var browser in ChromiumBrowsers())
            {
                if (!Directory.Exists(browser.UserDataDir)) continue;
                try
                {
                    foreach (var (name, value) in ExtractFromChromium(browser, domain))
                        jar[name] = value;
                }
                catch (Exception ex)
                {
                    Log.Debug($"Cookie extract failed for {browser.Name}/{domain}: {ex.Message}");
                }
            }

            foreach (var browser in FirefoxBrowsers())
            {
                if (!Directory.Exists(browser.ProfilesDir)) continue;
                try
                {
                    foreach (var (name, value) in ExtractFromFirefox(browser, domain))
                        jar[name] = value;
                }
                catch (Exception ex)
                {
                    Log.Debug($"Cookie extract failed for {browser.Name}/{domain}: {ex.Message}");
                }
            }

            if (jar.Count == 0) return null;
            return string.Join("; ", jar.Select(kv => $"{kv.Key}={kv.Value}"));
        }

        /// <summary>
        /// Returns cookie jars separately for each browser profile. Unlike <see cref="GetCookieHeader"/>,
        /// this method never combines cookies from different profiles and preserves Firefox cookie
        /// chunks. OpenCode uses it to choose a complete, decryptable session instead of accepting
        /// a hybrid made from stale and current browser cookies.
        /// </summary>
        internal static IReadOnlyList<CookieSource> GetCookieSources(params string[] domains)
        {
            var requestedDomains = domains
                .Where(domain => !string.IsNullOrWhiteSpace(domain))
                .Select(domain => domain.Trim().TrimStart('.'))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (requestedDomains.Length == 0)
                return Array.Empty<CookieSource>();

            var sources = new List<CookieSource>();

            foreach (var browser in ChromiumBrowsers())
            {
                if (!Directory.Exists(browser.UserDataDir)) continue;

                byte[] key;
                try { key = GetEncryptionKey(Path.Combine(browser.UserDataDir, "Local State")); }
                catch (Exception ex)
                {
                    Log.Debug($"{browser.Name} key error: {ex.Message}");
                    continue;
                }

                try
                {
                    foreach (var profile in EnumerateChromiumProfiles(browser.UserDataDir)
                        .Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        var cookiesDb = FindChromiumCookiesDb(profile);
                        if (cookiesDb == null) continue;

                        var jar = new Dictionary<string, string>(StringComparer.Ordinal);
                        foreach (var domain in requestedDomains)
                        {
                            foreach (var (name, value) in ReadChromiumCookies(cookiesDb, key, domain))
                                jar[name] = value;
                        }

                        if (jar.Count > 0)
                        {
                            sources.Add(new CookieSource(
                                browser.Name,
                                Path.GetFileName(profile),
                                jar.Select(cookie => (cookie.Key, cookie.Value)).ToList()));
                        }
                    }
                }
                catch (Exception ex) { Log.Debug($"Cookie source scan failed for {browser.Name}: {ex.Message}"); }
            }

            foreach (var browser in FirefoxBrowsers())
            {
                if (!Directory.Exists(browser.ProfilesDir)) continue;

                try
                {
                    foreach (var profile in EnumerateFirefoxProfiles(browser.ProfilesDir)
                        .Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        var cookiesDb = Path.Combine(profile, "cookies.sqlite");
                        if (!File.Exists(cookiesDb)) continue;

                        var cookies = new Dictionary<string, string>(StringComparer.Ordinal);
                        foreach (var domain in requestedDomains)
                        {
                            foreach (var (name, value) in ReadFirefoxCookiesRaw(cookiesDb, domain))
                                cookies[name] = value;
                        }

                        if (cookies.Count > 0)
                        {
                            sources.Add(new CookieSource(
                                browser.Name,
                                Path.GetFileName(profile),
                                cookies.Select(cookie => (cookie.Key, cookie.Value)).ToList()));
                        }
                    }
                }
                catch (Exception ex) { Log.Debug($"Cookie source scan failed for {browser.Name}: {ex.Message}"); }
            }

            return sources;
        }

        /// <summary>
        /// Returns raw (name, value) cookie pairs for the domain WITHOUT recombining Firefox's
        /// chunked cookies. Needed for browser-cookie based requests: chunked cookies (e.g.
        /// NextAuth's __Secure-next-auth.session-token.0/.1) must stay separate because each
        /// chunk fits Chromium's ~4 KB per-cookie limit and the server reassembles them.
        /// </summary>
        public static List<(string name, string value)> GetCookiePairs(string domain)
        {
            var jar = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (var browser in ChromiumBrowsers())
            {
                if (!Directory.Exists(browser.UserDataDir)) continue;
                try
                {
                    foreach (var (name, value) in ExtractFromChromium(browser, domain))
                        jar[name] = value;
                }
                catch (Exception ex) { Log.Debug($"Cookie pairs failed for {browser.Name}/{domain}: {ex.Message}"); }
            }

            foreach (var browser in FirefoxBrowsers())
            {
                if (!Directory.Exists(browser.ProfilesDir)) continue;
                try
                {
                    foreach (var profileDir in EnumerateFirefoxProfiles(browser.ProfilesDir))
                    {
                        var cookiesDb = Path.Combine(profileDir, "cookies.sqlite");
                        if (!File.Exists(cookiesDb)) continue;
                        foreach (var (name, value) in ReadFirefoxCookiesRaw(cookiesDb, domain))
                            jar[name] = value;
                    }
                }
                catch (Exception ex) { Log.Debug($"Cookie pairs failed for {browser.Name}/{domain}: {ex.Message}"); }
            }

            return jar.Select(kv => (kv.Key, kv.Value)).ToList();
        }

        private static IEnumerable<(string name, string value)> ExtractFromChromium(Browser browser, string domain)
        {
            var localStatePath = Path.Combine(browser.UserDataDir, "Local State");
            if (!File.Exists(localStatePath)) yield break;

            byte[] key;
            try { key = GetEncryptionKey(localStatePath); }
            catch (Exception ex) { Log.Debug($"{browser.Name} key error: {ex.Message}"); yield break; }

            foreach (var profile in EnumerateChromiumProfiles(browser.UserDataDir))
            {
                var cookiesDb = FindChromiumCookiesDb(profile);
                if (cookiesDb == null) continue;

                foreach (var c in ReadChromiumCookies(cookiesDb, key, domain))
                    yield return c;
            }
        }

        private static string? FindChromiumCookiesDb(string profile)
        {
            var networkCookies = Path.Combine(profile, "Network", "Cookies");
            if (File.Exists(networkCookies)) return networkCookies;

            var legacyCookies = Path.Combine(profile, "Cookies");
            return File.Exists(legacyCookies) ? legacyCookies : null;
        }

        private static IEnumerable<(string name, string value)> ExtractFromFirefox(FirefoxBrowser browser, string domain)
        {
            foreach (var profileDir in EnumerateFirefoxProfiles(browser.ProfilesDir))
            {
                var cookiesDb = Path.Combine(profileDir, "cookies.sqlite");
                if (!File.Exists(cookiesDb)) continue;

                foreach (var c in ReadFirefoxCookies(cookiesDb, domain))
                    yield return c;
            }
        }

        private static IEnumerable<string> EnumerateChromiumProfiles(string userDataDir)
        {
            if (File.Exists(Path.Combine(userDataDir, "Network", "Cookies")) ||
                File.Exists(Path.Combine(userDataDir, "Cookies")))
                yield return userDataDir;

            var def = Path.Combine(userDataDir, "Default");
            if (Directory.Exists(def)) yield return def;
            foreach (var dir in Directory.GetDirectories(userDataDir, "Profile *"))
                yield return dir;
        }

        /// <summary>
        /// Enumerates Windows Mozilla Firefox profiles from profiles.ini (handling IsRelative=0/1)
        /// and the Profiles directory (covering Firefox 138+ profile groups and localized names),
        /// excluding background task profiles. Does not read any cookie values.
        /// </summary>
        internal static IReadOnlyList<FirefoxProfileInfo> EnumerateFirefoxProfileInfos(string? firefoxRootOverride = null)
        {
            var firefoxRoot = string.IsNullOrWhiteSpace(firefoxRootOverride)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Mozilla", "Firefox")
                : firefoxRootOverride;
            if (!Directory.Exists(firefoxRoot))
                return Array.Empty<FirefoxProfileInfo>();

            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var discovered = new List<(string FullPath, string? IniName, bool IsDefault)>();

            var profilesIni = Path.Combine(firefoxRoot, "profiles.ini");
            if (File.Exists(profilesIni))
            {
                try
                {
                    foreach (var entry in ParseFirefoxProfilesIni(firefoxRoot, File.ReadAllLines(profilesIni)))
                    {
                        if (!Directory.Exists(entry.FullPath) || IsBackgroundTaskProfile(entry.FullPath, entry.Name))
                            continue;
                        if (seenPaths.Add(entry.FullPath))
                            discovered.Add((entry.FullPath, entry.Name, entry.IsDefault));
                    }
                }
                catch (Exception ex)
                {
                    Log.Debug($"Firefox profiles.ini parse failed: {ex.Message}");
                }
            }

            var profilesRoot = Path.Combine(firefoxRoot, "Profiles");
            if (Directory.Exists(profilesRoot))
            {
                try
                {
                    foreach (var dir in Directory.GetDirectories(profilesRoot).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                    {
                        var fullPath = Path.GetFullPath(dir);
                        var folderName = Path.GetFileName(fullPath);
                        if (IsBackgroundTaskProfile(fullPath, folderName))
                            continue;
                        if (seenPaths.Add(fullPath))
                            discovered.Add((fullPath, null, false));
                    }
                }
                catch (Exception ex)
                {
                    Log.Debug($"Firefox Profiles directory scan failed: {ex.Message}");
                }
            }

            var folderNameCounts = discovered
                .GroupBy(item => Path.GetFileName(item.FullPath), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

            var profilesRootFull = Path.GetFullPath(profilesRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;

            var results = new List<FirefoxProfileInfo>(discovered.Count);
            foreach (var (fullPath, iniName, _) in discovered)
            {
                var folderName = Path.GetFileName(fullPath);
                bool underProfilesDir = fullPath.StartsWith(profilesRootFull, StringComparison.OrdinalIgnoreCase);
                string id = underProfilesDir && folderNameCounts.TryGetValue(folderName, out var count) && count == 1
                    ? folderName
                    : fullPath;
                string displayName = DeriveFirefoxProfileDisplayName(folderName, iniName, underProfilesDir, fullPath);
                bool hasCookies = File.Exists(Path.Combine(fullPath, "cookies.sqlite"));
                results.Add(new FirefoxProfileInfo(id, displayName, fullPath, hasCookies));
            }

            return results;
        }

        internal static FirefoxProfileInfo? FindFirefoxProfile(string? profileId, string? firefoxRootOverride = null)
        {
            if (string.IsNullOrWhiteSpace(profileId))
                return null;

            var target = profileId.Trim();
            string? canonicalTargetPath = null;
            if (Path.IsPathRooted(target))
            {
                try
                {
                    canonicalTargetPath = Path.GetFullPath(target)
                        .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                }
                catch
                {
                    canonicalTargetPath = null;
                }
            }

            var profiles = EnumerateFirefoxProfileInfos(firefoxRootOverride);
            foreach (var profile in profiles)
            {
                if (string.Equals(profile.Id, target, StringComparison.OrdinalIgnoreCase))
                    return profile;

                if (canonicalTargetPath is not null)
                {
                    var canonicalProfilePath = profile.ProfilePath
                        .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    if (string.Equals(canonicalProfilePath, canonicalTargetPath, StringComparison.OrdinalIgnoreCase))
                        return profile;
                }
            }

            return null;
        }

        /// <summary>
        /// Reads only default-container, unexpired Firefox cookies that a browser would actually send
        /// to <paramref name="requestUri"/> per RFC 6265 host/path/secure matching. Opens cookies.sqlite
        /// read-only without copying it to %TEMP%, and never logs cookie names or values.
        /// </summary>
        internal static IReadOnlyList<(string Name, string Value)> ReadFirefoxCookiesForRequestUrl(
            string profilePath,
            Uri requestUri,
            DateTimeOffset? nowUtc = null)
        {
            if (string.IsNullOrWhiteSpace(profilePath) || requestUri is null)
                return Array.Empty<(string Name, string Value)>();

            var cookiesDb = Path.Combine(profilePath, "cookies.sqlite");
            if (!File.Exists(cookiesDb))
                return Array.Empty<(string Name, string Value)>();

            var allowedHosts = AllowedCookieHostsForUri(requestUri);
            if (allowedHosts.Count == 0)
                return Array.Empty<(string Name, string Value)>();

            var nowUnixSeconds = (nowUtc ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();
            var requestPath = string.IsNullOrEmpty(requestUri.AbsolutePath) ? "/" : requestUri.AbsolutePath;
            bool isHttps = string.Equals(requestUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);

            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    using var conn = OpenReadOnlyConnection(cookiesDb);
                    conn.Open();

                    bool hasOriginAttributes = HasSqliteColumn(conn, "moz_cookies", "originAttributes");
                    bool hasIsSecure = HasSqliteColumn(conn, "moz_cookies", "isSecure");

                    using var cmd = conn.CreateCommand();
                    var hostParams = new List<string>(allowedHosts.Count);
                    for (int i = 0; i < allowedHosts.Count; i++)
                    {
                        var paramName = $"$h{i}";
                        hostParams.Add(paramName);
                        cmd.Parameters.AddWithValue(paramName, allowedHosts[i]);
                    }

                    var selectCols = "name, value, host, path, expiry"
                        + (hasIsSecure ? ", isSecure" : ", 0")
                        + (hasOriginAttributes ? ", originAttributes" : ", ''");
                    var oaFilter = hasOriginAttributes
                        ? " AND (originAttributes IS NULL OR originAttributes = '')"
                        : string.Empty;

                    cmd.CommandText =
                        $"SELECT {selectCols} FROM moz_cookies " +
                        $"WHERE lower(host) IN ({string.Join(", ", hostParams)}){oaFilter}";

                    var matched = new List<((int HostExact, int HostLen, int PathLen) Specificity, string Name, string Value)>();
                    var targetHost = requestUri.Host.TrimEnd('.').ToLowerInvariant();

                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        if (reader.IsDBNull(0)) continue;
                        string name = reader.GetString(0);
                        if (string.IsNullOrEmpty(name)) continue;

                        string value = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
                        string host = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
                        string cookiePath = reader.IsDBNull(3) ? "/" : (reader.GetString(3) is { Length: > 0 } p ? p : "/");
                        long expiry = reader.IsDBNull(4) ? 0 : reader.GetInt64(4);
                        bool cookieIsSecure = !reader.IsDBNull(5) && reader.GetInt64(5) != 0;

                        if (cookieIsSecure && !isHttps)
                            continue;

                        if (expiry > 0)
                        {
                            long expirySec = expiry > 10_000_000_000L ? expiry / 1000L : expiry;
                            if (expirySec <= nowUnixSeconds)
                                continue;
                        }

                        if (!CookiePathMatches(cookiePath, requestPath))
                            continue;

                        var normalizedHost = host.Trim().TrimStart('.').TrimEnd('.').ToLowerInvariant();
                        int hostExact = string.Equals(normalizedHost, targetHost, StringComparison.Ordinal) ? 1 : 0;
                        matched.Add(((hostExact, normalizedHost.Length, cookiePath.Length), name, value));
                    }

                    // Apply less-specific cookies first so more-specific host/path cookies win on duplicate names.
                    matched.Sort((a, b) => a.Specificity.CompareTo(b.Specificity));
                    var jar = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var item in matched)
                        jar[item.Name] = item.Value;

                    return jar.Select(kv => (kv.Key, kv.Value)).ToList();
                }
                catch (Exception ex) when (attempt < 2 && IsTransientSqliteLock(ex))
                {
                    System.Threading.Thread.Sleep(50 * (attempt + 1));
                }
                catch (Exception ex)
                {
                    Log.Debug($"Scoped Firefox cookie read failed: {ex.Message}");
                    break;
                }
            }

            return Array.Empty<(string Name, string Value)>();
        }

        internal static IReadOnlyList<string> AllowedCookieHostsForUri(Uri requestUri)
        {
            var host = requestUri.Host.Trim().TrimEnd('.').ToLowerInvariant();
            if (string.IsNullOrEmpty(host))
                return Array.Empty<string>();

            var hosts = new List<string> { host, "." + host };
            var labels = host.Split('.', StringSplitOptions.RemoveEmptyEntries);
            // Include dotted parent domains down to registrable two-label domain (e.g. .google.com for gemini.google.com).
            // Never include bare parent hosts (host-only google.com cookies must not be sent to subdomains),
            // never include single-label TLDs (.com), and never include sibling subdomains (mail.google.com).
            for (int start = 1; start <= labels.Length - 2; start++)
            {
                var parent = string.Join('.', labels, start, labels.Length - start);
                hosts.Add("." + parent);
            }

            return hosts.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }

        internal static bool CookiePathMatches(string cookiePath, string requestPath)
        {
            if (string.IsNullOrEmpty(cookiePath) || cookiePath == "/")
                return true;
            if (string.Equals(requestPath, cookiePath, StringComparison.Ordinal))
                return true;
            if (!requestPath.StartsWith(cookiePath, StringComparison.Ordinal))
                return false;
            return cookiePath.EndsWith('/') || requestPath[cookiePath.Length] == '/';
        }

        private static bool HasSqliteColumn(SqliteConnection conn, string table, string column)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"PRAGMA table_info({table})";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (!reader.IsDBNull(1) && string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private static IEnumerable<(string FullPath, string? Name, bool IsDefault)> ParseFirefoxProfilesIni(
            string firefoxRoot,
            string[] lines)
        {
            string? section = null;
            string? name = null;
            string? path = null;
            bool isRelative = true;
            bool isDefault = false;

            IEnumerable<(string FullPath, string? Name, bool IsDefault)> Flush()
            {
                if (section is not null
                    && section.StartsWith("Profile", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(path))
                {
                    var normalized = path.Trim().Replace('/', Path.DirectorySeparatorChar);
                    string? resolved = null;
                    try
                    {
                        resolved = isRelative
                            ? Path.GetFullPath(Path.Combine(firefoxRoot, normalized))
                            : Path.GetFullPath(normalized);
                    }
                    catch
                    {
                        resolved = null;
                    }

                    if (!string.IsNullOrEmpty(resolved))
                        yield return (resolved, string.IsNullOrWhiteSpace(name) ? null : name.Trim(), isDefault);
                }
            }

            foreach (var rawLine in lines)
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith(';') || line.StartsWith('#'))
                    continue;

                if (line.StartsWith('[') && line.EndsWith(']'))
                {
                    foreach (var item in Flush())
                        yield return item;

                    section = line[1..^1].Trim();
                    name = null;
                    path = null;
                    isRelative = true;
                    isDefault = false;
                    continue;
                }

                int eq = line.IndexOf('=');
                if (eq <= 0)
                    continue;

                var key = line[..eq].Trim();
                var value = line[(eq + 1)..].Trim();
                if (key.Equals("Name", StringComparison.OrdinalIgnoreCase))
                    name = value;
                else if (key.Equals("Path", StringComparison.OrdinalIgnoreCase))
                    path = value;
                else if (key.Equals("IsRelative", StringComparison.OrdinalIgnoreCase))
                    isRelative = !string.Equals(value, "0", StringComparison.Ordinal);
                else if (key.Equals("Default", StringComparison.OrdinalIgnoreCase))
                    isDefault = string.Equals(value, "1", StringComparison.Ordinal);
            }

            foreach (var item in Flush())
                yield return item;
        }

        private static bool IsBackgroundTaskProfile(string fullPath, string? name)
        {
            var folder = Path.GetFileName(fullPath);
            return folder.Contains("MozillaBackgroundTask-", StringComparison.OrdinalIgnoreCase)
                || (name is not null && name.Contains("MozillaBackgroundTask-", StringComparison.OrdinalIgnoreCase));
        }

        private static string DeriveFirefoxProfileDisplayName(
            string folderName,
            string? iniName,
            bool underProfilesDir,
            string fullPath)
        {
            if (!string.IsNullOrWhiteSpace(iniName))
                return underProfilesDir ? $"{iniName} ({folderName})" : $"{iniName} ({fullPath})";

            int dot = folderName.IndexOf('.');
            if (dot > 0 && dot < folderName.Length - 1)
            {
                var friendly = folderName[(dot + 1)..];
                return $"{friendly} ({folderName})";
            }

            return underProfilesDir ? folderName : fullPath;
        }

        private static IEnumerable<string> EnumerateFirefoxProfiles(string profilesDir)
        {
            var profilesIni = Path.Combine(profilesDir, "profiles.ini");
            if (File.Exists(profilesIni))
            {
                foreach (var line in File.ReadAllLines(profilesIni))
                {
                    if (!line.StartsWith("Path=", StringComparison.OrdinalIgnoreCase)) continue;
                    var relative = line["Path=".Length..].Trim();
                    var absolute = Path.Combine(profilesDir, relative.Replace('/', Path.DirectorySeparatorChar));
                    if (Directory.Exists(absolute)) yield return absolute;
                }
            }

            var profilesRoot = Path.Combine(profilesDir, "Profiles");
            if (Directory.Exists(profilesRoot))
            {
                foreach (var dir in Directory.GetDirectories(profilesRoot))
                    yield return dir;
            }
        }

        private static List<(string name, string value)> ReadChromiumCookies(string cookiesDb, byte[] key, string domain)
        {
            var results = new List<(string, string)>();
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    // Read the live browser database without copying it to %TEMP%; the copy operation
                    // created TaskbarQuota_* SQLite/journal files and could race the browser's writes.
                    // SQLite permits a read-only connection while the browser owns the write connection.
                    using var conn = OpenReadOnlyConnection(cookiesDb);
                    conn.Open();
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText =
                        "SELECT name, encrypted_value, host_key FROM cookies " +
                        "WHERE host_key = $exact OR host_key = $subdomain OR host_key LIKE $suffix";
                    cmd.Parameters.AddWithValue("$exact", domain);
                    cmd.Parameters.AddWithValue("$subdomain", "." + domain);
                    cmd.Parameters.AddWithValue("$suffix", "%." + domain);
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        string name = reader.GetString(0);
                        byte[] enc = (byte[])reader[1];
                        var val = DecryptCookie(enc, key);
                        if (val != null) results.Add((name, val));
                    }
                    return results;
                }
                catch (Exception ex) when (attempt == 0 && IsTransientSqliteLock(ex))
                {
                    System.Threading.Thread.Sleep(50);
                }
                catch (Exception ex)
                {
                    Log.Debug($"chromium cookie db read failed: {ex.Message}");
                    break;
                }
            }
            return results;
        }

        private static List<(string name, string value)> ReadFirefoxCookiesRaw(string cookiesDb, string domain)
        {
            var raw = new List<(string name, string value)>();
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    // Use the browser's database in read-only mode; never create a temp SQLite copy.
                    using var conn = OpenReadOnlyConnection(cookiesDb);
                    conn.Open();
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText =
                        "SELECT name, value, host FROM moz_cookies " +
                        "WHERE host = $exact OR host = $subdomain OR host LIKE $suffix";
                    cmd.Parameters.AddWithValue("$exact", domain);
                    cmd.Parameters.AddWithValue("$subdomain", "." + domain);
                    cmd.Parameters.AddWithValue("$suffix", "%." + domain);
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        string name = reader.GetString(0);
                        string value = reader.IsDBNull(1) ? "" : reader.GetString(1);
                        if (!string.IsNullOrEmpty(name))
                            raw.Add((name, value));
                    }
                    return raw;
                }
                catch (Exception ex) when (attempt == 0 && IsTransientSqliteLock(ex))
                {
                    System.Threading.Thread.Sleep(50);
                }
                catch (Exception ex)
                {
                    Log.Debug($"firefox cookie db read failed: {ex.Message}");
                    break;
                }
            }
            return raw;
        }

        private static bool IsTransientSqliteLock(Exception ex)
        {
            var message = ex.Message;
            return message.Contains("locked", StringComparison.OrdinalIgnoreCase)
                || message.Contains("busy", StringComparison.OrdinalIgnoreCase);
        }

        private static List<(string name, string value)> ReadFirefoxCookies(string cookiesDb, string domain)
        {
            var raw = ReadFirefoxCookiesRaw(cookiesDb, domain);

            // Firefox splits cookies >4KB into .0, .1, .N chunks; recombine them.
            var grouped = new Dictionary<string, SortedDictionary<int, string>>(StringComparer.Ordinal);
            foreach (var (name, value) in raw)
            {
                var dotIdx = name.LastIndexOf('.');
                if (dotIdx > 0 && int.TryParse(name[(dotIdx + 1)..], out var chunk))
                {
                    var baseName = name[..dotIdx];
                    if (!grouped.TryGetValue(baseName, out var chunks))
                    {
                        chunks = new SortedDictionary<int, string>();
                        grouped[baseName] = chunks;
                    }
                    chunks[chunk] = value;
                }
                else
                {
                    if (!grouped.TryGetValue(name, out var chunks))
                    {
                        chunks = new SortedDictionary<int, string>();
                        grouped[name] = chunks;
                    }
                    chunks[-1] = value; // single-chunk cookie uses sentinel key
                }
            }

            var results = new List<(string name, string value)>(grouped.Count);
            foreach (var (baseName, chunks) in grouped)
            {
                if (chunks.Count == 1 && chunks.ContainsKey(-1))
                {
                    // Single-chunk cookie, return as-is
                    results.Add((baseName, chunks[-1]));
                }
                else
                {
                    // Multi-chunk cookie: concatenate values in order (.0, .1, ...)
                    var combined = new System.Text.StringBuilder();
                    foreach (var kv in chunks)
                        combined.Append(kv.Value);
                    results.Add((baseName, combined.ToString()));
                }
            }
            return results;
        }

        private static SqliteConnection OpenReadOnlyConnection(string databasePath)
        {
            return new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
                DefaultTimeout = 1,
            }.ToString());
        }

        private static byte[] GetEncryptionKey(string localStatePath)
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(localStatePath));
            var b64 = doc.RootElement.GetProperty("os_crypt").GetProperty("encrypted_key").GetString()
                      ?? throw new InvalidOperationException("no encrypted_key");
            var encrypted = Convert.FromBase64String(b64);
            if (encrypted.Length < 5 || Encoding.ASCII.GetString(encrypted, 0, 5) != "DPAPI")
                throw new InvalidOperationException("invalid key format");
            var withoutPrefix = encrypted[5..];
            return ProtectedData.Unprotect(withoutPrefix, null, DataProtectionScope.CurrentUser);
        }

        /// <summary>
        /// Decrypts an Electron/Chromium <c>v10</c> (or legacy DPAPI) blob using the
        /// <c>os_crypt</c> key from a browser or Cursor <c>Local State</c> file.
        /// </summary>
        /// <param name="localStatePath">Path to the profile's <c>Local State</c> JSON.</param>
        /// <param name="encrypted">Raw safeStorage bytes (including the <c>v10</c> prefix when applicable).</param>
        /// <returns>UTF-8 plaintext, empty string for an empty blob, or null on failure.</returns>
        internal static string? TryDecryptFromLocalState(string localStatePath, byte[] encrypted)
        {
            if (encrypted.Length == 0)
                return string.Empty;
            try
            {
                if (!File.Exists(localStatePath))
                    return null;
                return DecryptCookie(encrypted, GetEncryptionKey(localStatePath));
            }
            catch (Exception ex)
            {
                Log.Debug($"Local State decrypt failed ({localStatePath}): {ex.Message}");
                return null;
            }
        }

        private static string? DecryptCookie(byte[] enc, byte[] key)
        {
            if (enc.Length == 0) return string.Empty;
            // v10/v11: 3-byte prefix + 12-byte nonce + ciphertext + 16-byte tag
            if (enc.Length >= 31 && (enc[0] == 'v' && enc[1] == '1' && (enc[2] == '0' || enc[2] == '1')))
            {
                try
                {
                    var nonce = enc[3..15];
                    var tag = enc[^16..];
                    var ciphertext = enc[15..^16];
                    var plaintext = new byte[ciphertext.Length];
                    using var gcm = new AesGcm(key, 16);
                    gcm.Decrypt(nonce, ciphertext, tag, plaintext);
                    return Encoding.UTF8.GetString(plaintext);
                }
                catch { return null; } // ABE / wrong key
            }
            // Chromium's newer app-bound formats (for example v20) require browser-process
            // mediation and must not be mistaken for the legacy DPAPI format below.
            if (enc.Length >= 3
                && enc[0] == 'v'
                && enc[1] >= '0' && enc[1] <= '9'
                && enc[2] >= '0' && enc[2] <= '9'
                && !(enc[1] == '1' && (enc[2] == '0' || enc[2] == '1')))
                return null;
            // Legacy DPAPI-encrypted value (pre-v10)
            try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(enc, null, DataProtectionScope.CurrentUser)); }
            catch { return null; }
        }
    }
}

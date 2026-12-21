using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace TaskbarQuota.ActiveApp
{
    internal static class FirefoxSessionStoreReader
    {
        private static readonly byte[] MozLz4Magic = [0x6D, 0x6F, 0x7A, 0x4C, 0x7A, 0x34, 0x30, 0x00]; // mozLz40\0
        private const int MozLz4HeaderLength = 12; // 8-byte magic + 4-byte little-endian uncompressed size
        private const int MaxDecompressedBytes = 64 * 1024 * 1024;
        private const int MaxSessionCandidates = 6;
        private static readonly TimeSpan CacheTtl = TimeSpan.FromMilliseconds(500);
        private static readonly object CacheLock = new();
        private static readonly Dictionary<string, CachedSessionState> CacheByProcess = new(StringComparer.OrdinalIgnoreCase);

        private readonly record struct SessionFileCandidate(string Path, DateTime LastWriteTimeUtc, long Length);

        private sealed record CachedSessionState(
            DateTime CheckedAtUtc,
            SessionFileCandidate[]? CandidateStamps,
            string? Url);

        internal static string? TryReadSelectedTabUrl(string? processName)
        {
            if (!IsSupportedFirefoxFamily(processName))
                return null;

            var normalized = NormalizeProcessName(processName!);
            var root = GetProfilesRoot(normalized);
            return TryReadSelectedTabUrlFromRoot(normalized, root);
        }

        internal static string? TryReadSelectedTabUrlFromRoot(string cacheKey, string profilesRoot, DateTime? utcNow = null)
        {
            var now = utcNow ?? DateTime.UtcNow;
            CachedSessionState? cached;
            lock (CacheLock)
            {
                if (CacheByProcess.TryGetValue(cacheKey, out cached)
                    && now - cached.CheckedAtUtc < CacheTtl)
                {
                    return cached.Url;
                }
            }

            var candidates = EnumerateSessionCandidatesInRoot(profilesRoot);

            if (cached is not null && CandidatesMatch(cached.CandidateStamps, candidates))
            {
                lock (CacheLock)
                {
                    CacheByProcess[cacheKey] = cached with { CheckedAtUtc = now };
                }
                return cached.Url;
            }

            string? url = null;
            bool hadTransientReadError = false;
            foreach (var candidate in candidates)
            {
                try
                {
                    var json = TryReadMozLz4Json(candidate.Path);
                    if (json is null)
                        continue;

                    if (TryExtractSelectedTabUrl(json) is { } extracted)
                    {
                        url = extracted;
                        break;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    hadTransientReadError = true;
                    Diagnostics.Log.Debug($"[browser] Firefox session read failed ({candidate.Path}): {ex.Message}");
                }
                catch (Exception ex)
                {
                    Diagnostics.Log.Debug($"[browser] Firefox session read failed ({candidate.Path}): {ex.Message}");
                }
            }

            var cachedStamps = hadTransientReadError ? null : candidates.ToArray();
            lock (CacheLock)
            {
                CacheByProcess[cacheKey] = new CachedSessionState(now, cachedStamps, url);
            }
            return url;
        }

        private static bool CandidatesMatch(SessionFileCandidate[]? cachedStamps, List<SessionFileCandidate> current)
        {
            if (cachedStamps is null || cachedStamps.Length != current.Count)
                return false;

            for (var i = 0; i < cachedStamps.Length; i++)
            {
                if (cachedStamps[i] != current[i])
                    return false;
            }

            return true;
        }

        internal static void ResetCacheForTesting()
        {
            lock (CacheLock)
            {
                CacheByProcess.Clear();
            }
        }

        private static bool IsSupportedFirefoxFamily(string? processName)
            => !string.IsNullOrWhiteSpace(processName)
            && NormalizeProcessName(processName) is "zen" or "firefox";

        private static string GetProfilesRoot(string normalizedProcessName)
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return normalizedProcessName == "zen"
                ? Path.Combine(appData, "zen", "Profiles")
                : Path.Combine(appData, "Mozilla", "Firefox", "Profiles");
        }

        internal static IReadOnlyList<string> EnumerateSessionFilesInRoot(string root)
            => EnumerateSessionCandidatesInRoot(root).Select(c => c.Path).ToArray();

        private static List<SessionFileCandidate> EnumerateSessionCandidatesInRoot(string root)
        {
            var results = new List<SessionFileCandidate>();
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                return results;

            try
            {
                foreach (var profileDir in Directory.EnumerateDirectories(root))
                {
                    TryAddCandidate(results, Path.Combine(profileDir, "sessionstore-backups", "recovery.jsonlz4"));
                    TryAddCandidate(results, Path.Combine(profileDir, "sessionstore.jsonlz4"));
                }
            }
            catch
            {
                return results;
            }

            if (results.Count > 1)
                results.Sort(static (a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));

            if (results.Count > MaxSessionCandidates)
                results.RemoveRange(MaxSessionCandidates, results.Count - MaxSessionCandidates);

            return results;
        }

        private static void TryAddCandidate(List<SessionFileCandidate> results, string path)
        {
            try
            {
                var info = new FileInfo(path);
                if (info.Exists)
                    results.Add(new SessionFileCandidate(path, info.LastWriteTimeUtc, info.Length));
            }
            catch
            {
                // Ignore inaccessible profile paths.
            }
        }

        internal static string? TryReadMozLz4Json(string path)
        {
            if (!File.Exists(path))
                return null;

            byte[] bytes;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (stream.Length < MozLz4HeaderLength)
                    return null;
                if (stream.Length > MaxDecompressedBytes)
                    throw new InvalidDataException($"mozLz40 file size ({stream.Length}) exceeds limit.");

                bytes = new byte[stream.Length];
                stream.ReadExactly(bytes);
            }

            if (!bytes.AsSpan(0, MozLz4Magic.Length).SequenceEqual(MozLz4Magic))
                return null;

            var expectedSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(MozLz4Magic.Length, 4));
            if (expectedSize == 0)
                return string.Empty;

            if (expectedSize > MaxDecompressedBytes)
                throw new InvalidDataException($"mozLz40 uncompressed size ({expectedSize}) exceeds limit.");

            var decompressed = DecompressLz4Block(bytes.AsSpan(MozLz4HeaderLength), (int)expectedSize);
            return Encoding.UTF8.GetString(decompressed);
        }

        internal static byte[] DecompressLz4Block(ReadOnlySpan<byte> input)
        {
            var output = new List<byte>(Math.Max(64, input.Length * 3));
            var i = 0;
            while (i < input.Length)
            {
                var token = input[i++];
                var literalLength = token >> 4;
                if (literalLength == 15)
                    literalLength += ReadExtendedLength(input, ref i);

                if (i + literalLength > input.Length)
                    throw new InvalidDataException("Invalid LZ4 literal length.");
                for (var n = 0; n < literalLength; n++)
                    output.Add(input[i++]);

                if (i >= input.Length)
                    break;

                if (i + 2 > input.Length)
                    throw new InvalidDataException("Invalid LZ4 offset.");
                var offset = input[i] | (input[i + 1] << 8);
                i += 2;
                if (offset <= 0 || offset > output.Count)
                    throw new InvalidDataException("Invalid LZ4 match offset.");

                var matchLength = (token & 0x0F) + 4;
                if ((token & 0x0F) == 15)
                    matchLength += ReadExtendedLength(input, ref i);

                var start = output.Count - offset;
                for (var n = 0; n < matchLength; n++)
                    output.Add(output[start + n]);
            }

            return output.ToArray();
        }

        internal static byte[] DecompressLz4Block(ReadOnlySpan<byte> input, int expectedLength)
        {
            if (expectedLength < 0 || expectedLength > MaxDecompressedBytes)
                throw new InvalidDataException($"Invalid expected LZ4 length: {expectedLength}.");

            var output = new byte[expectedLength];
            var i = 0;
            var o = 0;
            while (i < input.Length)
            {
                var token = input[i++];
                var literalLength = token >> 4;
                if (literalLength == 15)
                    literalLength += ReadExtendedLength(input, ref i);

                if (literalLength < 0 || i + literalLength > input.Length || o + literalLength > expectedLength)
                    throw new InvalidDataException("Invalid LZ4 literal length.");

                input.Slice(i, literalLength).CopyTo(output.AsSpan(o, literalLength));
                i += literalLength;
                o += literalLength;

                if (i >= input.Length)
                    break;

                if (i + 2 > input.Length)
                    throw new InvalidDataException("Invalid LZ4 offset.");
                var offset = input[i] | (input[i + 1] << 8);
                i += 2;
                if (offset <= 0 || offset > o)
                    throw new InvalidDataException("Invalid LZ4 match offset.");

                var matchLength = (token & 0x0F) + 4;
                if ((token & 0x0F) == 15)
                    matchLength += ReadExtendedLength(input, ref i);

                if (matchLength < 0 || o + matchLength > expectedLength)
                    throw new InvalidDataException("Invalid LZ4 match length.");

                var start = o - offset;
                if (offset >= matchLength)
                {
                    output.AsSpan(start, matchLength).CopyTo(output.AsSpan(o, matchLength));
                    o += matchLength;
                }
                else
                {
                    for (var n = 0; n < matchLength; n++)
                        output[o++] = output[start + n];
                }
            }

            return o == expectedLength ? output : output.AsSpan(0, o).ToArray();
        }

        private static int ReadExtendedLength(ReadOnlySpan<byte> input, ref int i)
        {
            var length = 0;
            while (i < input.Length)
            {
                var b = input[i++];
                length += b;
                if (length > MaxDecompressedBytes)
                    throw new InvalidDataException("Invalid LZ4 extended length.");
                if (b != 255)
                    return length;
            }
            throw new InvalidDataException("Invalid LZ4 extended length.");
        }

        internal static string? TryExtractSelectedTabUrl(string json)
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("windows", out var windows) || windows.ValueKind != JsonValueKind.Array || windows.GetArrayLength() == 0)
                return null;

            var selectedWindowIndex = ReadOneBasedIndex(root, "selectedWindow", windows.GetArrayLength()) ?? 0;
            if (selectedWindowIndex < 0 || selectedWindowIndex >= windows.GetArrayLength())
                selectedWindowIndex = 0;

            return TryExtractSelectedTabUrl(windows[selectedWindowIndex]);
        }

        private static string? TryExtractSelectedTabUrl(JsonElement window)
        {
            if (!window.TryGetProperty("tabs", out var tabs) || tabs.ValueKind != JsonValueKind.Array || tabs.GetArrayLength() == 0)
                return null;

            var selectedTabIndex = ReadOneBasedIndex(window, "selected", tabs.GetArrayLength()) ?? 0;
            if (selectedTabIndex < 0 || selectedTabIndex >= tabs.GetArrayLength())
                selectedTabIndex = 0;

            var tab = tabs[selectedTabIndex];
            if (!tab.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() == 0)
                return null;

            var entryIndex = ReadOneBasedIndex(tab, "index", entries.GetArrayLength()) ?? entries.GetArrayLength() - 1;
            if (entryIndex < 0 || entryIndex >= entries.GetArrayLength())
                entryIndex = entries.GetArrayLength() - 1;

            var entry = entries[entryIndex];
            return entry.TryGetProperty("url", out var url) && url.ValueKind == JsonValueKind.String
                ? url.GetString()
                : null;
        }

        private static int? ReadOneBasedIndex(JsonElement owner, string propertyName, int count)
        {
            if (!owner.TryGetProperty(propertyName, out var prop) || !prop.TryGetInt32(out var raw))
                return null;
            var index = raw - 1;
            return index >= 0 && index < count ? index : null;
        }

        private static string NormalizeProcessName(string processName)
            => processName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? processName[..^4].ToLowerInvariant()
                : processName.ToLowerInvariant();
    }
}

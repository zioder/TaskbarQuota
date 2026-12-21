using System.Buffers.Binary;
using System.Text;
using TaskbarQuota.ActiveApp;

namespace TaskbarQuota.Tests;

public class FirefoxSessionStoreReaderTests
{
    [Fact]
    public void TryExtractSelectedTabUrl_ReadsSelectedWindowAndTab()
    {
        var json = """
            {
              "selectedWindow": 2,
              "windows": [
                {
                  "selected": 1,
                  "tabs": [
                    { "index": 1, "entries": [ { "url": "https://example.com/" } ] }
                  ]
                },
                {
                  "selected": 2,
                  "tabs": [
                    { "index": 1, "entries": [ { "url": "https://claude.ai/new" } ] },
                    { "index": 2, "entries": [
                      { "url": "https://example.org/old" },
                      { "url": "https://chatgpt.com/c/abc" }
                    ] }
                  ]
                }
              ]
            }
            """;

        Assert.Equal("https://chatgpt.com/c/abc", FirefoxSessionStoreReader.TryExtractSelectedTabUrl(json));
    }

    [Fact]
    public void DecompressLz4Block_DecodesLiteralOnlyBlock()
    {
        var text = "hello";
        var compressed = new byte[] { 0x50 }.Concat(Encoding.UTF8.GetBytes(text)).ToArray();

        var decoded = FirefoxSessionStoreReader.DecompressLz4Block(compressed);

        Assert.Equal(text, Encoding.UTF8.GetString(decoded));
    }

    [Fact]
    public void DecompressLz4Block_DecodesBackReference()
    {
        // Literals "abc", then copy 3 bytes from offset 3 with match length 6: "abcabcabc".
        var compressed = new byte[] { 0x32, (byte)'a', (byte)'b', (byte)'c', 0x03, 0x00 };

        var decoded = FirefoxSessionStoreReader.DecompressLz4Block(compressed);

        Assert.Equal("abcabcabc", Encoding.UTF8.GetString(decoded));
    }

    [Fact]
    public void TryReadMozLz4Json_SkipsFourByteUncompressedLengthHeader()
    {
        var tempDir = CreateTempDir();
        try
        {
            var payload = """{"windows":[{"selected":1,"tabs":[{"index":1,"entries":[{"url":"https://claude.ai/new"}]}]}]}""";
            var path = Path.Combine(tempDir, "recovery.jsonlz4");
            File.WriteAllBytes(path, BuildMozLz4LiteralOnly(payload));

            var json = FirefoxSessionStoreReader.TryReadMozLz4Json(path);

            Assert.Equal(payload, json);
            Assert.Equal("https://claude.ai/new", FirefoxSessionStoreReader.TryExtractSelectedTabUrl(json!));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void TryReadMozLz4Json_ReturnsNullForTruncatedOrInvalidHeader()
    {
        var tempDir = CreateTempDir();
        try
        {
            var truncatedPath = Path.Combine(tempDir, "truncated.jsonlz4");
            File.WriteAllBytes(truncatedPath, "mozLz40\0\x05\x00"u8.ToArray());
            Assert.Null(FirefoxSessionStoreReader.TryReadMozLz4Json(truncatedPath));

            var badMagicPath = Path.Combine(tempDir, "badmagic.jsonlz4");
            File.WriteAllBytes(badMagicPath, "notLz40\0\x05\x00\x00\x00\x50hello"u8.ToArray());
            Assert.Null(FirefoxSessionStoreReader.TryReadMozLz4Json(badMagicPath));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void EnumerateSessionFilesInRoot_OnlyInspectsTopLevelProfilesAndSkipsNestedStorage()
    {
        var root = CreateTempDir();
        try
        {
            var profile1 = Path.Combine(root, "abc.default-release");
            var backupsDir = Path.Combine(profile1, "sessionstore-backups");
            var nestedStorageDir = Path.Combine(profile1, "storage", "default", "https+++example.com");
            Directory.CreateDirectory(backupsDir);
            Directory.CreateDirectory(nestedStorageDir);

            var recovery = Path.Combine(backupsDir, "recovery.jsonlz4");
            var sessionStore = Path.Combine(profile1, "sessionstore.jsonlz4");
            var nestedDecoy = Path.Combine(nestedStorageDir, "recovery.jsonlz4");

            File.WriteAllBytes(sessionStore, [1]);
            File.WriteAllBytes(recovery, [2]);
            File.WriteAllBytes(nestedDecoy, [3]);

            var now = DateTime.UtcNow;
            File.SetLastWriteTimeUtc(sessionStore, now.AddMinutes(-5));
            File.SetLastWriteTimeUtc(recovery, now.AddMinutes(-1));
            File.SetLastWriteTimeUtc(nestedDecoy, now);

            var found = FirefoxSessionStoreReader.EnumerateSessionFilesInRoot(root);

            Assert.Equal([recovery, sessionStore], found);
            Assert.DoesNotContain(nestedDecoy, found);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void TryReadSelectedTabUrlFromRoot_UsesFileStampCacheAndDetectsUpdates()
    {
        FirefoxSessionStoreReader.ResetCacheForTesting();
        var root = CreateTempDir();
        try
        {
            var backupsDir = Path.Combine(root, "p1.default", "sessionstore-backups");
            Directory.CreateDirectory(backupsDir);
            var recovery = Path.Combine(backupsDir, "recovery.jsonlz4");

            var firstJson = """{"windows":[{"selected":1,"tabs":[{"index":1,"entries":[{"url":"https://claude.ai/chat/1"}]}]}]}""";
            var firstBytes = BuildMozLz4LiteralOnly(firstJson);
            File.WriteAllBytes(recovery, firstBytes);
            var tFile1 = new DateTime(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(recovery, tFile1);

            var cacheKey = $"test-{Guid.NewGuid():N}";
            var tNow = new DateTime(2026, 12, 21, 10, 0, 10, DateTimeKind.Utc);
            Assert.Equal("https://claude.ai/chat/1", FirefoxSessionStoreReader.TryReadSelectedTabUrlFromRoot(cacheKey, root, tNow));

            // Overwrite with corrupt bytes of the exact same length and timestamp:
            // past the 500ms TTL, the unchanged file stamp must prevent re-reading or decompressing the file.
            File.WriteAllBytes(recovery, new byte[firstBytes.Length]);
            File.SetLastWriteTimeUtc(recovery, tFile1);
            Assert.Equal("https://claude.ai/chat/1", FirefoxSessionStoreReader.TryReadSelectedTabUrlFromRoot(cacheKey, root, tNow.AddSeconds(2)));

            // Updating the file content and timestamp invalidates the file-stamp cache once past TTL.
            var secondJson = """{"windows":[{"selected":1,"tabs":[{"index":1,"entries":[{"url":"https://claude.ai/chat/222"}]}]}]}""";
            File.WriteAllBytes(recovery, BuildMozLz4LiteralOnly(secondJson));
            File.SetLastWriteTimeUtc(recovery, tFile1.AddSeconds(5));
            Assert.Equal("https://claude.ai/chat/222", FirefoxSessionStoreReader.TryReadSelectedTabUrlFromRoot(cacheKey, root, tNow.AddSeconds(4)));
        }
        finally
        {
            FirefoxSessionStoreReader.ResetCacheForTesting();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void TryReadSelectedTabUrlFromRoot_InvalidatesCacheWhenFallbackCandidateRemoved()
    {
        FirefoxSessionStoreReader.ResetCacheForTesting();
        var root = CreateTempDir();
        try
        {
            var profile = Path.Combine(root, "p1.default");
            var backupsDir = Path.Combine(profile, "sessionstore-backups");
            Directory.CreateDirectory(backupsDir);

            var recovery = Path.Combine(backupsDir, "recovery.jsonlz4");
            var sessionStore = Path.Combine(profile, "sessionstore.jsonlz4");

            File.WriteAllBytes(recovery, BuildMozLz4LiteralOnly("""{"windows":[]}"""));
            File.WriteAllBytes(sessionStore, BuildMozLz4LiteralOnly("""{"windows":[{"selected":1,"tabs":[{"index":1,"entries":[{"url":"https://claude.ai/new"}]}]}]}"""));

            var tFile = new DateTime(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(sessionStore, tFile.AddMinutes(-2));
            File.SetLastWriteTimeUtc(recovery, tFile);

            var cacheKey = $"test-{Guid.NewGuid():N}";
            var tNow = new DateTime(2026, 12, 21, 10, 0, 10, DateTimeKind.Utc);
            Assert.Equal("https://claude.ai/new", FirefoxSessionStoreReader.TryReadSelectedTabUrlFromRoot(cacheKey, root, tNow));

            File.Delete(sessionStore);
            Assert.Null(FirefoxSessionStoreReader.TryReadSelectedTabUrlFromRoot(cacheKey, root, tNow.AddSeconds(2)));
        }
        finally
        {
            FirefoxSessionStoreReader.ResetCacheForTesting();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void TryReadSelectedTabUrlFromRoot_RetriesAfterTransientIoErrorWhenStampUnchanged()
    {
        FirefoxSessionStoreReader.ResetCacheForTesting();
        var root = CreateTempDir();
        try
        {
            var backupsDir = Path.Combine(root, "p1.default", "sessionstore-backups");
            Directory.CreateDirectory(backupsDir);
            var recovery = Path.Combine(backupsDir, "recovery.jsonlz4");

            var json = """{"windows":[{"selected":1,"tabs":[{"index":1,"entries":[{"url":"https://claude.ai/chat/retry"}]}]}]}""";
            File.WriteAllBytes(recovery, BuildMozLz4LiteralOnly(json));
            var tFile = new DateTime(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(recovery, tFile);

            var cacheKey = $"test-{Guid.NewGuid():N}";
            var tNow = new DateTime(2026, 12, 21, 10, 0, 10, DateTimeKind.Utc);

            using (var exclusiveLock = new FileStream(recovery, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.Null(FirefoxSessionStoreReader.TryReadSelectedTabUrlFromRoot(cacheKey, root, tNow));
            }

            Assert.Equal("https://claude.ai/chat/retry", FirefoxSessionStoreReader.TryReadSelectedTabUrlFromRoot(cacheKey, root, tNow.AddSeconds(2)));
        }
        finally
        {
            FirefoxSessionStoreReader.ResetCacheForTesting();
            Directory.Delete(root, recursive: true);
        }
    }

    private static string CreateTempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), $"tbq-ff-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static byte[] BuildMozLz4LiteralOnly(string text)
    {
        var utf8 = Encoding.UTF8.GetBytes(text);
        var header = new byte[12];
        Encoding.ASCII.GetBytes("mozLz40\0").CopyTo(header, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8, 4), (uint)utf8.Length);

        var block = new List<byte>(utf8.Length + 8);
        if (utf8.Length < 15)
        {
            block.Add((byte)(utf8.Length << 4));
        }
        else
        {
            block.Add(0xF0);
            var remaining = utf8.Length - 15;
            while (remaining >= 255)
            {
                block.Add(255);
                remaining -= 255;
            }
            block.Add((byte)remaining);
        }

        block.AddRange(utf8);
        return [.. header, .. block];
    }
}

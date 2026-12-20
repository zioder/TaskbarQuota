using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace TaskbarQuota.AgentActivity;

/// <summary>Reads Codex's own persisted thread names from its append-only session index.</summary>
internal sealed class CodexThreadNameResolver
{
    private const int ContinuitySampleBytes = 64;
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(10);
    private readonly string _indexPath;
    private readonly Func<DateTimeOffset> _now;
    private readonly object _lock = new();
    private readonly Dictionary<string, string> _names = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset _loadedAt = DateTimeOffset.MinValue;
    private long _lastLength = -1;
    private long _lastWriteTicksUtc;
    private long _lastCreationTicksUtc;
    private long _readOffset;
    private byte[] _headSample = Array.Empty<byte>();
    private byte[] _tailSample = Array.Empty<byte>();

    internal int OpenCountForTesting { get; private set; }
    internal long BytesReadForTesting { get; private set; }

    public CodexThreadNameResolver(string? indexPath = null)
        : this(indexPath, static () => DateTimeOffset.UtcNow)
    {
    }

    internal CodexThreadNameResolver(string? indexPath, Func<DateTimeOffset> now)
    {
        _indexPath = indexPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "session_index.jsonl");
        _now = now;
    }

    public string? GetName(string? threadId)
    {
        if (string.IsNullOrWhiteSpace(threadId))
            return null;

        lock (_lock)
        {
            RefreshIfNeeded();
            return _names.TryGetValue(threadId, out var name) ? name : null;
        }
    }

    private void RefreshIfNeeded()
    {
        var now = _now();
        if (now - _loadedAt < CacheLifetime)
            return;

        _loadedAt = now;
        try
        {
            var info = new FileInfo(_indexPath);
            if (!info.Exists)
            {
                ResetState();
                return;
            }

            long length = info.Length;
            long writeTicksUtc = info.LastWriteTimeUtc.Ticks;
            long creationTicksUtc = info.CreationTimeUtc.Ticks;
            if (length == _lastLength && writeTicksUtc == _lastWriteTicksUtc && creationTicksUtc == _lastCreationTicksUtc)
                return;

            if (length == 0)
            {
                _names.Clear();
                _readOffset = 0;
                _headSample = Array.Empty<byte>();
                _tailSample = Array.Empty<byte>();
                _lastLength = 0;
                _lastWriteTicksUtc = writeTicksUtc;
                _lastCreationTicksUtc = creationTicksUtc;
                return;
            }

            if (length < _readOffset
                || creationTicksUtc != _lastCreationTicksUtc
                || (length == _readOffset && writeTicksUtc != _lastWriteTicksUtc))
            {
                _names.Clear();
                _readOffset = 0;
                _headSample = Array.Empty<byte>();
                _tailSample = Array.Empty<byte>();
            }

            ReadIncremental(length, writeTicksUtc, creationTicksUtc);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void ReadIncremental(long observedLength, long writeTicksUtc, long creationTicksUtc)
    {
        using var stream = new FileStream(
            _indexPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        OpenCountForTesting++;

        long streamLength = stream.Length;
        if (streamLength < _readOffset || (_readOffset > 0 && !VerifyAppendContinuity(stream)))
        {
            _names.Clear();
            _readOffset = 0;
            _headSample = Array.Empty<byte>();
            _tailSample = Array.Empty<byte>();
        }

        if (streamLength == _readOffset)
        {
            _lastLength = streamLength;
            _lastWriteTicksUtc = writeTicksUtc;
            _lastCreationTicksUtc = creationTicksUtc;
            return;
        }

        long startOffset = _readOffset;
        stream.Seek(startOffset, SeekOrigin.Begin);
        long bytesToRead = streamLength - startOffset;
        var buffer = new byte[bytesToRead];
        int totalRead = 0;
        while (totalRead < buffer.Length)
        {
            int read = stream.Read(buffer, totalRead, buffer.Length - totalRead);
            if (read == 0)
                break;
            totalRead += read;
        }

        BytesReadForTesting += totalRead;
        int lastNewline = buffer.AsSpan(0, totalRead).LastIndexOf((byte)'\n');
        if (lastNewline < 0)
        {
            _lastLength = observedLength;
            _lastWriteTicksUtc = writeTicksUtc;
            _lastCreationTicksUtc = creationTicksUtc;
            return;
        }

        int decodeStart = 0;
        int decodeLength = lastNewline + 1;
        if (startOffset == 0
            && decodeLength >= 3
            && buffer[0] == 0xEF
            && buffer[1] == 0xBB
            && buffer[2] == 0xBF)
        {
            decodeStart = 3;
            decodeLength -= 3;
        }

        var text = Encoding.UTF8.GetString(buffer, decodeStart, decodeLength);
        using (var reader = new StringReader(text))
        {
            string? line;
            while ((line = reader.ReadLine()) is not null)
                ParseLine(line);
        }

        _readOffset = startOffset + lastNewline + 1;
        UpdateContinuitySamples(stream, startOffset, buffer, lastNewline + 1);
        _lastLength = observedLength;
        _lastWriteTicksUtc = writeTicksUtc;
        _lastCreationTicksUtc = creationTicksUtc;
    }

    private bool VerifyAppendContinuity(FileStream stream)
    {
        if (_headSample.Length > 0 && !MatchesSlice(stream, 0, _headSample))
            return false;
        if (_tailSample.Length > 0 && !MatchesSlice(stream, _readOffset - _tailSample.Length, _tailSample))
            return false;
        return true;
    }

    private static bool MatchesSlice(FileStream stream, long offset, byte[] expected)
    {
        if (offset < 0 || offset + expected.Length > stream.Length)
            return false;
        stream.Seek(offset, SeekOrigin.Begin);
        var actual = new byte[expected.Length];
        int read = 0;
        while (read < actual.Length)
        {
            int n = stream.Read(actual, read, actual.Length - read);
            if (n == 0)
                return false;
            read += n;
        }
        return actual.AsSpan().SequenceEqual(expected);
    }

    private void UpdateContinuitySamples(FileStream stream, long startOffset, byte[] buffer, int consumedLength)
    {
        if (startOffset == 0)
        {
            int headLen = Math.Min(ContinuitySampleBytes, consumedLength);
            _headSample = buffer.AsSpan(0, headLen).ToArray();
        }

        int tailLen = (int)Math.Min(ContinuitySampleBytes, _readOffset);
        if (consumedLength >= tailLen)
        {
            _tailSample = buffer.AsSpan(consumedLength - tailLen, tailLen).ToArray();
        }
        else if (tailLen > 0)
        {
            var tail = new byte[tailLen];
            stream.Seek(_readOffset - tailLen, SeekOrigin.Begin);
            int read = 0;
            while (read < tail.Length)
            {
                int n = stream.Read(tail, read, tail.Length - read);
                if (n == 0) break;
                read += n;
            }
            _tailSample = read == tail.Length ? tail : Array.Empty<byte>();
        }
    }

    private void ParseLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return;
        try
        {
            using var entry = JsonDocument.Parse(line);
            var root = entry.RootElement;
            if (!root.TryGetProperty("id", out var id)
                || id.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("thread_name", out var name)
                || name.ValueKind != JsonValueKind.String)
                return;
            var idValue = id.GetString();
            var nameValue = name.GetString()?.Trim();
            if (!string.IsNullOrWhiteSpace(idValue) && !string.IsNullOrWhiteSpace(nameValue))
                _names[idValue] = nameValue;
        }
        catch (JsonException)
        {
            // session_index.jsonl is append-only; skip malformed entries without dropping valid names.
        }
    }

    private void ResetState()
    {
        _names.Clear();
        _lastLength = -1;
        _lastWriteTicksUtc = 0;
        _lastCreationTicksUtc = 0;
        _readOffset = 0;
        _headSample = Array.Empty<byte>();
        _tailSample = Array.Empty<byte>();
    }
}

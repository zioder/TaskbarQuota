using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace TaskbarQuota.AgentActivity;

/// <summary>Reads Codex's own persisted thread names from its append-only session index.</summary>
internal sealed class CodexThreadNameResolver
{
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(10);
    private readonly string _indexPath;
    private readonly Func<DateTimeOffset> _now;
    private readonly object _lock = new();
    private readonly Dictionary<string, string> _names = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset _loadedAt = DateTimeOffset.MinValue;
    private long _lastLength = -1;
    private long _lastWriteTicksUtc;
    private long _readOffset;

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
            if (length == _lastLength && writeTicksUtc == _lastWriteTicksUtc)
                return;

            if (length == 0)
            {
                _names.Clear();
                _readOffset = 0;
                _lastLength = 0;
                _lastWriteTicksUtc = writeTicksUtc;
                return;
            }

            if (length < _readOffset || (length == _readOffset && writeTicksUtc != _lastWriteTicksUtc))
            {
                _names.Clear();
                _readOffset = 0;
            }

            ReadIncremental(length, writeTicksUtc);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void ReadIncremental(long observedLength, long writeTicksUtc)
    {
        using var stream = new FileStream(
            _indexPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        OpenCountForTesting++;

        long streamLength = stream.Length;
        if (streamLength < _readOffset)
        {
            _names.Clear();
            _readOffset = 0;
        }

        if (streamLength == _readOffset)
        {
            _lastLength = streamLength;
            _lastWriteTicksUtc = writeTicksUtc;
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
        _lastLength = observedLength;
        _lastWriteTicksUtc = writeTicksUtc;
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
        _readOffset = 0;
    }
}

using System;
using System.IO;
using System.Text.Json;
using System.Threading;

namespace TaskbarQuota.Services;

/// <summary>
/// Immutable snapshot of the user's non-secret Gemini Web Firefox session selection.
/// Captured before starting an async fetch so late responses from a previous profile,
/// account slot, or revoked authorization cannot overwrite newer state.
/// </summary>
public sealed record GeminiWebAccountContext(
    bool Authorized,
    string ProfileId,
    int AccountIndex,
    long Generation)
{
    public string? AccountKey => Authorized && !string.IsNullOrWhiteSpace(ProfileId)
        ? $"firefox:{ProfileId.Trim()}:u{AccountIndex}"
        : null;
}

/// <summary>
/// Persists non-secret Gemini Web preferences (explicit Firefox session reuse authorization,
/// chosen Firefox profile identifier, and Google web login slot index 0..3).
/// Never stores cookies, session tokens, or account credentials.
/// </summary>
public static class GeminiWebSettingsService
{
    public const int MinAccountIndex = 0;
    public const int MaxAccountIndex = 3;

    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private static string? _loadedPath;
    private static bool _authorized;
    private static string _profileId = string.Empty;
    private static int _accountIndex;
    private static long _generation = 1;
    private static bool _savePending;
    internal static Action<string, string>? SaveWriterOverrideForTesting;

    /// <summary>
    /// Raised whenever authorization, profile, account slot, or explicit account-state reset changes.
    /// Subscribers (UsageCoordinator, UsageService, QuotaAlertService, UI) use this to clear
    /// cached snapshots and alert baselines immediately.
    /// </summary>
    public static event EventHandler? ContextChanged;

    public static bool LastSaveFailed
    {
        get
        {
            lock (Gate)
                return _savePending;
        }
    }

    public static bool IsAuthorized
    {
        get
        {
            lock (Gate)
            {
                EnsureLoaded();
                return _authorized;
            }
        }
    }

    public static string ProfileId
    {
        get
        {
            lock (Gate)
            {
                EnsureLoaded();
                return _profileId;
            }
        }
    }

    public static int AccountIndex
    {
        get
        {
            lock (Gate)
            {
                EnsureLoaded();
                return _accountIndex;
            }
        }
    }

    public static long Generation
    {
        get
        {
            lock (Gate)
            {
                EnsureLoaded();
                return _generation;
            }
        }
    }

    public static string? CurrentAccountKey => GetContext().AccountKey;

    public static bool IsConfiguredAndAuthorized
    {
        get
        {
            var ctx = GetContext();
            return ctx.Authorized && !string.IsNullOrWhiteSpace(ctx.ProfileId);
        }
    }

    public static GeminiWebAccountContext GetContext()
    {
        lock (Gate)
        {
            EnsureLoaded();
            return new GeminiWebAccountContext(_authorized, _profileId, _accountIndex, _generation);
        }
    }

    public static bool IsCurrent(GeminiWebAccountContext context)
    {
        lock (Gate)
        {
            EnsureLoaded();
            return _generation == context.Generation
                && _authorized == context.Authorized
                && string.Equals(_profileId, context.ProfileId, StringComparison.Ordinal)
                && _accountIndex == context.AccountIndex;
        }
    }

    public static void SetAuthorized(bool authorized)
    {
        bool changed;
        lock (Gate)
        {
            EnsureLoaded();
            changed = _authorized != authorized;
            if (!changed && !_savePending)
                return;

            if (changed)
            {
                _authorized = authorized;
                _generation++;
            }
            Save();
        }

        if (changed)
            ContextChanged?.Invoke(null, EventArgs.Empty);
    }

    public static void SetProfileId(string? profileId)
    {
        var normalized = profileId?.Trim() ?? string.Empty;
        bool changed;
        lock (Gate)
        {
            EnsureLoaded();
            changed = !string.Equals(_profileId, normalized, StringComparison.Ordinal);
            if (!changed && !_savePending)
                return;

            if (changed)
            {
                _profileId = normalized;
                _generation++;
            }
            Save();
        }

        if (changed)
            ContextChanged?.Invoke(null, EventArgs.Empty);
    }

    public static void SetAccountIndex(int accountIndex)
    {
        var clamped = Math.Clamp(accountIndex, MinAccountIndex, MaxAccountIndex);
        bool changed;
        lock (Gate)
        {
            EnsureLoaded();
            changed = _accountIndex != clamped;
            if (!changed && !_savePending)
                return;

            if (changed)
            {
                _accountIndex = clamped;
                _generation++;
            }
            Save();
        }

        if (changed)
            ContextChanged?.Invoke(null, EventArgs.Empty);
    }

    public static void Configure(bool authorized, string? profileId, int accountIndex)
    {
        var normalizedProfile = profileId?.Trim() ?? string.Empty;
        var clampedIndex = Math.Clamp(accountIndex, MinAccountIndex, MaxAccountIndex);
        bool changed;
        lock (Gate)
        {
            EnsureLoaded();
            changed = _authorized != authorized
                || !string.Equals(_profileId, normalizedProfile, StringComparison.Ordinal)
                || _accountIndex != clampedIndex;
            if (!changed && !_savePending)
                return;

            if (changed)
            {
                _authorized = authorized;
                _profileId = normalizedProfile;
                _accountIndex = clampedIndex;
                _generation++;
            }
            Save();
        }

        if (changed)
            ContextChanged?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>
    /// Explicitly invalidates cached snapshots and alert baselines for the current Gemini slot
    /// (for example after the user switches Google accounts inside the same Firefox /u/N slot).
    /// </summary>
    public static void ResetAccountState()
    {
        lock (Gate)
        {
            EnsureLoaded();
            _generation++;
        }

        ContextChanged?.Invoke(null, EventArgs.Empty);
    }

    public static string AccountSlotDisplayName(int index) => Math.Clamp(index, MinAccountIndex, MaxAccountIndex) switch
    {
        0 => "Default account (/u/0)",
        var n => $"Account slot {n} (/u/{n})",
    };

    internal static void ResetForTesting()
    {
        lock (Gate)
        {
            _loadedPath = null;
            _authorized = false;
            _profileId = string.Empty;
            _accountIndex = 0;
            _savePending = false;
            SaveWriterOverrideForTesting = null;
            _generation++;
        }
    }

    private static void EnsureLoaded()
    {
        var path = Path.Combine(AppStorage.AppDataDirectory, "gemini-web-settings.json");
        if (string.Equals(_loadedPath, path, StringComparison.OrdinalIgnoreCase))
            return;

        _loadedPath = path;
        _authorized = false;
        _profileId = string.Empty;
        _accountIndex = 0;
        _savePending = false;

        try
        {
            if (!File.Exists(path))
                return;

            var stored = JsonSerializer.Deserialize<StoredSettings>(File.ReadAllText(path));
            if (stored is null)
                return;

            _authorized = stored.Authorized;
            _profileId = stored.ProfileId?.Trim() ?? string.Empty;
            _accountIndex = Math.Clamp(stored.AccountIndex, MinAccountIndex, MaxAccountIndex);
        }
        catch
        {
            // Missing or malformed file falls back safely to unauthorized default.
        }
    }

    private static void Save()
    {
        var path = _loadedPath ?? Path.Combine(AppStorage.AppDataDirectory, "gemini-web-settings.json");
        var tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var payload = new StoredSettings
            {
                Authorized = _authorized,
                ProfileId = _profileId,
                AccountIndex = _accountIndex,
            };
            var json = JsonSerializer.Serialize(payload, JsonOptions);
            if (SaveWriterOverrideForTesting is { } customWriter)
            {
                customWriter(path, json);
            }
            else
            {
                File.WriteAllText(tempPath, json);
                File.Move(tempPath, path, overwrite: true);
            }
            _savePending = false;
        }
        catch (Exception ex)
        {
            _savePending = true;
            Diagnostics.Log.Warning(ex, "Failed to persist Gemini Web settings");
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        }
    }

    private sealed class StoredSettings
    {
        public bool Authorized { get; set; }
        public string? ProfileId { get; set; }
        public int AccountIndex { get; set; }
    }
}

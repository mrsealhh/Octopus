using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using AwA.Arc;
using AwA.Arc.Fonts;
using AwA.Arc.Themes.Corners;
using Octopus.Core.Updates;
using Octopus.Mobile.Localization;

namespace Octopus.Mobile.Common;

/// <summary>Theme override for the mobile app.</summary>
public enum MobileThemeMode
{
    System = 0,
    Dark = 1,
    Light = 2,
}

/// <summary>Display language override for the mobile app.</summary>
public enum MobileLanguageMode
{
    System = 0,
    ZhCN = 1,
    EnUS = 2,
}

/// <summary>Session list sort direction on mobile host &amp; project pages.</summary>
public enum MobileSessionSortOrder
{
    NewestFirst = 0,
    OldestFirst = 1,
}

/// <summary>Three-tier background notification preset controlling OS interrupt intensity.</summary>
public enum MobileNotificationTier
{
    All = 0,
    ActionRequiredOnly = 1,
    Silent = 2,
}

/// <summary>
/// Persisted mobile app preferences (appearance, localization, background anti-freeze stream protection,
/// terminal defaults, and notification policy). Uses source-generated JSON so it stays 100% NativeAOT-safe.
/// </summary>
public sealed class MobilePreferences
{
    private const string FileName = "mobile-prefs.json";
    public const double ArcCornerScale = 0.5;
    public const int DefaultImageCacheMaxMb = 128;
    public const int MinImageCacheMaxMb = 32;
    public const int MaxImageCacheMaxMb = 1024;
    public const int DefaultQuietHoursStartHour = 23;
    public const int DefaultQuietHoursEndHour = 8;

    private readonly object _gate = new();
    private readonly object _ioGate = new();
    private string? _filePath;
    private MobileThemeMode _themeMode = MobileThemeMode.System;
    private MobileLanguageMode _languageMode = MobileLanguageMode.System;
    private bool _compactDensity = true;
    private bool _suspendStreamInBackground = true;
    private bool _snapshotResyncOnResume = true;
    private double _terminalFontSize = 12;
    private bool _terminalPasteConfirm = true;
    private bool _diagnosticsCollectionEnabled;
    private int _markdownImageCacheMaxMb = DefaultImageCacheMaxMb;
    private MobileSessionSortOrder _sessionSortOrder = MobileSessionSortOrder.NewestFirst;
    private bool _backgroundNotificationsEnabled = true;
    private bool _notifyApprovals = true;
    private bool _notifyCompleted = true;
    private bool _notifyFailed = true;
    private MobileNotificationTier _notificationTier = MobileNotificationTier.All;
    private bool _quietHoursEnabled;
    private int _quietHoursStartHour = DefaultQuietHoursStartHour;
    private int _quietHoursEndHour = DefaultQuietHoursEndHour;
    private readonly HashSet<string> _mutedNotificationHostIds = new(StringComparer.Ordinal);
    private int _updateDeferDays = UpdateSettingValues.DeferImmediate;
    private DateTimeOffset? _updateCooldownBaselineAt;
    private DateTimeOffset? _updateDeferredUntil;
    private string? _updateLastSeenVersion;

    public static MobilePreferences Current { get; } = new();

    public string? DataDirectory
    {
        get
        {
            lock (_gate)
            {
                return _filePath is null ? null : Path.GetDirectoryName(_filePath);
            }
        }
    }

    public event Action? Changed;

    public MobileThemeMode ThemeMode
    {
        get => _themeMode;
        set
        {
            if (_themeMode == value) return;
            _themeMode = value;
            ApplyTheme();
            SaveAndNotify();
        }
    }

    public MobileLanguageMode LanguageMode
    {
        get => _languageMode;
        set
        {
            if (_languageMode == value) return;
            _languageMode = value;
            ApplyLanguage();
            SaveAndNotify();
        }
    }

    public bool CompactDensity
    {
        get => _compactDensity;
        set
        {
            if (_compactDensity == value) return;
            _compactDensity = value;
            ApplyTheme();
            SaveAndNotify();
        }
    }

    public bool SuspendStreamInBackground
    {
        get => _suspendStreamInBackground;
        set
        {
            if (_suspendStreamInBackground == value) return;
            _suspendStreamInBackground = value;
            SaveAndNotify();
        }
    }

    public bool SnapshotResyncOnResume
    {
        get => _snapshotResyncOnResume;
        set
        {
            if (_snapshotResyncOnResume == value) return;
            _snapshotResyncOnResume = value;
            SaveAndNotify();
        }
    }

    public double TerminalFontSize
    {
        get => _terminalFontSize;
        set
        {
            var clamped = Math.Clamp(Math.Round(value, 1), 8, 20);
            if (Math.Abs(_terminalFontSize - clamped) < 0.05) return;
            _terminalFontSize = clamped;
            SaveAndNotify();
        }
    }

    public bool TerminalPasteConfirm
    {
        get => _terminalPasteConfirm;
        set
        {
            if (_terminalPasteConfirm == value) return;
            _terminalPasteConfirm = value;
            SaveAndNotify();
        }
    }

    public bool DiagnosticsCollectionEnabled
    {
        get => _diagnosticsCollectionEnabled;
        set
        {
            if (_diagnosticsCollectionEnabled == value) return;
            _diagnosticsCollectionEnabled = value;
            SaveAndNotify();
        }
    }

    public int MarkdownImageCacheMaxMb
    {
        get => _markdownImageCacheMaxMb;
        set
        {
            var clamped = Math.Clamp(value, MinImageCacheMaxMb, MaxImageCacheMaxMb);
            if (_markdownImageCacheMaxMb == clamped) return;
            _markdownImageCacheMaxMb = clamped;
            SaveAndNotify();
        }
    }

    public MobileSessionSortOrder SessionSortOrder
    {
        get => _sessionSortOrder;
        set
        {
            if (_sessionSortOrder == value) return;
            _sessionSortOrder = value;
            SaveAndNotify();
        }
    }

    public bool BackgroundNotificationsEnabled
    {
        get => _backgroundNotificationsEnabled;
        set
        {
            if (_backgroundNotificationsEnabled == value) return;
            _backgroundNotificationsEnabled = value;
            SaveAndNotify();
        }
    }

    public bool NotifyApprovals
    {
        get => _notifyApprovals;
        set
        {
            if (_notifyApprovals == value) return;
            _notifyApprovals = value;
            SaveAndNotify();
        }
    }

    public bool NotifyCompleted
    {
        get => _notifyCompleted;
        set
        {
            if (_notifyCompleted == value) return;
            _notifyCompleted = value;
            SaveAndNotify();
        }
    }

    public bool NotifyFailed
    {
        get => _notifyFailed;
        set
        {
            if (_notifyFailed == value) return;
            _notifyFailed = value;
            SaveAndNotify();
        }
    }

    public MobileNotificationTier NotificationTier
    {
        get => _notificationTier;
        set
        {
            if (_notificationTier == value) return;
            _notificationTier = value;
            SaveAndNotify();
        }
    }

    public bool QuietHoursEnabled
    {
        get => _quietHoursEnabled;
        set
        {
            if (_quietHoursEnabled == value) return;
            _quietHoursEnabled = value;
            SaveAndNotify();
        }
    }

    public int QuietHoursStartHour
    {
        get => _quietHoursStartHour;
        set
        {
            var clamped = Math.Clamp(value, 0, 23);
            if (_quietHoursStartHour == clamped) return;
            _quietHoursStartHour = clamped;
            SaveAndNotify();
        }
    }

    public int QuietHoursEndHour
    {
        get => _quietHoursEndHour;
        set
        {
            var clamped = Math.Clamp(value, 0, 23);
            if (_quietHoursEndHour == clamped) return;
            _quietHoursEndHour = clamped;
            SaveAndNotify();
        }
    }

    public int UpdateDeferDays
    {
        get => _updateDeferDays;
        set
        {
            var normalized = UpdateSettingValues.NormalizeDeferDays(value);
            if (_updateDeferDays == normalized) return;
            _updateDeferDays = normalized;
            if (normalized > 0 && _updateCooldownBaselineAt is null)
            {
                _updateCooldownBaselineAt = DateTimeOffset.UtcNow;
            }
            SaveAndNotify();
        }
    }

    public DateTimeOffset? UpdateCooldownBaselineAt
    {
        get => _updateCooldownBaselineAt;
        set
        {
            if (_updateCooldownBaselineAt == value) return;
            _updateCooldownBaselineAt = value;
            SaveAndNotify();
        }
    }

    public DateTimeOffset? UpdateDeferredUntil
    {
        get => _updateDeferredUntil;
        set
        {
            if (_updateDeferredUntil == value) return;
            _updateDeferredUntil = value;
            SaveAndNotify();
        }
    }

    public string? UpdateLastSeenVersion
    {
        get => _updateLastSeenVersion;
        set
        {
            if (string.Equals(_updateLastSeenVersion, value, StringComparison.Ordinal)) return;
            _updateLastSeenVersion = value;
            SaveAndNotify();
        }
    }

    public IReadOnlyList<string> MutedNotificationHostIds
    {
        get
        {
            lock (_gate)
            {
                return [.. _mutedNotificationHostIds];
            }
        }
    }

    public bool IsHostNotificationMuted(string? hostId)
    {
        if (string.IsNullOrWhiteSpace(hostId)) return false;
        lock (_gate)
        {
            return _mutedNotificationHostIds.Contains(hostId);
        }
    }

    public void SetHostNotificationMuted(string hostId, bool muted)
    {
        if (string.IsNullOrWhiteSpace(hostId)) return;
        bool changed;
        lock (_gate)
        {
            changed = muted
                ? _mutedNotificationHostIds.Add(hostId)
                : _mutedNotificationHostIds.Remove(hostId);
        }
        if (changed) SaveAndNotify();
    }

    public bool IsInQuietHours(DateTimeOffset localNow)
    {
        bool enabled;
        int start;
        int end;
        lock (_gate)
        {
            enabled = _quietHoursEnabled;
            start = _quietHoursStartHour;
            end = _quietHoursEndHour;
        }
        if (!enabled || start == end) return false;
        var hour = localNow.Hour;
        return start < end ? hour >= start && hour < end : hour >= start || hour < end;
    }

    public void Load(string? dataDirectory)
    {
        lock (_gate)
        {
            _filePath = string.IsNullOrWhiteSpace(dataDirectory) ? null : Path.Combine(dataDirectory, FileName);
            if (_filePath is not null && File.Exists(_filePath))
            {
                try
                {
                    var json = File.ReadAllText(_filePath);
                    if (JsonSerializer.Deserialize(json, MobilePreferencesJsonContext.Default.MobilePreferencesData) is { } data)
                    {
                        _themeMode = Enum.IsDefined(data.ThemeMode) ? data.ThemeMode : MobileThemeMode.System;
                        _languageMode = Enum.IsDefined(data.LanguageMode) ? data.LanguageMode : MobileLanguageMode.System;
                        _compactDensity = data.CompactDensity;
                        _suspendStreamInBackground = data.SuspendStreamInBackground;
                        _snapshotResyncOnResume = data.SnapshotResyncOnResume;
                        _terminalFontSize = Math.Clamp(data.TerminalFontSize, 8, 20);
                        _terminalPasteConfirm = data.TerminalPasteConfirm;
                        _diagnosticsCollectionEnabled = data.DiagnosticsCollectionEnabled;
                        _markdownImageCacheMaxMb = data.MarkdownImageCacheMaxMb is >= MinImageCacheMaxMb and <= MaxImageCacheMaxMb
                            ? data.MarkdownImageCacheMaxMb
                            : DefaultImageCacheMaxMb;
                        _sessionSortOrder = Enum.IsDefined(data.SessionSortOrder) ? data.SessionSortOrder : MobileSessionSortOrder.NewestFirst;
                        _backgroundNotificationsEnabled = data.BackgroundNotificationsEnabled;
                        _notifyApprovals = data.NotifyApprovals;
                        _notifyCompleted = data.NotifyCompleted;
                        _notifyFailed = data.NotifyFailed;
                        _notificationTier = Enum.IsDefined(data.NotificationTier) ? data.NotificationTier : MobileNotificationTier.All;
                        _quietHoursEnabled = data.QuietHoursEnabled;
                        _quietHoursStartHour = Math.Clamp(data.QuietHoursStartHour, 0, 23);
                        _quietHoursEndHour = Math.Clamp(data.QuietHoursEndHour, 0, 23);
                        _mutedNotificationHostIds.Clear();
                        if (data.MutedNotificationHostIds is { Count: > 0 })
                        {
                            foreach (var id in data.MutedNotificationHostIds)
                            {
                                if (!string.IsNullOrWhiteSpace(id)) _mutedNotificationHostIds.Add(id);
                            }
                        }
                        _updateDeferDays = UpdateSettingValues.NormalizeDeferDays(data.UpdateDeferDays);
                        _updateCooldownBaselineAt = data.UpdateCooldownBaselineAt;
                        _updateDeferredUntil = data.UpdateDeferredUntil;
                        _updateLastSeenVersion = data.UpdateLastSeenVersion;
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
                {
                }
            }
        }
        ApplyTheme();
        ApplyLanguage();
        Changed?.Invoke();
    }

    public bool ResolveDark(bool systemPrefersDark = false) => _themeMode switch
    {
        MobileThemeMode.Dark => true,
        MobileThemeMode.Light => false,
        _ => systemPrefersDark,
    };

    public void ApplyTheme(bool systemPrefersDark = false)
    {
        var dark = ResolveDark(systemPrefersDark);
        ArcTheme.Apply(builder => builder
            .Dark(dark)
            .Accent(ArcAccentPreset.Blue)
            .Compact(_compactDensity)
            .CornerScale(ArcCornerScale)
            .HalfCorners()
            .UseArcFonts());
        MobileHost.PlatformBridge?.SyncSystemBars(dark);
    }

    public void ApplyLanguage()
    {
        var target = ResolveLanguageTag(_languageMode);
        MobileLangResources.TrySetLanguage(target);
    }

    public static string ResolveLanguageTag(MobileLanguageMode mode) => mode switch
    {
        MobileLanguageMode.ZhCN => "zh-CN",
        MobileLanguageMode.EnUS => "en-US",
        _ => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase)
            ? "zh-CN"
            : "en-US",
    };

    internal void ResetToDefaults()
    {
        lock (_gate)
        {
            _filePath = null;
            _themeMode = MobileThemeMode.System;
            _languageMode = MobileLanguageMode.System;
            _compactDensity = true;
            _suspendStreamInBackground = true;
            _snapshotResyncOnResume = true;
            _terminalFontSize = 12;
            _terminalPasteConfirm = true;
            _diagnosticsCollectionEnabled = false;
            _markdownImageCacheMaxMb = DefaultImageCacheMaxMb;
            _sessionSortOrder = MobileSessionSortOrder.NewestFirst;
            _backgroundNotificationsEnabled = true;
            _notifyApprovals = true;
            _notifyCompleted = true;
            _notifyFailed = true;
            _notificationTier = MobileNotificationTier.All;
            _quietHoursEnabled = false;
            _quietHoursStartHour = DefaultQuietHoursStartHour;
            _quietHoursEndHour = DefaultQuietHoursEndHour;
            _mutedNotificationHostIds.Clear();
            _updateDeferDays = UpdateSettingValues.DeferImmediate;
            _updateCooldownBaselineAt = null;
            _updateDeferredUntil = null;
            _updateLastSeenVersion = null;
        }
        ApplyTheme();
        ApplyLanguage();
        Changed?.Invoke();
    }

    private void SaveAndNotify()
    {
        string? path;
        MobilePreferencesData snapshot;
        lock (_gate)
        {
            path = _filePath;
            snapshot = new MobilePreferencesData
            {
                ThemeMode = _themeMode,
                LanguageMode = _languageMode,
                CompactDensity = _compactDensity,
                SuspendStreamInBackground = _suspendStreamInBackground,
                SnapshotResyncOnResume = _snapshotResyncOnResume,
                TerminalFontSize = _terminalFontSize,
                TerminalPasteConfirm = _terminalPasteConfirm,
                DiagnosticsCollectionEnabled = _diagnosticsCollectionEnabled,
                MarkdownImageCacheMaxMb = _markdownImageCacheMaxMb,
                SessionSortOrder = _sessionSortOrder,
                BackgroundNotificationsEnabled = _backgroundNotificationsEnabled,
                NotifyApprovals = _notifyApprovals,
                NotifyCompleted = _notifyCompleted,
                NotifyFailed = _notifyFailed,
                NotificationTier = _notificationTier,
                QuietHoursEnabled = _quietHoursEnabled,
                QuietHoursStartHour = _quietHoursStartHour,
                QuietHoursEndHour = _quietHoursEndHour,
                MutedNotificationHostIds = _mutedNotificationHostIds.Count > 0 ? [.. _mutedNotificationHostIds] : null,
                UpdateDeferDays = _updateDeferDays,
                UpdateCooldownBaselineAt = _updateCooldownBaselineAt,
                UpdateDeferredUntil = _updateDeferredUntil,
                UpdateLastSeenVersion = _updateLastSeenVersion,
            };
        }

        if (path is not null)
        {
            lock (_ioGate)
            {
                string? tempPath = null;
                try
                {
                    var dir = Path.GetDirectoryName(path)!;
                    Directory.CreateDirectory(dir);
                    var json = JsonSerializer.Serialize(snapshot, MobilePreferencesJsonContext.Default.MobilePreferencesData);
                    tempPath = Path.Combine(dir, $"{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
                    File.WriteAllText(tempPath, json);
                    File.Move(tempPath, path, overwrite: true);
                    tempPath = null;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                }
                finally
                {
                    if (tempPath is not null && File.Exists(tempPath))
                    {
                        try { File.Delete(tempPath); }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                    }
                }
            }
        }

        Changed?.Invoke();
    }
}

internal sealed class MobilePreferencesData
{
    public MobileThemeMode ThemeMode { get; set; } = MobileThemeMode.System;
    public MobileLanguageMode LanguageMode { get; set; } = MobileLanguageMode.System;
    public bool CompactDensity { get; set; } = true;
    public bool SuspendStreamInBackground { get; set; } = true;
    public bool SnapshotResyncOnResume { get; set; } = true;
    public double TerminalFontSize { get; set; } = 12;
    public bool TerminalPasteConfirm { get; set; } = true;
    public bool DiagnosticsCollectionEnabled { get; set; }
    public int MarkdownImageCacheMaxMb { get; set; } = MobilePreferences.DefaultImageCacheMaxMb;
    public MobileSessionSortOrder SessionSortOrder { get; set; } = MobileSessionSortOrder.NewestFirst;
    public bool BackgroundNotificationsEnabled { get; set; } = true;
    public bool NotifyApprovals { get; set; } = true;
    public bool NotifyCompleted { get; set; } = true;
    public bool NotifyFailed { get; set; } = true;
    public MobileNotificationTier NotificationTier { get; set; } = MobileNotificationTier.All;
    public bool QuietHoursEnabled { get; set; }
    public int QuietHoursStartHour { get; set; } = MobilePreferences.DefaultQuietHoursStartHour;
    public int QuietHoursEndHour { get; set; } = MobilePreferences.DefaultQuietHoursEndHour;
    public List<string>? MutedNotificationHostIds { get; set; }
    public int UpdateDeferDays { get; set; } = UpdateSettingValues.DeferImmediate;
    public DateTimeOffset? UpdateCooldownBaselineAt { get; set; }
    public DateTimeOffset? UpdateDeferredUntil { get; set; }
    public string? UpdateLastSeenVersion { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(MobilePreferencesData))]
internal sealed partial class MobilePreferencesJsonContext : JsonSerializerContext;

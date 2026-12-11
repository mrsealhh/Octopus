using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia;
using Avalonia.Styling;
using Avalonia.Threading;
using Octopus.Core.Updates;
using TKCode.Arc;
using TKCode.Arc.Localization;
using TKCode.Arc.Mobile.DesignTokens;
using TKCode.Arc.Themes.Corners;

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
    /// <summary>Honors individual category toggles (Approvals, Completed, Failed).</summary>
    All = 0,
    /// <summary>Interrupts only for actionable items (Approvals &amp; Failed); suppresses Completed banners.</summary>
    ActionRequiredOnly = 1,
    /// <summary>Suppresses all local OS background banners while keeping Activity badges updated.</summary>
    Silent = 2,
}

/// <summary>
/// Persisted mobile app preferences (appearance, background anti-freeze stream protection, terminal defaults).
/// Uses source-generated JSON serialization so it stays 100% NativeAOT-safe.
/// </summary>
public sealed class MobilePreferences
{
    private const string FileName = "mobile-prefs.json";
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
    private int _updateDeferDays = UpdateSettingValues.DeferImmediate;
    private DateTimeOffset? _updateCooldownBaselineAt;
    private DateTimeOffset? _updateDeferredUntil;
    private string? _updateLastSeenVersion;

    public const int DefaultImageCacheMaxMb = 128;
    public const int MinImageCacheMaxMb = 32;
    public const int MaxImageCacheMaxMb = 1024;
    public const int DefaultQuietHoursStartHour = 23;
    public const int DefaultQuietHoursEndHour = 8;

    public static MobilePreferences Current { get; } = new();

    public event Action? Changed;

    public MobileThemeMode ThemeMode
    {
        get => _themeMode;
        set
        {
            if (_themeMode == value) return;
            _themeMode = value;
            ApplyThemeToApplication(value);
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
            ApplyLanguageToApplication(value);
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
            SaveAndNotify();
        }
    }

    /// <summary>When true, pauses live ACP streaming UI updates while the app is backgrounded to avoid wakeup freezes.</summary>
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

    /// <summary>When true, returning from background replaces stale streaming bursts with one clean snapshot sync.</summary>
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

    /// <summary>
    /// Opt-in consent for local crash and diagnostic log collection. Always defaults to <c>false</c> (disabled)
    /// until the user explicitly enables it.
    /// </summary>
    public bool DiagnosticsCollectionEnabled
    {
        get => _diagnosticsCollectionEnabled;
        set
        {
            if (_diagnosticsCollectionEnabled == value) return;
            _diagnosticsCollectionEnabled = value;
            Diagnostics.MobileDiagnostics.SetCollectionEnabled(value);
            SaveAndNotify();
        }
    }

    /// <summary>Maximum disk cache size (in MiB) for Markdown and remote-host images.</summary>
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

    /// <summary>Session list sort direction (defaults to newest first).</summary>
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

    /// <summary>Master switch for local background notifications when remote agents need attention or finish.</summary>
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

    /// <summary>When true, sends a local notification while backgrounded when a remote agent waits for approval.</summary>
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

    /// <summary>When true, sends a local notification while backgrounded when a running agent completes its task.</summary>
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

    /// <summary>When true, sends a local notification while backgrounded when a running agent fails with an error.</summary>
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

    /// <summary>Three-tier background notification preset (All / ActionRequiredOnly / Silent).</summary>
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

    /// <summary>When true, suppresses local OS background notification banners during the configured quiet-hours window.</summary>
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

    /// <summary>Local start hour (0–23) for quiet hours (inclusive). Defaults to 23:00.</summary>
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

    /// <summary>Local end hour (0–23) for quiet hours (exclusive). Defaults to 08:00.</summary>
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

    /// <summary>Returns true when quiet hours are enabled and <paramref name="localNow"/> falls inside the window.</summary>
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
        return start < end
            ? hour >= start && hour < end
            : hour >= start || hour < end;
    }

    /// <summary>Minimum days between quiet startup update checks on mobile: 0 (immediate), 3, 7, 14, or 30.</summary>
    public int UpdateDeferDays
    {
        get => _updateDeferDays;
        set => SetUpdateDeferDays(value, DateTimeOffset.UtcNow);
    }

    internal void SetUpdateDeferDays(int days, DateTimeOffset now)
    {
        var normalized = UpdateSettingValues.NormalizeDeferDays(days);
        if (_updateDeferDays == normalized) return;
        var previous = _updateDeferDays;
        _updateDeferDays = normalized;
        if (normalized > 0 && (previous == 0 || _updateCooldownBaselineAt is null))
        {
            _updateCooldownBaselineAt = now;
        }
        SaveAndNotify();
    }

    /// <summary>UTC baseline timestamp used with <see cref="UpdateDeferDays"/> to determine the next automatic check.</summary>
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

    /// <summary>UTC deadline set when the user explicitly defers an update banner or sheet.</summary>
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

    /// <summary>Last installed mobile version seen by the updater, used to reset cooldown after an upgrade.</summary>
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

    /// <summary>Loads persisted preferences from <paramref name="dataDirectory"/> if present and applies theme.</summary>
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
        Diagnostics.MobileDiagnostics.SetCollectionEnabled(_diagnosticsCollectionEnabled);
        ApplyThemeToApplication(_themeMode);
        ApplyLanguageToApplication(_languageMode);
        Changed?.Invoke();
    }

    /// <summary>Scale applied to all Arc component corner radii on mobile (half of Arc's default radii; pills stay round).</summary>
    public const double ArcCornerScale = 0.5;

    /// <summary>Applies the saved appearance and halved Arc component corners during <c>AppBuilder.UseArc(arc => arc.WithTheme(...))</c> before the first frame.</summary>
    public void ApplyStartupTheme(ArcThemeBuilder theme)
    {
        theme.Appearance(ToArcAppearance(_themeMode))
             .Corners(ArcCornerStyle.Scale(ArcCornerScale))
             // TKCode.Arc.Themes.Corners covers ArcDesign + desktop control tokens; halve TKCode.Arc.Mobile's own radius tokens too.
             .Token(SheetTokens.Identity, "PanelRadius", "8,8,0,0")
             .Token(ModalPageTokens.Identity, "SheetRadius", "8,8,0,0")
             .Token(BannerNotificationTokens.Identity, "CardRadius", "7")
             .Token(RadioCardTokens.Identity, "FocusRingRadius", "9.5")
             .Token(SegmentedTokens.Identity, "TrackRadius", "5")
             .Token(SegmentedItemTokens.Identity, "ItemRadius", "4")
             .Token(CheckboxTokens.Identity, "BoxRadius", "3");
    }

    /// <summary>Applies the active theme and language preferences to Arc and Avalonia (safe from any thread).</summary>
    public void ApplyTheme()
    {
        ApplyThemeToApplication(_themeMode);
        ApplyLanguageToApplication(_languageMode);
    }

    /// <summary>Applies the active display language preference to <see cref="ArcLanguage"/>.</summary>
    public void ApplyLanguage() => ApplyLanguageToApplication(_languageMode);

    /// <summary>Resolves the effective <see cref="LanguageTag"/> for <paramref name="mode"/>.</summary>
    public static LanguageTag ResolveLanguageTag(MobileLanguageMode mode) => mode switch
    {
        MobileLanguageMode.ZhCN => LanguageTags.ZhCN,
        MobileLanguageMode.EnUS => LanguageTags.EnUS,
        _ => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase)
            ? LanguageTags.ZhCN
            : LanguageTags.EnUS,
    };

    /// <summary>Resets all preferences to defaults (useful for tests).</summary>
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
            _updateDeferDays = UpdateSettingValues.DeferImmediate;
            _updateCooldownBaselineAt = null;
            _updateDeferredUntil = null;
            _updateLastSeenVersion = null;
        }
        Diagnostics.MobileDiagnostics.SetCollectionEnabled(false);
        ApplyThemeToApplication(_themeMode);
        ApplyLanguageToApplication(_languageMode);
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

    private static ArcAppearance ToArcAppearance(MobileThemeMode mode) => mode switch
    {
        MobileThemeMode.Dark => ArcAppearance.Dark,
        MobileThemeMode.Light => ArcAppearance.Light,
        _ => ArcAppearance.System,
    };

    private static void ApplyThemeToApplication(MobileThemeMode mode)
    {
        var appearance = ToArcAppearance(mode);
        var variant = mode switch
        {
            MobileThemeMode.Dark => ThemeVariant.Dark,
            MobileThemeMode.Light => ThemeVariant.Light,
            _ => ThemeVariant.Default,
        };

        void ApplyNow()
        {
            try
            {
                // Update Arc's design token palette (Background, Surface, Foreground, Border, etc.) — setting
                // RequestedThemeVariant alone does not update ArcDesignTokenResource bindings.
                ArcTheme.Apply(t => t.Appearance(appearance));
            }
            catch (InvalidOperationException)
            {
                // ArcRuntime may not be initialized yet in pure unit tests without a headless Avalonia app.
            }

            if (Application.Current is { } app)
            {
                app.RequestedThemeVariant = variant;
            }
        }

        if (Application.Current is null)
        {
            ApplyNow();
            return;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            ApplyNow();
        }
        else
        {
            Dispatcher.UIThread.Post(ApplyNow);
        }
    }

    private static void ApplyLanguageToApplication(MobileLanguageMode mode)
    {
        var target = ResolveLanguageTag(mode);
        void ApplyNow()
        {
            try
            {
                if (ArcLanguage.Current != target)
                {
                    ArcLanguage.Set(target);
                }
            }
            catch (InvalidOperationException)
            {
                // ArcRuntime / ArcLanguage may not be initialized yet in pure unit tests.
            }
        }

        if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
        {
            ApplyNow();
        }
        else
        {
            Dispatcher.UIThread.Post(ApplyNow);
        }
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
    public int UpdateDeferDays { get; set; } = UpdateSettingValues.DeferImmediate;
    public DateTimeOffset? UpdateCooldownBaselineAt { get; set; }
    public DateTimeOffset? UpdateDeferredUntil { get; set; }
    public string? UpdateLastSeenVersion { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(MobilePreferencesData))]
internal sealed partial class MobilePreferencesJsonContext : JsonSerializerContext;

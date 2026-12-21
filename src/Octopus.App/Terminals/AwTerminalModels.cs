using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.App.Activity;
using Octopus.App.Localization;
using Octopus.Core.Terminals;
using Octopus.Storage;
using Octopus.Terminal;
using Octopus.Terminal.AwAUI;

namespace Octopus.App.Terminals;

public sealed record AwSandboxPortPill(string Label, string Url);

public sealed record AwSessionMcpItem(
    string Id,
    string Name,
    string SourceBadgeText,
    string TransportBadge,
    string StateBadgeText,
    bool IsHealthy = true,
    string? EndpointSummary = null)
{
    public bool HasEndpointSummary => !string.IsNullOrWhiteSpace(EndpointSummary);
}

public sealed record AwSshConnectStep(
    string Key,
    string Label,
    bool IsDone,
    bool IsCurrent)
{
    public bool IsPending => !IsDone && !IsCurrent;
}

public sealed partial class AwSshConnectProgress : ObservableObject
{
    [ObservableProperty]
    private bool _isVisible;

    [ObservableProperty]
    private bool _isConnecting;

    [ObservableProperty]
    private string _title = string.Empty;

    [ObservableProperty]
    private string _protocolTitle = string.Empty;

    public ObservableCollection<AwSshConnectStep> Steps { get; } = [];

    public ObservableCollection<string> RecentLines { get; } = [];
}

public sealed record AwPendingPasteRequest(
    string Text,
    string PreviewLines,
    int RemainingLineCount,
    Action Confirm,
    Action Cancel,
    int LineCount = 0)
{
    public int EffectiveLineCount => LineCount > 0 ? LineCount : TerminalPasteGuard.CountLines(Text);
}

/// <summary>
/// Pure C# NativeAOT-safe state model for <see cref="AwTerminalTabView"/>.
/// Can be driven standalone in tests/previews or adapted from Octopus workspace terminal controllers.
/// </summary>
public sealed partial class AwTerminalTabState : ObservableObject
{
    [ObservableProperty]
    private string _tabId = string.Empty;

    [ObservableProperty]
    private string _title = string.Empty;

    [ObservableProperty]
    private bool _isRunning;

    [ObservableProperty]
    private int? _exitCode;

    [ObservableProperty]
    private bool _isTeamReadOnlyViewer;

    [ObservableProperty]
    private string _teamReadOnlyBadgeText = string.Empty;

    [ObservableProperty]
    private string _teamReadOnlyBadgeTip = string.Empty;

    [ObservableProperty]
    private bool _isSandboxed;

    [ObservableProperty]
    private string _sandboxBadgeText = string.Empty;

    [ObservableProperty]
    private string _sandboxBadgeTip = string.Empty;

    [ObservableProperty]
    private bool _hasWorkspaceContext;

    [ObservableProperty]
    private string _workspaceBranch = string.Empty;

    [ObservableProperty]
    private string _workspaceShortPath = string.Empty;

    [ObservableProperty]
    private string _taskKey = string.Empty;

    [ObservableProperty]
    private string _taskTitle = string.Empty;

    [ObservableProperty]
    private string _taskUrl = string.Empty;

    [ObservableProperty]
    private string _sessionMcpOverrideBadgeText = string.Empty;

    [ObservableProperty]
    private string _error = string.Empty;

    [ObservableProperty]
    private string _statusText = string.Empty;

    [ObservableProperty]
    private bool _hasPendingBell;

    [ObservableProperty]
    private int _bellCount;

    [ObservableProperty]
    private string? _dropOverlayHint;

    [ObservableProperty]
    private bool _pathLinksEnabled = true;

    [ObservableProperty]
    private bool _isMirror;

    [ObservableProperty]
    private float _terminalFontSize = 13f;

    [ObservableProperty]
    private double _terminalLineHeight = 1.25;

    [ObservableProperty]
    private int _scrollbackLines = 10_000;

    [ObservableProperty]
    private string _terminalFontFamily = string.Empty;

    [ObservableProperty]
    private bool _confirmMultilinePaste = true;

    [ObservableProperty]
    private bool _enableInlineImages = true;

    [ObservableProperty]
    private int _inlineImageMaxMemoryMb = 32;

    [ObservableProperty]
    private int _inlineImageMaxSingleMb = 8;

    [ObservableProperty]
    private bool _enableShellIntegration = true;

    [ObservableProperty]
    private bool _isDarkTheme = true;

    [ObservableProperty]
    private bool _isSearchOpen;

    [ObservableProperty]
    private string _searchQuery = string.Empty;

    [ObservableProperty]
    private long _searchTotal;

    [ObservableProperty]
    private long? _searchPosition;

    [ObservableProperty]
    private AwPendingPasteRequest? _pendingPaste;

    public ObservableCollection<AwSandboxPortPill> SandboxPorts { get; } = [];

    public ObservableCollection<AwSessionMcpItem> AttachedMcpServers { get; } = [];

    public AwSshConnectProgress Connect { get; } = new();

    public LaunchSpec? LaunchSpec { get; set; }

    public Func<string, TerminalLaunch?>? LaunchFactory { get; set; }

    public ITerminalConnectionFactory? ConnectionFactory { get; set; }

    public TerminalSessionRegistry? SessionRegistry { get; set; }

    public string? SessionKey { get; set; }

    public IItemActivityService? ActivityService { get; set; }

    public bool StartWhenHidden { get; set; }

    public Func<IReadOnlyList<string>, Task>? OnExternalFilesDropped { get; set; }

    public bool HasTask => !string.IsNullOrWhiteSpace(TaskKey) || !string.IsNullOrWhiteSpace(TaskTitle);

    public bool HasTaskUrl => !string.IsNullOrWhiteSpace(TaskUrl);

    public bool HasAttachedMcpServers => AttachedMcpServers.Count > 0;

    public bool HasError => !string.IsNullOrWhiteSpace(Error);

    public bool HasStatusText => !string.IsNullOrWhiteSpace(StatusText);

    public bool HasContextBar =>
        IsTeamReadOnlyViewer
        || IsSandboxed
        || HasWorkspaceContext
        || SandboxPorts.Count > 0
        || HasTask
        || HasAttachedMcpServers
        || !string.IsNullOrWhiteSpace(Title);

    public string AttachedMcpBadgeText => $"MCP {AttachedMcpServers.Count}";

    public void ApplySettings(ISettingsStore settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var terminal = settings.Current.Terminal;
        TerminalFontSize = (float)Math.Clamp(terminal.FontSize, 8, 48);
        TerminalLineHeight = Math.Clamp(terminal.LineHeight, 1.0, 2.2);
        ScrollbackLines = Math.Max(500, terminal.ScrollbackLines);
        TerminalFontFamily = terminal.FontFamily ?? string.Empty;
        ConfirmMultilinePaste = terminal.ConfirmMultilinePaste;
        EnableInlineImages = terminal.EnableInlineImages;
        InlineImageMaxMemoryMb = terminal.InlineImageMaxMemoryMb;
        InlineImageMaxSingleMb = terminal.InlineImageMaxSingleMb;
        EnableShellIntegration = terminal.EnableShellIntegration;
    }

    public string FormatSearchCount()
    {
        if (string.IsNullOrEmpty(SearchQuery))
        {
            return string.Empty;
        }

        return SearchTotal == 0
            ? AppLangResources.Get(AppLangResourceKind.TerminalSearchNoMatches)
            : AppLangResources.Format(AppLangResourceKind.TerminalSearchCount, SearchPosition ?? 0, SearchTotal);
    }
}

public enum AwAccountLoginStatus
{
    Running,
    Success,
    Failed,
}

/// <summary>
/// Pure C# state model for <see cref="AwAccountLoginTerminalView"/>.
/// Mirrors <c>Octopus.App.Dialogs.AccountLoginTerminalView</c> URL picking and lifecycle state.
/// </summary>
public sealed partial class AwAccountLoginTerminalState : ObservableObject
{
    [ObservableProperty]
    private AwAccountLoginStatus _status = AwAccountLoginStatus.Running;

    [ObservableProperty]
    private int? _exitCode;

    [ObservableProperty]
    private string? _detectedAuthUrl;

    [ObservableProperty]
    private bool _isRestarting;

    [ObservableProperty]
    private bool _linkCopied;

    [ObservableProperty]
    private float _fontSize = 13f;

    [ObservableProperty]
    private int _scrollbackLines = 1000;

    [ObservableProperty]
    private string _fontFamily = string.Empty;

    public LaunchSpec? LaunchSpec { get; set; }

    public ITerminalConnectionFactory? ConnectionFactory { get; set; }

    public bool HasDetectedAuthUrl => !string.IsNullOrWhiteSpace(DetectedAuthUrl);

    public string StatusText => Status switch
    {
        AwAccountLoginStatus.Success => AppLangResources.Get(AppLangResourceKind.AccountLoginStatusSuccess),
        AwAccountLoginStatus.Failed => AppLangResources.Format(
            AppLangResourceKind.AccountLoginStatusExited,
            (object?)(ExitCode?.ToString() ?? "?")),
        _ => AppLangResources.Get(AppLangResourceKind.AccountLoginStatusRunning),
    };

    public static string? PickAuthUrl(IReadOnlyList<string> urls)
    {
        ArgumentNullException.ThrowIfNull(urls);
        string? httpFallback = null;
        for (var i = urls.Count - 1; i >= 0; i--)
        {
            var url = urls[i];
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                continue;
            }

            if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            {
                continue;
            }

            if (IsLoopbackHost(uri))
            {
                continue;
            }

            if (uri.Scheme == Uri.UriSchemeHttps)
            {
                return url;
            }

            httpFallback ??= url;
        }

        return httpFallback;
    }

    private static bool IsLoopbackHost(Uri uri) =>
        uri.IsLoopback
        || string.Equals(uri.Host, "0.0.0.0", StringComparison.Ordinal)
        || string.Equals(uri.Host, "::", StringComparison.Ordinal);
}

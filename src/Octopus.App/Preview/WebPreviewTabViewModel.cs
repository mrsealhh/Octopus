using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.Core.Projects;
using Octopus.Platform;

namespace Octopus.App.Preview;

/// <summary>Responsive viewport presets for the built-in Web Preview tab.</summary>
public enum PreviewViewportPreset
{
    Desktop,
    Tablet,
    Mobile,
}

/// <summary>
/// ViewModel for a built-in Web Preview tab (<see cref="ProjectItemKind.WebPreview"/>).
/// Enforces <see cref="PreviewUrlPolicy"/> on every navigation and redirect, manages any owned
/// <see cref="LocalHtmlPreviewServer"/> for local HTML files, supports viewport presets,
/// lazy-loads restored tabs on focus, and surfaces friendly fallback cards for unavailable
/// platform backends or connection errors.
/// </summary>
public sealed partial class WebPreviewTabViewModel : ObservableObject, IDisposable
{
    public const double TabletViewportWidth = 768;
    public const double TabletViewportHeight = 1024;
    public const double MobileViewportWidth = 390;
    public const double MobileViewportHeight = 844;

    private readonly Project _project;
    private readonly IWebViewFactory _webViewFactory;
    private readonly IFileOpener? _fileOpener;
    private readonly IProjectService? _projects;
    private LocalHtmlPreviewServer? _localServer;
    private bool _disposed;

    public WebPreviewTabViewModel(
        Project project,
        ProjectItem item,
        IWebViewFactory webViewFactory,
        IFileOpener? fileOpener = null,
        IProjectService? projects = null,
        bool isRestored = false)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(webViewFactory);

        _project = project;
        Item = item;
        _webViewFactory = webViewFactory;
        _fileOpener = fileOpener;
        _projects = projects;
        IsRestored = isRestored;

        IsLocalHtmlFile = !string.IsNullOrWhiteSpace(item.PreviewFilePath);
        LocalFileName = IsLocalHtmlFile ? Path.GetFileName(item.PreviewFilePath!) : null;
        AddressText = IsLocalHtmlFile
            ? item.PreviewFilePath!
            : (item.PreviewUrl ?? string.Empty);
        CurrentUrl = item.PreviewUrl;
        IsDeferredRestore = isRestored && (!string.IsNullOrWhiteSpace(item.PreviewUrl) || IsLocalHtmlFile);
    }

    public ProjectItem Item { get; }
    public IWebViewFactory WebViewFactory => _webViewFactory;
    public bool IsRestored { get; }
    public bool IsLocalHtmlFile { get; }
    public string? LocalFileName { get; }

    /// <summary>True once initial navigation or local HTML server start has been triggered.</summary>
    public bool HasLoaded { get; private set; }

    /// <summary>The live <see cref="LocalHtmlPreviewServer"/> when previewing a local HTML file; null for dev-server URLs.</summary>
    internal LocalHtmlPreviewServer? LocalServer => _localServer;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanOpenExternal), nameof(IsBlankState), nameof(ShowWebViewSurface))]
    public partial string AddressText { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanOpenExternal), nameof(IsBlankState), nameof(ShowWebViewSurface), nameof(EffectiveExternalUrl))]
    public partial string? CurrentUrl { get; private set; }

    [ObservableProperty]
    public partial string? PageTitle { get; private set; }

    [ObservableProperty]
    public partial bool IsLoading { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(GoBackCommand))]
    public partial bool CanGoBack { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(GoForwardCommand))]
    public partial bool CanGoForward { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(IsDesktopViewport),
        nameof(IsTabletViewport),
        nameof(IsMobileViewport),
        nameof(HasFixedViewport),
        nameof(ViewportWidth),
        nameof(ViewportHeight))]
    public partial PreviewViewportPreset ViewportPreset { get; set; } = PreviewViewportPreset.Desktop;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowWebViewSurface))]
    public partial bool HasPolicyError { get; private set; }

    [ObservableProperty]
    public partial string? PolicyErrorMessage { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowWebViewSurface))]
    public partial bool HasLoadError { get; private set; }

    [ObservableProperty]
    public partial string? LoadErrorMessage { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowWebViewSurface))]
    public partial bool IsDeferredRestore { get; private set; }

    public bool IsBackendSupported => _webViewFactory.IsSupported;
    public bool IsBackendUnavailable => !_webViewFactory.IsSupported;
    public string UnavailableReason => _webViewFactory.UnavailableReason ?? UnsupportedWebViewFactory.DefaultReason;

    public bool IsDesktopViewport => ViewportPreset == PreviewViewportPreset.Desktop;
    public bool IsTabletViewport => ViewportPreset == PreviewViewportPreset.Tablet;
    public bool IsMobileViewport => ViewportPreset == PreviewViewportPreset.Mobile;
    public bool HasFixedViewport => ViewportPreset != PreviewViewportPreset.Desktop;
    public double ViewportWidth => ViewportPreset switch
    {
        PreviewViewportPreset.Tablet => TabletViewportWidth,
        PreviewViewportPreset.Mobile => MobileViewportWidth,
        _ => double.NaN,
    };
    public double ViewportHeight => ViewportPreset switch
    {
        PreviewViewportPreset.Tablet => TabletViewportHeight,
        PreviewViewportPreset.Mobile => MobileViewportHeight,
        _ => double.NaN,
    };

    public bool IsBlankState =>
        !IsLocalHtmlFile
        && string.IsNullOrWhiteSpace(CurrentUrl)
        && !HasPolicyError
        && !HasLoadError;

    public bool ShowWebViewSurface =>
        IsBackendSupported
        && !IsBlankState
        && !IsDeferredRestore
        && !HasLoadError;

    public string? EffectiveExternalUrl
    {
        get
        {
            if (_localServer is not null)
            {
                return _localServer.EntryUri.AbsoluteUri;
            }
            if (!string.IsNullOrWhiteSpace(CurrentUrl) && Uri.TryCreate(CurrentUrl, UriKind.Absolute, out var current)
                && current.Scheme is "http" or "https")
            {
                return current.AbsoluteUri;
            }
            var normalized = PreviewUrlPolicy.NormalizeUserInput(AddressText);
            if (Uri.TryCreate(normalized, UriKind.Absolute, out var typed)
                && typed.Scheme is "http" or "https")
            {
                return typed.AbsoluteUri;
            }
            return null;
        }
    }

    public bool CanOpenExternal => EffectiveExternalUrl is not null || (IsLocalHtmlFile && File.Exists(Item.PreviewFilePath));

    /// <summary>Raised when the view should navigate its <see cref="WebViewHost"/> to an allowlisted URI.</summary>
    public event Action<Uri>? NavigateRequested;

    /// <summary>Raised when the view should reload its <see cref="WebViewHost"/>.</summary>
    public event Action? ReloadRequested;

    /// <summary>Raised when the view should navigate back in its <see cref="WebViewHost"/>.</summary>
    public event Action? GoBackRequested;

    /// <summary>Raised when the view should navigate forward in its <see cref="WebViewHost"/>.</summary>
    public event Action? GoForwardRequested;

    /// <summary>
    /// Lazily starts any owned <see cref="LocalHtmlPreviewServer"/> and initiates the first navigation
    /// once the tab is visible/focused. Never called in the constructor so restored tabs do not hit
    /// dead dev-server ports in the background at startup.
    /// </summary>
    public void EnsureLoaded(bool force = false)
    {
        if (_disposed) return;
        if (HasLoaded && !force) return;

        IsDeferredRestore = false;
        HasLoaded = true;

        if (IsLocalHtmlFile && !string.IsNullOrWhiteSpace(Item.PreviewFilePath))
        {
            StartOrNavigateLocalHtml();
            return;
        }

        if (!string.IsNullOrWhiteSpace(Item.PreviewUrl))
        {
            NavigateToInput(Item.PreviewUrl);
        }
    }

    /// <summary>Validates and navigates to the given URL string (or shorthand loopback address).</summary>
    public bool NavigateToInput(string? rawInput)
    {
        if (_disposed) return false;
        IsDeferredRestore = false;
        HasLoaded = true;

        var normalized = PreviewUrlPolicy.NormalizeUserInput(rawInput);
        var decision = PreviewUrlPolicy.Evaluate(normalized);
        switch (decision.Kind)
        {
            case PreviewUrlDecisionKind.Allow when decision.NormalizedUri is { } allowedUri:
                HasPolicyError = false;
                PolicyErrorMessage = null;
                HasLoadError = false;
                LoadErrorMessage = null;
                CurrentUrl = allowedUri.AbsoluteUri;
                AddressText = allowedUri.AbsoluteUri;
                if (!IsLocalHtmlFile)
                {
                    PersistUrl(allowedUri);
                }
                if (IsBackendSupported)
                {
                    IsLoading = true;
                    NavigateRequested?.Invoke(allowedUri);
                }
                return true;

            case PreviewUrlDecisionKind.External when decision.NormalizedUri is { } externalUri:
                HasPolicyError = false;
                PolicyErrorMessage = null;
                _fileOpener?.OpenUrl(externalUri.AbsoluteUri);
                if (!string.IsNullOrWhiteSpace(CurrentUrl))
                {
                    AddressText = CurrentUrl!;
                }
                return false;

            default:
                HasPolicyError = true;
                PolicyErrorMessage = decision.Reason ?? AppLangResources.Get(AppLangResourceKind.WebPreviewPolicyBlockedTitle);
                IsLoading = false;
                return false;
        }
    }

    /// <summary>Enforces <see cref="PreviewUrlPolicy"/> on every navigation/redirect initiated inside the WebView.</summary>
    public void HandleNavigationStarting(WebViewNavigationStartingEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (_disposed)
        {
            e.Cancel = true;
            return;
        }

        var decision = PreviewUrlPolicy.Evaluate(e.Uri);
        switch (decision.Kind)
        {
            case PreviewUrlDecisionKind.Allow:
                if (e.IsMainFrame)
                {
                    HasPolicyError = false;
                    PolicyErrorMessage = null;
                    HasLoadError = false;
                    LoadErrorMessage = null;
                    IsLoading = true;
                }
                break;

            case PreviewUrlDecisionKind.External when decision.NormalizedUri is { } externalUri:
                e.Cancel = true;
                _fileOpener?.OpenUrl(externalUri.AbsoluteUri);
                break;

            default:
                e.Cancel = true;
                if (e.IsMainFrame)
                {
                    HasPolicyError = true;
                    PolicyErrorMessage = decision.Reason ?? AppLangResources.Get(AppLangResourceKind.WebPreviewPolicyBlockedTitle);
                    IsLoading = false;
                }
                break;
        }
    }

    /// <summary>Updates navigation state, address bar, title, or friendly load-error fallback card.</summary>
    public void HandleNavigationCompleted(WebViewNavigationCompletedEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (_disposed) return;

        IsLoading = false;
        CanGoBack = e.CanGoBack;
        CanGoForward = e.CanGoForward;

        if (e.IsSuccess)
        {
            HasLoadError = false;
            LoadErrorMessage = null;
            if (e.Uri is not null && PreviewUrlPolicy.IsAllowed(e.Uri))
            {
                CurrentUrl = e.Uri.AbsoluteUri;
                AddressText = e.Uri.AbsoluteUri;
            }
            if (!string.IsNullOrWhiteSpace(e.Title))
            {
                PageTitle = e.Title;
            }
        }
        else
        {
            HasLoadError = true;
            LoadErrorMessage = string.IsNullOrWhiteSpace(e.ErrorMessage)
                ? AppLangResources.Get(AppLangResourceKind.WebPreviewLoadFailedHint)
                : e.ErrorMessage;
        }
    }

    /// <summary>Handles <c>target="_blank"</c> / <c>window.open</c> requests safely via system browser.</summary>
    public void HandleExternalLinkRequested(WebViewExternalLinkEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (_disposed) return;
        if (e.Uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
            || e.Uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
        {
            _fileOpener?.OpenUrl(e.Uri.AbsoluteUri);
        }
    }

    [RelayCommand]
    private void NavigateAddress() => NavigateToInput(AddressText);

    [RelayCommand]
    private void LoadNow() => EnsureLoaded(force: true);

    [RelayCommand]
    private void Reload()
    {
        if (_disposed) return;
        HasLoadError = false;
        LoadErrorMessage = null;
        HasPolicyError = false;
        PolicyErrorMessage = null;

        if (!HasLoaded)
        {
            EnsureLoaded(force: true);
            return;
        }

        if (IsLocalHtmlFile && _localServer is null)
        {
            StartOrNavigateLocalHtml();
            return;
        }

        if (!IsBackendSupported)
        {
            return;
        }

        if (CurrentUrl is { Length: > 0 } current && Uri.TryCreate(current, UriKind.Absolute, out var uri))
        {
            IsLoading = true;
            NavigateRequested?.Invoke(uri);
        }
        else
        {
            IsLoading = true;
            ReloadRequested?.Invoke();
        }
    }

    [RelayCommand(CanExecute = nameof(CanGoBack))]
    private void GoBack() => GoBackRequested?.Invoke();

    [RelayCommand(CanExecute = nameof(CanGoForward))]
    private void GoForward() => GoForwardRequested?.Invoke();

    [RelayCommand]
    private void OpenExternal()
    {
        if (IsLocalHtmlFile && _localServer is null && !string.IsNullOrWhiteSpace(Item.PreviewFilePath))
        {
            EnsureLocalServerStarted();
        }
        if (EffectiveExternalUrl is { Length: > 0 } url)
        {
            _fileOpener?.OpenUrl(url);
        }
    }

    [RelayCommand]
    private void SetViewportDesktop() => ViewportPreset = PreviewViewportPreset.Desktop;

    [RelayCommand]
    private void SetViewportTablet() => ViewportPreset = PreviewViewportPreset.Tablet;

    [RelayCommand]
    private void SetViewportMobile() => ViewportPreset = PreviewViewportPreset.Mobile;

    private void StartOrNavigateLocalHtml()
    {
        if (!EnsureLocalServerStarted() || _localServer is null)
        {
            return;
        }
        NavigateToInput(_localServer.EntryUri.AbsoluteUri);
    }

    private bool EnsureLocalServerStarted()
    {
        if (_localServer is not null)
        {
            return true;
        }
        var htmlPath = Item.PreviewFilePath;
        if (string.IsNullOrWhiteSpace(htmlPath) || !File.Exists(htmlPath))
        {
            HasLoadError = true;
            LoadErrorMessage = $"HTML file not found: {htmlPath}";
            return false;
        }

        try
        {
            var root = ResolvePreviewRoot(htmlPath);
            _localServer = new LocalHtmlPreviewServer(root, htmlPath, enableAutoReload: true);
            _localServer.FilesChanged += OnLocalFilesChanged;
            OnPropertyChanged(nameof(EffectiveExternalUrl));
            OnPropertyChanged(nameof(CanOpenExternal));
            return true;
        }
        catch (Exception ex)
        {
            HasLoadError = true;
            LoadErrorMessage = ex.Message;
            return false;
        }
    }

    private string ResolvePreviewRoot(string htmlPath)
    {
        var fullHtml = Path.GetFullPath(htmlPath);
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

        if (!string.IsNullOrWhiteSpace(Item.WorkspaceId)
            && _project.Workspaces.FirstOrDefault(w => w.Id == Item.WorkspaceId) is { Path.Length: > 0 } ws
            && Directory.Exists(ws.Path)
            && IsInsideDirectory(fullHtml, ws.Path, comparison))
        {
            return Path.GetFullPath(ws.Path);
        }

        if (!string.IsNullOrWhiteSpace(_project.Path)
            && Directory.Exists(_project.Path)
            && IsInsideDirectory(fullHtml, _project.Path, comparison))
        {
            return Path.GetFullPath(_project.Path);
        }

        return Path.GetDirectoryName(fullHtml) ?? _project.Path;
    }

    private static bool IsInsideDirectory(string filePath, string directoryPath, StringComparison comparison)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryPath));
        return filePath.Length > root.Length
            && filePath.StartsWith(root, comparison)
            && (filePath[root.Length] == Path.DirectorySeparatorChar || filePath[root.Length] == Path.AltDirectorySeparatorChar);
    }

    private void OnLocalFilesChanged(object? sender, EventArgs e)
    {
        if (_disposed || !IsBackendSupported) return;
        ReloadRequested?.Invoke();
    }

    private void PersistUrl(Uri uri)
    {
        var absolute = uri.AbsoluteUri;
        if (string.Equals(Item.PreviewUrl, absolute, StringComparison.Ordinal))
        {
            return;
        }
        Item.PreviewUrl = absolute;
        if (string.IsNullOrWhiteSpace(Item.CustomTitle))
        {
            var title = PreviewUrlPolicy.FormatTabTitle(uri);
            if (!string.Equals(Item.Title, title, StringComparison.Ordinal))
            {
                _projects?.SetItemTitle(Item.Id, title);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_localServer is { } server)
        {
            _localServer = null;
            server.FilesChanged -= OnLocalFilesChanged;
            server.Dispose();
        }
    }
}

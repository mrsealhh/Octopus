using AwAUI.Platform;
using Octopus.App.Common.Abstractions;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Platform;
using Octopus.FileSystem;

namespace Octopus.App.Dialogs;

public enum AwDialogKind
{
    Confirm,
    NameInput,
    NewProject,
    CreateWorkspace,
    SshHost,
    Appearance,
    FanOutDispatch,
    WorktreeConvergence,
    CreatePullRequest,
    RelocateProject,
    ProjectSandbox,
    TunnelForm,
    InspectWorkspaces,
    Choice,
    FileConflict,
    AccessPassword,
    SandboxLogs,
    LongText,
    FolderBrowser,
    CloseWindowAction,
}

public sealed record AwConfirmDialogRequest(
    string Title,
    string Message,
    string ConfirmLabel,
    string? CancelLabel = null,
    bool IsDanger = false);

public sealed record AwNameInputDialogRequest(
    string Title,
    string Placeholder,
    string InitialValue = "",
    string? ConfirmLabel = null,
    Func<string, string?>? Validate = null);

public sealed record AwNewProjectLocationOption(
    string Value,
    string Label,
    bool IsRemote = false);

public sealed record AwNewProjectSandboxProfileOption(
    string Id,
    string Name,
    string? ProviderLabel = null,
    bool SupportsPerWorktree = true);

public sealed record AwNewProjectDialogRequest(
    string InitialPath = "",
    IReadOnlyList<AwNewProjectLocationOption>? Locations = null,
    string? InitialLocation = null,
    IReadOnlyList<AwNewProjectSandboxProfileOption>? SandboxProfiles = null,
    string? InitialSandboxProfileId = null,
    bool InitialEnableSandbox = false,
    Func<string, IFolderBrowser?>? BrowserFactory = null);

public sealed record AwNewProjectDialogResult(
    string Path,
    string Name,
    string Location = "local",
    bool EnableSandbox = false,
    string? SandboxProfileId = null,
    string? SandboxWorktreeMode = null);

public sealed record AwCreateWorkspaceDialogResult(
    string BranchName,
    string BaseBranch,
    bool UseExistingBranch = false,
    string? CustomBaseDirectory = null);

public sealed record AwSshHostDialogResult(
    string Alias,
    string HostName,
    string User = "",
    int Port = 22,
    string? IdentityFile = null,
    string? ProxyJump = null,
    string? TestCommand = null);

public sealed record AwAppearanceDialogRequest(
    string EntityName,
    string Subtitle,
    string? InitialColor,
    string? InitialIcon,
    string? InitialImagePath,
    bool IsDevice = false);

public sealed record AwAppearanceDialogResult(
    string? Color,
    string? Icon,
    string? ImagePath);

public sealed record AwFanOutAgentOption(
    string AgentId,
    string DisplayName,
    string? ModelPreview = null,
    string? BranchPreview = null,
    bool Preselected = false);

public sealed record AwFanOutDispatchRequest(
    IReadOnlyList<AwFanOutAgentOption> Agents,
    string InitialPrompt = "",
    bool DefaultCreateWorktrees = true,
    string? ProjectName = null);

public sealed record AwFanOutDispatchResult(
    string Prompt,
    IReadOnlyList<string> AgentIds,
    bool CreateWorktrees);

public sealed record AwWorktreeBranchItem(
    string WorkspaceId,
    string BranchName,
    int AheadCount = 0,
    int BehindCount = 0,
    int DirtyFileCount = 0,
    string? AgentName = null,
    string? Summary = null);

public sealed record AwWorktreeConvergenceRequest(
    IReadOnlyList<AwWorktreeBranchItem> Worktrees,
    IReadOnlyList<string>? TargetBranches = null,
    string DefaultTargetBranch = "main",
    string DefaultStrategy = "Merge",
    bool DefaultDeleteAfterMerge = true,
    string? ProjectName = null);

public sealed record AwWorktreeConvergenceResult(
    string WorkspaceId,
    string TargetBranch,
    string Strategy,
    bool DeleteAfterMerge);

public sealed record AwCreatePullRequestRequest(
    string HeadBranch,
    string BaseBranch = "main",
    IReadOnlyList<string>? BaseBranches = null,
    string InitialTitle = "",
    string InitialBody = "",
    bool InitialIsDraft = false);

public sealed record AwCreatePullRequestResult(
    string Title,
    string Body,
    string BaseBranch,
    string HeadBranch,
    bool IsDraft);

public sealed record AwRelocateProjectRequest(
    string ProjectId,
    string ProjectName,
    string CurrentFolderPath,
    string? InitialNewFolderPath = null,
    IReadOnlyDictionary<string, string>? ExistingProjectFolders = null);

public sealed record AwRelocateProjectResult(
    string ProjectId,
    string NewFolderPath);

public sealed record AwProjectSandboxRequest(
    string ProjectId,
    string ProjectName,
    bool Enabled = false,
    string Backend = "Docker",
    string Image = "",
    string NetworkPolicy = "Allow",
    bool ReadOnlyMount = false);

public sealed record AwProjectSandboxResult(
    string ProjectId,
    bool Enabled,
    string Backend,
    string Image,
    string NetworkPolicy,
    bool ReadOnlyMount);

public sealed record AwTunnelFormRequest(
    bool IsEdit = false,
    string? HostAlias = null,
    string InitialName = "",
    int? InitialLocalPort = null,
    string InitialRemoteHost = "127.0.0.1",
    int? InitialRemotePort = null,
    bool InitialAutoStart = false);

public sealed record AwTunnelFormResult(
    string Name,
    int LocalPort,
    string RemoteHost,
    int RemotePort,
    bool AutoStart);

public enum AwWorkspaceInspectStatus
{
    Clean,
    Dirty,
    Orphaned,
    Missing,
}

public sealed record AwInspectWorkspaceItem(
    string WorkspaceId,
    string ProjectName,
    string BranchName,
    string FolderPath,
    AwWorkspaceInspectStatus Status = AwWorkspaceInspectStatus.Clean,
    string? DiskUsageHint = null,
    string? AgeHint = null,
    bool IsPinned = false,
    bool CanOpenFolder = true,
    bool CanRemove = true);

public sealed record AwInspectWorkspacesRequest(
    IReadOnlyList<AwInspectWorkspaceItem> Workspaces,
    bool IsLoading = false,
    Action<AwInspectWorkspaceItem>? OnOpenFolder = null,
    Func<AwInspectWorkspaceItem, Task<bool>>? OnRemoveWorkspaceAsync = null,
    Action<AwInspectWorkspaceItem>? OnRemoveWorkspace = null,
    Func<CancellationToken, Task<IReadOnlyList<AwInspectWorkspaceItem>>>? OnRefreshAsync = null);

public sealed record AwChoiceOption(
    string Id,
    string Label,
    string? Description = null,
    bool IsPrimary = false,
    bool IsDanger = false);

public sealed record AwChoiceDialogRequest(
    string Title,
    string Message,
    IReadOnlyList<AwChoiceOption> Choices,
    string? CancelLabel = null);

public enum AwFileConflictAction
{
    Cancel,
    Overwrite,
    Skip,
    KeepBoth,
}

public sealed record AwFileConflictDialogRequest(
    string FileName,
    bool AllowApplyToAll = true,
    string? TargetFolderDisplay = null);

public sealed record AwFileConflictDecision(
    AwFileConflictAction Action,
    bool ApplyToAll = false);

public sealed record AwAccessPasswordDialogRequest(
    string HostName,
    string? ErrorText = null);

public sealed record AwSandboxLogsDialogRequest(
    string Title,
    Func<Task<string>> LoadLogsAsync,
    string? Description = null);

public sealed record AwLongTextDialogRequest(
    string Title,
    string Text,
    string? ActionLabel = null);

public sealed record AwFolderBrowserEntry(
    string Name,
    string Path,
    bool IsHidden = false,
    bool IsExistingProject = false,
    bool IsDrive = false);

public sealed record AwFolderBrowserPage(
    string CurrentPath,
    string? ParentPath,
    string Separator,
    string HomePath,
    IReadOnlyList<AwFolderBrowserEntry> Entries,
    IReadOnlyList<AwFolderBrowserEntry>? Roots = null);

public sealed record AwFolderBrowserRequest(
    string? Title = null,
    string? InitialPath = null,
    string? HostDisplayName = null,
    IFolderBrowser? Browser = null,
    Func<string?, bool, CancellationToken, Task<AwFolderBrowserPage>>? ListDirectoryAsync = null,
    Func<string, string, CancellationToken, Task<string>>? CreateFolderAsync = null,
    bool CanCreateFolder = true);

public enum AwCloseWindowDecision
{
    Cancel,
    MinimizeToTray,
    Quit,
}

public sealed record AwCloseWindowActionResult(
    AwCloseWindowDecision Decision,
    bool RememberChoice = false);

/// <summary>Adapts <see cref="AwStoragePicker"/> to the UI-agnostic <see cref="IAppStoragePicker"/> contract.</summary>
public sealed class AwStoragePickerAdapter : IAppStoragePicker
{
    private readonly AwStoragePicker _picker;

    public AwStoragePickerAdapter(AwStoragePicker picker)
    {
        _picker = picker ?? throw new ArgumentNullException(nameof(picker));
    }

    public async Task<string?> OpenFileAsync(AppOpenFileOptions? options = null, CancellationToken cancellationToken = default)
    {
        var file = await _picker.OpenFileAsync(ToFilePickerOptions(options?.Title), cancellationToken).ConfigureAwait(false);
        return file?.Path;
    }

    public async Task<IReadOnlyList<string>> OpenFilesAsync(AppOpenFileOptions? options = null, CancellationToken cancellationToken = default)
    {
        var files = await _picker.OpenFilesAsync(ToFilePickerOptions(options?.Title), cancellationToken).ConfigureAwait(false);
        if (files.Count == 0)
        {
            return [];
        }

        var paths = new List<string>(files.Count);
        foreach (var file in files)
        {
            if (!string.IsNullOrWhiteSpace(file.Path))
            {
                paths.Add(file.Path);
            }
        }

        return paths;
    }

    public async Task<string?> SaveFileAsync(AppSaveFileOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var file = await _picker.SaveFileAsync(ToFilePickerOptions(options.Title), cancellationToken).ConfigureAwait(false);
        return file?.Path;
    }

    public async Task<string?> PickFolderAsync(AppFolderPickerOptions? options = null, CancellationToken cancellationToken = default)
    {
        var folder = await _picker.OpenFolderAsync(ToFilePickerOptions(options?.Title), cancellationToken).ConfigureAwait(false);
        if (folder is null)
        {
            return null;
        }

        return !string.IsNullOrWhiteSpace(folder.Path) ? folder.Path : folder.Name;
    }

    public async Task<IReadOnlyList<string>> PickFoldersAsync(AppFolderPickerOptions? options = null, CancellationToken cancellationToken = default)
    {
        var picked = await PickFolderAsync(options, cancellationToken).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(picked) ? [] : [picked];
    }

    private static FilePickerOptions ToFilePickerOptions(string? title) =>
        new()
        {
            Title = title ?? AppLangResources.Get(AppLangResourceKind.ChooseProjectFolder),
        };
}

/// <summary>Async modal dialog service contract for AwAUI workbench views and tests.</summary>
public interface IAwDialogService
{
    Task<bool> ConfirmAsync(string title, string message, string confirmLabel, bool isDanger = false, CancellationToken ct = default);

    Task<string?> PromptNameAsync(AwNameInputDialogRequest request, CancellationToken ct = default);

    Task<AwNewProjectDialogResult?> ShowNewProjectAsync(string? initialPath = null, CancellationToken ct = default);

    Task<AwNewProjectDialogResult?> ShowNewProjectAsync(AwNewProjectDialogRequest request, CancellationToken ct = default) =>
        ShowNewProjectAsync(request?.InitialPath, ct);

    Task<AwCreateWorkspaceDialogResult?> ShowCreateWorkspaceAsync(string projectRootPath, IReadOnlyList<string>? baseBranches = null, CancellationToken ct = default);

    Task<AwSshHostDialogResult?> ShowSshHostFormAsync(AwSshHostDialogResult? initial = null, CancellationToken ct = default);

    Task<AwAppearanceDialogResult?> ShowAppearanceAsync(AwAppearanceDialogRequest request, CancellationToken ct = default) =>
        Task.FromResult<AwAppearanceDialogResult?>(null);

    Task<AwFanOutDispatchResult?> ShowFanOutDispatchAsync(AwFanOutDispatchRequest request, CancellationToken ct = default) =>
        Task.FromResult<AwFanOutDispatchResult?>(null);

    Task<AwWorktreeConvergenceResult?> ShowWorktreeConvergenceAsync(AwWorktreeConvergenceRequest request, CancellationToken ct = default) =>
        Task.FromResult<AwWorktreeConvergenceResult?>(null);

    Task<AwCreatePullRequestResult?> ShowCreatePullRequestAsync(AwCreatePullRequestRequest request, CancellationToken ct = default) =>
        Task.FromResult<AwCreatePullRequestResult?>(null);

    Task<AwRelocateProjectResult?> ShowRelocateProjectAsync(AwRelocateProjectRequest request, CancellationToken ct = default) =>
        Task.FromResult<AwRelocateProjectResult?>(null);

    Task<AwProjectSandboxResult?> ShowProjectSandboxAsync(AwProjectSandboxRequest request, CancellationToken ct = default) =>
        Task.FromResult<AwProjectSandboxResult?>(null);

    Task<AwTunnelFormResult?> ShowTunnelFormAsync(AwTunnelFormRequest request, CancellationToken ct = default) =>
        Task.FromResult<AwTunnelFormResult?>(null);

    Task ShowInspectWorkspacesAsync(AwInspectWorkspacesRequest request, CancellationToken ct = default) =>
        Task.CompletedTask;

    Task<string?> AskChoiceAsync(
        string title,
        string message,
        IReadOnlyList<AwChoiceOption> choices,
        CancellationToken ct = default) =>
        Task.FromResult<string?>(null);

    Task<AwFileConflictDecision> AskFileConflictAsync(
        string fileName,
        bool allowApplyToAll = true,
        string? targetFolderDisplay = null,
        CancellationToken ct = default) =>
        Task.FromResult(new AwFileConflictDecision(AwFileConflictAction.Cancel, false));

    Task<string?> AskAccessPasswordAsync(
        string hostName,
        string? errorText = null,
        CancellationToken ct = default) =>
        Task.FromResult<string?>(null);

    Task ShowSandboxLogsAsync(
        string title,
        Func<Task<string>> loadLogsAsync,
        CancellationToken ct = default) =>
        Task.CompletedTask;

    Task<bool> ShowLongTextAsync(
        string title,
        string text,
        string? actionLabel = null,
        CancellationToken ct = default) =>
        Task.FromResult(false);

    Task<string?> ShowFolderBrowserAsync(
        AwFolderBrowserRequest request,
        CancellationToken ct = default) =>
        Task.FromResult<string?>(null);

    Task<AwCloseWindowActionResult> AskCloseWindowActionAsync(CancellationToken ct = default) =>
        Task.FromResult(new AwCloseWindowActionResult(AwCloseWindowDecision.Cancel, false));
}

/// <summary>
/// Active modal dialog session coordinator backing <see cref="AwModalDialogHost"/>.
/// Supports both interactive UI submission and deterministic headless test resolution.
/// </summary>
public sealed class AwDialogCoordinator : IAwDialogService
{
    private ActiveDialog? _active;

    public bool IsOpen => _active is not null;

    public AwDialogKind? ActiveKind => _active?.Kind;

    public object? ActivePayload => _active?.Payload;

    /// <summary>Optional native folder picker callback invoked by dialogs such as <see cref="AwNewProjectDialogView"/>.</summary>
    public Func<CancellationToken, Task<string?>>? OnPickFolder { get; set; }

    /// <summary>Optional <see cref="IAppStoragePicker"/> used when <see cref="OnPickFolder"/> is not explicitly set.</summary>
    public IAppStoragePicker? StoragePicker { get; set; }

    public event EventHandler? Changed;

    public Task<bool> ConfirmAsync(string title, string message, string confirmLabel, bool isDanger = false, CancellationToken ct = default)
    {
        var req = new AwConfirmDialogRequest(title, message, confirmLabel, IsDanger: isDanger);
        return EnqueueAsync<bool>(AwDialogKind.Confirm, req, fallbackOnCancel: false, ct);
    }

    public Task<string?> PromptNameAsync(AwNameInputDialogRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return EnqueueAsync<string?>(AwDialogKind.NameInput, request, fallbackOnCancel: null, ct);
    }

    public Task<AwNewProjectDialogResult?> ShowNewProjectAsync(string? initialPath = null, CancellationToken ct = default) =>
        EnqueueAsync<AwNewProjectDialogResult?>(AwDialogKind.NewProject, initialPath ?? string.Empty, fallbackOnCancel: null, ct);

    public Task<AwNewProjectDialogResult?> ShowNewProjectAsync(AwNewProjectDialogRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return EnqueueAsync<AwNewProjectDialogResult?>(AwDialogKind.NewProject, request, fallbackOnCancel: null, ct);
    }

    public Task<AwCreateWorkspaceDialogResult?> ShowCreateWorkspaceAsync(
        string projectRootPath,
        IReadOnlyList<string>? baseBranches = null,
        CancellationToken ct = default)
    {
        var payload = new CreateWorkspacePayload(projectRootPath, baseBranches is { Count: > 0 } ? baseBranches : ["main"]);
        return EnqueueAsync<AwCreateWorkspaceDialogResult?>(AwDialogKind.CreateWorkspace, payload, fallbackOnCancel: null, ct);
    }

    public Task<AwSshHostDialogResult?> ShowSshHostFormAsync(AwSshHostDialogResult? initial = null, CancellationToken ct = default) =>
        EnqueueAsync<AwSshHostDialogResult?>(AwDialogKind.SshHost, initial ?? new AwSshHostDialogResult(string.Empty, string.Empty), fallbackOnCancel: null, ct);

    public Task<AwAppearanceDialogResult?> ShowAppearanceAsync(AwAppearanceDialogRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return EnqueueAsync<AwAppearanceDialogResult?>(AwDialogKind.Appearance, request, fallbackOnCancel: null, ct);
    }

    public Task<AwFanOutDispatchResult?> ShowFanOutDispatchAsync(AwFanOutDispatchRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return EnqueueAsync<AwFanOutDispatchResult?>(AwDialogKind.FanOutDispatch, request, fallbackOnCancel: null, ct);
    }

    public Task<AwWorktreeConvergenceResult?> ShowWorktreeConvergenceAsync(AwWorktreeConvergenceRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return EnqueueAsync<AwWorktreeConvergenceResult?>(AwDialogKind.WorktreeConvergence, request, fallbackOnCancel: null, ct);
    }

    public Task<AwCreatePullRequestResult?> ShowCreatePullRequestAsync(AwCreatePullRequestRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return EnqueueAsync<AwCreatePullRequestResult?>(AwDialogKind.CreatePullRequest, request, fallbackOnCancel: null, ct);
    }

    public Task<AwRelocateProjectResult?> ShowRelocateProjectAsync(AwRelocateProjectRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return EnqueueAsync<AwRelocateProjectResult?>(AwDialogKind.RelocateProject, request, fallbackOnCancel: null, ct);
    }

    public Task<AwProjectSandboxResult?> ShowProjectSandboxAsync(AwProjectSandboxRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return EnqueueAsync<AwProjectSandboxResult?>(AwDialogKind.ProjectSandbox, request, fallbackOnCancel: null, ct);
    }

    public Task<AwTunnelFormResult?> ShowTunnelFormAsync(AwTunnelFormRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return EnqueueAsync<AwTunnelFormResult?>(AwDialogKind.TunnelForm, request, fallbackOnCancel: null, ct);
    }

    public Task ShowInspectWorkspacesAsync(AwInspectWorkspacesRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return EnqueueAsync<bool>(AwDialogKind.InspectWorkspaces, request, fallbackOnCancel: false, ct);
    }

    public Task<string?> AskChoiceAsync(
        string title,
        string message,
        IReadOnlyList<AwChoiceOption> choices,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(choices);
        var req = new AwChoiceDialogRequest(title, message, choices);
        return EnqueueAsync<string?>(AwDialogKind.Choice, req, fallbackOnCancel: null, ct);
    }

    public Task<AwFileConflictDecision> AskFileConflictAsync(
        string fileName,
        bool allowApplyToAll = true,
        string? targetFolderDisplay = null,
        CancellationToken ct = default)
    {
        var req = new AwFileConflictDialogRequest(fileName, allowApplyToAll, targetFolderDisplay);
        return EnqueueAsync(
            AwDialogKind.FileConflict,
            req,
            fallbackOnCancel: new AwFileConflictDecision(AwFileConflictAction.Cancel, false),
            ct);
    }

    public Task<string?> AskAccessPasswordAsync(
        string hostName,
        string? errorText = null,
        CancellationToken ct = default)
    {
        var req = new AwAccessPasswordDialogRequest(hostName, errorText);
        return EnqueueAsync<string?>(AwDialogKind.AccessPassword, req, fallbackOnCancel: null, ct);
    }

    public Task ShowSandboxLogsAsync(
        string title,
        Func<Task<string>> loadLogsAsync,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(loadLogsAsync);
        var req = new AwSandboxLogsDialogRequest(title, loadLogsAsync);
        return EnqueueAsync<bool>(AwDialogKind.SandboxLogs, req, fallbackOnCancel: false, ct);
    }

    public Task<bool> ShowLongTextAsync(
        string title,
        string text,
        string? actionLabel = null,
        CancellationToken ct = default)
    {
        var req = new AwLongTextDialogRequest(title, text ?? string.Empty, actionLabel);
        return EnqueueAsync(AwDialogKind.LongText, req, fallbackOnCancel: false, ct);
    }

    public Task<string?> ShowFolderBrowserAsync(
        AwFolderBrowserRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return EnqueueAsync<string?>(AwDialogKind.FolderBrowser, request, fallbackOnCancel: null, ct);
    }

    public Task<AwCloseWindowActionResult> AskCloseWindowActionAsync(CancellationToken ct = default) =>
        EnqueueAsync(
            AwDialogKind.CloseWindowAction,
            payload: true,
            fallbackOnCancel: new AwCloseWindowActionResult(AwCloseWindowDecision.Cancel, false),
            ct);

    /// <summary>
    /// Picks a folder using <see cref="OnPickFolder"/>, <see cref="StoragePicker"/>, or the initialized
    /// <see cref="AwAppHost"/> platform storage picker as a seamless out-of-the-box fallback.
    /// </summary>
    public Task<string?> PickFolderAsync(string? title = null, string? startDirectory = null, CancellationToken ct = default) =>
        ResolveFolderPickerAsync(OnPickFolder, StoragePicker, title, startDirectory, ct);

    public void Complete(object? result)
    {
        var current = _active;
        if (current is null)
        {
            return;
        }

        _active = null;
        Changed?.Invoke(this, EventArgs.Empty);
        current.Complete(result);
    }

    public void Cancel()
    {
        var current = _active;
        if (current is null)
        {
            return;
        }

        _active = null;
        Changed?.Invoke(this, EventArgs.Empty);
        current.Cancel();
    }

    internal static Task<string?> ResolveFolderPickerAsync(
        Func<CancellationToken, Task<string?>>? explicitCallback,
        IAppStoragePicker? explicitStoragePicker,
        string? title = null,
        string? startDirectory = null,
        CancellationToken ct = default)
    {
        if (explicitCallback is not null)
        {
            return explicitCallback(ct);
        }

        var options = new AppFolderPickerOptions(
            Title: title ?? AppLangResources.Get(AppLangResourceKind.ChooseProjectFolder),
            StartDirectory: string.IsNullOrWhiteSpace(startDirectory) ? null : startDirectory);

        if (explicitStoragePicker is not null)
        {
            return explicitStoragePicker.PickFolderAsync(options, ct);
        }

        if (AwAppHost.IsInitialized)
        {
            if (AwAppHost.TryGetExisting<IAppStoragePicker>() is { } registeredPicker)
            {
                return registeredPicker.PickFolderAsync(options, ct);
            }

            if (AwAppHost.TryGetExisting<AwPlatformServices>() is { StoragePicker.IsSupported: true } platform)
            {
                return new AwStoragePickerAdapter(platform.StoragePicker).PickFolderAsync(options, ct);
            }
        }

        return Task.FromResult<string?>(null);
    }

    private Task<T> EnqueueAsync<T>(AwDialogKind kind, object payload, T fallbackOnCancel, CancellationToken ct)
    {
        Cancel();
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = new ActiveDialog(
            kind,
            payload,
            result => tcs.TrySetResult(result is T typed ? typed : fallbackOnCancel),
            () => tcs.TrySetResult(fallbackOnCancel));
        _active = active;

        if (ct.CanBeCanceled)
        {
            ct.Register(() =>
            {
                if (ReferenceEquals(_active, active))
                {
                    Cancel();
                }
                else
                {
                    tcs.TrySetResult(fallbackOnCancel);
                }
            });
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return tcs.Task;
    }

    internal sealed record CreateWorkspacePayload(string ProjectRootPath, IReadOnlyList<string> BaseBranches);

    private sealed class ActiveDialog(AwDialogKind kind, object payload, Action<object?> complete, Action cancel)
    {
        public AwDialogKind Kind { get; } = kind;

        public object Payload { get; } = payload;

        public void Complete(object? result) => complete(result);

        public void Cancel() => cancel();
    }
}

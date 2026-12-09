using System.Collections.ObjectModel;
using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.Core.Projects;
using Octopus.Storage;

namespace Octopus.App.Debug;

/// <summary>One row in the Call Stack section of the Debug panel.</summary>
public sealed partial class DebugFrameItemViewModel(DapStackFrame frame, bool isSelected) : ObservableObject
{
    public DapStackFrame Frame { get; } = frame;
    public int Id => Frame.Id;
    public string Name => Frame.Name;
    public string Location => Frame.DisplayLocation;
    public string? SourcePath => Frame.Source?.Path;
    public int Line => Frame.Line;

    [ObservableProperty] public partial bool IsSelected { get; set; } = isSelected;
}

/// <summary>One row in the Variables / Locals tree list with lazy <c>variablesReference</c> child expansion.</summary>
public sealed partial class DebugVariableItemViewModel(DapVariable variable, int depth) : ObservableObject
{
    public DapVariable Variable { get; } = variable;
    public string Name => Variable.Name;
    public string Value => Variable.Value;
    public string? Type => Variable.Type;
    public int VariablesReference => Variable.VariablesReference;
    public int Depth { get; } = depth;
    public bool CanExpand => Variable.VariablesReference > 0;
    public bool HasType => !string.IsNullOrWhiteSpace(Type);
    public Thickness IndentMargin => new(Depth * 14, 0, 0, 0);

    [ObservableProperty] public partial bool IsExpanded { get; set; }
    [ObservableProperty] public partial bool IsLoading { get; set; }
    public bool ChildrenLoaded { get; set; }
    public List<DebugVariableItemViewModel> Children { get; } = [];
}

/// <summary>One line in the Debug Console (adapter output or REPL evaluation).</summary>
public sealed record DebugConsoleEntry(string Category, string Text)
{
    public bool IsError => string.Equals(Category, "stderr", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Category, "error", StringComparison.OrdinalIgnoreCase);

    public bool IsInput => string.Equals(Category, "input", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Selectable run configuration option in the Debug launch bar.</summary>
public sealed record DebugRunConfigChoice(string Id, string Label, ProjectRunConfiguration? Config);

/// <summary>
/// View model for <c>ExplorerTab.Debug</c>: launch bar, adapter-missing hint, stepping toolbar,
/// and three compact collapsible sections (Call Stack, Variables/Locals, Debug Console).
/// </summary>
public sealed partial class DebugPanelViewModel : ObservableObject, IDisposable
{
    private const int MaxConsoleEntries = 500;

    private readonly IDebugSessionManager _sessions;
    private readonly IBreakpointStore _breakpoints;
    private readonly IProjectService? _projects;
    private readonly ISettingsStore? _settings;
    private readonly UiContext _ui = new();
    private readonly Dictionary<string, (string Program, string Args, string Cwd, bool Build)> _launchStateByProject =
        new(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _detectCts;
    private bool _hasScannedAdapter;
    private bool _isPanelActive;
    private bool _disposed;

    public DebugPanelViewModel(
        IDebugSessionManager sessions,
        IBreakpointStore breakpoints,
        IProjectService? projects = null,
        ISettingsStore? settings = null)
    {
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        _breakpoints = breakpoints ?? throw new ArgumentNullException(nameof(breakpoints));
        _projects = projects;
        _settings = settings;

        _sessions.StateChanged += OnSessionStateChanged;
        _sessions.OutputReceived += OnSessionOutputReceived;
        _projects?.Changed += OnProjectsChanged;
        _settings?.Changed += OnSettingsChanged;
    }

    public bool IsPanelActive
    {
        get => _isPanelActive;
        set
        {
            if (_isPanelActive == value) return;
            _isPanelActive = value;
            if (value && !_hasScannedAdapter)
            {
                _ = RefreshAdapterStatusAsync();
            }
        }
    }

    public ObservableCollection<DebugFrameItemViewModel> CallStack { get; } = [];
    public ObservableCollection<DebugVariableItemViewModel> Variables { get; } = [];
    public ObservableCollection<DebugConsoleEntry> ConsoleEntries { get; } = [];
    public ObservableCollection<DebugRunConfigChoice> RunConfigurations { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProject))]
    public partial string? ProjectRoot { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStart))]
    public partial string ProgramPath { get; set; } = "";

    [ObservableProperty] public partial string ArgumentsText { get; set; } = "";
    [ObservableProperty] public partial string WorkingDirectory { get; set; } = "";
    [ObservableProperty] public partial bool BuildBeforeLaunch { get; set; }
    [ObservableProperty] public partial bool StopAtEntry { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRunConfigurations))]
    public partial DebugRunConfigChoice? SelectedRunConfig { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(IsActive),
        nameof(IsPaused),
        nameof(IsRunning),
        nameof(IsStarting),
        nameof(CanStart),
        nameof(CanStop),
        nameof(CanContinue),
        nameof(CanStep),
        nameof(CanPause),
        nameof(CanEvaluate),
        nameof(StatusText),
        nameof(HasError))]
    public partial DebugSessionStatus Status { get; private set; } = DebugSessionStatus.Idle;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? ErrorMessage { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStart))]
    public partial bool IsAdapterMissing { get; private set; }

    [ObservableProperty] public partial string AdapterMissingMessage { get; private set; } = "";
    [ObservableProperty] public partial string? AdapterPath { get; private set; }
    [ObservableProperty] public partial bool IsScanningAdapter { get; private set; }

    [ObservableProperty] public partial bool IsCallStackExpanded { get; set; } = true;
    [ObservableProperty] public partial bool IsVariablesExpanded { get; set; } = true;
    [ObservableProperty] public partial bool IsConsoleExpanded { get; set; } = true;
    [ObservableProperty] public partial string ConsoleInput { get; set; } = "";

    public bool HasProject => !string.IsNullOrWhiteSpace(ProjectRoot);
    public bool HasRunConfigurations => RunConfigurations.Count > 1;
    public bool IsActive => Status is DebugSessionStatus.Starting or DebugSessionStatus.Running or DebugSessionStatus.Paused;
    public bool IsPaused => Status == DebugSessionStatus.Paused;
    public bool IsRunning => Status == DebugSessionStatus.Running;
    public bool IsStarting => Status == DebugSessionStatus.Starting;
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);
    public bool HasCallStack => CallStack.Count > 0;
    public bool HasVariables => Variables.Count > 0;
    public bool HasConsoleEntries => ConsoleEntries.Count > 0;

    public bool CanStart => HasProject && !IsActive && !IsAdapterMissing && !string.IsNullOrWhiteSpace(ProgramPath);
    public bool CanStop => HasProject && IsActive;
    public bool CanContinue => HasProject && IsPaused;
    public bool CanStep => HasProject && IsPaused;
    public bool CanPause => HasProject && IsRunning;
    public bool CanEvaluate => HasProject && IsActive;

    public string StatusText => Status switch
    {
        DebugSessionStatus.Starting => AppLangResources.Get(AppLangResourceKind.DebugStatusStarting),
        DebugSessionStatus.Running => AppLangResources.Get(AppLangResourceKind.DebugStatusRunning),
        DebugSessionStatus.Paused => AppLangResources.Get(AppLangResourceKind.DebugStatusPaused),
        DebugSessionStatus.Terminated => AppLangResources.Get(AppLangResourceKind.DebugStatusTerminated),
        DebugSessionStatus.Error => AppLangResources.Get(AppLangResourceKind.DebugStatusError),
        _ => AppLangResources.Get(AppLangResourceKind.DebugStatusIdle),
    };

    partial void OnSelectedRunConfigChanged(DebugRunConfigChoice? value)
    {
        if (value?.Config is not { } cfg) return;
        if (!string.IsNullOrWhiteSpace(cfg.WorkingDirectory))
        {
            WorkingDirectory = cfg.WorkingDirectory;
        }
        var tokens = DebugSessionManager.SplitCommandLine(cfg.Command);
        if (tokens.Count > 0)
        {
            // Recognize `dotnet <path/to/app.dll> [args...]` to pre-fill target DLL and arguments.
            if (string.Equals(tokens[0], "dotnet", StringComparison.OrdinalIgnoreCase)
                && tokens.Count >= 2
                && tokens[1].EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                ProgramPath = tokens[1];
                ArgumentsText = tokens.Count > 2 ? string.Join(' ', tokens.Skip(2)) : "";
            }
            else if (tokens[0].EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                || tokens[0].EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                ProgramPath = tokens[0];
                ArgumentsText = tokens.Count > 1 ? string.Join(' ', tokens.Skip(1)) : "";
            }
        }
    }

    public void SetProject(string? projectRoot)
    {
        var normalized = string.IsNullOrWhiteSpace(projectRoot) ? null : BreakpointStore.NormalizePath(projectRoot);
        if (string.Equals(ProjectRoot, normalized, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(ProjectRoot))
        {
            _launchStateByProject[ProjectRoot] = (ProgramPath, ArgumentsText, WorkingDirectory, BuildBeforeLaunch);
        }

        ProjectRoot = normalized;
        if (normalized is not null && _launchStateByProject.TryGetValue(normalized, out var saved))
        {
            ProgramPath = saved.Program;
            ArgumentsText = saved.Args;
            WorkingDirectory = saved.Cwd;
            BuildBeforeLaunch = saved.Build;
        }
        else
        {
            ProgramPath = "";
            ArgumentsText = "";
            WorkingDirectory = "";
            BuildBeforeLaunch = false;
        }

        RefreshRunConfigurations();
        ApplySnapshot(normalized is null ? DebugSessionSnapshot.Idle("") : _sessions.GetSnapshot(normalized));
        NotifyAllCommandStates();
    }

    [RelayCommand]
    public async Task RefreshAdapterStatusAsync()
    {
        _hasScannedAdapter = true;
        _detectCts?.Cancel();
        _detectCts?.Dispose();
        var cts = new CancellationTokenSource();
        _detectCts = cts;
        IsScanningAdapter = true;
        try
        {
            var detected = await _sessions.DetectAdaptersAsync(cts.Token);
            if (_disposed || cts.IsCancellationRequested) return;
            var primary = detected.FirstOrDefault(d => string.Equals(d.Spec.Id, DebugAdapterCatalog.Default.Id, StringComparison.OrdinalIgnoreCase))
                ?? detected.FirstOrDefault();
            if (primary is { IsInstalled: true })
            {
                IsAdapterMissing = false;
                AdapterPath = primary.ExecutablePath;
                AdapterMissingMessage = "";
            }
            else
            {
                IsAdapterMissing = true;
                AdapterPath = null;
                var hint = primary?.FormatInstallHint()
                    ?? new DetectedDebugAdapter(DebugAdapterCatalog.Default, null).FormatInstallHint();
                AdapterMissingMessage = AppLangResources.Format(AppLangResourceKind.DebugAdapterMissingBody, hint);
            }
            NotifyAllCommandStates();
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(_detectCts, cts))
            {
                IsScanningAdapter = false;
            }
        }
    }

    [RelayCommand(CanExecute = nameof(CanStart))]
    public async Task StartAsync()
    {
        if (string.IsNullOrWhiteSpace(ProjectRoot) || string.IsNullOrWhiteSpace(ProgramPath)) return;
        ErrorMessage = null;
        var args = DebugSessionManager.SplitCommandLine(ArgumentsText);
        var config = new DebugLaunchConfig(
            ProjectRoot: ProjectRoot,
            Program: ProgramPath.Trim(),
            Args: args,
            Cwd: string.IsNullOrWhiteSpace(WorkingDirectory) ? ProjectRoot : WorkingDirectory.Trim(),
            StopAtEntry: StopAtEntry,
            BuildBeforeLaunch: BuildBeforeLaunch,
            AdapterId: DebugAdapterCatalog.Default.Id);

        var snap = await _sessions.StartAsync(config);
        ApplySnapshot(snap);
    }

    [RelayCommand]
    public Task StartOrContinueAsync()
    {
        if (CanContinue) return ContinueAsync();
        if (CanStart) return StartAsync();
        return Task.CompletedTask;
    }

    [RelayCommand(CanExecute = nameof(CanStop))]
    public async Task StopAsync()
    {
        if (string.IsNullOrWhiteSpace(ProjectRoot)) return;
        await _sessions.StopAsync(ProjectRoot).ConfigureAwait(false);
    }

    [RelayCommand(CanExecute = nameof(CanContinue))]
    public async Task ContinueAsync()
    {
        if (string.IsNullOrWhiteSpace(ProjectRoot)) return;
        await _sessions.ContinueAsync(ProjectRoot).ConfigureAwait(false);
    }

    [RelayCommand(CanExecute = nameof(CanStep))]
    public async Task StepOverAsync()
    {
        if (string.IsNullOrWhiteSpace(ProjectRoot)) return;
        await _sessions.StepOverAsync(ProjectRoot).ConfigureAwait(false);
    }

    [RelayCommand(CanExecute = nameof(CanStep))]
    public async Task StepInAsync()
    {
        if (string.IsNullOrWhiteSpace(ProjectRoot)) return;
        await _sessions.StepInAsync(ProjectRoot).ConfigureAwait(false);
    }

    [RelayCommand(CanExecute = nameof(CanStep))]
    public async Task StepOutAsync()
    {
        if (string.IsNullOrWhiteSpace(ProjectRoot)) return;
        await _sessions.StepOutAsync(ProjectRoot).ConfigureAwait(false);
    }

    [RelayCommand(CanExecute = nameof(CanPause))]
    public async Task PauseAsync()
    {
        if (string.IsNullOrWhiteSpace(ProjectRoot)) return;
        await _sessions.PauseAsync(ProjectRoot).ConfigureAwait(false);
    }

    [RelayCommand]
    public async Task SelectFrameAsync(DebugFrameItemViewModel? frame)
    {
        if (frame is null || string.IsNullOrWhiteSpace(ProjectRoot)) return;
        await _sessions.SelectFrameAsync(ProjectRoot, frame.Id).ConfigureAwait(false);
    }

    [RelayCommand]
    public async Task ToggleVariableExpandAsync(DebugVariableItemViewModel? item)
    {
        if (item is null || !item.CanExpand || string.IsNullOrWhiteSpace(ProjectRoot)) return;
        var index = Variables.IndexOf(item);
        if (index < 0) return;

        if (item.IsExpanded)
        {
            item.IsExpanded = false;
            RemoveDescendantRows(index, item.Depth);
            return;
        }

        if (!item.ChildrenLoaded)
        {
            item.IsLoading = true;
            try
            {
                var children = await _sessions.GetVariablesAsync(ProjectRoot, item.VariablesReference);
                item.IsLoading = false;
                item.ChildrenLoaded = true;
                item.Children.Clear();
                foreach (var child in children)
                {
                    item.Children.Add(new DebugVariableItemViewModel(child, item.Depth + 1));
                }
                var liveIdx = Variables.IndexOf(item);
                if (liveIdx < 0) return;
                item.IsExpanded = true;
                InsertExpandedChildren(liveIdx, item);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                item.IsLoading = false;
                AppendConsoleEntry("error", $"Failed to expand '{item.Name}': {ex.Message}");
            }
            return;
        }

        item.IsExpanded = true;
        InsertExpandedChildren(index, item);
    }

    [RelayCommand]
    public async Task EvaluateConsoleAsync()
    {
        var expr = ConsoleInput.Trim();
        if (expr.Length == 0 || string.IsNullOrWhiteSpace(ProjectRoot) || !CanEvaluate) return;
        ConsoleInput = "";
        AppendConsoleEntry("input", $"> {expr}");
        try
        {
            var result = await _sessions.EvaluateAsync(ProjectRoot, expr);
            var line = string.IsNullOrWhiteSpace(result.Type)
                ? result.Result
                : $"{result.Result} ({result.Type})";
            AppendConsoleEntry("console", line);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppendConsoleEntry("error", ex.Message);
        }
    }

    [RelayCommand]
    public void ClearConsole()
    {
        ConsoleEntries.Clear();
        OnPropertyChanged(nameof(HasConsoleEntries));
    }

    [RelayCommand]
    private void ToggleCallStackSection() => IsCallStackExpanded = !IsCallStackExpanded;

    [RelayCommand]
    private void ToggleVariablesSection() => IsVariablesExpanded = !IsVariablesExpanded;

    [RelayCommand]
    private void ToggleConsoleSection() => IsConsoleExpanded = !IsConsoleExpanded;

    public int GetBreakpointCount() =>
        string.IsNullOrWhiteSpace(ProjectRoot)
            ? 0
            : _breakpoints.GetForProject(ProjectRoot).Values.Sum(v => v.Count);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _detectCts?.Cancel();
        _detectCts?.Dispose();
        _detectCts = null;
        _sessions.StateChanged -= OnSessionStateChanged;
        _sessions.OutputReceived -= OnSessionOutputReceived;
        _projects?.Changed -= OnProjectsChanged;
        _settings?.Changed -= OnSettingsChanged;
    }

    private void OnSessionStateChanged(object? sender, DebugSessionStateChangedEventArgs e)
    {
        if (_disposed || string.IsNullOrWhiteSpace(ProjectRoot)) return;
        var cmp = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (!string.Equals(e.ProjectRoot, ProjectRoot, cmp)) return;
        _ui.Post(() =>
        {
            if (!_disposed && string.Equals(e.ProjectRoot, ProjectRoot, cmp))
            {
                ApplySnapshot(e.Snapshot);
            }
        });
    }

    private void OnSessionOutputReceived(object? sender, DebugOutputEventArgs e)
    {
        if (_disposed || string.IsNullOrWhiteSpace(ProjectRoot)) return;
        var cmp = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (!string.Equals(e.ProjectRoot, ProjectRoot, cmp)) return;
        _ui.Post(() =>
        {
            if (!_disposed && string.Equals(e.ProjectRoot, ProjectRoot, cmp))
            {
                AppendConsoleEntry(e.Category, e.Text.TrimEnd('\r', '\n'));
            }
        });
    }

    private void OnProjectsChanged(object? sender, ProjectChangedEventArgs e)
    {
        if (_disposed) return;
        _ui.Post(RefreshRunConfigurations);
    }

    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        if (_disposed) return;
        _ui.Post(NotifyAllCommandStates);
    }

    private void ApplySnapshot(DebugSessionSnapshot snapshot)
    {
        Status = snapshot.Status;
        ErrorMessage = snapshot.ErrorMessage;

        CallStack.Clear();
        foreach (var frame in snapshot.SafeCallStack)
        {
            CallStack.Add(new DebugFrameItemViewModel(frame, snapshot.PausedFrameId == frame.Id));
        }
        OnPropertyChanged(nameof(HasCallStack));

        Variables.Clear();
        foreach (var variable in snapshot.SafeLocals)
        {
            Variables.Add(new DebugVariableItemViewModel(variable, depth: 0));
        }
        OnPropertyChanged(nameof(HasVariables));
        NotifyAllCommandStates();
    }

    private void RemoveDescendantRows(int parentIndex, int parentDepth)
    {
        var removeIndex = parentIndex + 1;
        while (removeIndex < Variables.Count && Variables[removeIndex].Depth > parentDepth)
        {
            Variables.RemoveAt(removeIndex);
        }
    }

    private void InsertExpandedChildren(int parentIndex, DebugVariableItemViewModel parent)
    {
        var insertAt = parentIndex + 1;
        foreach (var child in parent.Children)
        {
            Variables.Insert(insertAt++, child);
            if (child.IsExpanded && child.Children.Count > 0)
            {
                InsertExpandedChildren(insertAt - 1, child);
                insertAt = Variables.IndexOf(child) + 1 + CountExpandedDescendants(child);
            }
        }
    }

    private static int CountExpandedDescendants(DebugVariableItemViewModel node)
    {
        if (!node.IsExpanded) return 0;
        var total = 0;
        foreach (var child in node.Children)
        {
            total += 1 + CountExpandedDescendants(child);
        }
        return total;
    }

    private void AppendConsoleEntry(string category, string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        while (ConsoleEntries.Count >= MaxConsoleEntries)
        {
            ConsoleEntries.RemoveAt(0);
        }
        ConsoleEntries.Add(new DebugConsoleEntry(category, text));
        OnPropertyChanged(nameof(HasConsoleEntries));
    }

    private void RefreshRunConfigurations()
    {
        RunConfigurations.Clear();
        var none = new DebugRunConfigChoice("", AppLangResources.Get(AppLangResourceKind.DebugRunConfigNone), null);
        RunConfigurations.Add(none);
        if (_projects?.Current is { } project
            && !string.IsNullOrWhiteSpace(ProjectRoot)
            && project.RunConfigurations.Count > 0)
        {
            foreach (var cfg in project.RunConfigurations)
            {
                var label = string.IsNullOrWhiteSpace(cfg.Name) ? cfg.Command : cfg.Name;
                RunConfigurations.Add(new DebugRunConfigChoice(cfg.Id, label, cfg));
            }
        }
        SelectedRunConfig = none;
        OnPropertyChanged(nameof(HasRunConfigurations));
    }

    partial void OnProgramPathChanged(string value) => NotifyAllCommandStates();

    private void NotifyAllCommandStates()
    {
        StartCommand.NotifyCanExecuteChanged();
        StopCommand.NotifyCanExecuteChanged();
        ContinueCommand.NotifyCanExecuteChanged();
        StepOverCommand.NotifyCanExecuteChanged();
        StepInCommand.NotifyCanExecuteChanged();
        StepOutCommand.NotifyCanExecuteChanged();
        PauseCommand.NotifyCanExecuteChanged();
    }
}

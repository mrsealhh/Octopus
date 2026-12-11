using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Microsoft.Extensions.DependencyInjection;
using Octopus.Agents;
using Octopus.Agents.Providers;
using Octopus.App.Activity;
using Octopus.App.AgentGui;
using Octopus.App.Bots;
using Octopus.App.Bots.Groups;
using Octopus.App.Bots.Remote;
using Octopus.App.Common;
using Octopus.App.Explorer;
using Octopus.App.Explorer.Files;
using Octopus.App.Explorer.Search;
using Octopus.App.Services;
using Octopus.App.Shell.Chrome;
using Octopus.App.Workspace;
using Octopus.Core.Bots;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Storage;
using TKCode.Arc.Icons.Lucide;

namespace Octopus.App.Windows;

/// <summary>
/// Coordinates standalone <see cref="DetachedSessionWindow"/> instances for project sessions, Bot chats/files,
/// and Bot Group rooms, ensuring live controls transfer cleanly between the main dock and detached windows.
/// </summary>
public sealed class DetachedWindowService : IDetachedWindowService, IDisposable
{
    private sealed class WindowEntry(
        string key,
        DetachedSessionWindow window,
        Action<Control?, bool> onCloseCleanup)
    {
        public string Key { get; } = key;
        public DetachedSessionWindow Window { get; } = window;
        public Action<Control?, bool> OnCloseCleanup { get; } = onCloseCleanup;
    }

    private readonly IServiceProvider _services;
    private readonly IProjectService _projects;
    private readonly IWindowChrome _chrome;
    private readonly IItemActivityService? _activity;
    private readonly IBotService? _bots;
    private readonly IBotGroupService? _botGroups;
    private readonly IProjectIconStore? _icons;
    private readonly Dictionary<string, WindowEntry> _windows = new(StringComparer.Ordinal);
    private bool _disposed;
    private bool _shuttingDown;

    public DetachedWindowService(
        IServiceProvider services,
        IProjectService projects,
        IWindowChrome chrome,
        IItemActivityService? activity = null,
        IBotService? bots = null,
        IBotGroupService? botGroups = null,
        IProjectIconStore? icons = null)
    {
        _services = services;
        _projects = projects;
        _chrome = chrome;
        _activity = activity;
        _bots = bots;
        _botGroups = botGroups;
        _icons = icons;

        _projects.Changed += OnProjectsChanged;
        _bots?.Changed += OnBotsChanged;
        _botGroups?.Changed += OnBotGroupsChanged;
    }

    public event EventHandler<string>? Changed;

    public bool IsDetached(string key) => !string.IsNullOrEmpty(key) && _windows.ContainsKey(key);

    public bool FocusIfOpen(string key)
    {
        if (!_windows.TryGetValue(key, out var entry))
        {
            return false;
        }
        UiContext.Run(() => entry.Window.ActivateAndExpand());
        return true;
    }

    public bool OpenProjectItem(string itemId)
    {
        if (_disposed || _shuttingDown || string.IsNullOrWhiteSpace(itemId))
        {
            return false;
        }
        var key = DetachedWindowKeys.ForItem(itemId);
        if (FocusIfOpen(key))
        {
            return true;
        }

        var (project, item) = FindProjectItem(itemId);
        if (project is null || item is null)
        {
            return false;
        }

        var workspace = _services.GetRequiredService<WorkspaceViewModel>();
        var placeholder = new DetachedSessionPlaceholderView(item.DisplayTitle, () => FocusIfOpen(key));
        var content = workspace.DetachProjectItemToWindow(project, item, placeholder);
        if (content is null)
        {
            return false;
        }

        var kind = item.Kind switch
        {
            ProjectItemKind.Agent => DetachedSessionKind.ProjectAgent,
            ProjectItemKind.Terminal => DetachedSessionKind.ProjectTerminal,
            ProjectItemKind.File => DetachedSessionKind.ProjectFile,
            ProjectItemKind.Plugin => DetachedSessionKind.ProjectPlugin,
            ProjectItemKind.WebPreview => DetachedSessionKind.ProjectWebPreview,
            _ => DetachedSessionKind.ProjectTerminal,
        };

        var subtitle = project.Name;
        if (!string.IsNullOrEmpty(item.WorkspaceId)
            && project.Workspaces.FirstOrDefault(w => string.Equals(w.Id, item.WorkspaceId, StringComparison.Ordinal)) is { } ws
            && !string.IsNullOrWhiteSpace(ws.ShortBranchName))
        {
            subtitle = $"{project.Name} · {ws.ShortBranchName}";
        }

        var agentModel = content.DataContext as AgentGuiTabViewModel;
        var vm = new DetachedSessionWindowViewModel(
            key: key,
            kind: kind,
            title: item.DisplayTitle,
            subtitle: subtitle,
            leftInset: _chrome.LeftInset,
            showsCaptionButtons: _chrome.ShowsCaptionButtons,
            hasRightPanel: true,
            agentId: item.AgentId,
            activity: _activity,
            activityItemId: item.Id,
            agentModel: agentModel);

        Func<Control?> rightDrawerFactory = () =>
        {
            var explorer = new ExplorerPanelView
            {
                ProjectPath = project.Path,
                ProjectName = project.Name,
                ProjectSshHost = project.SshHost,
                TrailingInset = 0,
            };
            explorer.FileOpenRequested += (_, path) => _services.GetService<IItemOpener>()?.OpenFile(path);
            explorer.FileOpenAtRequested += (_, request) => _services.GetService<IItemOpener>()?.OpenFile(request.Path, request.Line, request.Column, request.Length);
            explorer.DiffRequested += (_, request) => _services.GetService<IWorkspaceCommands>()?.OpenDiff(request);
            return explorer;
        };

        ShowDetachedWindow(
            key,
            vm,
            content,
            rightDrawerFactory,
            (returnedContent, reattach) =>
            {
                if (reattach)
                {
                    workspace.ReattachProjectItemFromWindow(project.Id, item.Id, returnedContent);
                }
                else if (returnedContent is ITabContent tabContent)
                {
                    tabContent.SetHostVisible(false);
                }
            });

        return true;
    }

    public bool OpenBotItem(string botId, string itemId)
    {
        if (_disposed || _shuttingDown || _bots is null || string.IsNullOrWhiteSpace(botId) || string.IsNullOrWhiteSpace(itemId))
        {
            return false;
        }
        var key = DetachedWindowKeys.ForItem(itemId);
        if (FocusIfOpen(key))
        {
            return true;
        }

        var bot = _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.Ordinal));
        if (bot is null)
        {
            return false;
        }

        var backingItem = _bots.FindItem(itemId);
        if (backingItem is null && bot.Chats.Any(c => string.Equals(c.Id, itemId, StringComparison.Ordinal)))
        {
            backingItem = _bots.EnsureChatOpenInBackground(botId, itemId);
        }
        if (backingItem is null)
        {
            return false;
        }

        var workspace = _services.GetRequiredService<WorkspaceViewModel>();
        var placeholder = new DetachedSessionPlaceholderView(backingItem.DisplayTitle, () => FocusIfOpen(key));
        var content = workspace.DetachBotItemToWindow(bot, backingItem.Id, placeholder);
        if (content is null)
        {
            return false;
        }

        var kind = backingItem.Kind == ProjectItemKind.File
            ? DetachedSessionKind.BotFile
            : DetachedSessionKind.BotChat;
        var avatarBrush = BotGroupUiHelpers.ParseBrush(bot.Color);
        var avatarImage = LoadBotAvatar(bot);
        var avatarInitial = bot.Name.Length > 0 ? bot.Name[..1].ToUpperInvariant() : "B";
        var avatarIcon = NewBotDialogViewModel.ParseIcon(bot.Icon, LucideIconKind.Bot);
        var agentModel = content.DataContext as AgentGuiTabViewModel;

        var vm = new DetachedSessionWindowViewModel(
            key: key,
            kind: kind,
            title: backingItem.DisplayTitle,
            subtitle: bot.Name,
            leftInset: _chrome.LeftInset,
            showsCaptionButtons: _chrome.ShowsCaptionButtons,
            hasRightPanel: true,
            avatarBrush: avatarBrush,
            avatarInitial: avatarInitial,
            avatarImage: avatarImage,
            avatarIcon: avatarIcon,
            activity: _activity,
            activityItemId: backingItem.Id,
            agentModel: agentModel);

        PinnedBotService? pinnedBotService = null;
        Func<Control?> rightDrawerFactory = () =>
        {
            pinnedBotService = new PinnedBotService(_bots, bot.Id, backingItem.Id);
            var panelVm = new BotRightPanelViewModel(
                pinnedBotService,
                _services.GetRequiredService<IDialogService>(),
                _services.GetRequiredService<IAgentCatalog>(),
                _services.GetRequiredService<IFileOpener>(),
                _services.GetRequiredService<FileTreeViewModel>(),
                _services.GetRequiredService<FileSearchViewModel>(),
                _icons,
                _services.GetService<IPickerService>(),
                _activity,
                _services.GetService<IAgentScanner>(),
                _services.GetService<ISettingsStore>(),
                _services.GetService<BotScheduler>(),
                _services.GetService<IModelDiscovery>(),
                _services.GetService<IModelProviderService>(),
                _services.GetService<Octopus.App.Bots.Channels.BotChannelRuntime>(),
                _services.GetService<IBotChannelStore>());
            return new BotRightPanelView
            {
                TrailingInset = 0,
                DataContext = panelVm,
            };
        };

        ShowDetachedWindow(
            key,
            vm,
            content,
            rightDrawerFactory,
            (returnedContent, reattach) =>
            {
                pinnedBotService?.Dispose();
                if (reattach)
                {
                    workspace.ReattachBotItemFromWindow(bot.Id, backingItem.Id, returnedContent);
                }
                else if (returnedContent is ITabContent tabContent)
                {
                    tabContent.SetHostVisible(false);
                }
            });

        return true;
    }

    public bool OpenBotGroup(string groupId, string? threadId = null)
    {
        if (_disposed || _shuttingDown || _botGroups is null || _bots is null || string.IsNullOrWhiteSpace(groupId))
        {
            return false;
        }
        var key = DetachedWindowKeys.ForBotGroup(groupId, threadId);
        if (FocusIfOpen(key))
        {
            return true;
        }

        var group = _botGroups.FindGroup(groupId);
        if (group is null)
        {
            return false;
        }

        var thread = string.IsNullOrWhiteSpace(threadId)
            ? null
            : group.Threads.FirstOrDefault(t => string.Equals(t.Id, threadId, StringComparison.Ordinal));
        var title = thread is null ? group.Name : $"{group.Name} · #{thread.Title}";
        var subtitle = Localization.AppLangResources.Format(Localization.AppLangResourceKind.BotGroupMemberCount, group.Members.Count);

        var pinnedGroups = new PinnedBotGroupService(_botGroups, group.Id, thread?.Id);
        var dialogs = _services.GetRequiredService<IDialogService>();
        var catalog = _services.GetRequiredService<IAgentCatalog>();
        var sharedBots = _services.GetService<SharedBotsViewModel>();

        var roomVm = new BotGroupRoomViewModel(pinnedGroups, _bots, dialogs, catalog, _icons, sharedBots);
        var roomView = new BotGroupRoomView { DataContext = roomVm };

        var firstMemberColor = group.Members
            .Select(m => _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, m.BotId, StringComparison.Ordinal))?.Color)
            .FirstOrDefault(c => !string.IsNullOrWhiteSpace(c));

        var vm = new DetachedSessionWindowViewModel(
            key: key,
            kind: DetachedSessionKind.BotGroup,
            title: title,
            subtitle: subtitle,
            leftInset: _chrome.LeftInset,
            showsCaptionButtons: _chrome.ShowsCaptionButtons,
            hasRightPanel: true,
            avatarBrush: BotGroupUiHelpers.ParseBrush(firstMemberColor ?? "#6366f1"),
            avatarIcon: LucideIconKind.MessagesSquare,
            botGroups: pinnedGroups,
            groupId: group.Id,
            getGroupThreadId: () => pinnedGroups.CurrentThreadId);

        Func<Control?> rightDrawerFactory = () =>
        {
            var rightVm = new BotGroupRightPanelViewModel(pinnedGroups, _bots, dialogs, catalog, _icons, sharedBots);
            return new BotGroupRightPanelView
            {
                TrailingInset = 0,
                DataContext = rightVm,
            };
        };

        ShowDetachedWindow(
            key,
            vm,
            roomView,
            rightDrawerFactory,
            (_, _) =>
            {
                roomVm.Dispose();
                pinnedGroups.Dispose();
            });

        return true;
    }

    public void CloseDetached(string key, bool reattachToMain = true)
    {
        if (!_windows.TryGetValue(key, out var entry))
        {
            return;
        }
        UiContext.Run(() => entry.Window.CloseProgrammatically(reattachToMain));
    }

    public void CloseAllForShutdown()
    {
        _shuttingDown = true;
        var entries = _windows.Values.ToList();
        foreach (var entry in entries)
        {
            try
            {
                entry.Window.CloseProgrammatically(reattachToMain: false);
            }
            catch (Exception)
            {
                // Shutdown must not fail because a secondary window is already closing.
            }
        }
        _windows.Clear();
    }

    private void ShowDetachedWindow(
        string key,
        DetachedSessionWindowViewModel vm,
        Control content,
        Func<Control?>? rightDrawerFactory,
        Action<Control?, bool> onCloseCleanup)
    {
        var window = new DetachedSessionWindow(
            vm,
            content,
            rightDrawerFactory,
            (closedWindow, reattach) => HandleWindowClosed(key, closedWindow, reattach));

        _windows[key] = new WindowEntry(key, window, onCloseCleanup);

        // Cascade slightly when opening multiple detached windows so they don't stack directly on top of each other.
        var offset = (_windows.Count - 1) % 6 * 28;
        if (_services.GetService<IWindowAccessor>()?.Window is Window mainWindow && mainWindow.IsVisible)
        {
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Position = new Avalonia.PixelPoint(mainWindow.Position.X + 80 + offset, mainWindow.Position.Y + 64 + offset);
        }
        else
        {
            window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        window.Show();
        window.Activate();
        Changed?.Invoke(this, key);
    }

    private void HandleWindowClosed(string key, DetachedSessionWindow closedWindow, bool reattach)
    {
        if (!_windows.Remove(key, out var entry))
        {
            return;
        }
        var returnedContent = closedWindow.TakeHostedContent();
        try
        {
            entry.OnCloseCleanup(returnedContent, reattach && !_shuttingDown);
        }
        finally
        {
            Changed?.Invoke(this, key);
        }
    }

    private (Project? Project, ProjectItem? Item) FindProjectItem(string itemId)
    {
        foreach (var project in _projects.Projects)
        {
            var item = project.Items.FirstOrDefault(i => string.Equals(i.Id, itemId, StringComparison.Ordinal));
            if (item is not null)
            {
                return (project, item);
            }
        }
        return (null, null);
    }

    private Bitmap? LoadBotAvatar(BotDefinition bot) => _icons?.Load(bot.Image);

    private void OnProjectsChanged(object? sender, ProjectChangedEventArgs e)
    {
        if (_disposed || _windows.Count == 0) return;
        UiContext.Run(() =>
        {
            if (_disposed) return;
            if (e.Kind == ProjectChangeKind.ItemTitle && e.Item is { } renamed
                && _windows.TryGetValue(DetachedWindowKeys.ForItem(renamed.Id), out var renamedEntry))
            {
                renamedEntry.Window.Model.Title = renamed.DisplayTitle;
                return;
            }
            if (e.Kind is ProjectChangeKind.Items or ProjectChangeKind.Projects or ProjectChangeKind.Device)
            {
                foreach (var (key, entry) in _windows.ToList())
                {
                    if (entry.Window.Model.Kind is DetachedSessionKind.BotChat or DetachedSessionKind.BotFile or DetachedSessionKind.BotGroup)
                    {
                        continue;
                    }
                    if (_projects.FindItem(key) is null)
                    {
                        entry.Window.CloseProgrammatically(reattachToMain: false);
                    }
                }
            }
        });
    }

    private void OnBotsChanged(object? sender, BotChangedEventArgs e)
    {
        if (_disposed || _bots is null || _windows.Count == 0) return;
        UiContext.Run(() =>
        {
            if (_disposed) return;
            foreach (var (key, entry) in _windows.ToList())
            {
                if (entry.Window.Model.Kind is not (DetachedSessionKind.BotChat or DetachedSessionKind.BotFile))
                {
                    continue;
                }
                var item = _bots.FindItem(key);
                var owner = _bots.FindItemOwner(key);
                if (item is null || owner is null)
                {
                    entry.Window.CloseProgrammatically(reattachToMain: false);
                }
                else
                {
                    entry.Window.Model.Title = item.DisplayTitle;
                    entry.Window.Model.Subtitle = owner.Name;
                }
            }
        });
    }

    private void OnBotGroupsChanged(object? sender, BotGroupChangedEventArgs e)
    {
        if (_disposed || _botGroups is null || _windows.Count == 0) return;
        if (e.Kind != BotGroupChangeKind.Groups) return;
        UiContext.Run(() =>
        {
            if (_disposed) return;
            foreach (var (key, entry) in _windows.ToList())
            {
                if (entry.Window.Model.Kind != DetachedSessionKind.BotGroup) continue;
                var parts = key.Split(':');
                if (parts.Length >= 2 && _botGroups.FindGroup(parts[1]) is null)
                {
                    entry.Window.CloseProgrammatically(reattachToMain: false);
                }
            }
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _projects.Changed -= OnProjectsChanged;
        _bots?.Changed -= OnBotsChanged;
        _botGroups?.Changed -= OnBotGroupsChanged;
        CloseAllForShutdown();
    }
}

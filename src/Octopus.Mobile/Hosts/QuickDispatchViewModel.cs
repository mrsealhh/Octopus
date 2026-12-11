using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Voice;
using Octopus.Mobile.Workspace;
using TKCode.Arc;

namespace Octopus.Mobile.Hosts;

public enum QuickDispatchTargetKind
{
    Bot,
    Project,
}

public sealed class QuickDispatchTargetItem
{
    public QuickDispatchTargetItem(string key, QuickDispatchTargetKind kind, string label, string hostName, bool isCloud, RemoteBot? bot, RemoteProject? project)
    {
        Key = key;
        Kind = kind;
        Label = label;
        HostName = hostName;
        IsCloud = isCloud;
        Bot = bot;
        Project = project;
        DisplayText = $"{label} · {hostName}";
        Icon = kind == QuickDispatchTargetKind.Bot
            ? ArcIcons.MessageSquare
            : (isCloud ? ArcIcons.Cloud : ArcIcons.Monitor);
    }

    public string Key { get; }
    public QuickDispatchTargetKind Kind { get; }
    public string Label { get; }
    public string HostName { get; }
    public bool IsCloud { get; }
    public RemoteBot? Bot { get; }
    public RemoteProject? Project { get; }
    public string DisplayText { get; }
    public Geometry Icon { get; }
}

/// <summary>
/// Phase 2 global "Quick Dispatch" sheet state (design: octopus-mobile-product-design.md §4.3):
/// lets users pick any online Bot or Project (remembering last choice), pick a quick prompt chip or dictate via voice,
/// and dispatch an async task in 1 tap from the Activity tab.
/// </summary>
public sealed partial class QuickDispatchViewModel : ObservableObject, IDisposable
{
    private readonly IRemoteWorkspace _workspace;
    private readonly INavigator _navigator;
    private string? _lastTargetKey;

    public QuickDispatchViewModel(IRemoteWorkspace workspace, INavigator navigator)
    {
        _workspace = workspace;
        _navigator = navigator;
        QuickPrompts =
        [
            MobileLangResources.Get(MobileLangResourceKind.QuickDispatchChipCi),
            MobileLangResources.Get(MobileLangResourceKind.QuickDispatchChipSummary),
            MobileLangResources.Get(MobileLangResourceKind.QuickDispatchChipTests),
        ];
        Voice = new VoiceComposerViewModel(
            MobileHost.Voice,
            fill: AppendDictatedText,
            send: async text =>
            {
                AppendDictatedText(text);
                await DispatchAsync();
            },
            openSettings: () => _navigator.ShowSettings(),
            notice: msg => ErrorText = msg);
    }

    public ObservableCollection<QuickDispatchTargetItem> Targets { get; } = [];
    public IReadOnlyList<string> QuickPrompts { get; }
    public VoiceComposerViewModel Voice { get; }

    [ObservableProperty] public partial bool IsOpen { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedTarget), nameof(CanDispatch))]
    public partial int SelectedTargetIndex { get; set; } = -1;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanDispatch))]
    public partial string Prompt { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanDispatch), nameof(SendButtonText))]
    public partial bool IsSending { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? ErrorText { get; private set; }

    public bool HasTargets => Targets.Count > 0;
    public bool HasNoTargets => Targets.Count == 0;
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorText);
    public QuickDispatchTargetItem? SelectedTarget => SelectedTargetIndex >= 0 && SelectedTargetIndex < Targets.Count ? Targets[SelectedTargetIndex] : null;
    public bool CanDispatch => !IsSending && SelectedTarget is not null && !string.IsNullOrWhiteSpace(Prompt);
    public string SendButtonText => MobileLangResources.Get(
        IsSending ? MobileLangResourceKind.QuickDispatchSendingAction : MobileLangResourceKind.QuickDispatchSendAction);

    public void RefreshTargets()
    {
        var previousKey = SelectedTarget?.Key ?? _lastTargetKey;
        Targets.Clear();

        foreach (var host in _workspace.Hosts.Where(h => h.IsOnline && h.IsPaired))
        {
            foreach (var bot in host.Bots)
            {
                Targets.Add(new QuickDispatchTargetItem(
                    $"bot:{host.Id}:{bot.Id}",
                    QuickDispatchTargetKind.Bot,
                    bot.Name,
                    host.Name,
                    host.IsCloud,
                    bot,
                    project: null));
            }
        }

        foreach (var host in _workspace.Hosts.Where(h => h.IsOnline && h.IsPaired))
        {
            foreach (var project in host.Projects)
            {
                Targets.Add(new QuickDispatchTargetItem(
                    $"proj:{host.Id}:{project.Id}",
                    QuickDispatchTargetKind.Project,
                    project.Name,
                    host.Name,
                    host.IsCloud,
                    bot: null,
                    project));
            }
        }

        var idx = -1;
        if (!string.IsNullOrEmpty(previousKey))
        {
            for (var i = 0; i < Targets.Count; i++)
            {
                if (string.Equals(Targets[i].Key, previousKey, StringComparison.Ordinal))
                {
                    idx = i;
                    break;
                }
            }
        }
        if (idx < 0 && Targets.Count > 0) idx = 0;
        SelectedTargetIndex = idx;

        OnPropertyChanged(nameof(HasTargets));
        OnPropertyChanged(nameof(HasNoTargets));
        OnPropertyChanged(nameof(SelectedTarget));
        OnPropertyChanged(nameof(CanDispatch));
    }

    [RelayCommand]
    private void Open()
    {
        ErrorText = null;
        RefreshTargets();
        IsOpen = true;
    }

    [RelayCommand]
    private void Close() => IsOpen = false;

    [RelayCommand]
    private void ApplyQuickPrompt(string? chip)
    {
        if (string.IsNullOrWhiteSpace(chip)) return;
        Prompt = chip.Trim();
        ErrorText = null;
    }

    [RelayCommand]
    private async Task DispatchAsync()
    {
        if (!CanDispatch) return;
        var target = SelectedTarget!;
        var text = Prompt.Trim();
        _lastTargetKey = target.Key;
        IsSending = true;
        ErrorText = null;
        try
        {
            if (target.Kind == QuickDispatchTargetKind.Bot && target.Bot is { } bot)
            {
                await DispatchToBotAsync(bot, text);
            }
            else if (target.Kind == QuickDispatchTargetKind.Project && target.Project is { } project)
            {
                await DispatchToProjectAsync(project, text);
            }

            Prompt = "";
            IsOpen = false;
        }
        catch (IOException ex)
        {
            ErrorText = string.IsNullOrWhiteSpace(ex.Message)
                ? MobileLangResources.Get(MobileLangResourceKind.StatusError)
                : ex.Message;
        }
        finally
        {
            IsSending = false;
        }
    }

    private async Task DispatchToBotAsync(RemoteBot bot, string prompt)
    {
        var chat = bot.Chats.FirstOrDefault(c => c.IsHome) ?? bot.Chats.FirstOrDefault();
        RemoteBotChat opened;
        if (chat is not null)
        {
            opened = await _workspace.OpenBotChatAsync(chat);
        }
        else
        {
            var agentId = bot.Host.Agents.FirstOrDefault()?.Id ?? bot.AgentId;
            var created = await _workspace.CreateBotChatAsync(bot, new CreateRemoteBotChatRequest(agentId, Title: null));
            opened = await _workspace.OpenBotChatAsync(created);
        }

        var session = opened.ToRemoteSession();
        if (session.IsGui && _workspace.SupportsConversations(bot.Host))
        {
            using var conv = await _workspace.OpenConversationAsync(session);
            await conv.SendAsync(prompt);
        }
        _navigator.ShowSession(session);
    }

    private async Task DispatchToProjectAsync(RemoteProject project, string prompt)
    {
        var agentId = project.Host.Agents.FirstOrDefault()?.Id
            ?? "claude";
        var session = await _workspace.CreateSessionAsync(
            project,
            new NewSessionRequest(agentId, Model: null, Effort: null, Prompt: prompt, LaunchAsGui: true));
        _navigator.ShowSession(session);
    }

    private void AppendDictatedText(string dictated)
    {
        if (string.IsNullOrWhiteSpace(dictated)) return;
        Prompt = string.IsNullOrWhiteSpace(Prompt)
            ? dictated.Trim()
            : $"{Prompt.TrimEnd()} {dictated.Trim()}";
    }

    public void Dispose() => Voice.Dispose();
}

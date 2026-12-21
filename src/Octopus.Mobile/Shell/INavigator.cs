using Octopus.Mobile.Workspace;

namespace Octopus.Mobile.Shell;

/// <summary>
/// Navigation contract for all mobile pages and view models, 1:1 with <c>Octopus.Mobile.Shell.INavigator</c>.
/// </summary>
public interface INavigator
{
    void ShowHost(RemoteHost host);
    void ShowProjectHub(RemoteProject project, int initialTab = 0);
    void ShowSession(RemoteSession session);
    void ShowConversation(RemoteSession session);
    void ShowTerminal(RemoteSession session);
    void ShowSessionDetails(RemoteSession session);
    void ShowBot(RemoteBot bot, BotDetailTab initialTab = BotDetailTab.Sessions);
    void ShowBotGroup(RemoteBotGroup group);
    void ShowBotCalendar(RemoteBot? scopeBot = null);
    void ShowFiles(RemoteProject project, string? folder = null);
    void ShowFile(RemoteProject project, string path, bool editMode = false);
    void ShowChanges(RemoteProject project);
    void ShowDiff(RemoteProject project, RemoteChange change);
    void ShowAddHost(string? initialTarget = null, bool autoConnect = false);
    void ShowPairing(RemoteHost host);
    void ShowPairing(string hostName, PairingAttempt attempt);
    void ShowAccessPassword(RemoteHost host);
    void ShowCustomServer(string? initialLink = null);
    void ShowSignIn();
    void ShowSettings();
    void ShowNotifications();
    void ShowTeams();
    void ShowDiagnostics();
    void ShowVoiceSettings();
    void ShowUpdates();
    void ShowWallet();
    void ShowUsage(RemoteHost? host = null);
    void ShowTunnels(RemoteHost? host = null);
    void ShowDesktopSettings(RemoteHost? host = null);
    void ShowTab(string tabId);
    void ShowFirst();
    bool Back();
}

/// <summary>Page lifecycle hook invoked when a page is permanently popped from the navigation stack.</summary>
public interface IClosablePage
{
    void OnClosed();
}

using Octopus.Core.Agents;
using Octopus.Core.Projects;

namespace Octopus.App.Services;

/// <summary>Creates items in the current project; the dock layout puts the new tab in its active group.</summary>
public interface IItemOpener
{
    /// <summary>Pass as <c>workspaceId</c> to force the project's default directory rather than following the active tab's workspace.</summary>
    const string DefaultWorkspaceId = "";

    ProjectItem? OpenTerminal(string? workspaceId = null, string? workingDirectory = null);
    /// <summary>Starts an agent tab. <paramref name="parentItemId"/> nests it under that session in the sidebar and its collab ribbon.</summary>
    ProjectItem? OpenAgent(string agentId, AgentLaunchOptions? launch = null, string? workspaceId = null, string? workingDirectory = null, string? parentItemId = null);
    /// <summary>Starts an agent tab in a specific local project (optionally without stealing active tab focus, e.g. for scheduled tasks).</summary>
    ProjectItem? OpenAgentInProject(
        Project project,
        string agentId,
        AgentLaunchOptions? launch = null,
        string? workspaceId = null,
        string? workingDirectory = null,
        string? parentItemId = null,
        string? customTitle = null,
        bool activate = true) =>
        OpenAgent(agentId, launch, workspaceId, workingDirectory, parentItemId);
    ProjectItem? OpenFile(string path);
    /// <summary>Opens a file tab and scrolls to a 1-based line (and optional column) when supported.</summary>
    ProjectItem? OpenFile(string path, int? line, int? column = null) => OpenFile(path);
    /// <summary>Opens a file tab, scrolls to a 1-based line/column, and selects <paramref name="length"/> characters when supported.</summary>
    ProjectItem? OpenFile(string path, int? line, int? column, int? length) => OpenFile(path, line, column);
    /// <summary>A file of the project's remote or SSH host: copied here and opened (see <c>ItemOpener</c>).</summary>
    Task<ProjectItem?> OpenRemoteFileAsync(string remotePath);
    /// <summary>Opens a file on a remote or SSH host, optionally navigating to a 1-based line/column or opening HTML in Web Preview.</summary>
    Task<ProjectItem?> OpenRemoteFileAsync(
        string remotePath,
        int? line,
        int? column = null,
        int? length = null,
        string? hostId = null,
        Project? targetProject = null,
        bool preferWebPreviewForHtml = false) =>
        OpenRemoteFileAsync(remotePath);
    /// <summary>Opens a plugin view tab with optional initial state belonging to the package that supplied it.</summary>
    ProjectItem? OpenView(string viewId, string title, PluginViewState? state = null);
    /// <summary>
    /// Opens a built-in Web Preview tab for an allowlisted loopback/preview URL or local HTML file path,
    /// deduplicating normalized URLs in the current project. Pass an empty string to open a blank preview tab.
    /// </summary>
    ProjectItem? OpenWebPreview(string urlOrHtmlPath, bool splitRight = false) => null;
    /// <summary>Asks for a file (starting in the workspace or project directory) and opens it.</summary>
    Task<ProjectItem?> PickAndOpenFileAsync(string? workspaceId = null);
    /// <summary>Asks for a directory and adds it as a project (or switches to it).</summary>
    Task<Project?> PickAndAddProjectAsync();
    /// <summary>Prompts for a new local folder and relocates an existing project while keeping its id and metadata.</summary>
    Task<ProjectRelocateResult?> PickAndRelocateProjectAsync(string projectId) =>
        Task.FromResult<ProjectRelocateResult?>(null);
    /// <summary>Starts the default agent of the settings, if it is installed.</summary>
    ProjectItem? OpenDefaultAgent(string? workspaceId = null, AgentLaunchOptions? launch = null);
    /// <summary>Opens a new terminal item executing a configured Run/Test command in the active worktree (or project root).</summary>
    ProjectItem? OpenRunConfiguration(
        ProjectRunConfiguration configuration,
        string? workspaceId = null,
        IReadOnlyDictionary<string, string>? resolvedEnvironment = null);
}

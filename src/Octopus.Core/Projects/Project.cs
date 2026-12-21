namespace Octopus.Core.Projects;

/// <summary>A local directory the user works in: the container of terminals, agents and files.</summary>
public sealed class Project
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    /// <summary>Absolute path of the project directory; the default working directory of its items.</summary>
    public string Path { get; set; } = "";
    /// <summary>
    /// Previous local paths this project lived at before relocation, kept so same-day usage spend recorded under an
    /// earlier folder path still rolls into this project's per-project budget accounting.
    /// </summary>
    public List<string> PreviousPaths { get; set; } = [];
    /// <summary>
    /// The SSH host (an alias from ~/.ssh/config) when the project is on another machine: <see cref="Path"/> is then a
    /// folder on that host, kept as typed. Null: a folder on this computer.
    /// </summary>
    public string? SshHost { get; set; }
    /// <summary>
    /// The device id of another computer that runs Octopus, when the project lives there (design/12-远程操作.md):
    /// <see cref="Path"/> is then a folder on that computer and <see cref="RemoteId"/> the project's id there. Its
    /// terminals and agents run on that computer; the items kept here are a copy of that computer's list. Null: not such a project.
    /// </summary>
    public string? RemoteHost { get; set; }
    /// <summary>The id the project has on <see cref="RemoteHost"/>.</summary>
    public string? RemoteId { get; set; }
    /// <summary>Optional Octopus Team id binding this project to Team Cloud Config and Team Enforced Policy (<c>design/team/04</c>).</summary>
    public string? TeamId { get; set; }
    public string? Color { get; set; }
    /// <summary>A Lucide icon name shown on the project's square instead of its initial; null shows the initial.</summary>
    public string? Icon { get; set; }
    /// <summary>
    /// The file name of the project's picture: a square thumbnail Octopus made from the chosen image and keeps under
    /// <c>&lt;DataDirectory&gt;/project-icons</c>. Shown instead of <see cref="Icon"/> and the color; null: none.
    /// </summary>
    public string? Image { get; set; }
    public bool IsExpanded { get; set; } = true;
    /// <summary>When true, the project is tucked into the rail's bottom-left overflow drawer instead of the main project rail.</summary>
    public bool IsHidden { get; set; }
    /// <summary>The <see cref="ProjectGroup"/> the project's square sits in on the rail; null: no group.</summary>
    public string? GroupId { get; set; }
    /// <summary>The item that last had focus.</summary>
    public string? ActiveItemId { get; set; }
    /// <summary>The workspace's dock layout (tab groups and splits) as saved by the dock control; null is the default layout.</summary>
    public string? DockLayout { get; set; }
    /// <summary>Per-project remembered right-panel tab key (<c>files</c>, <c>git</c>, <c>tunnels</c>, <c>sessions</c>, <c>collab</c>, <c>schedules</c>, or <c>plugin:&lt;id&gt;</c>).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? RightPanelTab { get; set; }
    /// <summary>
    /// Client-side remembered active item id for remote/transient restoration across restarts so reconnecting to a
    /// remote project restores the last active tab instead of jumping to the first synced item.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? RememberedActiveItemId { get; set; }
    /// <summary>Client-side remembered dock layout JSON for remote host projects whose mirror items rehydrate after restart.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? RememberedDockLayout { get; set; }
    /// <summary>Client-side remembered remote mirror item ids whose tabs were closed on this client.</summary>
    public List<string> RememberedClosedItemIds { get; set; } = [];
    public List<ProjectItem> Items { get; set; } = [];
    /// <summary>Git worktree workspaces created under ~/.octopus/workspaces/&lt;project&gt;/&lt;branch&gt;; empty when operating only on the project root.</summary>
    public List<ProjectWorkspace> Workspaces { get; set; } = [];
    /// <summary>
    /// The projects of other computers that hold this project's repository, one per host (design/27); used to create
    /// branch workspaces there. Empty for projects that are not on this computer.
    /// </summary>
    public List<DeviceRepoBinding> DeviceRepos { get; set; } = [];
    /// <summary>The port forwards of a project on an SSH host (design/11-SSH隧道.md); empty for any other project.</summary>
    public List<TunnelSpec> Tunnels { get; set; } = [];
    /// <summary>Project-level default account id per agent id (design/13-多账户切换.md §4.3); empty follows global profile defaults.</summary>
    public Dictionary<string, string> AgentAccounts { get; set; } = [];
    /// <summary>Project-level default backend ref (<c>account:*</c>, <c>provider:*</c>, or <c>tunnel:*</c>) per agent id (design/20-模型提供商与模型托管.md §3.2).</summary>
    public Dictionary<string, string> AgentBackends { get; set; } = [];
    /// <summary>
    /// Persisted per-item backend ref (<c>tunnel:*</c>, etc.) keyed by remote item id. Mirrored items on remote/Cloud
    /// projects are transient on disk and recreated on sync, so keeping item-level tunnel bindings here ensures they
    /// survive client restarts and upgrades without falling back to unauthenticated remote defaults.
    /// </summary>
    public Dictionary<string, string> RemoteItemBackends { get; set; } = [];
    /// <summary>Project-level sandbox execution configuration and per-worktree isolation mode (design/22-沙盒与Worktree隔离执行环境.md §3.1).</summary>
    public Sandboxes.ProjectSandboxConfig? Sandbox { get; set; }
    /// <summary>Named Run/Test command configurations for this project, launched relative to the active worktree.</summary>
    public List<ProjectRunConfiguration> RunConfigurations { get; set; } = [];
    /// <summary>Sidebar sort mode for top-level sessions (default: <see cref="ProjectItemSortMode.Auto"/>).</summary>
    public ProjectItemSortMode ItemSortMode { get; set; } = ProjectItemSortMode.Auto;
    /// <summary>Top-level session item ids pinned to the top of this project's sidebar, in pinned order.</summary>
    public List<string> PinnedItemIds { get; set; } = [];
    /// <summary>Saved manual order of top-level session item ids when <see cref="ItemSortMode"/> is <see cref="ProjectItemSortMode.Manual"/>.</summary>
    public List<string> ManualItemOrder { get; set; } = [];
    /// <summary>
    /// Opt-in flag enabling persistent, cursor-resumable privacy-minimal agent lifecycle events for this project (Issue #367).
    /// Defaults to false so external consumers cannot observe projects without explicit user consent.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool LifecycleEventsEnabled { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>How top-level sessions (terminals and agents) are ordered in a project's sidebar.</summary>
public enum ProjectItemSortMode
{
    /// <summary>Automatic ordering (default): pinned items first, then recent activity / natural order.</summary>
    Auto,
    /// <summary>User-arranged manual order preserved across restarts until reset back to <see cref="Auto"/>.</summary>
    Manual,
}

/// <summary>Outcome of the most recent finished or cancelled turn for a session item.</summary>
public enum SessionOutcome
{
    Completed,
    Error,
    Cancelled,
}

public enum ProjectItemKind
{
    Terminal,
    Agent,
    File,
    /// <summary>A tab whose content a plugin renders (design/plugins/06-标签与渲染.md §3).</summary>
    Plugin,
    /// <summary>A built-in web preview tab for local dev servers or generated HTML files (Issue #68).</summary>
    WebPreview
}

/// <summary>Something opened under a project. Shown both as a sidebar row and as a tab.</summary>
public sealed class ProjectItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public ProjectItemKind Kind { get; set; }
    /// <summary>The default title: shell name, agent name or file name.</summary>
    public string Title { get; set; } = "";
    /// <summary>The title the user typed; shown instead of <see cref="Title"/> when set.</summary>
    public string? CustomTitle { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    /// <summary>Latest live activity timestamp used when ordering sessions in <see cref="ProjectItemSortMode.Auto"/> mode.</summary>
    public DateTimeOffset? LastActivityAt { get; set; }
    /// <summary>Latest UTC timestamp when a turn finished (completed or errored); null when never finished.</summary>
    public DateTimeOffset? LastCompletedAt { get; set; }
    /// <summary>Outcome of the latest finished or cancelled turn; null when never finished.</summary>
    public SessionOutcome? LastOutcome { get; set; }
    /// <summary>
    /// Terminal and agent: its tab was closed, but the item was not. It keeps its sidebar row and keeps running; only
    /// its tab (and the controls drawing it) is gone. Activating the item opens the tab again.
    /// </summary>
    public bool TabClosed { get; set; }

    /// <summary>Terminal and agent: the working directory; null means the project directory.</summary>
    public string? WorkingDirectory { get; set; }
    /// <summary>The <see cref="ProjectWorkspace.Id"/> this item belongs to; null means the project's default directory.</summary>
    public string? WorkspaceId { get; set; }

    /// <summary>Agent: the id of the agent definition.</summary>
    public string? AgentId { get; set; }
    /// <summary>Agent: what was chosen when it was created.</summary>
    public Agents.AgentLaunchOptions? Launch { get; set; }
    /// <summary>Agent: whether this tab runs as an ACP GUI or as a native terminal; null defaults to Terminal for legacy items.</summary>
    public Agents.AgentSurface? Surface { get; set; }
    /// <summary>Agent (GUI): the ACP session id reported by <c>session/new</c> so the session can be resumed or continued in a terminal.</summary>
    public string? AcpSessionId { get; set; }
    /// <summary>
    /// Agent (GUI): true while a prompt turn is actively in flight, persisted so a client restart can detect an
    /// interrupted turn and either auto-resume it or offer a manual continue bar (Issue #334).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool PendingTurn { get; set; }
    /// <summary>
    /// Ordered history of agent segments recorded when the user switches agents within this GUI session.
    /// Null for ordinary single-agent sessions.
    /// </summary>
    public List<AgentSessionSegment>? AgentSegments { get; set; }
    /// <summary>
    /// Collaboration: id of the parent agent <see cref="ProjectItem"/> that directly spawned this agent session.
    /// When set, this item is displayed nested underneath its parent in the sidebar and in the parent's collab ribbon.
    /// </summary>
    public string? ParentItemId { get; set; }
    /// <summary>Collaboration: effective isolation mode used when this item was spawned (<c>shared</c>, <c>worktree</c>, or <c>read_only</c>).</summary>
    public string? CollabIsolation { get; set; }
    /// <summary>
    /// Collaboration across computers: the name of the device whose agent delegated this session here (for example
    /// <c>MacBook-Pro</c>); null for a session started on this computer.
    /// </summary>
    public string? CollabOriginDevice { get; set; }
    /// <summary>Immutable device id of <see cref="CollabOriginDevice"/> (design/29: prevents self-origin badges on the caller computer).</summary>
    public string? CollabOriginDeviceId { get; set; }
    /// <summary>Collaboration across computers: the delegating session as that device labels it (<c>Claude Code · Lead</c>).</summary>
    public string? CollabOriginSession { get; set; }
    /// <summary>Item id of the delegating session on <see cref="CollabOriginDeviceId"/>, when known.</summary>
    public string? CollabOriginSessionId { get; set; }

    /// <summary>File: absolute path. For a file on an SSH host, the read-only copy kept on this computer.</summary>
    public string? FilePath { get; set; }
    /// <summary>File on an SSH or remote Octopus host: the path of the file there. Null for a file of this computer.</summary>
    public string? RemotePath { get; set; }
    /// <summary>Optional remote host device id or SSH alias owning <see cref="RemotePath"/> (used when the file lives outside the project's default host or workspace root).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? RemoteHostId { get; set; }

    /// <summary>Plugin: the view contribution's id. File: the chosen way to open it; null opens it with the default.</summary>
    public string? ViewId { get; set; }
    /// <summary>File opened by a plugin, or legacy plugin tab state without a recorded owner. Plugin tabs ignore legacy state.</summary>
    public string? ViewState { get; set; }
    /// <summary>Plugin tab state is restored only to the package ID that supplied it, across reloads and app restarts.</summary>
    public PluginViewState? PluginViewState { get; set; }

    /// <summary>WebPreview: target loopback or hosted preview URL (e.g. <c>http://localhost:5173/</c>).</summary>
    public string? PreviewUrl { get; set; }
    /// <summary>WebPreview: local HTML file path served through <c>LocalHtmlPreviewServer</c>, when previewing a file.</summary>
    public string? PreviewFilePath { get; set; }

    /// <summary>Transient runtime metadata for a launched Run/Test configuration; never persisted to disk.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? RunConfigurationId { get; set; }
    /// <summary>Transient command line executed when this Run/Test terminal starts; never persisted to disk.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? RunCommand { get; set; }
    /// <summary>Transient resolved environment (including secret values from <c>ISecretStore</c>); never persisted to disk.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Dictionary<string, string>? RunEnvironment { get; set; }

    public string DisplayTitle => string.IsNullOrWhiteSpace(CustomTitle) ? Title : CustomTitle!;
}

/// <summary>The package ID and its saved JSON are persisted together so a save cannot mix state from different packages.</summary>
public sealed record PluginViewState(string PluginId, string Json);

/// <summary>
/// One contiguous agent execution segment within a multi-agent GUI session (for example Claude → Codex → Claude).
/// Keeps per-segment native ACP session identity, account/model metadata, and any handoff note path.
/// </summary>
public sealed class AgentSessionSegment
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string AgentId { get; set; } = "";
    public string? AgentName { get; set; }
    public string? AcpSessionId { get; set; }
    public string? Model { get; set; }
    public string? AccountId { get; set; }
    public string? BackendRef { get; set; }
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? EndedAt { get; set; }
    public string? HandoffNotePath { get; set; }
    public string? HandoffMode { get; set; }
}

/// <summary>
/// Projects kept together on the rail: closed, one folder square showing its first projects; open, its projects in a
/// tinted capsule. The order of its projects is their order in <see cref="ProjectsDocument.Projects"/>.
/// </summary>
public sealed class ProjectGroup
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    /// <summary>The tint of the folder and the capsule (data, like a project's color); null: a neutral one.</summary>
    public string? Color { get; set; }
    /// <summary>
    /// When true, launching an agent that supports multiple working directories in a local project of this group
    /// automatically passes the group's other local project directories as additional working directories.
    /// </summary>
    public bool MergeWorkspaces { get; set; }
    /// <summary>
    /// The device id of another computer that runs Octopus, when this group is mirrored from that host.
    /// Null for a local group.
    /// </summary>
    public string? RemoteHost { get; set; }
    /// <summary>The id the group has on <see cref="RemoteHost"/>; null for a local group.</summary>
    public string? RemoteId { get; set; }
}

/// <summary>The content of projects.json.</summary>
public sealed class ProjectsDocument
{
    public int Version { get; set; } = 1;
    public string? ActiveProjectId { get; set; }
    public List<Project> Projects { get; set; } = [];
    /// <summary>The groups, in their order on the rail (after the projects in no group).</summary>
    public List<ProjectGroup> Groups { get; set; } = [];
    /// <summary>The one group that is open on the rail; opening another closes it. Null: all closed.</summary>
    public string? ExpandedGroupId { get; set; }
    /// <summary>The device currently shown on the sidebar rail (<see cref="DeviceKeys"/>); null follows the active project or local.</summary>
    public string? ActiveDeviceKey { get; set; }
    /// <summary>Last active project id per device key, restored when switching back to that device.</summary>
    public Dictionary<string, string> LastProjectByDevice { get; set; } = [];
    /// <summary>Custom color, icon or picture thumbnail per device key.</summary>
    public Dictionary<string, DeviceAppearance> DeviceAppearances { get; set; } = [];
}

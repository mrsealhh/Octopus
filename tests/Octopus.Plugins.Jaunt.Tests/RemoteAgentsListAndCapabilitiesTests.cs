using Octopus.Agents;
using Octopus.Core.Agents;
using Octopus.Plugins.Runtime;
using Octopus.Plugins.Runtime.Modules;
using Xunit;

namespace Octopus.Plugins.Jaunt.Tests;

/// <summary>
/// End-to-end Jaunt JS plugin tests for <c>agents.list({ device?, projectId?, refresh? })</c>,
/// <c>supportsPluginTools</c> across local/remote/SSH devices, and host capabilities.
/// </summary>
public sealed class RemoteAgentsListAndCapabilitiesTests
{
    [Fact]
    public async Task AgentsList_SupportsLocalAndRemoteDeviceAndProjectFilteringWithSupportsPluginTools()
    {
        var ct = TestContext.Current.CancellationToken;
        var catalog = new FakeAgentCatalog(
        [
            new AgentDefinition { Id = "claude", Name = "Claude Code", Acp = new AgentAcpDefinition() },
            new AgentDefinition { Id = "codex", Name = "Codex CLI" },
        ]);
        var scanner = new FakeAgentScanner(new AgentInstallation { AgentId = "claude", Path = "/usr/local/bin/claude", Version = "2.1.0" });
        var projects = new FakeProjectContext(
            current: new PluginProjectInfo("proj-cloud", "Cloud App", "/srv/cloud-app", null, "remote:cloud-1", "remote", RemoteHost: "cloud-1"),
            all:
            [
                new PluginProjectInfo("proj-local", "Local App", "/work/local-app", null, "local", "local"),
                new PluginProjectInfo("proj-cloud", "Cloud App", "/srv/cloud-app", null, "remote:cloud-1", "remote", RemoteHost: "cloud-1"),
                new PluginProjectInfo("proj-peer2", "Peer Two", "/srv/peer2", null, "remote:peer-2", "remote", RemoteHost: "peer-2"),
                new PluginProjectInfo("proj-ssh", "Prod SSH", "/srv/prod", null, "ssh:prod-1", "ssh", SshHost: "prod-1"),
            ]);
        var devices = new FakeDeviceContext();
        var remoteCatalog = new FakeRemoteAgentCatalog(new Dictionary<string, IReadOnlyList<PluginRemoteAgentInfo>>(StringComparer.Ordinal)
        {
            ["cloud-1"] =
            [
                new PluginRemoteAgentInfo("codex", "Codex CLI", Installed: true, Version: null, SupportsAcp: true, DefaultSurface: "gui", SupportsPluginTools: false),
                new PluginRemoteAgentInfo("opencode", "OpenCode", Installed: true, Version: null, SupportsAcp: false, DefaultSurface: "terminal", SupportsPluginTools: false),
            ],
            ["peer-2"] =
            [
                new PluginRemoteAgentInfo("claude", "Claude Code", Installed: true, Version: null, SupportsAcp: true, DefaultSurface: "gui", SupportsPluginTools: false),
            ],
        });

        await using var harness = new Harness();
        harness.ExtraModules.Add(new DevicesModule(devices));
        harness.ExtraModules.Add(new ProjectsModule(projects));
        harness.ExtraModules.Add(new AgentsListModule(catalog, scanner, projects, devices, remoteCatalog));

        harness.InstalledPlugin(
            "acme.dispatch",
            """
            import { agents, commands, devices, env } from 'octopus';

            export function activate(ctx) {
              ctx.subscriptions.push(
                commands.register('acme.dispatch.probe', async () => {
                  const localDefault = await agents.list();
                  const localExplicit = await agents.list({ device: 'local' });
                  const localByProject = await agents.list({ projectId: 'proj-local' });
                  const remoteByDevice = await agents.list({ device: 'remote:cloud-1' });
                  const remoteByBareHost = await agents.list({ device: 'cloud-1', refresh: true });
                  const remoteByCurrentProject = await agents.list({ projectId: 'proj-cloud' });
                  const remoteByOtherProject = await agents.list({ projectId: 'proj-peer2' });
                  const allDevices = await devices.list();
                  return {
                    caps: {
                      remoteList: env.hasCapability('agents.list.remote'),
                      pluginTools: env.hasCapability('agents.supportsPluginTools'),
                      remoteEvents: env.hasCapability('sessions.remoteEvents'),
                    },
                    currentDevice: devices.current,
                    allDevices,
                    localDefault,
                    localExplicit,
                    localByProject,
                    remoteByDevice,
                    remoteByBareHost,
                    remoteByCurrentProject,
                    remoteByOtherProject,
                  };
                }),
                commands.register('acme.dispatch.errors', async () => {
                  async function capture(fn) {
                    try {
                      await fn();
                      return { ok: true };
                    } catch (e) {
                      return { ok: false, code: e.code, message: e.message };
                    }
                  }
                  return {
                    sshDevice: await capture(() => agents.list({ device: 'ssh:prod-1' })),
                    sshProject: await capture(() => agents.list({ projectId: 'proj-ssh' })),
                    offlineHost: await capture(() => agents.list({ device: 'remote:offline-1' })),
                    unknownHost: await capture(() => agents.list({ device: 'remote:missing-host' })),
                    unknownProject: await capture(() => agents.list({ projectId: 'proj-missing' })),
                    conflict: await capture(() => agents.list({ device: 'local', projectId: 'proj-cloud' })),
                  };
                }),
              );
            }
            """,
            manifestExtra: """
            "permissions": {
              "projects": "read",
              "devices": "read"
            },
            "contributes": {
              "commands": [
                { "id": "acme.dispatch.probe", "title": "Probe" },
                { "id": "acme.dispatch.errors", "title": "Errors" }
              ]
            }
            """,
            grants: new Dictionary<string, string>
            {
                ["projects"] = "granted",
                ["devices"] = "granted",
            });

        var manager = await harness.StartAsync();
        var probe = (await manager.ExecuteCommandAsync("acme.dispatch.probe", [], ct))!.AsObject();

        // Host capabilities
        Assert.True(probe["caps"]!["remoteList"]!.GetValue<bool>());
        Assert.True(probe["caps"]!["pluginTools"]!.GetValue<bool>());
        Assert.True(probe["caps"]!["remoteEvents"]!.GetValue<bool>());

        // Devices expose supportsPluginTools (true on local, false on remote/SSH)
        Assert.False(probe["currentDevice"]!["supportsPluginTools"]!.GetValue<bool>());
        var allDevices = probe["allDevices"]!.AsArray();
        var localDev = allDevices.Select(static n => n!.AsObject()).Single(static d => d["key"]!.GetValue<string>() == "local");
        var remoteDev = allDevices.Select(static n => n!.AsObject()).Single(static d => d["key"]!.GetValue<string>() == "remote:cloud-1");
        var sshDev = allDevices.Select(static n => n!.AsObject()).Single(static d => d["key"]!.GetValue<string>() == "ssh:prod-1");
        Assert.True(localDev["supportsPluginTools"]!.GetValue<bool>());
        Assert.False(remoteDev["supportsPluginTools"]!.GetValue<bool>());
        Assert.False(sshDev["supportsPluginTools"]!.GetValue<bool>());

        // Local agents.list() preserves local catalog + exposes supportsPluginTools: true
        var localList = probe["localDefault"]!.AsArray();
        Assert.Equal(2, localList.Count);
        var localClaude = localList[0]!.AsObject();
        Assert.Equal("claude", localClaude["id"]!.GetValue<string>());
        Assert.True(localClaude["installed"]!.GetValue<bool>());
        Assert.Equal("2.1.0", localClaude["version"]!.GetValue<string>());
        Assert.Equal("local", localClaude["device"]!.GetValue<string>());
        Assert.True(localClaude["supportsAcp"]!.GetValue<bool>());
        Assert.True(localClaude["supportsPluginTools"]!.GetValue<bool>());
        var localCodex = localList[1]!.AsObject();
        Assert.Equal("codex", localCodex["id"]!.GetValue<string>());
        Assert.False(localCodex["installed"]!.GetValue<bool>());
        Assert.True(localCodex["supportsPluginTools"]!.GetValue<bool>());

        Assert.Equal(2, probe["localExplicit"]!.AsArray().Count);
        Assert.Equal(2, probe["localByProject"]!.AsArray().Count);

        // Remote agents.list({ device / projectId }) returns target host's installed agents with supportsPluginTools: false
        var remoteList = probe["remoteByDevice"]!.AsArray();
        Assert.Equal(2, remoteList.Count);
        var remoteCodex = remoteList[0]!.AsObject();
        Assert.Equal("codex", remoteCodex["id"]!.GetValue<string>());
        Assert.Equal("Codex CLI", remoteCodex["name"]!.GetValue<string>());
        Assert.True(remoteCodex["installed"]!.GetValue<bool>());
        Assert.Equal("remote:cloud-1", remoteCodex["device"]!.GetValue<string>());
        Assert.True(remoteCodex["supportsAcp"]!.GetValue<bool>());
        Assert.Equal("gui", remoteCodex["defaultSurface"]!.GetValue<string>());
        Assert.False(remoteCodex["supportsPluginTools"]!.GetValue<bool>());

        Assert.Equal(2, probe["remoteByBareHost"]!.AsArray().Count);
        Assert.Contains(("cloud-1", true), remoteCatalog.Calls);
        Assert.Equal(2, probe["remoteByCurrentProject"]!.AsArray().Count);

        var peer2List = probe["remoteByOtherProject"]!.AsArray();
        Assert.Single(peer2List);
        Assert.Equal("claude", peer2List[0]!["id"]!.GetValue<string>());
        Assert.Equal("remote:peer-2", peer2List[0]!["device"]!.GetValue<string>());
        Assert.False(peer2List[0]!["supportsPluginTools"]!.GetValue<bool>());

        // Error paths
        var errors = (await manager.ExecuteCommandAsync("acme.dispatch.errors", [], ct))!.AsObject();
        Assert.Equal("Unsupported", errors["sshDevice"]!["code"]!.GetValue<string>());
        Assert.Equal("Unsupported", errors["sshProject"]!["code"]!.GetValue<string>());
        Assert.Equal("Unavailable", errors["offlineHost"]!["code"]!.GetValue<string>());
        Assert.Equal("NotFound", errors["unknownHost"]!["code"]!.GetValue<string>());
        Assert.Equal("NotFound", errors["unknownProject"]!["code"]!.GetValue<string>());
        Assert.Equal("InvalidArgument", errors["conflict"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task AgentsList_ProjectId_AllowsCurrentProjectWithoutProjectsPermissionAndDeniesOtherProjects()
    {
        var ct = TestContext.Current.CancellationToken;
        var catalog = new FakeAgentCatalog([new AgentDefinition { Id = "claude", Name = "Claude Code" }]);
        var scanner = new FakeAgentScanner();
        var projects = new FakeProjectContext(
            current: new PluginProjectInfo("proj-cloud", "Cloud App", "/srv/cloud-app", null, "remote:cloud-1", "remote", RemoteHost: "cloud-1"),
            all:
            [
                new PluginProjectInfo("proj-cloud", "Cloud App", "/srv/cloud-app", null, "remote:cloud-1", "remote", RemoteHost: "cloud-1"),
                new PluginProjectInfo("proj-other", "Other", "/srv/other", null, "remote:peer-2", "remote", RemoteHost: "peer-2"),
            ]);
        var remoteCatalog = new FakeRemoteAgentCatalog(new Dictionary<string, IReadOnlyList<PluginRemoteAgentInfo>>(StringComparer.Ordinal)
        {
            ["cloud-1"] = [new PluginRemoteAgentInfo("codex", "Codex CLI", SupportsPluginTools: false)],
            ["peer-2"] = [new PluginRemoteAgentInfo("claude", "Claude Code", SupportsPluginTools: false)],
        });

        await using var harness = new Harness();
        harness.ExtraModules.Add(new ProjectsModule(projects));
        harness.ExtraModules.Add(new AgentsListModule(catalog, scanner, projects, new FakeDeviceContext(), remoteCatalog));

        harness.InstalledPlugin(
            "acme.unprivileged",
            """
            import { agents, commands } from 'octopus';
            export function activate(ctx) {
              ctx.subscriptions.push(
                commands.register('acme.unprivileged.check', async () => {
                  const currentAgents = await agents.list({ projectId: 'proj-cloud' });
                  let otherCode = null;
                  try {
                    await agents.list({ projectId: 'proj-other' });
                  } catch (e) {
                    otherCode = e.code;
                  }
                  return { currentCount: currentAgents.length, otherCode };
                }),
              );
            }
            """,
            manifestExtra: """
            "contributes": {
              "commands": [{ "id": "acme.unprivileged.check", "title": "Check" }]
            }
            """,
            grants: new Dictionary<string, string>());

        var manager = await harness.StartAsync();
        var result = (await manager.ExecuteCommandAsync("acme.unprivileged.check", [], ct))!.AsObject();
        Assert.Equal(1, result["currentCount"]!.GetValue<int>());
        Assert.Equal("PermissionDenied", result["otherCode"]!.GetValue<string>());
    }

    private sealed class FakeAgentCatalog(IReadOnlyList<AgentDefinition> definitions) : IAgentCatalog
    {
        public IReadOnlyList<AgentDefinition> Definitions => definitions;
        public AgentDefinition? Find(string agentId) => definitions.FirstOrDefault(d => string.Equals(d.Id, agentId, StringComparison.OrdinalIgnoreCase));
        public void Reload() { }
        public event EventHandler? Changed { add { } remove { } }
    }

    private sealed class FakeAgentScanner(params AgentInstallation[] installations) : IAgentScanner
    {
        public AgentScanResult Current { get; } = new() { Installations = [.. installations] };
        public bool IsScanning => false;
        public event EventHandler? Changed { add { } remove { } }
        public Task LoadCacheAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<AgentScanResult> ScanAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);
        public AgentInstallation? Find(string agentId) => Current.Installations.FirstOrDefault(i => string.Equals(i.AgentId, agentId, StringComparison.OrdinalIgnoreCase));
    }

    private sealed class FakeProjectContext(PluginProjectInfo? current, IReadOnlyList<PluginProjectInfo> all) : IPluginProjectContext
    {
        public PluginProjectInfo? Current => current;
        public IReadOnlyList<PluginProjectInfo> All => all;
        public event EventHandler? CurrentChanged { add { } remove { } }
        public event EventHandler? ProjectsChanged { add { } remove { } }
    }

    private sealed class FakeDeviceContext : IPluginDeviceContext
    {
        private static readonly PluginDeviceInfo Local = new("local", "local", "MyMac", null, "local", ["system.metrics", "plugin.tools"], SupportsPluginTools: true);
        private static readonly PluginDeviceInfo Cloud = new("remote:cloud-1", "remote", "Octopus Cloud", "cloud-1", "online", ["system.metrics"], SupportsPluginTools: false);
        private static readonly PluginDeviceInfo Ssh = new("ssh:prod-1", "ssh", "prod-1", "prod-1", "unknown", ["system.metrics"], SupportsPluginTools: false);

        public PluginDeviceInfo Current => Cloud;
        public IReadOnlyList<PluginDeviceInfo> All => [Local, Cloud, Ssh];
        public event EventHandler? CurrentChanged { add { } remove { } }
        public event EventHandler? ListChanged { add { } remove { } }
    }

    private sealed class FakeRemoteAgentCatalog(IReadOnlyDictionary<string, IReadOnlyList<PluginRemoteAgentInfo>> byHost) : IPluginRemoteAgentCatalog
    {
        public List<(string HostId, bool Refresh)> Calls { get; } = [];

        public Task<IReadOnlyList<PluginRemoteAgentInfo>> ListAgentsAsync(string hostId, bool refresh = false, CancellationToken cancellationToken = default)
        {
            Calls.Add((hostId, refresh));
            if (string.Equals(hostId, "offline-1", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Remote host \"offline-1\" is not connected.");
            }
            if (!byHost.TryGetValue(hostId, out var list))
            {
                throw new KeyNotFoundException($"Remote device \"{hostId}\" was not found.");
            }
            return Task.FromResult(list);
        }
    }
}

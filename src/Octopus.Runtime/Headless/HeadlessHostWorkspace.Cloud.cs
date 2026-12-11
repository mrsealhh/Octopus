using System.Text;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Core.SystemMetrics;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Ssh;

namespace Octopus.Runtime.Headless;

public sealed partial class HeadlessHostWorkspace
{
    // ------------------------------------------------------------------ Team Mode & LlmTunnel

    internal static void ApplyTeamSessionProxy(ProjectItem item, TeamSessionProxyContext? teamProxy)
    {
        if (item.Kind != ProjectItemKind.Agent || teamProxy is null)
        {
            return;
        }

        item.Launch ??= new AgentLaunchOptions();
        // Host-managed TeamGatewayLoopbackProxy always overrides any controller tunnel or local personal backend.
        item.Launch.TunnelProvider = null;
        item.Launch.TunnelLoopbackBaseUrl = null;
        item.Launch.BackendPinned = true;
        item.Launch.BackendRef = null;
        item.Launch.Env ??= new Dictionary<string, string>(StringComparer.Ordinal);
        var placeholderKey = "oct-team-" + teamProxy.GrantToken;
        item.Launch.Env["ANTHROPIC_BASE_URL"] = teamProxy.AnthropicBaseUrl;
        item.Launch.Env["ANTHROPIC_API_KEY"] = placeholderKey;
        item.Launch.Env["OPENAI_BASE_URL"] = teamProxy.OpenAiBaseUrl;
        item.Launch.Env["OPENAI_API_KEY"] = placeholderKey;
        item.Launch.Env["OCTOPUS_TEAM_ID"] = teamProxy.TeamId;
        item.Launch.Env["OCTOPUS_TEAM_ACCOUNT_ID"] = teamProxy.AccountId;
        item.Launch.Env["CLAUDE_CODE_AUTO_MODE_SERVER"] = "0";
    }

    internal void ApplyEnforcedAgentLaunchPolicy(Project project, ProjectItem item)
    {
        if (item.Kind != ProjectItemKind.Agent || _teamConfig is null)
        {
            return;
        }

        EnsureProjectTeamId(project);
        var agentId = item.AgentId ?? "";
        var cwd = AgentLaunchPaths.EffectiveWorkingDirectory(project, item);
        var enforced = ResolveActiveEnforcedPolicy(project);
        var effective = _teamConfig.ResolveEffectiveAgentDefaults(project, agentId, cwd, item.Launch);

        item.Launch ??= new AgentLaunchOptions();
        if (string.IsNullOrWhiteSpace(item.Launch.Model) && !string.IsNullOrWhiteSpace(effective.Model))
        {
            item.Launch.Model = effective.Model;
        }
        if (string.IsNullOrWhiteSpace(item.Launch.Effort) && !string.IsNullOrWhiteSpace(effective.Effort))
        {
            item.Launch.Effort = effective.Effort;
        }
        if (string.IsNullOrWhiteSpace(item.Launch.Permission) && !string.IsNullOrWhiteSpace(effective.Permission))
        {
            item.Launch.Permission = effective.Permission;
        }
        if (item.Launch.Fast is null && effective.Fast is not null)
        {
            item.Launch.Fast = effective.Fast;
        }

        if (enforced is not null)
        {
            if (!string.IsNullOrWhiteSpace(enforced.MaxPermissionMode))
            {
                item.Launch.Permission = effective.Permission;
            }
            if (!string.IsNullOrWhiteSpace(enforced.ForcedModel)
                || enforced.BlockedModels is { Count: > 0 }
                || enforced.AllowedModels is { Count: > 0 })
            {
                item.Launch.Model = effective.Model;
                item.Launch.ModelPinned = true;
            }
        }
    }

    public bool IsWorkspaceExportDisallowed(string? projectId = null)
    {
        if (_teamConfig is null) return false;
        lock (_projectsGate)
        {
            var projects = ActiveProjectsLocked();
            if (!string.IsNullOrWhiteSpace(projectId))
            {
                var project = projects.FirstOrDefault(p => p.Id == projectId && ProjectLocation.IsOnThisComputer(p));
                if (project is not null)
                {
                    return ResolveActiveEnforcedPolicy(project)?.DisallowWorkspaceExport == true;
                }
            }
            if (ResolveActiveEnforcedPolicy()?.DisallowWorkspaceExport == true) return true;
            return projects.Any(p =>
                ProjectLocation.IsOnThisComputer(p)
                && _teamConfig.ResolveEnforcedPolicy(p)?.DisallowWorkspaceExport == true);
        }
    }

    public bool IsHostConfigExportDisallowed()
    {
        if (_teamConfig is null) return false;
        lock (_projectsGate)
        {
            if (ResolveActiveEnforcedPolicy()?.DisallowHostConfigExport == true) return true;
            return ActiveProjectsLocked().Any(p =>
                ProjectLocation.IsOnThisComputer(p)
                && _teamConfig.ResolveEnforcedPolicy(p)?.DisallowHostConfigExport == true);
        }
    }

    private TeamEnforcedPolicy? ResolveActiveEnforcedPolicy(Project? project = null)
    {
        if (_teamConfig is null) return null;
        if (project is not null)
        {
            EnsureProjectTeamId(project);
            if (_teamConfig.ResolveEnforcedPolicy(project) is { } projectPolicy)
            {
                return projectPolicy;
            }
        }
        return !string.IsNullOrWhiteSpace(HostTeamId)
            ? _teamConfig.GetTeamCloudConfig(HostTeamId)?.EnforcedPolicy
            : null;
    }

    private void EnsureProjectTeamId(Project project, string? explicitTeamId = null)
    {
        if (!string.IsNullOrWhiteSpace(project.TeamId)) return;
        var effectiveTeamId = !string.IsNullOrWhiteSpace(explicitTeamId) ? explicitTeamId.Trim() : HostTeamId?.Trim();
        if (!string.IsNullOrWhiteSpace(effectiveTeamId))
        {
            project.TeamId = effectiveTeamId;
        }
    }

    private void ValidateConversationOptionAgainstPolicy(Project project, ProjectItem item, AcpSetOptionMessage option)
    {
        _ = item;
        var enforced = ResolveActiveEnforcedPolicy(project);
        if (enforced is null || string.IsNullOrWhiteSpace(option.Value))
        {
            return;
        }

        var value = option.Value.Trim();
        if (option.Kind is AcpOptionKinds.Permission or AcpOptionKinds.Mode
            && !string.IsNullOrWhiteSpace(enforced.MaxPermissionMode)
            && PermissionRank(value, unknownAsMax: true) > PermissionRank(enforced.MaxPermissionMode, unknownAsMax: false))
        {
            throw new RemoteException(RemoteMethods.NotAllowed, "policy_permission_denied");
        }

        if (option.Kind == AcpOptionKinds.Model)
        {
            if (!string.IsNullOrWhiteSpace(enforced.ForcedModel)
                && !string.Equals(value, enforced.ForcedModel.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                throw new RemoteException(RemoteMethods.NotAllowed, "policy_model_denied");
            }
            if (enforced.BlockedModels is { Count: > 0 } blocked
                && blocked.Any(b => string.Equals(b?.Trim(), value, StringComparison.OrdinalIgnoreCase)))
            {
                throw new RemoteException(RemoteMethods.NotAllowed, "policy_model_denied");
            }
            if (enforced.AllowedModels is { Count: > 0 } allowed
                && !allowed.Any(a => string.Equals(a?.Trim(), value, StringComparison.OrdinalIgnoreCase)))
            {
                throw new RemoteException(RemoteMethods.NotAllowed, "policy_model_denied");
            }
        }
    }

    private static int PermissionRank(string mode, bool unknownAsMax = false) => mode.Trim().ToLowerInvariant() switch
    {
        "plan" => 0,
        "default" => 1,
        "acceptedits" => 2,
        "auto" => 3,
        "dontask" => 4,
        "full" => 5,
        _ => unknownAsMax ? 5 : 1,
    };

    private static bool ApplyTunnelProvider(ProjectItem item, LlmTunnelProviderMessage? tunnel)
    {
        if (item.Kind != ProjectItemKind.Agent
            || tunnel is null
            || string.IsNullOrWhiteSpace(tunnel.LoopbackBaseUrl))
        {
            return false;
        }
        var previousLoopback = item.Launch?.TunnelLoopbackBaseUrl;
        var previousGrant = item.Launch?.TunnelProvider?.GrantToken;
        var changed = item.Launch?.TunnelProvider is null
            || !string.Equals(previousLoopback, tunnel.LoopbackBaseUrl, StringComparison.Ordinal)
            || !string.Equals(previousGrant, tunnel.GrantToken, StringComparison.Ordinal);
        item.Launch ??= new AgentLaunchOptions();
        item.Launch.TunnelLoopbackBaseUrl = tunnel.LoopbackBaseUrl;
        item.Launch.TunnelProvider = new RemoteTunnelProviderSpec
        {
            GrantToken = tunnel.GrantToken,
            DisplayName = tunnel.DisplayName,
            Protocol = ParseTunnelProtocol(tunnel.Protocol),
            AuthEnvPreference = tunnel.AuthEnvPreference,
            IsolateConfigDir = tunnel.IsolateConfigDir,
            EnableAutoModeServer = tunnel.EnableAutoModeServer,
            Models =
            [
                .. tunnel.Models.Select(m => new ManagedModelSpec
                {
                    Id = m.Id,
                    DisplayName = m.DisplayName,
                    Enabled = true,
                    Tier = Enum.TryParse<ModelSlotTier>(m.Tier, ignoreCase: true, out var tier) ? tier : ModelSlotTier.None,
                    SupportedEfforts = m.SupportedEfforts is { Count: > 0 } ? [.. m.SupportedEfforts] : null,
                }),
            ],
        };
        return changed;
    }

    private static ProviderProtocol ParseTunnelProtocol(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "openairesponses" or "openai_responses" or "openai-responses" => ProviderProtocol.OpenAIResponses,
        "openaichat" or "openai_chat" or "openai-chat" => ProviderProtocol.OpenAIChat,
        "gemini" => ProviderProtocol.Gemini,
        "geminiofficialkey" or "gemini_official_key" => ProviderProtocol.GeminiOfficialKey,
        _ => ProviderProtocol.Anthropic,
    };

    // ------------------------------------------------------------------ Project Groups

    public Task<IReadOnlyList<ProjectGroupMessage>> ListProjectGroupsAsync()
    {
        if (_projectService is null) return Task.FromResult<IReadOnlyList<ProjectGroupMessage>>([]);
        lock (_projectsGate)
        {
            IReadOnlyList<ProjectGroupMessage> groups = [.. _projectService.Groups.Where(g => g.RemoteHost is null).Select(ToGroupMessage)];
            return Task.FromResult(groups);
        }
    }

    public async Task<ProjectGroupMessage> CreateProjectGroupAsync(CreateProjectGroupMessage request)
    {
        if (_projectService is null) throw new RemoteException(RemoteProtocol.MethodNotFound, "Project groups are not configured on this host.");
        var name = request.Name.Trim();
        if (name.Length == 0) throw new RemoteException(RemoteProtocol.InvalidParams, "Group name is required.");
        ProjectGroup group;
        lock (_projectsGate)
        {
            var localProjectIds = request.ProjectIds?
                .Where(id => _projectService.Projects.Any(p => p.Id == id && ProjectLocation.IsOnThisComputer(p)))
                .ToList();
            group = _projectService.AddGroup(name, localProjectIds);
            if (!string.IsNullOrWhiteSpace(request.Color)) _projectService.SetGroupColor(group.Id, request.Color.Trim());
            if (request.MergeWorkspaces) _projectService.SetGroupMergeWorkspaces(group.Id, true);
        }
        await SaveProjectsAsync().ConfigureAwait(false);
        Changed?.Invoke();
        return ToGroupMessage(group);
    }

    public async Task<ProjectGroupMessage> UpdateProjectGroupAsync(UpdateProjectGroupMessage request)
    {
        if (_projectService is null) throw new RemoteException(RemoteProtocol.MethodNotFound, "Project groups are not configured on this host.");
        ProjectGroup group;
        lock (_projectsGate)
        {
            group = _projectService.Groups.FirstOrDefault(g => g.Id == request.GroupId && g.RemoteHost is null)
                ?? throw new RemoteException(RemoteMethods.NotFound, "The project group does not exist on the host.");
            if (!string.IsNullOrWhiteSpace(request.Name)) _projectService.RenameGroup(group.Id, request.Name.Trim());
            if (request.ClearColor) _projectService.SetGroupColor(group.Id, null);
            else if (request.Color is not null) _projectService.SetGroupColor(group.Id, string.IsNullOrWhiteSpace(request.Color) ? null : request.Color.Trim());
            if (request.MergeWorkspaces is { } merge) _projectService.SetGroupMergeWorkspaces(group.Id, merge);
        }
        await SaveProjectsAsync().ConfigureAwait(false);
        Changed?.Invoke();
        return ToGroupMessage(group);
    }

    public async Task DeleteProjectGroupAsync(string groupId)
    {
        if (_projectService is null) throw new RemoteException(RemoteProtocol.MethodNotFound, "Project groups are not configured on this host.");
        lock (_projectsGate)
        {
            if (_projectService.Groups.All(g => g.Id != groupId || g.RemoteHost is not null))
                throw new RemoteException(RemoteMethods.NotFound, "The project group does not exist on the host.");
            _projectService.RemoveGroup(groupId);
        }
        await SaveProjectsAsync().ConfigureAwait(false);
        Changed?.Invoke();
    }

    public async Task SetProjectGroupAsync(string projectId, string? groupId)
    {
        if (_projectService is null) throw new RemoteException(RemoteProtocol.MethodNotFound, "Project groups are not configured on this host.");
        lock (_projectsGate)
        {
            if (ActiveProjectsLocked().All(p => p.Id != projectId))
                throw new RemoteException(RemoteMethods.NotFound, $"Project not found: {projectId}");
            if (!string.IsNullOrWhiteSpace(groupId) && _projectService.Groups.All(g => g.Id != groupId || g.RemoteHost is not null))
                throw new RemoteException(RemoteMethods.NotFound, "The project group does not exist on the host.");
            _projectService.MoveProjectToGroup(projectId, string.IsNullOrWhiteSpace(groupId) ? null : groupId);
        }
        await SaveProjectsAsync().ConfigureAwait(false);
        Changed?.Invoke();
    }

    private static ProjectGroupMessage ToGroupMessage(ProjectGroup group) => new()
    {
        Id = group.Id,
        Name = group.Name,
        Color = group.Color,
        MergeWorkspaces = group.MergeWorkspaces,
    };

    // ------------------------------------------------------------------ System Metrics & Process Run

    public async Task<SystemMetricsSnapshotMessage> GetSystemMetricsAsync(SystemMetricsRequestMessage request, CancellationToken cancellationToken = default)
    {
        if (_metrics is null) throw new RemoteException(RemoteProtocol.MethodNotFound, "System metrics collector is not configured.");
        var snapshot = await _metrics.CollectAsync(new SystemMetricsRequest
        {
            IncludeCpu = request.IncludeCpu,
            IncludeMemory = request.IncludeMemory,
            IncludeDisk = request.IncludeDisk,
            IncludeNetwork = request.IncludeNetwork,
            IncludeProcesses = request.IncludeProcesses,
            ProcessLimit = Math.Clamp(request.ProcessLimit, 1, 200),
            ProcessSort = request.ProcessSort,
            ProcessFilter = request.ProcessFilter,
        }, cancellationToken).ConfigureAwait(false);

        return new SystemMetricsSnapshotMessage
        {
            SampledAtMs = snapshot.SampledAtMs,
            DurationMs = snapshot.DurationMs,
            Host = new SystemHostMessage
            {
                Hostname = snapshot.Host.Hostname,
                Os = snapshot.Host.Os,
                OsVersion = snapshot.Host.OsVersion,
                Arch = snapshot.Host.Arch,
                Kernel = snapshot.Host.Kernel,
                UptimeSeconds = snapshot.Host.UptimeSeconds,
            },
            Cpu = snapshot.Cpu is null ? null : new CpuMetricsMessage
            {
                UsagePercent = snapshot.Cpu.UsagePercent,
                UserPercent = snapshot.Cpu.UserPercent,
                SystemPercent = snapshot.Cpu.SystemPercent,
                IdlePercent = snapshot.Cpu.IdlePercent,
                Cores = snapshot.Cpu.Cores,
                Model = snapshot.Cpu.Model,
                LoadAvg1 = snapshot.Cpu.LoadAvg1,
                LoadAvg5 = snapshot.Cpu.LoadAvg5,
                LoadAvg15 = snapshot.Cpu.LoadAvg15,
                PerCore = snapshot.Cpu.PerCore,
            },
            Memory = snapshot.Memory is null ? null : new MemoryMetricsMessage
            {
                TotalBytes = snapshot.Memory.TotalBytes,
                UsedBytes = snapshot.Memory.UsedBytes,
                AvailableBytes = snapshot.Memory.AvailableBytes,
                CachedBytes = snapshot.Memory.CachedBytes,
                UsedPercent = snapshot.Memory.UsedPercent,
                SwapTotalBytes = snapshot.Memory.SwapTotalBytes,
                SwapUsedBytes = snapshot.Memory.SwapUsedBytes,
                SwapPercent = snapshot.Memory.SwapPercent,
            },
            Disks = snapshot.Disks?.Select(d => new DiskMetricsMessage
            {
                Mount = d.Mount,
                Filesystem = d.Filesystem,
                TotalBytes = d.TotalBytes,
                UsedBytes = d.UsedBytes,
                AvailableBytes = d.AvailableBytes,
                UsedPercent = d.UsedPercent,
                ReadBytesPerSec = d.ReadBytesPerSec,
                WriteBytesPerSec = d.WriteBytesPerSec,
            }).ToList(),
            Network = snapshot.Network?.Select(n => new NetworkInterfaceMessage
            {
                Name = n.Name,
                RxBytesPerSec = n.RxBytesPerSec,
                TxBytesPerSec = n.TxBytesPerSec,
                RxTotalBytes = n.RxTotalBytes,
                TxTotalBytes = n.TxTotalBytes,
                Ipv4 = n.Ipv4,
            }).ToList(),
            Processes = snapshot.Processes?.Select(p => new ProcessMetricsMessage
            {
                Pid = p.Pid,
                Ppid = p.Ppid,
                Name = p.Name,
                User = p.User,
                State = p.State,
                CpuPercent = p.CpuPercent,
                MemPercent = p.MemPercent,
                RssBytes = p.RssBytes,
                Threads = p.Threads,
                Command = p.Command,
            }).ToList(),
        };
    }

    public async Task<bool> SignalProcessAsync(SignalProcessMessage request, CancellationToken cancellationToken = default)
    {
        if (_metrics is null) throw new RemoteException(RemoteProtocol.MethodNotFound, "System metrics collector is not configured.");
        var kind = (request.Signal ?? "TERM").ToUpperInvariant() switch
        {
            "KILL" => ProcessSignalKind.Kill,
            "INT" => ProcessSignalKind.Int,
            "HUP" => ProcessSignalKind.Hup,
            _ => ProcessSignalKind.Term,
        };
        try
        {
            return await _metrics.SignalProcessAsync(request.Pid, kind, cancellationToken).ConfigureAwait(false);
        }
        catch (ArgumentOutOfRangeException e) { throw new RemoteException(RemoteProtocol.InvalidParams, e.Message); }
        catch (UnauthorizedAccessException e) { throw new RemoteException(RemoteMethods.NotAllowed, e.Message); }
        catch (InvalidOperationException e) { throw new RemoteException(RemoteMethods.NotAllowed, e.Message); }
    }

    public async Task<RemoteProcessRunResultMessage> RunProcessAsync(RemoteProcessRunMessage request, CancellationToken cancellationToken = default)
    {
        if (_locator is null || _login is null) throw new RemoteException(RemoteProtocol.MethodNotFound, "Remote process execution is not configured.");
        var command = (request.Command ?? "").Trim();
        if (command.Length == 0 || command.IndexOfAny(['/', '\\']) >= 0)
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, "Command must be a plain executable name.");
        }
        var cwd = string.IsNullOrWhiteSpace(request.Cwd) ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) : ExpandHome(request.Cwd.Trim());
        if (!Directory.Exists(cwd)) throw new RemoteException(RemoteMethods.NotFound, $"Working directory '{cwd}' does not exist.");

        var env = await _login.GetAsync(cancellationToken).ConfigureAwait(false);
        var executable = _locator.FindAll(command, env.GetValueOrDefault("PATH")).FirstOrDefault()
            ?? throw new RemoteException(RemoteMethods.NotFound, $"{command} is not installed (not on PATH).");
        var timeout = TimeSpan.FromMilliseconds(Math.Clamp(request.TimeoutMs, 100, 600_000));

        var start = new System.Diagnostics.ProcessStartInfo(executable)
        {
            WorkingDirectory = cwd,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in request.Args ?? []) start.ArgumentList.Add(arg);
        start.Environment.Clear();
        foreach (var (k, v) in env)
        {
            if (!k.StartsWith("OCTOPUS_", StringComparison.Ordinal)) start.Environment[k] = v;
        }
        if (request.Env is not null)
        {
            foreach (var (k, v) in request.Env)
            {
                if (!k.StartsWith("OCTOPUS_", StringComparison.Ordinal)) start.Environment[k] = v;
            }
        }

        using var process = System.Diagnostics.Process.Start(start)
            ?? throw new RemoteException(RemoteMethods.StartFailed, $"{command} did not start.");
        var stdoutTask = ReadCappedStreamAsync(process.StandardOutput.BaseStream, 4 * 1024 * 1024);
        var stderrTask = ReadCappedStreamAsync(process.StandardError.BaseStream, 4 * 1024 * 1024);
        try
        {
            if (!string.IsNullOrEmpty(request.Stdin)) await process.StandardInput.WriteAsync(request.Stdin.AsMemory(), cancellationToken).ConfigureAwait(false);
            process.StandardInput.Close();
        }
        catch (IOException) { }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            timedOut = true;
            try { process.Kill(entireProcessTree: true); } catch { }
        }
        return new RemoteProcessRunResultMessage
        {
            ExitCode = timedOut ? -1 : process.ExitCode,
            StandardOutput = await stdoutTask.ConfigureAwait(false),
            StandardError = await stderrTask.ConfigureAwait(false),
            TimedOut = timedOut,
        };
    }

    private static async Task<string> ReadCappedStreamAsync(Stream stream, int maxBytes)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16384];
        int read;
        while ((read = await stream.ReadAsync(chunk).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length < maxBytes) buffer.Write(chunk, 0, (int)Math.Min(read, maxBytes - buffer.Length));
        }
        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    // ------------------------------------------------------------------ SSH Hosts & Tunnels

    public Task<IReadOnlyList<SshHostMessage>> ListSshHostsAsync()
    {
        if (_sshHosts is null) return Task.FromResult<IReadOnlyList<SshHostMessage>>([]);
        IReadOnlyList<SshHostMessage> list =
        [
            .. _sshHosts.Current.Hosts.Select(h => new SshHostMessage
            {
                Alias = h.Alias,
                HostName = h.HostName,
                User = h.User,
                Port = h.Port,
                Protocol = h.Protocol.ToString().ToLowerInvariant(),
                Editable = h.Editable,
            }),
        ];
        return Task.FromResult(list);
    }

    public async Task<SshHostTestResultMessage> TestSshHostAsync(string alias, CancellationToken cancellationToken = default)
    {
        if (_sshHosts is null || _sshTester is null)
        {
            throw new RemoteException(RemoteProtocol.MethodNotFound, "SSH host testing is unavailable on this host.");
        }
        var host = _sshHosts.Current.Hosts.FirstOrDefault(h => string.Equals(h.Alias, alias, StringComparison.Ordinal))
            ?? throw new RemoteException(RemoteMethods.NotFound, $"SSH host '{alias}' was not found.");
        var result = await _sshTester.TestAsync(host.ToDraft(), cancellationToken).ConfigureAwait(false);
        return new SshHostTestResultMessage
        {
            Outcome = result.Outcome switch
            {
                SshTestOutcome.Connected => "connected",
                SshTestOutcome.AuthenticationNeeded => "authNeeded",
                SshTestOutcome.MoshServerMissing => "moshMissing",
                _ => "failed",
            },
            Detail = result.Detail,
        };
    }

    public Task<IReadOnlyList<TunnelItemMessage>> ListTunnelsAsync()
    {
        var items = new List<TunnelItemMessage>();
        lock (_projectsGate)
        {
            foreach (var project in ActiveProjectsLocked())
            {
                if (string.IsNullOrWhiteSpace(project.SshHost)) continue;
                foreach (var spec in project.Tunnels)
                {
                    items.Add(ToTunnelMessage(project, spec));
                }
            }
        }
        return Task.FromResult<IReadOnlyList<TunnelItemMessage>>(items);
    }

    public async Task<TunnelItemMessage> CreateTunnelAsync(CreateTunnelMessage request)
    {
        if (_projectService is null) throw new RemoteException(RemoteProtocol.MethodNotFound, "SSH tunnels are unavailable on this host.");
        TunnelItemMessage message;
        lock (_projectsGate)
        {
            var sshHost = request.SshHost.Trim();
            if (sshHost.Length == 0 && !string.IsNullOrWhiteSpace(request.ProjectId))
            {
                sshHost = _projectService.Projects.FirstOrDefault(p => p.Id == request.ProjectId)?.SshHost ?? "";
            }
            if (sshHost.Length == 0)
            {
                throw new RemoteException(RemoteProtocol.InvalidParams, "An SSH host alias is required for a tunnel.");
            }
            var project = !string.IsNullOrWhiteSpace(request.ProjectId)
                ? _projectService.Projects.FirstOrDefault(p => p.Id == request.ProjectId && !string.IsNullOrWhiteSpace(p.SshHost))
                : _projectService.Projects.FirstOrDefault(p => string.Equals(p.SshHost, sshHost, StringComparison.OrdinalIgnoreCase));
            project ??= _projectService.AddProject("~", sshHost, sshHost: sshHost, activate: false);

            var spec = new TunnelSpec
            {
                Name = string.IsNullOrWhiteSpace(request.Name) ? null : request.Name.Trim(),
                Kind = string.Equals(request.Kind, "remote", StringComparison.OrdinalIgnoreCase) ? TunnelKind.Remote : TunnelKind.Local,
                BindAddress = string.IsNullOrWhiteSpace(request.BindAddress) ? "127.0.0.1" : request.BindAddress.Trim(),
                ListenPort = request.ListenPort,
                TargetHost = string.IsNullOrWhiteSpace(request.TargetHost) ? "localhost" : request.TargetHost.Trim(),
                TargetPort = request.TargetPort,
                AutoStart = request.AutoStart,
                AutoReconnect = request.AutoReconnect,
            };
            if (SshTunnelCommand.Validate(spec) is { } issue)
            {
                throw new RemoteException(RemoteProtocol.InvalidParams, issue.ToString() ?? "Invalid tunnel configuration.");
            }
            _projectService.AddTunnel(project, spec);
            if (request.StartImmediately && _tunnels is not null)
            {
                _tunnels.Start(project, spec);
            }
            message = ToTunnelMessage(project, spec);
        }
        await SaveProjectsAsync().ConfigureAwait(false);
        return message;
    }

    public Task<TunnelItemMessage> StartTunnelAsync(TunnelRefMessage request)
    {
        lock (_projectsGate)
        {
            var (project, spec) = FindTunnelLocked(request);
            _tunnels?.Start(project, spec);
            return Task.FromResult(ToTunnelMessage(project, spec));
        }
    }

    public Task<TunnelItemMessage> StopTunnelAsync(TunnelRefMessage request)
    {
        lock (_projectsGate)
        {
            var (project, spec) = FindTunnelLocked(request);
            _tunnels?.Stop(spec.Id);
            return Task.FromResult(ToTunnelMessage(project, spec));
        }
    }

    public async Task DeleteTunnelAsync(TunnelRefMessage request)
    {
        if (_projectService is null) throw new RemoteException(RemoteProtocol.MethodNotFound, "SSH tunnels are unavailable on this host.");
        lock (_projectsGate)
        {
            var (project, spec) = FindTunnelLocked(request);
            _tunnels?.Stop(spec.Id);
            _projectService.RemoveTunnel(project, spec.Id);
        }
        await SaveProjectsAsync().ConfigureAwait(false);
    }

    private (Project Project, TunnelSpec Spec) FindTunnelLocked(TunnelRefMessage request)
    {
        foreach (var project in ActiveProjectsLocked())
        {
            if (!string.IsNullOrWhiteSpace(request.ProjectId) && project.Id != request.ProjectId) continue;
            var spec = project.Tunnels.FirstOrDefault(t => t.Id == request.TunnelId);
            if (spec is not null) return (project, spec);
        }
        throw new RemoteException(RemoteMethods.NotFound, "The tunnel does not exist on this host.");
    }

    private TunnelItemMessage ToTunnelMessage(Project project, TunnelSpec spec)
    {
        var run = _tunnels?.RunOf(spec.Id);
        var status = run?.Status ?? TunnelStatus.Stopped;
        var log = run?.Log() ?? [];
        var recentLog = log.Count > 12 ? log.Skip(log.Count - 12).ToList() : [.. log];
        return new TunnelItemMessage
        {
            ProjectId = project.Id,
            ProjectName = project.Name,
            SshHost = project.SshHost ?? "",
            TunnelId = spec.Id,
            Name = string.IsNullOrWhiteSpace(spec.Name) ? $"{spec.ListenPort} -> {spec.TargetHost}:{spec.TargetPort}" : spec.Name!,
            Kind = spec.Kind == TunnelKind.Remote ? "remote" : "local",
            BindAddress = spec.BindAddress,
            ListenPort = spec.ListenPort,
            TargetHost = spec.TargetHost,
            TargetPort = spec.TargetPort,
            AutoStart = spec.AutoStart,
            AutoReconnect = spec.AutoReconnect,
            State = status.State.ToString().ToLowerInvariant(),
            Failure = status.Failure == TunnelFailure.None ? null : status.Failure.ToString(),
            Detail = status.Detail,
            Warning = status.Warning == TunnelWarning.None ? null : status.Warning.ToString(),
            IsActive = status.IsActive,
            RecentLog = recentLog,
        };
    }

    private static string ExpandHome(string path) =>
        path == "~" ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        : path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..])
            : path;
}

using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Mcp;
using Octopus.Core.Projects;
using Octopus.Core.Settings;
using Octopus.Core.Usage;
using Octopus.Plugins.Catalog;
using Octopus.Remote.Protocol;
using Octopus.Ssh;

namespace Octopus.App.Remote;

// Remote Mobile 2.0 platform parity handlers: global ACP inbox approvals, multi-agent usage & accounts,
// SSH hosts & port-forwarding tunnels, and remote Desktop settings & workspace cleanup.
public sealed partial class HostWorkspace
{
    public Task<IReadOnlyList<PendingApprovalMessage>> ListPendingApprovalsAsync() => OnUi<IReadOnlyList<PendingApprovalMessage>>(() =>
        _conversations.ListPendingApprovals(_projects.Projects.Where(ProjectLocation.IsOnThisComputer).ToList()));

    public async Task<HostUsageSummaryMessage> GetUsageSummaryAsync(UsageSummaryRequestMessage request, CancellationToken cancellationToken = default)
    {
        if (request.ForceRefresh && _pluginManager is not null)
        {
            try
            {
                await _pluginManager.ExecuteCommandAsync("octopus.agent-usage.refresh", null, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Best-effort refresh: still return the latest cached usage snapshots below.
            }
        }

        return await OnUi(() =>
        {
            var now = DateTimeOffset.Now;
            var summary = new HostUsageSummaryMessage { UpdatedAt = now };

            if (_usage is not null)
            {
                foreach (var state in _usage.All)
                {
                    var def = _catalog.Find(state.AgentId);
                    var card = new AgentUsageCardMessage
                    {
                        AgentId = state.AgentId,
                        AgentName = def?.Name ?? state.AgentId,
                        Account = state.Account ?? Str(state.Snapshot["account"]),
                        Plan = Str(state.Snapshot["plan"]),
                        UpdatedAt = state.UpdatedAt,
                        IsStale = state.IsStale(now),
                    };

                    if (state.Snapshot["unavailable"] is JsonObject unavailable)
                    {
                        card.UnavailableReason = Str(unavailable["reason"]);
                        card.UnavailableHint = Str(unavailable["hint"]);
                    }
                    if (state.Snapshot["session"] is JsonObject sessionObj)
                    {
                        card.SessionCostUsd = Num(sessionObj["costUsd"]);
                        card.ContextPercent = Num(sessionObj["contextPercent"]);
                        card.SessionModel = Str(sessionObj["model"]);
                    }
                    if (state.Snapshot["credits"] is JsonObject creditsObj)
                    {
                        card.CreditsBalance = creditsObj["balance"]?.ToString();
                        card.CreditsUnlimited = Bool(creditsObj["unlimited"]);
                    }
                    if (state.Snapshot["windows"] is JsonArray windows)
                    {
                        foreach (var item in windows)
                        {
                            if (item is not JsonObject win) continue;
                            card.Windows.Add(new UsageWindowMessage
                            {
                                Id = Str(win["id"]) ?? "",
                                Label = Str(win["label"]) ?? Str(win["id"]) ?? "",
                                UsedPercent = Num(win["usedPercent"]) ?? 0,
                                ResetsAt = DateOf(win["resetsAt"]),
                                Reset = Bool(win["reset"]),
                                Tag = Str(win["tag"]),
                            });
                        }
                    }

                    summary.Agents.Add(card);
                }
            }

            if (_accounts is not null)
            {
                foreach (var def in _catalog.Definitions)
                {
                    var activeId = _accounts.GetActiveGlobalAccountId(def.Id);
                    foreach (var account in _accounts.GetAccounts(def))
                    {
                        summary.Accounts.Add(new AgentAccountSummaryMessage
                        {
                            Id = account.Id,
                            AgentId = account.AgentId,
                            Label = account.Label,
                            Identity = account.Identity,
                            PlanTier = account.PlanTier,
                            Origin = account.Origin.ToString().ToLowerInvariant(),
                            IsActive = string.Equals(account.Id, activeId, StringComparison.Ordinal),
                        });
                    }
                }
            }

            return summary;
        }).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<SshHostMessage>> ListSshHostsAsync() => OnUi<IReadOnlyList<SshHostMessage>>(() =>
    {
        if (_sshHosts is null) return [];
        return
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
    });

    public async Task<SshHostTestResultMessage> TestSshHostAsync(string alias, CancellationToken cancellationToken = default)
    {
        if (_sshHosts is null || _sshTester is null)
        {
            throw new RemoteException(RemoteProtocol.MethodNotFound, "SSH host testing is unavailable on this host.");
        }
        var host = await OnUi(() => _sshHosts.Current.Hosts.FirstOrDefault(h => string.Equals(h.Alias, alias, StringComparison.Ordinal))).ConfigureAwait(false)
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

    public Task<IReadOnlyList<TunnelItemMessage>> ListTunnelsAsync() => OnUi<IReadOnlyList<TunnelItemMessage>>(() =>
    {
        var items = new List<TunnelItemMessage>();
        foreach (var project in _projects.Projects)
        {
            if (string.IsNullOrWhiteSpace(project.SshHost)) continue;
            foreach (var spec in project.Tunnels)
            {
                items.Add(ToTunnelMessage(project, spec));
            }
        }
        return items;
    });

    public Task<TunnelItemMessage> CreateTunnelAsync(CreateTunnelMessage request) => OnUi(() =>
    {
        var sshHost = request.SshHost.Trim();
        if (sshHost.Length == 0 && !string.IsNullOrWhiteSpace(request.ProjectId))
        {
            sshHost = _projects.Projects.FirstOrDefault(p => p.Id == request.ProjectId)?.SshHost ?? "";
        }
        if (sshHost.Length == 0)
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, "An SSH host alias is required for a tunnel.");
        }
        var project = !string.IsNullOrWhiteSpace(request.ProjectId)
            ? _projects.Projects.FirstOrDefault(p => p.Id == request.ProjectId && !string.IsNullOrWhiteSpace(p.SshHost))
            : _projects.Projects.FirstOrDefault(p => string.Equals(p.SshHost, sshHost, StringComparison.OrdinalIgnoreCase));
        project ??= _projects.AddProject("~", sshHost, sshHost: sshHost, activate: false);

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
        _projects.AddTunnel(project, spec);
        if (request.StartImmediately && _tunnels is not null)
        {
            _tunnels.Start(project, spec);
        }
        return ToTunnelMessage(project, spec);
    });

    public Task<TunnelItemMessage> StartTunnelAsync(TunnelRefMessage request) => OnUi(() =>
    {
        var (project, spec) = FindTunnel(request);
        _tunnels?.Start(project, spec);
        return ToTunnelMessage(project, spec);
    });

    public Task<TunnelItemMessage> StopTunnelAsync(TunnelRefMessage request) => OnUi(() =>
    {
        var (project, spec) = FindTunnel(request);
        _tunnels?.Stop(spec.Id);
        return ToTunnelMessage(project, spec);
    });

    public Task DeleteTunnelAsync(TunnelRefMessage request) => OnUi(() =>
    {
        var (project, spec) = FindTunnel(request);
        _tunnels?.Stop(spec.Id);
        _projects.RemoveTunnel(project, spec.Id);
        return true;
    });

    public async Task<HostSettingsSnapshotMessage> GetHostSettingsAsync(CancellationToken cancellationToken = default)
    {
        var candidateCount = 0;
        if (_cleanup is not null)
        {
            try
            {
                var candidates = await _cleanup.InspectAllAsync(fetchRemotes: false, cancellationToken).ConfigureAwait(false);
                candidateCount = candidates.Count(c => c.IsRecommendedForManualCleanup);
            }
            catch (Exception)
            {
            }
        }

        var providerSecrets = new Dictionary<string, bool>(StringComparer.Ordinal);
        if (_providers is not null)
        {
            foreach (var p in _providers.ListProviders())
            {
                try
                {
                    providerSecrets[p.Id] = await _providers.HasSecretAsync(p.Id).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    providerSecrets[p.Id] = false;
                }
            }
        }

        return await OnUi(() => BuildHostSettingsSnapshot(candidateCount, providerSecrets)).ConfigureAwait(false);
    }

    public async Task<HostSettingsSnapshotMessage> UpdateHostSettingsAsync(UpdateHostSettingsMessage request, CancellationToken cancellationToken = default)
    {
        await OnUi(() =>
        {
            _settings.Update(model =>
            {
                // Safety guardrail: remote callers may rename the device, but never toggle LanEnabled/RelayHostEnabled remotely.
                if (request.DeviceName is not null)
                {
                    var trimmed = request.DeviceName.Trim();
                    model.Remote.DeviceName = trimmed.Length == 0 ? null : trimmed;
                }
                if (request.Theme is "system" or "light" or "dark") model.Appearance.Theme = request.Theme;
                if (UiDensityValues.IsKnown(request.Density)) model.Appearance.Density = request.Density!;
                if (request.LaunchAtLogin is { } launchAtLogin) model.Startup.LaunchAtLogin = launchAtLogin;
                if (request.StartInTray is { } startInTray) model.Startup.StartInTray = startInTray;
                if (request.CloseToTray is { } closeToTray)
                {
                    model.Tray.CloseToTray = closeToTray;
                    model.Tray.CloseAction = closeToTray ? TrayCloseActions.MinimizeToTray : TrayCloseActions.Quit;
                }
                if (request.UpdateMode is "auto" or "notify" or "off") model.Updates.Mode = request.UpdateMode;
                if (request.UpdateChannel is "stable" or "preview") model.Updates.Channel = request.UpdateChannel;
                if (request.UpdateDeferDays is { } deferDays && Octopus.Core.Updates.UpdateSettingValues.IsKnownDeferDays(deferDays))
                    model.Updates.DeferDays = deferDays;
                if (request.TerminalFontSize is { } fontSize) model.Terminal.FontSize = Math.Clamp(fontSize, 8, 28);
                if (request.ScrollbackLines is { } scrollback) model.Terminal.ScrollbackLines = Math.Clamp(scrollback, 100, 100_000);
                if (request.ClearShell == true)
                {
                    model.Terminal.Shell = null;
                }
                else if (request.Shell is not null)
                {
                    var shell = request.Shell.Trim();
                    model.Terminal.Shell = shell.Length == 0 ? null : shell;
                }
                if (request.RestoreItemsOnStartup is { } restore) model.Terminal.RestoreItemsOnStartup = restore;
                if (request.ResumeAgentsOnRestart is { } resume) model.Terminal.ResumeAgentsOnRestart = resume;
                if (request.ConfirmMultilinePaste is { } confirmPaste) model.Terminal.ConfirmMultilinePaste = confirmPaste;
                if (request.EnableShellIntegration is { } shellInt) model.Terminal.EnableShellIntegration = shellInt;
                if (request.DefaultAgentId is { } defaultAgent) model.Agents.DefaultAgentId = string.IsNullOrWhiteSpace(defaultAgent) ? null : defaultAgent;
                if (request.DefaultSurface is { } surface)
                {
                    model.Agents.DefaultSurface = string.Equals(surface, "gui", StringComparison.OrdinalIgnoreCase) ? AgentSurface.Gui : AgentSurface.Terminal;
                }
                if (request.DefaultPermission is { Length: > 0 } perm) model.Agents.DefaultPermission = perm;
                if (request.ClearDefaultModel == true)
                {
                    model.Agents.DefaultModel = null;
                }
                else if (request.DefaultModel is not null)
                {
                    var dm = request.DefaultModel.Trim();
                    model.Agents.DefaultModel = dm.Length == 0 ? null : dm;
                }
                if (!string.IsNullOrWhiteSpace(request.AcpAdapterPolicy))
                {
                    model.Agents.AcpAdapterPolicy = ParseAcpAdapterPolicy(request.AcpAdapterPolicy);
                }
                if (request.AcpEnableFormElicitation is { } acpForm) model.Agents.AcpEnableFormElicitation = acpForm;
                if (request.AcpEnableUrlElicitation is { } acpUrl) model.Agents.AcpEnableUrlElicitation = acpUrl;
                if (request.AcpEnableClientFileSystem is { } acpFs) model.Agents.AcpEnableClientFileSystem = acpFs;
                if (request.AcpEnableClientTerminal is { } acpTerm) model.Agents.AcpEnableClientTerminal = acpTerm;
                if (request.UseSystemProxy is { } proxy) model.Agents.UseSystemProxy = proxy;
                if (request.CollabEnabled is { } collab) model.Agents.Collab.Enabled = collab;
                if (!string.IsNullOrWhiteSpace(request.CollabDefaultIsolation))
                {
                    model.Agents.Collab.DefaultIsolation = ParseCollabIsolation(request.CollabDefaultIsolation);
                }
                if (request.CollabEnableTerminalBridge is { } cliBridge) model.Agents.Collab.EnableTerminalBridge = cliBridge;
                if (request.AllowRemoteHosts is { } allowRemote) model.Agents.Collab.AllowRemoteHosts = allowRemote;
                if (request.ClearWorkspaceRootDirectory == true)
                {
                    model.Workspaces.RootDirectory = null;
                }
                else if (request.WorkspaceRootDirectory is not null)
                {
                    var root = request.WorkspaceRootDirectory.Trim();
                    model.Workspaces.RootDirectory = root.Length == 0 ? null : root;
                }
                if (request.CleanupDeleteMerged is { } delMerged) model.WorkspaceCleanup.DeleteMerged = delMerged;
                if (request.CleanupDeleteMergedBranch is { } delMergedBranch) model.WorkspaceCleanup.DeleteMergedBranch = delMergedBranch;
                if (request.CleanupDeleteUnchanged is { } delUnchanged) model.WorkspaceCleanup.DeleteUnchanged = delUnchanged;
                if (request.CleanupDeleteInactive is { } delInactive) model.WorkspaceCleanup.DeleteInactive = delInactive;
                if (request.CleanupInactiveDays is { } days)
                {
                    model.WorkspaceCleanup.InactiveDays = Math.Clamp(days, WorkspaceCleanupSettings.MinInactiveDays, WorkspaceCleanupSettings.MaxInactiveDays);
                }
                if (!string.IsNullOrWhiteSpace(request.ToggleAgentId) && request.ToggleAgentEnabled is { } agentEnabled)
                {
                    if (!model.Agents.Profiles.TryGetValue(request.ToggleAgentId, out var profile))
                    {
                        model.Agents.Profiles[request.ToggleAgentId] = profile = new AgentProfile();
                    }
                    profile.Enabled = agentEnabled;
                }
                if (!string.IsNullOrWhiteSpace(request.SetAgentModelId))
                {
                    if (!model.Agents.Profiles.TryGetValue(request.SetAgentModelId, out var profile))
                    {
                        model.Agents.Profiles[request.SetAgentModelId] = profile = new AgentProfile();
                    }
                    var nextModel = request.SetAgentModelValue?.Trim();
                    profile.Model = string.IsNullOrWhiteSpace(nextModel) ? null : nextModel;
                }
                if (!string.IsNullOrWhiteSpace(request.ToggleMcpServerId) && request.ToggleMcpServerEnabled is { } mcpEnabled)
                {
                    var server = model.Agents.McpServers.FirstOrDefault(s => string.Equals(s.Id, request.ToggleMcpServerId, StringComparison.Ordinal));
                    server?.Enabled = mcpEnabled;
                }
                if (request.UpsertMcpServers is { Count: > 0 } upsertMcps)
                {
                    foreach (var incoming in upsertMcps)
                    {
                        if (string.IsNullOrWhiteSpace(incoming.Name)) continue;
                        var existing = !string.IsNullOrWhiteSpace(incoming.Id)
                            ? model.Agents.McpServers.FirstOrDefault(s => string.Equals(s.Id, incoming.Id, StringComparison.Ordinal))
                            : model.Agents.McpServers.FirstOrDefault(s => string.Equals(s.Name, incoming.Name.Trim(), StringComparison.OrdinalIgnoreCase));
                        if (existing is null)
                        {
                            existing = new McpServerRecord
                            {
                                Id = string.IsNullOrWhiteSpace(incoming.Id) ? Guid.NewGuid().ToString("N")[..12] : incoming.Id.Trim(),
                            };
                            model.Agents.McpServers.Add(existing);
                        }
                        existing.Name = incoming.Name.Trim();
                        existing.Description = string.IsNullOrWhiteSpace(incoming.Description) ? null : incoming.Description.Trim();
                        existing.Transport = McpTransportKinds.Normalize(incoming.Transport);
                        existing.Command = string.IsNullOrWhiteSpace(incoming.Command) ? null : incoming.Command.Trim();
                        existing.Args = incoming.Args is { Count: > 0 } ? [.. incoming.Args] : [];
                        existing.Url = string.IsNullOrWhiteSpace(incoming.Url) ? null : incoming.Url.Trim();
                        existing.Enabled = incoming.Enabled;
                        existing.AssignMode = McpAssignModes.Normalize(incoming.AssignMode);
                        existing.AssignedAgentIds = incoming.AssignedAgentIds is { Count: > 0 } ? [.. incoming.AssignedAgentIds] : [];
                    }
                }
                if (request.Budget is { } budget)
                {
                    model.UsageBudget.Enabled = budget.Enabled;
                    model.UsageBudget.DailyLimitUsd = budget.DailyLimitUsd is > 0 ? budget.DailyLimitUsd : null;
                    model.UsageBudget.WeeklyLimitUsd = budget.WeeklyLimitUsd is > 0 ? budget.WeeklyLimitUsd : null;
                    model.UsageBudget.MonthlyLimitUsd = budget.MonthlyLimitUsd is > 0 ? budget.MonthlyLimitUsd : null;
                    if (UsageBudgetActions.IsKnown(budget.Action)) model.UsageBudget.Action = budget.Action;
                    model.UsageBudget.FallbackModelId = string.IsNullOrWhiteSpace(budget.FallbackModelId) ? null : budget.FallbackModelId.Trim();
                }
            });

            if (request.LaunchAtLogin is { } autoStartValue && _autoStart is not null)
            {
                try { _autoStart.SetEnabled(autoStartValue); }
                catch (Exception) { }
            }
            if (!string.IsNullOrWhiteSpace(request.ToggleProviderId) && request.ToggleProviderEnabled is { } providerEnabled)
            {
                _providers?.SetEnabled(request.ToggleProviderId, providerEnabled);
            }
            return true;
        }).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(request.ToggleProviderTunnelId) && request.ToggleProviderTunnelEnabled is { } tunnelEnabled && _providers is not null)
        {
            if (_providers.Find(request.ToggleProviderTunnelId) is { } existing)
            {
                existing.AllowRemoteTunnel = tunnelEnabled;
                await _providers.SaveAsync(existing, newApiKey: null, cancellationToken).ConfigureAwait(false);
            }
        }

        if (request.UpsertProviders is { Count: > 0 } upsertProviders && _providers is not null)
        {
            foreach (var incoming in upsertProviders)
            {
                if (string.IsNullOrWhiteSpace(incoming.Name)) continue;
                var existing = !string.IsNullOrWhiteSpace(incoming.Id)
                    ? _providers.Find(incoming.Id)
                    : _providers.ListProviders().FirstOrDefault(p => string.Equals(p.Name, incoming.Name.Trim(), StringComparison.OrdinalIgnoreCase));
                var record = existing ?? new ModelProviderRecord
                {
                    Id = string.IsNullOrWhiteSpace(incoming.Id) ? Guid.NewGuid().ToString("N")[..12] : incoming.Id.Trim(),
                };
                record.Name = incoming.Name.Trim();
                record.Protocol = ParseProviderProtocol(incoming.Protocol);
                record.BaseUrl = incoming.BaseUrl?.Trim() ?? "";
                record.Enabled = incoming.Enabled;
                record.AllowRemoteTunnel = incoming.AllowRemoteTunnel;
                if (!string.IsNullOrWhiteSpace(incoming.AuthEnvPreference))
                {
                    record.AuthEnvPreference = incoming.AuthEnvPreference.Trim();
                }
                if (incoming.ModelIds is { Count: > 0 })
                {
                    record.Models = [.. incoming.ModelIds.Where(m => !string.IsNullOrWhiteSpace(m)).Select(m => new ManagedModelSpec { Id = m.Trim(), DisplayName = m.Trim() })];
                }
                await _providers.SaveAsync(record, string.IsNullOrWhiteSpace(incoming.ApiKey) ? null : incoming.ApiKey, cancellationToken).ConfigureAwait(false);
            }
        }

        if (request.SyncCoWorkProviders == true && _cowork is not null)
        {
            try
            {
                await _cowork.SyncProvidersAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Best-effort sync; still return latest host snapshot below.
            }
        }

        if (!string.IsNullOrWhiteSpace(request.TogglePluginId) && request.TogglePluginEnabled is { } pluginEnabled && _pluginManager is not null)
        {
            await _pluginManager.SetEnabledAsync(request.TogglePluginId, pluginEnabled).ConfigureAwait(false);
        }

        return await GetHostSettingsAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<CleanupRunResultMessage> RunWorkspaceCleanupAsync(CancellationToken cancellationToken = default)
    {
        if (_cleanup is null)
        {
            throw new RemoteException(RemoteProtocol.MethodNotFound, "Workspace cleanup is unavailable on this host.");
        }
        var summary = await _cleanup.RunAutoCleanupAsync(isAutomatic: false, cancellationToken).ConfigureAwait(false);
        return new CleanupRunResultMessage
        {
            RemovedCount = summary.RemovedCount,
            SkippedCount = summary.SkippedCount,
            Summary = $"Removed {summary.RemovedCount}, skipped {summary.SkippedCount} (inspected {summary.InspectedCount}).",
        };
    }

    public async Task<ConfigPreviewResponseMessage> PreviewConfigImportAsync(string archivePath, CancellationToken cancellationToken = default)
    {
        if (IsHostConfigExportDisallowed())
        {
            throw new RemoteException(RemoteMethods.NotAllowed, "host_config_export_disallowed_by_policy");
        }
        if (_configBackup is null)
        {
            throw new RemoteException(RemoteProtocol.MethodNotFound, "Remote configuration sync is unavailable on this host.");
        }
        var inspected = await _configBackup.InspectBackupAsync(archivePath, cancellationToken).ConfigureAwait(false);
        return new ConfigPreviewResponseMessage
        {
            IsValid = inspected.IsValid,
            ChecksumValid = inspected.ChecksumValid,
            ValidationError = inspected.ValidationError,
            SchemaVersion = inspected.SchemaVersion,
            CreatedAtUtc = inspected.CreatedAtUtc,
            SourceDeviceName = inspected.SourceDeviceName,
            Counts = ToCountsMessage(inspected.Counts),
            MachineLocalPaths = [.. inspected.MachineLocalPaths.Select(static p => new ConfigLocalPathMessage
            {
                Section = p.Section,
                ItemName = p.ItemName,
                Path = p.Path,
                Kind = p.Kind,
            })],
            ReauthorizationItems = [.. inspected.ReauthorizationItems.Select(static r => new ConfigReauthItemMessage
            {
                Category = r.Category,
                Id = r.Id,
                DisplayName = r.DisplayName,
                Reason = r.Reason,
            })],
        };
    }

    public async Task<ConfigApplyResponseMessage> ApplyConfigImportAsync(
        string archivePath,
        ConfigApplyRequestMessage request,
        CancellationToken cancellationToken = default)
    {
        if (IsHostConfigExportDisallowed())
        {
            throw new RemoteException(RemoteMethods.NotAllowed, "host_config_export_disallowed_by_policy");
        }
        if (_configBackup is null)
        {
            throw new RemoteException(RemoteProtocol.MethodNotFound, "Remote configuration sync is unavailable on this host.");
        }

        var mode = string.Equals(request.Mode, "overwrite", StringComparison.OrdinalIgnoreCase)
            ? Octopus.Storage.BackupRestoreMode.Overwrite
            : Octopus.Storage.BackupRestoreMode.Merge;
        var filter = ToBackupSectionFilter(request.Sections);

        // Defense in depth: always preserve host identity (Remote.*, Workspaces.RootDirectory, Terminal.Shell)
        // when applying a pushed configuration snapshot over the network.
        var options = new Octopus.Storage.BackupRestoreOptions(mode, filter, PreserveHostIdentity: true);
        var result = await _configBackup.RestoreBackupAsync(archivePath, options, cancellationToken).ConfigureAwait(false);

        if (result.Success)
        {
            if (filter.Projects)
            {
                try { await _projects.LoadAsync().ConfigureAwait(false); }
                catch (Exception) { }
            }
            if (filter.Settings || filter.AgentDefinitions || filter.Providers)
            {
                AgentCatalogChanged?.Invoke();
            }
            Changed?.Invoke();
        }

        return new ConfigApplyResponseMessage
        {
            Success = result.Success,
            Mode = mode == Octopus.Storage.BackupRestoreMode.Overwrite ? "overwrite" : "merge",
            Error = result.Error,
            RestoredCounts = ToCountsMessage(result.RestoredCounts),
            MachineLocalPaths = [.. result.MachineLocalPaths.Select(static p => new ConfigLocalPathMessage
            {
                Section = p.Section,
                ItemName = p.ItemName,
                Path = p.Path,
                Kind = p.Kind,
            })],
            ReauthorizationItems = [.. result.ReauthorizationItems.Select(static r => new ConfigReauthItemMessage
            {
                Category = r.Category,
                Id = r.Id,
                DisplayName = r.DisplayName,
                Reason = r.Reason,
            })],
        };
    }

    private static Octopus.Storage.BackupSectionFilter ToBackupSectionFilter(ConfigSectionFilterMessage? dto) => dto is null
        ? Octopus.Storage.BackupSectionFilter.PortableDefaults
        : new Octopus.Storage.BackupSectionFilter(
            Settings: dto.Settings,
            Providers: dto.Providers,
            AgentDefinitions: dto.AgentDefinitions,
            Plugins: dto.Plugins,
            Projects: dto.Projects,
            Accounts: dto.Accounts,
            Sandboxes: dto.Sandboxes,
            Bots: dto.Bots,
            BotGroups: dto.BotGroups);

    private static ConfigSectionCountsMessage ToCountsMessage(Octopus.Storage.BackupSectionCounts counts) => new()
    {
        Projects = counts.Projects,
        ProjectGroups = counts.ProjectGroups,
        Workspaces = counts.Workspaces,
        Tunnels = counts.Tunnels,
        AgentDefinitions = counts.AgentDefinitions,
        Providers = counts.Providers,
        PinnedPresets = counts.PinnedPresets,
        Accounts = counts.Accounts,
        Bots = counts.Bots,
        BotConnectors = counts.BotConnectors,
        BotGroups = counts.BotGroups,
        Plugins = counts.Plugins,
        Sandboxes = counts.Sandboxes,
        McpServers = counts.McpServers,
        AcpMcpServers = counts.AcpMcpServers,
    };

    private (Project Project, TunnelSpec Spec) FindTunnel(TunnelRefMessage request)
    {
        var project = _projects.Projects.FirstOrDefault(p => p.Id == request.ProjectId)
            ?? throw new RemoteException(RemoteMethods.NotFound, "Project not found.");
        var spec = project.Tunnels.FirstOrDefault(t => t.Id == request.TunnelId)
            ?? throw new RemoteException(RemoteMethods.NotFound, "Tunnel not found.");
        return (project, spec);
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

    private HostSettingsSnapshotMessage BuildHostSettingsSnapshot(int cleanupCandidates, Dictionary<string, bool> providerSecrets)
    {
        var cfg = _settings.Current;
        var isHeadless = Avalonia.Application.Current?.ApplicationLifetime is null;
        var snapshot = new HostSettingsSnapshotMessage
        {
            DeviceName = string.IsNullOrWhiteSpace(cfg.Remote.DeviceName) ? Environment.MachineName : cfg.Remote.DeviceName!.Trim(),
            AppVersion = AppVersion,
            Platform = $"{RuntimeInformation.OSDescription.Trim()} ({RuntimeInformation.ProcessArchitecture})",
            IsHeadless = isHeadless,
            DataDirectory = _appPaths?.DataDirectory,
            LanEnabled = cfg.Remote.LanEnabled,
            LanPort = cfg.Remote.LanPort,
            RelayHostEnabled = cfg.Remote.RelayHostEnabled,
            Theme = cfg.Appearance.Theme,
            Density = cfg.Appearance.Density,
            Language = cfg.Appearance.Language,
            LaunchAtLogin = cfg.Startup.LaunchAtLogin,
            StartInTray = cfg.Startup.StartInTray,
            CloseToTray = cfg.Tray.EffectiveCloseAction() == TrayCloseActions.MinimizeToTray,
            UpdateMode = cfg.Updates.Mode,
            UpdateChannel = cfg.Updates.Channel ?? "stable",
            UpdateDeferDays = cfg.Updates.DeferDays,
            TerminalFontSize = cfg.Terminal.FontSize,
            ScrollbackLines = cfg.Terminal.ScrollbackLines,
            Shell = cfg.Terminal.Shell ?? _shells.GetDefaultShell().Name,
            AvailableShells = [.. _shells.GetAvailableShells().Select(s => s.Name)],
            RestoreItemsOnStartup = cfg.Terminal.RestoreItemsOnStartup,
            ResumeAgentsOnRestart = cfg.Terminal.ResumeAgentsOnRestart,
            ConfirmMultilinePaste = cfg.Terminal.ConfirmMultilinePaste,
            EnableShellIntegration = cfg.Terminal.EnableShellIntegration,
            DefaultAgentId = cfg.Agents.DefaultAgentId,
            DefaultSurface = cfg.Agents.DefaultSurface == AgentSurface.Gui ? "gui" : "terminal",
            DefaultPermission = cfg.Agents.DefaultPermission,
            DefaultModel = cfg.Agents.DefaultModel,
            AcpAdapterPolicy = FormatAcpAdapterPolicy(cfg.Agents.AcpAdapterPolicy),
            AcpEnableFormElicitation = cfg.Agents.AcpEnableFormElicitation,
            AcpEnableUrlElicitation = cfg.Agents.AcpEnableUrlElicitation,
            AcpEnableClientFileSystem = cfg.Agents.AcpEnableClientFileSystem,
            AcpEnableClientTerminal = cfg.Agents.AcpEnableClientTerminal,
            UseSystemProxy = cfg.Agents.UseSystemProxy,
            CollabEnabled = cfg.Agents.Collab.Enabled,
            CollabDefaultIsolation = FormatCollabIsolation(cfg.Agents.Collab.DefaultIsolation),
            CollabEnableTerminalBridge = cfg.Agents.Collab.EnableTerminalBridge,
            AllowRemoteHosts = cfg.Agents.Collab.AllowRemoteHosts,
            WorkspaceRootDirectory = cfg.Workspaces.RootDirectory,
            CleanupDeleteMerged = cfg.WorkspaceCleanup.DeleteMerged,
            CleanupDeleteMergedBranch = cfg.WorkspaceCleanup.DeleteMergedBranch,
            CleanupDeleteUnchanged = cfg.WorkspaceCleanup.DeleteUnchanged,
            CleanupDeleteInactive = cfg.WorkspaceCleanup.DeleteInactive,
            CleanupInactiveDays = cfg.WorkspaceCleanup.InactiveDays,
            CleanupCandidateCount = cleanupCandidates,
            CleanupLastSummary = _cleanup?.LastRun is { } run
                ? $"{run.CompletedAt:HH:mm} · -{run.RemovedCount} / {run.InspectedCount}"
                : null,
            Budget = new HostBudgetSettingsMessage
            {
                Enabled = cfg.UsageBudget.Enabled,
                DailyLimitUsd = cfg.UsageBudget.DailyLimitUsd,
                WeeklyLimitUsd = cfg.UsageBudget.WeeklyLimitUsd,
                MonthlyLimitUsd = cfg.UsageBudget.MonthlyLimitUsd,
                Action = cfg.UsageBudget.EffectiveAction(),
                FallbackModelId = cfg.UsageBudget.FallbackModelId,
            },
        };

        foreach (var def in _catalog.Definitions)
        {
            var inst = _scanner.Find(def.Id);
            var profile = cfg.Agents.ProfileOf(def.Id);
            snapshot.Agents.Add(new HostAgentSettingMessage
            {
                Id = def.Id,
                Name = def.Name,
                Installed = inst is not null,
                Version = inst?.Version,
                Enabled = profile.Enabled,
                DefaultModel = profile.Model,
                DefaultEffort = profile.Effort,
                Surface = profile.Surface?.ToString().ToLowerInvariant(),
                SupportsAcp = def.SupportsAcp,
            });
        }

        if (_providers is not null)
        {
            foreach (var p in _providers.ListProviders())
            {
                snapshot.Providers.Add(new HostProviderSummaryMessage
                {
                    Id = p.Id,
                    Name = p.Name,
                    Protocol = ProviderProtocolNames.ToConfigName(p.Protocol),
                    BaseUrl = p.BaseUrl,
                    Enabled = p.Enabled,
                    HasSecret = providerSecrets.GetValueOrDefault(p.Id),
                    ModelCount = p.Models.Count,
                    AllowRemoteTunnel = p.AllowRemoteTunnel,
                });
            }
        }

        foreach (var mcp in cfg.Agents.McpServers)
        {
            snapshot.McpServers.Add(new HostMcpServerMessage
            {
                Id = mcp.Id,
                Name = mcp.Name,
                Description = mcp.Description,
                Transport = McpTransportKinds.Normalize(mcp.Transport),
                Command = mcp.Command,
                Args = [.. mcp.Args],
                Url = mcp.Url,
                Enabled = mcp.Enabled,
                AssignMode = McpAssignModes.Normalize(mcp.AssignMode),
                AssignedAgentIds = [.. mcp.AssignedAgentIds],
            });
        }

        if (_sshHosts is not null)
        {
            foreach (var h in _sshHosts.Current.Hosts)
            {
                snapshot.SshHosts.Add(new SshHostMessage
                {
                    Alias = h.Alias,
                    HostName = h.HostName,
                    User = h.User,
                    Port = h.Port,
                    Protocol = h.Protocol.ToString().ToLowerInvariant(),
                    Editable = h.Editable,
                });
            }
        }

        if (_pluginCatalog is not null)
        {
            foreach (var pkg in _pluginCatalog.Packages)
            {
                var host = _pluginManager?.Find(pkg.Id);
                snapshot.Plugins.Add(new HostPluginSummaryMessage
                {
                    Id = pkg.Id,
                    Name = pkg.Manifest?.Name ?? pkg.Id,
                    Version = pkg.Manifest?.Version ?? "",
                    Source = pkg.Source.ToString().ToLowerInvariant(),
                    Enabled = pkg.Status == PluginStatus.Enabled,
                    State = host?.State.ToString().ToLowerInvariant() ?? pkg.Status.ToString().ToLowerInvariant(),
                    LastError = host?.LastError,
                });
            }
        }

        return snapshot;
    }

    private static string FormatAcpAdapterPolicy(AcpAdapterPolicy policy) => policy switch
    {
        AcpAdapterPolicy.NativeOnly => "native_only",
        AcpAdapterPolicy.ManagedRegistry => "managed_registry",
        _ => "use_local_runners",
    };

    private static AcpAdapterPolicy ParseAcpAdapterPolicy(string value) => value.Trim().ToLowerInvariant() switch
    {
        "native_only" or "nativeonly" => AcpAdapterPolicy.NativeOnly,
        "managed_registry" or "managedregistry" => AcpAdapterPolicy.ManagedRegistry,
        _ => AcpAdapterPolicy.UseLocalRunners,
    };

    private static string FormatCollabIsolation(CollabIsolationMode mode) => mode switch
    {
        CollabIsolationMode.Worktree => "worktree",
        CollabIsolationMode.ReadOnly => "read_only",
        _ => "shared",
    };

    private static CollabIsolationMode ParseCollabIsolation(string value) => value.Trim().ToLowerInvariant() switch
    {
        "worktree" => CollabIsolationMode.Worktree,
        "read_only" or "readonly" => CollabIsolationMode.ReadOnly,
        _ => CollabIsolationMode.Shared,
    };

    private static ProviderProtocol ParseProviderProtocol(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "openairesponses" or "openai_responses" => ProviderProtocol.OpenAIResponses,
        "openaichat" or "openai_chat" => ProviderProtocol.OpenAIChat,
        "gemini" => ProviderProtocol.Gemini,
        "geminiofficialkey" or "gemini_official_key" => ProviderProtocol.GeminiOfficialKey,
        _ => ProviderProtocol.Anthropic,
    };

    private static string? Str(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;
    private static double? Num(JsonNode? node) => node is JsonValue v && v.TryGetValue<double>(out var d) ? d : null;
    private static bool Bool(JsonNode? node) => node is JsonValue v && v.TryGetValue<bool>(out var b) && b;
    private static DateTimeOffset? DateOf(JsonNode? node) =>
        Str(node) is { } s && DateTimeOffset.TryParse(s, out var parsed) ? parsed : null;
}

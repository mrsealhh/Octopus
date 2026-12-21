using Octopus.Core.Settings;

namespace Octopus.Storage;

internal static class SettingsNormalizer
{
    public static AppSettingsModel Normalize(AppSettingsModel? settings)
    {
        settings ??= new AppSettingsModel();
        settings.Appearance ??= new();
        settings.Sidebar ??= new();
        settings.RightPanel ??= new();
        settings.RightPanel.PluginPanelOrder = NormalizeDistinctStringList(settings.RightPanel.PluginPanelOrder);
        settings.Terminal ??= new();
        settings.Terminal.LineHeight = TerminalSettings.NormalizeLineHeight(settings.Terminal.LineHeight);
        settings.Agents ??= new();
        settings.Updates ??= new();
        settings.Tray ??= new();
        settings.Notifications ??= new();
        settings.Startup ??= new();
        settings.Power ??= new();
        settings.Power.PreventSleep = PreventSleepModes.Normalize(settings.Power.PreventSleep);
        settings.Remote ??= new();
        settings.Workspaces ??= new();
        settings.Workspaces.RootDirectory = string.IsNullOrWhiteSpace(settings.Workspaces.RootDirectory)
            ? null
            : settings.Workspaces.RootDirectory.Trim();
        settings.WorkspaceCleanup ??= new();
        settings.Experiments ??= new();
        settings.InlineAi ??= new();
        settings.InlineAi.AutoCompleteDebounceMs = InlineAiSettings.NormalizeDebounceMs(settings.InlineAi.AutoCompleteDebounceMs);
        settings.StarPrompt ??= new();
        settings.StarPrompt.ActiveDaysCount = Math.Max(0, settings.StarPrompt.ActiveDaysCount);
        settings.StarPrompt.CompletedAgentTurns = Math.Max(0, settings.StarPrompt.CompletedAgentTurns);
        settings.StarPrompt.SessionStartCount = Math.Max(0, settings.StarPrompt.SessionStartCount);
        settings.StarPrompt.PromptCount = Math.Max(0, settings.StarPrompt.PromptCount);
        if (string.IsNullOrWhiteSpace(settings.StarPrompt.LastActiveDate))
            settings.StarPrompt.LastActiveDate = null;
        settings.CoWorkPrompt ??= new();
        settings.Onboarding ??= new();
        if (string.IsNullOrWhiteSpace(settings.Onboarding.LayoutPreset))
            settings.Onboarding.LayoutPreset = null;
        else
            settings.Onboarding.LayoutPreset = settings.Onboarding.LayoutPreset.Trim();
        if (string.IsNullOrWhiteSpace(settings.Onboarding.ProjectId))
            settings.Onboarding.ProjectId = null;
        if (string.IsNullOrWhiteSpace(settings.Onboarding.AgentId))
            settings.Onboarding.AgentId = null;
        if (string.IsNullOrWhiteSpace(settings.Onboarding.BackendRef))
            settings.Onboarding.BackendRef = null;
        settings.CoWorkPrompt.PromptCount = Math.Max(0, settings.CoWorkPrompt.PromptCount);
        if (string.IsNullOrWhiteSpace(settings.CoWorkPrompt.AccountId))
            settings.CoWorkPrompt.AccountId = null;
        settings.WorkspaceCleanup.InactiveDays = settings.WorkspaceCleanup.InactiveDays <= 0
            ? WorkspaceCleanupSettings.DefaultInactiveDays
            : Math.Clamp(settings.WorkspaceCleanup.InactiveDays, WorkspaceCleanupSettings.MinInactiveDays, WorkspaceCleanupSettings.MaxInactiveDays);
        settings.WorkspaceCleanup.CheckIntervalMinutes = settings.WorkspaceCleanup.CheckIntervalMinutes <= 0
            ? WorkspaceCleanupSettings.DefaultCheckIntervalMinutes
            : Math.Clamp(settings.WorkspaceCleanup.CheckIntervalMinutes, WorkspaceCleanupSettings.MinCheckIntervalMinutes, WorkspaceCleanupSettings.MaxCheckIntervalMinutes);
        settings.WorkspaceCleanup.UnchangedGraceHours = settings.WorkspaceCleanup.UnchangedGraceHours < 0
            ? WorkspaceCleanupSettings.DefaultUnchangedGraceHours
            : Math.Clamp(settings.WorkspaceCleanup.UnchangedGraceHours, 0, WorkspaceCleanupSettings.MaxUnchangedGraceHours);
        if (!UiDensityValues.IsKnown(settings.Appearance.Density))
            settings.Appearance.Density = UiDensityValues.Compact;
        settings.Appearance.FontFamily = AppearanceSettings.NormalizeFontFamily(settings.Appearance.FontFamily);
        settings.Appearance.FontSize = AppearanceSettings.NormalizeFontSize(settings.Appearance.FontSize);
        settings.ComposerSendShortcut = ComposerSendShortcuts.Normalize(settings.ComposerSendShortcut);
        // 0 is allowed: the system then picks a free port (tests, and a second instance on one machine).
        if (settings.Remote.LanPort is < 0 or > 65535) settings.Remote.LanPort = Octopus.Core.Settings.RemoteSettings.DefaultLanPort;
        if (!Octopus.Core.Updates.UpdateSettingValues.IsKnownMode(settings.Updates.Mode))
            settings.Updates.Mode = Octopus.Core.Updates.UpdateSettingValues.Auto;
        if (!Octopus.Core.Updates.UpdateSettingValues.IsKnownChannel(settings.Updates.Channel))
            settings.Updates.Channel = null;
        settings.Updates.DeferDays = Octopus.Core.Updates.UpdateSettingValues.NormalizeDeferDays(settings.Updates.DeferDays);
        var customizations = settings.Agents.Customizations ??= new();
        customizations.SkillLocations ??= [];
        customizations.SkillLocations.RemoveAll(l => l is null || string.IsNullOrWhiteSpace(l.Path));
        customizations.AgentFileLocations ??= [];
        customizations.AgentFileLocations.RemoveAll(l => l is null || string.IsNullOrWhiteSpace(l.Path));
        customizations.SyncTargets ??= [];
        customizations.SyncTargets.RemoveAll(string.IsNullOrWhiteSpace);
        settings.Agents.Profiles ??= [];
        settings.Agents.ExpansionStates ??= [];
        settings.Agents.AcpMcpServers ??= [];
        settings.Agents.AcpMcpServers.RemoveAll(s => s is null);
        foreach (var mcp in settings.Agents.AcpMcpServers)
        {
            mcp.Args ??= [];
            mcp.Env = NormalizeStringDictionary(mcp.Env);
            mcp.Headers = NormalizeStringDictionary(mcp.Headers);
        }
        settings.Agents.McpServers ??= [];
        settings.Agents.McpServers.RemoveAll(s => s is null);
        foreach (var mcp in settings.Agents.McpServers)
        {
            if (string.IsNullOrWhiteSpace(mcp.Id)) mcp.Id = Guid.NewGuid().ToString("N")[..12];
            else mcp.Id = mcp.Id.Trim();
            mcp.Args ??= [];
            mcp.Env = NormalizeStringDictionary(mcp.Env);
            mcp.Headers = NormalizeStringDictionary(mcp.Headers);
            mcp.AssignedAgentIds ??= [];
        }
        foreach (var key in settings.Agents.Profiles.Where(p => p.Value is null).Select(p => p.Key).ToList())
            settings.Agents.Profiles[key] = new();
        foreach (var profile in settings.Agents.Profiles.Values)
        {
            profile.ExtraArgs ??= [];
            profile.Env ??= [];
            profile.Features ??= [];
        }
        settings.Sidebar.Width = Clamp(settings.Sidebar.Width, 200, 480);
        settings.Sidebar.ProjectStatusFilters = NormalizeProjectStatusFilters(settings.Sidebar.ProjectStatusFilters);
        settings.Terminal.FontSize = Clamp(settings.Terminal.FontSize, 8, 32);
        settings.Terminal.ScrollbackLines = (int)Clamp(settings.Terminal.ScrollbackLines, 100, 100_000);
        settings.ShortcutOverrides = NormalizeShortcutOverrides(settings.ShortcutOverrides);
        settings.TrustedTeamConfigHashes = NormalizeTrustedTeamConfigHashes(settings.TrustedTeamConfigHashes);
        return settings;
    }

    private static Dictionary<string, SessionStatusFilter> NormalizeProjectStatusFilters(Dictionary<string, SessionStatusFilter>? source)
    {
        var result = new Dictionary<string, SessionStatusFilter>(StringComparer.Ordinal);
        if (source is null) return result;
        foreach (var (key, value) in source)
        {
            if (string.IsNullOrWhiteSpace(key)) continue;
            if (!Enum.IsDefined(value) || value == SessionStatusFilter.All) continue;
            result[key.Trim()] = value;
        }
        return result;
    }

    private static Dictionary<string, string> NormalizeTrustedTeamConfigHashes(Dictionary<string, string>? source)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (source is null) return result;
        foreach (var (key, value) in source)
        {
            if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(value)) continue;
            result[key.Trim()] = value.Trim().ToLowerInvariant();
        }
        return result;
    }

    private static Dictionary<string, string> NormalizeShortcutOverrides(Dictionary<string, string>? source)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (source is null) return result;
        foreach (var (key, value) in source)
        {
            if (string.IsNullOrWhiteSpace(key)) continue;
            result[key.Trim()] = (value ?? "").Trim();
        }
        return result;
    }

    private static Dictionary<string, string> NormalizeStringDictionary(Dictionary<string, string>? source)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (source is null) return result;
        foreach (var (key, value) in source)
        {
            if (string.IsNullOrWhiteSpace(key)) continue;
            result[key] = value ?? "";
        }
        return result;
    }

    private static List<string> NormalizeDistinctStringList(List<string>? source)
    {
        List<string> result = [];
        if (source is null) return result;
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (var item in source)
        {
            if (string.IsNullOrWhiteSpace(item)) continue;
            var trimmed = item.Trim();
            if (seen.Add(trimmed)) result.Add(trimmed);
        }
        return result;
    }

    private static double Clamp(double value, double min, double max) =>
        double.IsNaN(value) ? min : Math.Clamp(value, min, max);
}

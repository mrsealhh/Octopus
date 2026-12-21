using System.Text.Json.Nodes;
using Octopus.Core.Plugins;
using Octopus.Plugins.Runtime;
using Octopus.Storage;

namespace Octopus.App.Plugins.Live;

/// <summary>
/// Bridges plugin-contributed bottom status bar items (<c>statusBar.*</c>) and header indicators (<c>indicators.*</c>)
/// directly to <see cref="AwPluginStatusBar"/> and live declarative popover surfaces.
/// </summary>
public sealed class AwPluginStatusBarHost
{
    public const int MaxStatusBarItemsPerPlugin = 4;
    public const int MaxIndicatorsPerPlugin = 4;
    public const int MaxTextLength = 72;

    private readonly AwPluginSurfaceHub _surfaces;
    private readonly ISettingsStore _settings;
    private readonly Lock _gate = new();
    private readonly List<LiveStatusBarEntry> _statusItems = [];
    private readonly List<LiveIndicatorEntry> _indicators = [];

    public AwPluginStatusBarHost(AwPluginSurfaceHub surfaces, ISettingsStore settings)
    {
        ArgumentNullException.ThrowIfNull(surfaces);
        ArgumentNullException.ThrowIfNull(settings);
        _surfaces = surfaces;
        _settings = settings;
    }

    public event EventHandler? Changed;

    public event EventHandler? IndicatorsChanged;

    /// <summary>Visible status bar items projected directly into <see cref="AwPluginStatusBarItem"/> records for <see cref="AwPluginStatusBar"/>.</summary>
    public IReadOnlyList<AwPluginStatusBarItem> VisibleItems
    {
        get
        {
            lock (_gate)
            {
                return _statusItems
                    .Where(static i => i.IsShown && (!string.IsNullOrEmpty(i.Text) || !string.IsNullOrEmpty(i.Icon)))
                    .OrderBy(static i => i.Order)
                    .ThenBy(static i => i.Plugin.Id, StringComparer.Ordinal)
                    .ThenBy(static i => i.Id, StringComparer.Ordinal)
                    .Select(ToAwItem)
                    .ToArray();
            }
        }
    }

    /// <summary>All created status bar items (including currently hidden ones).</summary>
    public IReadOnlyList<AwPluginStatusBarItem> AllItems
    {
        get
        {
            lock (_gate)
            {
                return _statusItems
                    .OrderBy(static i => i.Order)
                    .ThenBy(static i => i.Plugin.Id, StringComparer.Ordinal)
                    .ThenBy(static i => i.Id, StringComparer.Ordinal)
                    .Select(ToAwItem)
                    .ToArray();
            }
        }
    }

    /// <summary>Live header/top-bar indicators contributed via <c>octopus.indicators</c> (e.g. <c>octopus.agent-usage</c>).</summary>
    public IReadOnlyList<AwPluginIndicatorSnapshot> Indicators
    {
        get
        {
            var lang = AwPluginLiveHelpers.LanguageOf(_settings);
            lock (_gate)
            {
                return _indicators
                    .OrderBy(static i => i.Plugin.Id, StringComparer.Ordinal)
                    .ThenBy(static i => i.Id, StringComparer.Ordinal)
                    .Select(i => new AwPluginIndicatorSnapshot(
                        i.Id,
                        i.Plugin.Id,
                        i.Contribution.Localized.Pick(lang, "title") ?? i.Contribution.Title ?? i.Id,
                        i.Text,
                        AwPluginLiveHelpers.NormalizeIconName(i.Icon),
                        i.Tooltip,
                        i.Level,
                        i.Value,
                        i.Visible))
                    .ToArray();
            }
        }
    }

    /// <summary>Creates an <see cref="AwPluginStatusBar"/> component wired to this host's visible items and click handler.</summary>
    public AwPluginStatusBar CreateStatusBarComponent(Action<AwPluginLiveSurface>? onPopoverOpened = null) => new()
    {
        Items = VisibleItems,
        OnItemClicked = item =>
        {
            _ = HandleClickForComponentAsync(item.Id, onPopoverOpened);
        },
    };

    public void CreateStatusBarItem(PluginHost plugin, string id)
    {
        var contribution = plugin.Manifest.Contributes.StatusBar.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.Ordinal));
        if (contribution is null)
        {
            plugin.Write(PluginLogLevel.Warn, $"Status bar item \"{id}\" is not declared under contributes.statusBar; it is not shown.");
            return;
        }

        var added = false;
        lock (_gate)
        {
            if (_statusItems.Any(i => string.Equals(i.Plugin.Id, plugin.Id, StringComparison.Ordinal) && string.Equals(i.Id, id, StringComparison.Ordinal)))
            {
                return;
            }

            if (_statusItems.Count(i => string.Equals(i.Plugin.Id, plugin.Id, StringComparison.Ordinal)) >= MaxStatusBarItemsPerPlugin)
            {
                return;
            }

            _statusItems.Add(new LiveStatusBarEntry(plugin, contribution));
            added = true;
        }

        if (added)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public void UpdateStatusBarItem(PluginHost plugin, string id, JsonObject state)
    {
        var changed = false;
        lock (_gate)
        {
            var entry = _statusItems.FirstOrDefault(i =>
                string.Equals(i.Plugin.Id, plugin.Id, StringComparison.Ordinal)
                && string.Equals(i.Id, id, StringComparison.Ordinal));
            if (entry is not null)
            {
                changed = entry.ApplyUpdate(state);
            }
        }

        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public void RemoveStatusBarItem(PluginHost plugin, string id)
    {
        var removed = false;
        lock (_gate)
        {
            var idx = _statusItems.FindIndex(i =>
                string.Equals(i.Plugin.Id, plugin.Id, StringComparison.Ordinal)
                && string.Equals(i.Id, id, StringComparison.Ordinal));
            if (idx >= 0)
            {
                _statusItems.RemoveAt(idx);
                removed = true;
            }
        }

        if (removed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public void CreateIndicator(PluginHost plugin, string id)
    {
        var contribution = plugin.Manifest.Contributes.Indicators.FirstOrDefault(i => string.Equals(i.Id, id, StringComparison.Ordinal));
        if (contribution is null)
        {
            plugin.Write(PluginLogLevel.Warn, $"Indicator \"{id}\" is not declared under contributes.indicators; it is not shown.");
            return;
        }

        var added = false;
        lock (_gate)
        {
            if (_indicators.Any(i => string.Equals(i.Plugin.Id, plugin.Id, StringComparison.Ordinal) && string.Equals(i.Id, id, StringComparison.Ordinal)))
            {
                return;
            }

            if (_indicators.Count(i => string.Equals(i.Plugin.Id, plugin.Id, StringComparison.Ordinal)) >= MaxIndicatorsPerPlugin)
            {
                return;
            }

            _indicators.Add(new LiveIndicatorEntry(plugin, contribution));
            added = true;
        }

        if (added)
        {
            IndicatorsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void UpdateIndicator(PluginHost plugin, string id, JsonObject state)
    {
        var changed = false;
        lock (_gate)
        {
            var entry = _indicators.FirstOrDefault(i =>
                string.Equals(i.Plugin.Id, plugin.Id, StringComparison.Ordinal)
                && string.Equals(i.Id, id, StringComparison.Ordinal));
            if (entry is not null)
            {
                changed = entry.ApplyUpdate(state);
            }
        }

        if (changed)
        {
            IndicatorsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void RemoveIndicator(PluginHost plugin, string id)
    {
        var removed = false;
        lock (_gate)
        {
            var idx = _indicators.FindIndex(i =>
                string.Equals(i.Plugin.Id, plugin.Id, StringComparison.Ordinal)
                && string.Equals(i.Id, id, StringComparison.Ordinal));
            if (idx >= 0)
            {
                _indicators.RemoveAt(idx);
                removed = true;
            }
        }

        if (removed)
        {
            IndicatorsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void RemoveAll(PluginHost plugin)
    {
        var statusRemoved = false;
        var indicatorRemoved = false;
        lock (_gate)
        {
            statusRemoved = _statusItems.RemoveAll(i => string.Equals(i.Plugin.Id, plugin.Id, StringComparison.Ordinal)) > 0;
            indicatorRemoved = _indicators.RemoveAll(i => string.Equals(i.Plugin.Id, plugin.Id, StringComparison.Ordinal)) > 0;
        }

        if (statusRemoved)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }

        if (indicatorRemoved)
        {
            IndicatorsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Clicks a live status bar item (<c>statusBar.click:&lt;id&gt;</c>). When the plugin provides a popover,
    /// returns a live <see cref="AwPluginLiveSurface"/> wired to <see cref="AwPluginSurfaceHub"/>.
    /// </summary>
    public async Task<AwPluginLiveSurface?> ClickStatusBarItemAsync(string itemId, CancellationToken cancellationToken = default)
    {
        PluginHost? plugin;
        string title;
        lock (_gate)
        {
            var entry = _statusItems.FirstOrDefault(i => string.Equals(i.Id, itemId, StringComparison.Ordinal));
            if (entry is null)
            {
                return null;
            }

            plugin = entry.Plugin;
            title = AwPluginLiveHelpers.StatusBarTitleOf(entry.Contribution, AwPluginLiveHelpers.LanguageOf(_settings));
        }

        var json = await _surfaces.InvokeQuietlyAsync(
            plugin,
            $"statusBar.click:{itemId}",
            new JsonArray(),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json) || JsonNode.Parse(json) is not JsonObject result || result["tree"] is not { } tree)
        {
            return null;
        }

        var instanceId = AwPluginLiveHelpers.Str(result, "instanceId") ?? $"statusBar:{itemId}";
        return new AwPluginLiveSurface(_surfaces, plugin, itemId, instanceId, title, tree);
    }

    /// <summary>
    /// Clicks a live indicator (<c>indicator.click:&lt;id&gt;</c>). When the plugin provides a popover,
    /// returns a live <see cref="AwPluginLiveSurface"/> wired to <see cref="AwPluginSurfaceHub"/>.
    /// </summary>
    public async Task<AwPluginLiveSurface?> ClickIndicatorAsync(string indicatorId, CancellationToken cancellationToken = default)
    {
        PluginHost? plugin;
        string title;
        lock (_gate)
        {
            var entry = _indicators.FirstOrDefault(i => string.Equals(i.Id, indicatorId, StringComparison.Ordinal));
            if (entry is null)
            {
                return null;
            }

            plugin = entry.Plugin;
            var lang = AwPluginLiveHelpers.LanguageOf(_settings);
            title = entry.Contribution.Localized.Pick(lang, "title") ?? entry.Contribution.Title ?? indicatorId;
        }

        var json = await _surfaces.InvokeQuietlyAsync(
            plugin,
            $"indicator.click:{indicatorId}",
            new JsonArray(),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json) || JsonNode.Parse(json) is not JsonObject result || result["tree"] is not { } tree)
        {
            return null;
        }

        var instanceId = AwPluginLiveHelpers.Str(result, "instanceId") ?? $"indicator:{indicatorId}";
        return new AwPluginLiveSurface(_surfaces, plugin, indicatorId, instanceId, title, tree);
    }

    private async Task HandleClickForComponentAsync(string itemId, Action<AwPluginLiveSurface>? onPopoverOpened)
    {
        var surface = await ClickStatusBarItemAsync(itemId).ConfigureAwait(false);
        if (surface is not null)
        {
            onPopoverOpened?.Invoke(surface);
        }
    }

    private static AwPluginStatusBarItem ToAwItem(LiveStatusBarEntry entry)
    {
        var alignment = entry.Contribution.Alignment == StatusBarAlignment.Left
            ? AwPluginStatusBarAlignment.Left
            : AwPluginStatusBarAlignment.Right;
        // AwPluginStatusBar sorts descending by Priority; invert manifest Order so smaller order appears first.
        var priority = 10_000 - entry.Order;
        return new AwPluginStatusBarItem(
            Id: entry.Id,
            PluginId: entry.Plugin.Id,
            Text: entry.Text ?? string.Empty,
            IconName: AwPluginLiveHelpers.NormalizeIconName(entry.Icon),
            Tooltip: entry.Tooltip,
            CommandId: null,
            Alignment: alignment,
            Priority: priority,
            Tone: AwPluginLiveHelpers.ParseBadgeVariant(entry.Level));
    }

    private static string? TrimText(string? text) =>
        text is { Length: > MaxTextLength } ? text[..(MaxTextLength - 1)] + "…" : text;

    private sealed class LiveStatusBarEntry(PluginHost plugin, StatusBarContribution contribution)
    {
        public PluginHost Plugin { get; } = plugin;

        public StatusBarContribution Contribution { get; } = contribution;

        public string Id => Contribution.Id;

        public int Order => Contribution.Order;

        public string? Text { get; private set; }

        public string? Icon { get; private set; } = contribution.Icon;

        public string? Tooltip { get; private set; }

        public string? Level { get; private set; }

        public bool IsShown { get; private set; } = true;

        public bool ApplyUpdate(JsonObject state)
        {
            var changed = false;
            if (state.ContainsKey("text"))
            {
                var next = TrimText(AwPluginLiveHelpers.Str(state, "text"));
                if (!string.Equals(Text, next, StringComparison.Ordinal))
                {
                    Text = next;
                    changed = true;
                }
            }

            if (state.ContainsKey("icon"))
            {
                var next = AwPluginLiveHelpers.Str(state, "icon");
                if (!string.Equals(Icon, next, StringComparison.Ordinal))
                {
                    Icon = next;
                    changed = true;
                }
            }

            if (state.ContainsKey("tooltip"))
            {
                var next = AwPluginLiveHelpers.Str(state, "tooltip");
                if (!string.Equals(Tooltip, next, StringComparison.Ordinal))
                {
                    Tooltip = next;
                    changed = true;
                }
            }

            if (state.ContainsKey("level"))
            {
                var next = AwPluginLiveHelpers.Str(state, "level");
                if (!string.Equals(Level, next, StringComparison.Ordinal))
                {
                    Level = next;
                    changed = true;
                }
            }

            if (state.ContainsKey("visible"))
            {
                var next = AwPluginLiveHelpers.Bool(state, "visible") ?? true;
                if (IsShown != next)
                {
                    IsShown = next;
                    changed = true;
                }
            }

            return changed;
        }
    }

    private sealed class LiveIndicatorEntry(PluginHost plugin, NamedContribution contribution)
    {
        public PluginHost Plugin { get; } = plugin;

        public NamedContribution Contribution { get; } = contribution;

        public string Id => Contribution.Id;

        public string? Text { get; private set; }

        public string? Icon { get; private set; } = contribution.Icon;

        public string? Tooltip { get; private set; }

        public string? Level { get; private set; }

        public double? Value { get; private set; }

        public bool Visible { get; private set; } = true;

        public bool ApplyUpdate(JsonObject state)
        {
            var changed = false;
            if (state.ContainsKey("text"))
            {
                var next = TrimText(AwPluginLiveHelpers.Str(state, "text"));
                if (!string.Equals(Text, next, StringComparison.Ordinal))
                {
                    Text = next;
                    changed = true;
                }
            }

            if (state.ContainsKey("icon"))
            {
                var next = AwPluginLiveHelpers.Str(state, "icon");
                if (!string.Equals(Icon, next, StringComparison.Ordinal))
                {
                    Icon = next;
                    changed = true;
                }
            }

            if (state.ContainsKey("tooltip"))
            {
                var next = AwPluginLiveHelpers.Str(state, "tooltip");
                if (!string.Equals(Tooltip, next, StringComparison.Ordinal))
                {
                    Tooltip = next;
                    changed = true;
                }
            }

            if (state.ContainsKey("level"))
            {
                var next = AwPluginLiveHelpers.Str(state, "level");
                if (!string.Equals(Level, next, StringComparison.Ordinal))
                {
                    Level = next;
                    changed = true;
                }
            }

            if (state.ContainsKey("value"))
            {
                var next = AwPluginLiveHelpers.Num(state, "value");
                if (Value != next)
                {
                    Value = next;
                    changed = true;
                }
            }

            if (state.ContainsKey("visible"))
            {
                var next = AwPluginLiveHelpers.Bool(state, "visible") ?? true;
                if (Visible != next)
                {
                    Visible = next;
                    changed = true;
                }
            }

            return changed;
        }
    }
}

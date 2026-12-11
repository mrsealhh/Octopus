using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Octopus.App.Composition;
using Octopus.App.Plugins.Rendering;
using Octopus.Plugins.Runtime;
using TKCode.Arc;
using TKCode.Arc.Icons.Lucide;
using static Octopus.App.Plugins.Rendering.UiProps;

namespace Octopus.App.Plugins;

/// <summary>One toolbar action button/popover contributed inside agent composer cards (<c>contributes.composerActions</c>).</summary>
public sealed partial class PluginComposerAction(PluginHost plugin, string id, int order, string? icon, string? tooltip) : ObservableObject
{
    public PluginHost Plugin { get; } = plugin;
    public string Id { get; } = id;
    public int Order { get; } = order;

    [ObservableProperty] public partial string? Text { get; set; }
    [ObservableProperty] public partial string? Icon { get; set; } = icon;
    [ObservableProperty] public partial string? Tooltip { get; set; } = tooltip;
    [ObservableProperty] public partial string? Level { get; set; }
    [ObservableProperty] public partial bool IsShown { get; set; } = true;

    public event EventHandler? Updated;

    internal void ApplyUpdate(JsonObject state)
    {
        var changed = false;
        if (state.ContainsKey("text")) { var v = Trim(Str(state, "text")); if (Text != v) { Text = v; changed = true; } }
        if (state.ContainsKey("icon")) { var v = Str(state, "icon"); if (Icon != v) { Icon = v; changed = true; } }
        if (state.ContainsKey("tooltip")) { var v = Str(state, "tooltip"); if (Tooltip != v) { Tooltip = v; changed = true; } }
        if (state.ContainsKey("level")) { var v = Str(state, "level"); if (Level != v) { Level = v; changed = true; } }
        if (state.ContainsKey("visible")) { var v = Bool(state, "visible") ?? true; if (IsShown != v) { IsShown = v; changed = true; } }
        if (changed) Updated?.Invoke(this, EventArgs.Empty);
    }

    private static string? Trim(string? text) => text is { Length: > 24 } ? text[..23] + "…" : text;
}

/// <summary>One runtime-registered plugin slash command surfaced in the composer <c>/</c> picker.</summary>
public sealed record PluginSlashCommandEntry(
    PluginHost Plugin,
    string Id,
    string Name,
    string Title,
    string Description,
    string? Icon);

/// <summary>Optional draft mutation returned by a plugin slash command handler (never auto-sends).</summary>
public sealed record PluginSlashCommandResult(string? InsertText = null, string? ReplaceText = null, bool ClearInput = false);

/// <summary>
/// Manages plugin-contributed composer toolbar actions (<c>composer.createAction</c>) and custom slash commands
/// (<c>composer.registerSlashCommand</c>). Caps per-plugin actions at <see cref="MaxActionsPerPlugin"/> and drops
/// everything cleanly when a plugin stops.
/// </summary>
public sealed class PluginComposerService
{
    public const int MaxActionsPerPlugin = 3;
    private static readonly TimeSpan SlashCommandTimeout = TimeSpan.FromSeconds(5);

    private static volatile PluginComposerService? s_current;

    private readonly ConcurrentDictionary<(string PluginId, string CommandId), PluginSlashCommandEntry> _slashCommands = new();
    private volatile IReadOnlyList<PluginSlashCommandEntry> _slashSnapshot = [];

    public PluginComposerService()
    {
        s_current = this;
    }

    public static PluginComposerService? Current => s_current;

    public ObservableCollection<PluginComposerAction> Actions { get; } = [];

    public IReadOnlyList<PluginSlashCommandEntry> SlashCommands => _slashSnapshot;

    public bool HasSlashCommands => _slashSnapshot.Count > 0;

    public event EventHandler? SlashCommandsChanged;

    // ---------------------------------------------------------------- toolbar actions

    public void CreateAction(PluginHost plugin, string id)
    {
        var declared = plugin.Manifest.Contributes.ComposerActions.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.Ordinal));
        if (declared is null)
        {
            plugin.Write(PluginLogLevel.Warn, $"Composer action \"{id}\" is not declared under contributes.composerActions; it is not shown.");
            return;
        }
        var tooltip = declared.Localized.Pick(PluginText.Language, "tooltip")
            ?? declared.Tooltip
            ?? declared.Localized.Pick(PluginText.Language, "title")
            ?? declared.Title;
        Dispatcher.UIThread.Post(() =>
        {
            if (Actions.Any(a => a.Plugin.Id == plugin.Id && a.Id == id)) return;
            if (Actions.Count(a => a.Plugin.Id == plugin.Id) >= MaxActionsPerPlugin) return;
            var action = new PluginComposerAction(plugin, id, declared.Order, declared.Icon, tooltip);
            var index = 0;
            while (index < Actions.Count
                && (Actions[index].Order < declared.Order
                    || (Actions[index].Order == declared.Order && string.CompareOrdinal(Actions[index].Plugin.Id, plugin.Id) <= 0)))
            {
                index++;
            }
            Actions.Insert(index, action);
        });
    }

    public void UpdateAction(PluginHost plugin, string id, JsonObject state) => Dispatcher.UIThread.Post(() =>
    {
        if (Actions.FirstOrDefault(a => a.Plugin.Id == plugin.Id && a.Id == id) is { } action)
        {
            action.ApplyUpdate(state);
        }
    });

    public void RemoveAction(PluginHost plugin, string id) => Dispatcher.UIThread.Post(() =>
    {
        if (Actions.FirstOrDefault(a => a.Plugin.Id == plugin.Id && a.Id == id) is { } action)
        {
            Actions.Remove(action);
        }
    });

    // ---------------------------------------------------------------- slash commands

    public bool RegisterSlashCommand(PluginHost plugin, string id)
    {
        var declared = plugin.Manifest.Contributes.SlashCommands.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.Ordinal));
        if (declared is null)
        {
            plugin.Write(PluginLogLevel.Warn, $"Slash command \"{id}\" is not declared under contributes.slashCommands; ignored.");
            return false;
        }
        var title = declared.Localized.Pick(PluginText.Language, "title") ?? declared.Title;
        var desc = declared.Localized.Pick(PluginText.Language, "description") ?? declared.Description ?? title;
        _slashCommands[(plugin.Id, id)] = new PluginSlashCommandEntry(plugin, id, declared.Name, title, desc, declared.Icon);
        RebuildSlashSnapshot();
        return true;
    }

    public void UnregisterSlashCommand(PluginHost plugin, string id)
    {
        if (_slashCommands.TryRemove((plugin.Id, id), out _))
        {
            RebuildSlashSnapshot();
        }
    }

    public async Task<PluginSlashCommandResult?> ExecuteSlashCommandAsync(string commandId, JsonObject context)
    {
        var entry = _slashSnapshot.FirstOrDefault(c => string.Equals(c.Id, commandId, StringComparison.Ordinal));
        if (entry is null) return null;
        var json = await PluginWorkbench.InvokeQuietlyAsync(
            entry.Plugin,
            $"composer.slash:{entry.Id}",
            new JsonArray(context),
            SlashCommandTimeout).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var node = JsonNode.Parse(json);
            if (node is JsonValue v && v.TryGetValue<string>(out var text))
            {
                return new PluginSlashCommandResult(InsertText: text);
            }
            if (node is JsonObject obj)
            {
                return new PluginSlashCommandResult(
                    InsertText: Str(obj, "insertText"),
                    ReplaceText: Str(obj, "replaceText"),
                    ClearInput: Bool(obj, "clearInput") ?? false);
            }
        }
        catch (JsonException)
        {
            // Ignore malformed slash-command return payloads.
        }
        return null;
    }

    public void RemoveAll(PluginHost plugin)
    {
        Dispatcher.UIThread.Post(() =>
        {
            foreach (var action in Actions.Where(a => a.Plugin.Id == plugin.Id).ToList())
            {
                Actions.Remove(action);
            }
        });
        var removedSlash = false;
        foreach (var key in _slashCommands.Keys.Where(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal)).ToList())
        {
            removedSlash |= _slashCommands.TryRemove(key, out _);
        }
        if (removedSlash) RebuildSlashSnapshot();
    }

    private void RebuildSlashSnapshot()
    {
        _slashSnapshot = _slashCommands.Values
            .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.Plugin.Id, StringComparer.Ordinal)
            .ToList();
        SlashCommandsChanged?.Invoke(this, EventArgs.Empty);
    }
}

/// <summary>
/// Self-attaching strip rendered inside agent composer toolbars showing plugin-contributed action buttons and popovers.
/// Occupies zero layout space when no plugin registers composer actions.
/// </summary>
public sealed class PluginComposerToolbarStrip : Panel
{
    private readonly StackPanel _row = new() { Orientation = Orientation.Horizontal, Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
    private readonly Popover _popover = new() { Placement = PopoverPlacement.Top, Alignment = PopoverAlignment.Start, Offset = 6 };
    private PluginComposerService? _service;

    public PluginComposerToolbarStrip()
    {
        VerticalAlignment = VerticalAlignment.Center;
        IsVisible = false;
        Children.Add(_row);
        Children.Add(_popover);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_service is not null || Design.IsDesignMode) return;
        _service = AppHost.Services.GetService<PluginComposerService>();
        if (_service is null) return;
        _service.Actions.CollectionChanged += OnActionsChanged;
        Rebuild();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _service?.Actions.CollectionChanged -= OnActionsChanged;
        _service = null;
        ReleaseButtons();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnActionsChanged(object? sender, NotifyCollectionChangedEventArgs e) => Rebuild();

    private void ReleaseButtons()
    {
        foreach (var btn in _row.Children.OfType<ComposerActionButton>()) btn.Release();
        _row.Children.Clear();
        IsVisible = false;
    }

    private void Rebuild()
    {
        ReleaseButtons();
        if (_service is null || _service.Actions.Count == 0) return;
        foreach (var action in _service.Actions)
        {
            _row.Children.Add(new ComposerActionButton(action, _popover));
        }
        IsVisible = _row.Children.Count > 0;
    }

    private sealed class ComposerActionButton : TKCode.Arc.Button
    {
        private readonly PluginComposerAction _action;
        private readonly LucideIcon _icon = new() { Size = 13, VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _text = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 11.5 };
        private readonly Popover _popover;
        private Control? _rendered;
        private UiRenderer? _renderer;
        private string? _instanceId;

        protected override Type StyleKeyOverride => typeof(TKCode.Arc.Button);

        public ComposerActionButton(PluginComposerAction action, Popover popover)
        {
            _action = action;
            _popover = popover;
            Variant = ButtonVariant.Ghost;
            Size = ControlSize.Small;
            VerticalAlignment = VerticalAlignment.Center;
            Classes.Add("composerIcon");
            Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { _icon, _text } };
            action.Updated += OnActionUpdated;
            Click += async (_, _) => await OnClickAsync();
            Apply();
        }

        private void OnActionUpdated(object? sender, EventArgs e) => Apply();

        public void Release()
        {
            _action.Updated -= OnActionUpdated;
            UiRenderer.DisposeTree(_rendered);
            _rendered = null;
        }

        private void Apply()
        {
            IsVisible = _action.IsShown && (_action.Icon is not null || _action.Text is not null);
            _text.Text = _action.Text;
            _text.IsVisible = !string.IsNullOrEmpty(_action.Text);
            var kind = UiIcons.Parse(_action.Icon);
            _icon.IsVisible = kind is not null;
            if (kind is { } k) _icon.Kind = k;
            ToolTip.SetTip(this, _action.Tooltip is { } tip ? $"{tip}\n— {PluginWorkbench.NameOf(_action.Plugin)}" : PluginWorkbench.NameOf(_action.Plugin));
        }

        private async Task OnClickAsync()
        {
            if (_popover.IsOpen)
            {
                _popover.Close();
                return;
            }
            var plugin = _action.Plugin;
            var json = await PluginWorkbench.InvokeQuietlyAsync(plugin, $"composer.action.click:{_action.Id}", []);
            if (json is null || JsonNode.Parse(json) is not JsonObject result || result["tree"] is not { } tree) return;
            var workbench = AppHost.Get<PluginWorkbench>();
            _instanceId = result["instanceId"]?.GetValue<string>() ?? $"composerAction:{_action.Id}";
            _renderer ??= new UiRenderer(workbench.SinkFor(plugin, _instanceId), plugin.Package.Directory, () => plugin.Grants.Has("net") ? plugin.Grants.Details("net") : []);
            var instanceId = _instanceId;
            var host = new Border { Padding = new Thickness(12) };
            var scroll = new ScrollArea { Content = host, MinWidth = 260, MaxWidth = 400, MaxHeight = 460, FadeLength = 0 };
            var surface = new PopoverSurface(this, host);
            UiRenderer.DisposeTree(_rendered);
            _rendered = null;
            surface.Update(tree.DeepClone());
            workbench.Attach(plugin.Id, instanceId, surface);
            _popover.Content = scroll;
            EventHandler<OverlayClosedEventArgs>? closed = null;
            closed = (_, _) =>
            {
                _popover.Closed -= closed;
                workbench.Detach(plugin.Id, instanceId, surface);
                UiRenderer.DisposeTree(_rendered);
                _rendered = null;
                _popover.Content = null;
                _ = PluginWorkbench.InvokeQuietlyAsync(plugin, "view.close", new JsonArray(JsonValue.Create(instanceId)));
            };
            _popover.Closed += closed;
            _popover.ShowAt(this);
        }

        private sealed class PopoverSurface(ComposerActionButton owner, Border host) : IPluginSurface
        {
            public void Update(JsonNode? tree)
            {
                if (owner._renderer is null) return;
                owner._rendered = owner._renderer.Render(tree, owner._rendered);
                host.Child = owner._rendered;
            }

            public void Error(string message) => host.Child = UiRenderer.Placeholder(message);
        }
    }
}

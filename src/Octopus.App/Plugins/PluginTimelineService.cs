using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Octopus.App.Composition;
using Octopus.App.Plugins.Rendering;
using Octopus.Core.Plugins;
using Octopus.Plugins.Runtime;
using TKCode.Arc;
using TKCode.Arc.DesignTokens;
using TKCode.Arc.Icons.Lucide;

namespace Octopus.App.Plugins;

/// <summary>One runtime-registered action button/popover contributed to Agent GUI timeline turns.</summary>
public sealed record PluginTimelineActionEntry(
    PluginHost Plugin,
    string Id,
    string Title,
    string? Icon,
    string? Tooltip,
    TimelineActionRole Role,
    int Order);

/// <summary>One runtime-registered inline card provider contributed below Agent GUI timeline turns.</summary>
public sealed record PluginTimelineCardEntry(
    PluginHost Plugin,
    string Id,
    string Title,
    string? Icon,
    TimelineActionRole Role,
    int Order);

/// <summary>Declarative UI tree returned by a timeline action popover or inline card provider.</summary>
public sealed record PluginTimelineRenderedTree(JsonNode Tree, string InstanceId);

/// <summary>
/// Manages plugin-contributed Agent GUI timeline action buttons (<c>timeline.registerAction</c>) and inline cards
/// (<c>timeline.registerCard</c>). Caps contributions per plugin, enforces invocation timeouts, and drops everything
/// cleanly when a plugin stops.
/// </summary>
public sealed class PluginTimelineService
{
    public const int MaxActionsPerPlugin = 3;
    public const int MaxCardsPerPlugin = 2;
    private static readonly TimeSpan ActionTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CardRenderTimeout = TimeSpan.FromSeconds(2);

    private static volatile PluginTimelineService? s_current;

    private readonly ConcurrentDictionary<(string PluginId, string ActionId), PluginTimelineActionEntry> _actions = new();
    private readonly ConcurrentDictionary<(string PluginId, string CardId), PluginTimelineCardEntry> _cards = new();
    private volatile IReadOnlyList<PluginTimelineActionEntry> _actionSnapshot = [];
    private volatile IReadOnlyList<PluginTimelineCardEntry> _cardSnapshot = [];
    private long _cardVersion;
    private int _timelineActivated;

    public PluginTimelineService()
    {
        s_current = this;
    }

    public static PluginTimelineService? Current => s_current;

    public IReadOnlyList<PluginTimelineActionEntry> Actions => _actionSnapshot;
    public IReadOnlyList<PluginTimelineCardEntry> Cards => _cardSnapshot;
    public long CardVersion => Volatile.Read(ref _cardVersion);

    public event EventHandler? ActionsChanged;
    public event EventHandler? CardsChanged;

    // ---------------------------------------------------------------- registration

    public bool RegisterAction(PluginHost plugin, string id)
    {
        var declared = plugin.Manifest.Contributes.TimelineActions.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.Ordinal));
        if (declared is null)
        {
            plugin.Write(PluginLogLevel.Warn, $"Timeline action \"{id}\" is not declared under contributes.timelineActions; ignored.");
            return false;
        }
        var key = (plugin.Id, id);
        if (!_actions.ContainsKey(key) && _actions.Keys.Count(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal)) >= MaxActionsPerPlugin)
        {
            plugin.Write(PluginLogLevel.Warn, $"Timeline action limit ({MaxActionsPerPlugin}) reached for plugin \"{plugin.Id}\".");
            return false;
        }
        var title = declared.Localized.Pick(PluginText.Language, "title") ?? declared.Title;
        var tooltip = declared.Localized.Pick(PluginText.Language, "tooltip") ?? declared.Tooltip ?? title;
        _actions[key] = new PluginTimelineActionEntry(plugin, id, title, declared.Icon, tooltip, declared.Role, declared.Order);
        RebuildActions();
        return true;
    }

    public void UnregisterAction(PluginHost plugin, string id)
    {
        if (_actions.TryRemove((plugin.Id, id), out _))
        {
            RebuildActions();
        }
    }

    public bool RegisterCard(PluginHost plugin, string id)
    {
        var declared = plugin.Manifest.Contributes.TimelineCards.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.Ordinal));
        if (declared is null)
        {
            plugin.Write(PluginLogLevel.Warn, $"Timeline card \"{id}\" is not declared under contributes.timelineCards; ignored.");
            return false;
        }
        var key = (plugin.Id, id);
        if (!_cards.ContainsKey(key) && _cards.Keys.Count(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal)) >= MaxCardsPerPlugin)
        {
            plugin.Write(PluginLogLevel.Warn, $"Timeline card limit ({MaxCardsPerPlugin}) reached for plugin \"{plugin.Id}\".");
            return false;
        }
        var title = declared.Localized.Pick(PluginText.Language, "title") ?? declared.Title;
        _cards[key] = new PluginTimelineCardEntry(plugin, id, title, declared.Icon, declared.Role, declared.Order);
        RebuildCards();
        return true;
    }

    public void UnregisterCard(PluginHost plugin, string id)
    {
        if (_cards.TryRemove((plugin.Id, id), out _))
        {
            RebuildCards();
        }
    }

    public void RefreshCards(PluginHost plugin, string? cardId = null)
    {
        var hasMatching = cardId is null
            ? _cards.Keys.Any(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal))
            : _cards.ContainsKey((plugin.Id, cardId));
        if (!hasMatching) return;
        Interlocked.Increment(ref _cardVersion);
        RaiseOnUi(CardsChanged);
    }

    public void RemoveAll(PluginHost plugin)
    {
        var removedActions = false;
        foreach (var key in _actions.Keys.Where(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal)).ToList())
        {
            removedActions |= _actions.TryRemove(key, out _);
        }
        if (removedActions) RebuildActions();

        var removedCards = false;
        foreach (var key in _cards.Keys.Where(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal)).ToList())
        {
            removedCards |= _cards.TryRemove(key, out _);
        }
        if (removedCards) RebuildCards();
    }

    public int CountForPlugin(string pluginId) =>
        _actions.Keys.Count(k => string.Equals(k.PluginId, pluginId, StringComparison.Ordinal))
        + _cards.Keys.Count(k => string.Equals(k.PluginId, pluginId, StringComparison.Ordinal));

    public IReadOnlyList<PluginTimelineActionEntry> GetActionsForRole(TimelineActionRole role)
    {
        var all = _actionSnapshot;
        if (all.Count == 0) return [];
        List<PluginTimelineActionEntry> matching = [with(capacity: all.Count)];
        foreach (var item in all)
        {
            if (item.Role == TimelineActionRole.Any || item.Role == role) matching.Add(item);
        }
        return matching;
    }

    public IReadOnlyList<PluginTimelineCardEntry> GetCardsForRole(TimelineActionRole role)
    {
        var all = _cardSnapshot;
        if (all.Count == 0) return [];
        List<PluginTimelineCardEntry> matching = [with(capacity: all.Count)];
        foreach (var item in all)
        {
            if (item.Role == TimelineActionRole.Any || item.Role == role) matching.Add(item);
        }
        return matching;
    }

    public void EnsureTimelineActivated()
    {
        if (Interlocked.CompareExchange(ref _timelineActivated, 1, 0) != 0) return;
        try
        {
            var manager = AppHost.Services.GetService<PluginManager>();
            if (manager is not null)
            {
                _ = manager.FireAsync("onTimeline");
            }
        }
        catch (InvalidOperationException)
        {
            // AppHost is not initialized in isolated unit tests.
        }
    }

    // ---------------------------------------------------------------- invocation

    public async Task<PluginTimelineRenderedTree?> InvokeActionAsync(PluginTimelineActionEntry entry, JsonObject context)
    {
        var json = await PluginWorkbench.InvokeQuietlyAsync(
            entry.Plugin,
            $"timeline.action:{entry.Id}",
            new JsonArray(context),
            ActionTimeout).ConfigureAwait(false);
        return ParseRenderedTree(json, $"timelineAction:{entry.Id}");
    }

    public async Task<PluginTimelineRenderedTree?> RenderCardAsync(PluginTimelineCardEntry entry, string instanceId, JsonObject context)
    {
        var json = await PluginWorkbench.InvokeQuietlyAsync(
            entry.Plugin,
            $"timeline.card.render:{entry.Id}",
            new JsonArray(JsonValue.Create(instanceId), context),
            CardRenderTimeout).ConfigureAwait(false);
        return ParseRenderedTree(json, instanceId);
    }

    public static void DisposeCardInstance(PluginTimelineCardEntry entry, string instanceId)
    {
        if (entry.Plugin.State != PluginHostState.Running) return;
        _ = PluginWorkbench.InvokeQuietlyAsync(
            entry.Plugin,
            $"timeline.card.dispose:{entry.Id}",
            new JsonArray(JsonValue.Create(instanceId)),
            CardRenderTimeout);
    }

    internal static PluginTimelineRenderedTree? ParseRenderedTree(string? json, string fallbackInstanceId)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            if (JsonNode.Parse(json) is not JsonObject result || result["tree"] is not { } tree) return null;
            var instanceId = result["instanceId"]?.GetValue<string>() is { Length: > 0 } id ? id : fallbackInstanceId;
            return new PluginTimelineRenderedTree(tree.DeepClone(), instanceId);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static TimelineActionRole ParseRole(string? role) =>
        string.Equals(role, "user", StringComparison.OrdinalIgnoreCase)
            ? TimelineActionRole.User
            : TimelineActionRole.Assistant;

    internal static JsonObject BuildContext(string role, string? messageText, string? agentId, string? agentName)
    {
        var ctx = new JsonObject
        {
            ["role"] = role,
            ["text"] = messageText ?? "",
        };
        if (!string.IsNullOrWhiteSpace(agentId)) ctx["agentId"] = agentId;
        if (!string.IsNullOrWhiteSpace(agentName)) ctx["agentName"] = agentName;
        return ctx;
    }

    private void RebuildActions()
    {
        _actionSnapshot = _actions.Values
            .OrderBy(a => a.Order)
            .ThenBy(a => a.Plugin.Id, StringComparer.Ordinal)
            .ThenBy(a => a.Id, StringComparer.Ordinal)
            .ToList();
        RaiseOnUi(ActionsChanged);
    }

    private void RebuildCards()
    {
        _cardSnapshot = _cards.Values
            .OrderBy(c => c.Order)
            .ThenBy(c => c.Plugin.Id, StringComparer.Ordinal)
            .ThenBy(c => c.Id, StringComparer.Ordinal)
            .ToList();
        Interlocked.Increment(ref _cardVersion);
        RaiseOnUi(CardsChanged);
    }

    private void RaiseOnUi(EventHandler? handler)
    {
        if (handler is null) return;
        if (Dispatcher.UIThread.CheckAccess())
        {
            handler.Invoke(this, EventArgs.Empty);
            return;
        }
        Dispatcher.UIThread.Post(() => handler.Invoke(this, EventArgs.Empty), DispatcherPriority.Normal);
    }

    internal static PluginTimelineService? Resolve()
    {
        if (s_current is { } current) return current;
        try { return AppHost.Services.GetService<PluginTimelineService>(); }
        catch (InvalidOperationException) { return null; }
    }
}

/// <summary>
/// Self-attaching action strip mounted inside Agent GUI timeline message footers.
/// Allocates zero child controls and remains collapsed (<c>IsVisible = false</c>) when no plugin registers timeline actions.
/// </summary>
public sealed class PluginTimelineActionStrip : Panel
{
    public static readonly StyledProperty<string> RoleProperty =
        AvaloniaProperty.Register<PluginTimelineActionStrip, string>(nameof(Role), defaultValue: "assistant");

    public static readonly StyledProperty<string?> MessageTextProperty =
        AvaloniaProperty.Register<PluginTimelineActionStrip, string?>(nameof(MessageText));

    public static readonly StyledProperty<string?> AgentIdProperty =
        AvaloniaProperty.Register<PluginTimelineActionStrip, string?>(nameof(AgentId));

    public static readonly StyledProperty<string?> AgentNameProperty =
        AvaloniaProperty.Register<PluginTimelineActionStrip, string?>(nameof(AgentName));

    public static readonly StyledProperty<bool> IsTurnCompleteProperty =
        AvaloniaProperty.Register<PluginTimelineActionStrip, bool>(nameof(IsTurnComplete), defaultValue: true);

    private readonly StackPanel _row = new() { Orientation = Orientation.Horizontal, Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
    private readonly Popover _popover = new() { Placement = PopoverPlacement.Top, Alignment = PopoverAlignment.Start, Offset = 6 };
    private PluginTimelineService? _service;
    private Control? _renderedPopover;
    private UiRenderer? _popoverRenderer;

    public PluginTimelineActionStrip()
    {
        VerticalAlignment = VerticalAlignment.Center;
        IsVisible = false;
        Children.Add(_row);
        Children.Add(_popover);
    }

    public string Role
    {
        get => GetValue(RoleProperty);
        set => SetValue(RoleProperty, value);
    }

    public string? MessageText
    {
        get => GetValue(MessageTextProperty);
        set => SetValue(MessageTextProperty, value);
    }

    public string? AgentId
    {
        get => GetValue(AgentIdProperty);
        set => SetValue(AgentIdProperty, value);
    }

    public string? AgentName
    {
        get => GetValue(AgentNameProperty);
        set => SetValue(AgentNameProperty, value);
    }

    public bool IsTurnComplete
    {
        get => GetValue(IsTurnCompleteProperty);
        set => SetValue(IsTurnCompleteProperty, value);
    }

    internal int ButtonCount => _row.Children.Count;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_service is not null || Design.IsDesignMode) return;
        _service = PluginTimelineService.Resolve();
        if (_service is null) return;
        _service.EnsureTimelineActivated();
        _service.ActionsChanged += OnActionsChanged;
        Rebuild();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _service?.ActionsChanged -= OnActionsChanged;
        _service = null;
        ClearPopover();
        _row.Children.Clear();
        IsVisible = false;
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == RoleProperty || change.Property == IsTurnCompleteProperty)
        {
            Rebuild();
        }
    }

    private void OnActionsChanged(object? sender, EventArgs e) => Rebuild();

    private void ClearPopover()
    {
        if (_popover.IsOpen) _popover.Close();
        UiRenderer.DisposeTree(_renderedPopover);
        _renderedPopover = null;
        _popover.Content = null;
    }

    private void Rebuild()
    {
        _row.Children.Clear();
        if (_service is null || !IsTurnComplete)
        {
            IsVisible = false;
            return;
        }
        var actions = _service.GetActionsForRole(PluginTimelineService.ParseRole(Role));
        if (actions.Count == 0)
        {
            IsVisible = false;
            return;
        }
        foreach (var entry in actions)
        {
            _row.Children.Add(BuildButton(entry));
        }
        IsVisible = _row.Children.Count > 0;
    }

    private TKCode.Arc.Button BuildButton(PluginTimelineActionEntry entry)
    {
        var btn = new TKCode.Arc.Button
        {
            Variant = ButtonVariant.Ghost,
            Size = ControlSize.Small,
            VerticalAlignment = VerticalAlignment.Center,
            Padding = new Thickness(5, 2),
        };
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        if (UiIcons.Parse(entry.Icon) is { } iconKind)
        {
            content.Children.Add(new LucideIcon { Kind = iconKind, Size = 12, VerticalAlignment = VerticalAlignment.Center });
        }
        else
        {
            content.Children.Add(new TextBlock { Text = entry.Title, FontSize = 11, VerticalAlignment = VerticalAlignment.Center });
        }
        btn.Content = content;
        var tip = entry.Tooltip ?? entry.Title;
        ToolTip.SetTip(btn, $"{tip}\n— {PluginWorkbench.NameOf(entry.Plugin)}");
        btn.Click += async (_, _) => await InvokeActionAsync(entry, btn);
        return btn;
    }

    private async Task InvokeActionAsync(PluginTimelineActionEntry entry, Control anchor)
    {
        if (_service is null) return;
        if (_popover.IsOpen)
        {
            _popover.Close();
            return;
        }
        var ctx = PluginTimelineService.BuildContext(Role, MessageText, AgentId, AgentName);
        var rendered = await _service.InvokeActionAsync(entry, ctx);
        if (rendered is null) return;

        var workbench = AppHost.Services.GetService<PluginWorkbench>();
        if (workbench is null) return;

        var plugin = entry.Plugin;
        var instanceId = rendered.InstanceId;
        _popoverRenderer = new UiRenderer(
            workbench.SinkFor(plugin, instanceId),
            plugin.Package.Directory,
            () => plugin.Grants.Has("net") ? plugin.Grants.Details("net") : []);

        var host = new Border { Padding = new Thickness(12) };
        var scroll = new ScrollArea { Content = host, MinWidth = 240, MaxWidth = 420, MaxHeight = 460, FadeLength = 0 };
        var surface = new PopoverSurface(this, host);
        UiRenderer.DisposeTree(_renderedPopover);
        _renderedPopover = null;
        surface.Update(rendered.Tree);
        workbench.Attach(plugin.Id, instanceId, surface);
        _popover.Content = scroll;

        EventHandler<OverlayClosedEventArgs>? closed = null;
        closed = (_, _) =>
        {
            _popover.Closed -= closed;
            workbench.Detach(plugin.Id, instanceId, surface);
            UiRenderer.DisposeTree(_renderedPopover);
            _renderedPopover = null;
            _popover.Content = null;
            _ = PluginWorkbench.InvokeQuietlyAsync(plugin, "view.close", new JsonArray(JsonValue.Create(instanceId)));
        };
        _popover.Closed += closed;
        _popover.ShowAt(anchor);
    }

    private sealed class PopoverSurface(PluginTimelineActionStrip owner, Border host) : IPluginSurface
    {
        public void Update(JsonNode? tree)
        {
            if (owner._popoverRenderer is null) return;
            owner._renderedPopover = owner._popoverRenderer.Render(tree, owner._renderedPopover);
            host.Child = owner._renderedPopover;
        }

        public void Error(string message) => host.Child = UiRenderer.Placeholder(message);
    }
}

/// <summary>
/// Self-attaching inline card host mounted below completed Agent GUI timeline turns.
/// Remains collapsed (<c>IsVisible = false</c>) with zero JS calls until a plugin registers a matching
/// <c>timeline.registerCard</c> provider and the turn completes.
/// </summary>
public sealed class PluginTimelineCardHost : Panel
{
    public static readonly StyledProperty<string> RoleProperty =
        AvaloniaProperty.Register<PluginTimelineCardHost, string>(nameof(Role), defaultValue: "assistant");

    public static readonly StyledProperty<string?> MessageTextProperty =
        AvaloniaProperty.Register<PluginTimelineCardHost, string?>(nameof(MessageText));

    public static readonly StyledProperty<string?> AgentIdProperty =
        AvaloniaProperty.Register<PluginTimelineCardHost, string?>(nameof(AgentId));

    public static readonly StyledProperty<string?> AgentNameProperty =
        AvaloniaProperty.Register<PluginTimelineCardHost, string?>(nameof(AgentName));

    public static readonly StyledProperty<bool> IsTurnCompleteProperty =
        AvaloniaProperty.Register<PluginTimelineCardHost, bool>(nameof(IsTurnComplete), defaultValue: false);

    private static long s_nextInstanceSeq;

    private readonly StackPanel _cardsPanel = new() { Spacing = 6, Margin = new Thickness(0, 2, 0, 0) };
    private readonly List<MountedCard> _mounted = [];
    private PluginTimelineService? _service;
    private string? _lastFingerprint;
    private int _renderEpoch;

    public PluginTimelineCardHost()
    {
        IsVisible = false;
        Children.Add(_cardsPanel);
    }

    public string Role
    {
        get => GetValue(RoleProperty);
        set => SetValue(RoleProperty, value);
    }

    public string? MessageText
    {
        get => GetValue(MessageTextProperty);
        set => SetValue(MessageTextProperty, value);
    }

    public string? AgentId
    {
        get => GetValue(AgentIdProperty);
        set => SetValue(AgentIdProperty, value);
    }

    public string? AgentName
    {
        get => GetValue(AgentNameProperty);
        set => SetValue(AgentNameProperty, value);
    }

    public bool IsTurnComplete
    {
        get => GetValue(IsTurnCompleteProperty);
        set => SetValue(IsTurnCompleteProperty, value);
    }

    internal int RenderedCardCount => _mounted.Count;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_service is not null || Design.IsDesignMode) return;
        _service = PluginTimelineService.Resolve();
        if (_service is null) return;
        _service.EnsureTimelineActivated();
        _service.CardsChanged += OnCardsChanged;
        ScheduleRender(force: true);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _service?.CardsChanged -= OnCardsChanged;
        _service = null;
        _renderEpoch++;
        ReleaseMountedCards();
        _lastFingerprint = null;
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsTurnCompleteProperty
            || change.Property == MessageTextProperty
            || change.Property == RoleProperty
            || change.Property == AgentIdProperty)
        {
            ScheduleRender(force: false);
        }
    }

    private void OnCardsChanged(object? sender, EventArgs e) => ScheduleRender(force: true);

    private void ScheduleRender(bool force)
    {
        if (_service is null) return;
        if (!IsTurnComplete || string.IsNullOrWhiteSpace(MessageText))
        {
            if (_mounted.Count > 0) ReleaseMountedCards();
            _lastFingerprint = null;
            IsVisible = false;
            return;
        }
        var providers = _service.GetCardsForRole(PluginTimelineService.ParseRole(Role));
        if (providers.Count == 0)
        {
            if (_mounted.Count > 0) ReleaseMountedCards();
            _lastFingerprint = null;
            IsVisible = false;
            return;
        }

        var text = MessageText;
        var fingerprint = $"{Role}|{_service.CardVersion}|{AgentId}|{text.Length}:{StringComparer.Ordinal.GetHashCode(text)}";
        if (!force && string.Equals(fingerprint, _lastFingerprint, StringComparison.Ordinal))
        {
            return;
        }
        _lastFingerprint = fingerprint;
        var epoch = ++_renderEpoch;
        _ = RenderAllAsync(providers, text, epoch);
    }

    private async Task RenderAllAsync(IReadOnlyList<PluginTimelineCardEntry> providers, string messageText, int epoch)
    {
        if (_service is null) return;
        var ctx = PluginTimelineService.BuildContext(Role, messageText, AgentId, AgentName);
        List<(PluginTimelineCardEntry Entry, PluginTimelineRenderedTree Result)> rendered = [with(capacity: providers.Count)];
        foreach (var entry in providers)
        {
            if (epoch != _renderEpoch) return;
            var instanceId = $"timelineCard:{entry.Id}:{Interlocked.Increment(ref s_nextInstanceSeq)}";
            var res = await _service.RenderCardAsync(entry, instanceId, (JsonObject)ctx.DeepClone());
            if (epoch != _renderEpoch)
            {
                if (res is not null) PluginTimelineService.DisposeCardInstance(entry, res.InstanceId);
                return;
            }
            if (res is not null)
            {
                rendered.Add((entry, res));
            }
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (epoch != _renderEpoch || _service is null)
            {
                foreach (var (entry, res) in rendered) PluginTimelineService.DisposeCardInstance(entry, res.InstanceId);
                return;
            }
            ReleaseMountedCards();
            PluginWorkbench? workbench = null;
            try { workbench = AppHost.Services.GetService<PluginWorkbench>(); }
            catch (InvalidOperationException) { }

            foreach (var (entry, res) in rendered)
            {
                var mounted = MountCard(entry, res, workbench);
                _mounted.Add(mounted);
                _cardsPanel.Children.Add(mounted.Container);
            }
            IsVisible = _mounted.Count > 0;
        });
    }

    private static MountedCard MountCard(PluginTimelineCardEntry entry, PluginTimelineRenderedTree rendered, PluginWorkbench? workbench)
    {
        var plugin = entry.Plugin;
        var instanceId = rendered.InstanceId;
        var sink = workbench is not null
            ? workbench.SinkFor(plugin, instanceId)
            : new NoOpEventSink();
        var renderer = new UiRenderer(
            sink,
            plugin.Package.Directory,
            () => plugin.Grants.Has("net") ? plugin.Grants.Details("net") : []);

        var bodyHost = new Border();
        var card = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 8),
            Child = bodyHost,
        };
        var bgSub = ArcTokens.Bind(card, Border.BackgroundProperty, ArcDesignTokenKind.SurfaceMuted, BindingPriority.LocalValue);
        var borderSub = ArcTokens.Bind(card, Border.BorderBrushProperty, ArcDesignTokenKind.BorderSubtle, BindingPriority.LocalValue);

        var mounted = new MountedCard(entry, instanceId, renderer, bodyHost, card, workbench, bgSub, borderSub);
        mounted.Update(rendered.Tree);
        workbench?.Attach(plugin.Id, instanceId, mounted);
        return mounted;
    }

    private void ReleaseMountedCards()
    {
        foreach (var card in _mounted) card.Release();
        _mounted.Clear();
        _cardsPanel.Children.Clear();
        IsVisible = false;
    }

    private sealed class MountedCard(
        PluginTimelineCardEntry entry,
        string instanceId,
        UiRenderer renderer,
        Border host,
        Border container,
        PluginWorkbench? workbench,
        IDisposable bgBinding,
        IDisposable borderBinding) : IPluginSurface
    {
        private Control? _rendered;

        public Border Container { get; } = container;

        public void Update(JsonNode? tree)
        {
            _rendered = renderer.Render(tree, _rendered);
            host.Child = _rendered;
        }

        public void Error(string message) => host.Child = UiRenderer.Placeholder(message);

        public void Release()
        {
            workbench?.Detach(entry.Plugin.Id, instanceId, this);
            UiRenderer.DisposeTree(_rendered);
            _rendered = null;
            host.Child = null;
            bgBinding.Dispose();
            borderBinding.Dispose();
            PluginTimelineService.DisposeCardInstance(entry, instanceId);
        }
    }

    private sealed class NoOpEventSink : IUiEventSink
    {
        public void Fire(string handlerId, JsonArray args) { }
        public void ExecuteCommand(string commandId, JsonArray args) { }
        public Task<string?> PickPathAsync(bool folder, string? title) => Task.FromResult<string?>(null);
    }
}

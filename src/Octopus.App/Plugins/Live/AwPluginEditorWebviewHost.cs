using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using AwA.Arc;
using AwAUI.WebView;
using Octopus.App.Files;
using Octopus.Core.Plugins;
using Octopus.Plugins;
using Octopus.Plugins.Runtime;
using Octopus.Plugins.Runtime.Modules;
using Octopus.Storage;

namespace Octopus.App.Plugins.Live;

/// <summary>
/// Live <c>octopus.textEditor</c> host bridging plugin gutter/breakpoint decorations, edits, ViewZones,
/// and buffer snapshots directly to <see cref="AwPluginTextEditorBridge"/>, <see cref="CodeEditor"/>, and <see cref="GitModule"/>.
/// </summary>
public sealed class AwPluginTextEditorHost : IPluginTextEditorBufferProvider, IDisposable
{
    public const int MaxDecorationTypesPerPlugin = 32;
    public const int MaxEntriesPerTypePerEditor = 2000;
    public const int MaxViewZonesPerPluginPerEditor = 8;
    public const int MaxGetLinesCount = 2000;

    private readonly AwPluginTextEditorBridge _bridge;
    private readonly AwPluginSurfaceHub _surfaces;
    private readonly AwPluginContextStore _context;
    private readonly Func<PluginManager?> _managerAccessor;
    private readonly ConcurrentDictionary<string, LiveEditorEntry> _editors = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string Event, PluginHost Plugin), byte> _listeners = new();
    private readonly ConcurrentDictionary<(string PluginId, string HookId), string> _willSaveHooks = new();
    private readonly Lock _decorationLock = new();
    private readonly Dictionary<(string PluginId, string TypeId), DecorationTypeSpec> _types = [];
    private readonly Dictionary<(string EditorId, string PluginId, string TypeId), List<DecorationEntrySpec>> _entries = [];
    private readonly Dictionary<(string PluginId, string EditorId, string ZoneId), AwPluginEditorViewZone> _viewZones = [];
    private volatile string? _activeEditorId;
    private bool _disposed;

    public AwPluginTextEditorHost(
        AwPluginTextEditorBridge bridge,
        AwPluginSurfaceHub surfaces,
        AwPluginContextStore context,
        Func<PluginManager?> managerAccessor)
    {
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        _surfaces = surfaces ?? throw new ArgumentNullException(nameof(surfaces));
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _managerAccessor = managerAccessor ?? throw new ArgumentNullException(nameof(managerAccessor));
        _bridge.GutterLineClicked += OnBridgeGutterLineClicked;
    }

    public event EventHandler<AwPluginEditorViewZone>? ViewZoneChanged;

    public event EventHandler<(string EditorId, int Line, int? Column)>? LineRevealRequested;

    public IReadOnlyList<AwPluginEditorViewZone> ViewZones
    {
        get
        {
            lock (_decorationLock)
            {
                return _viewZones.Values.ToArray();
            }
        }
    }

    public int OpenEditorCount => _editors.Count;

    /// <summary>Registers a live <see cref="CodeEditor"/> with both this host and <see cref="AwPluginTextEditorBridge"/>.</summary>
    public void RegisterEditor(
        string editorId,
        string filePath,
        CodeEditor editor,
        string? languageId = null,
        string? projectId = null,
        bool isReadOnly = false,
        bool setActive = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(editorId);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(editor);

        UnregisterEditor(editorId);

        var fullPath = Path.GetFullPath(filePath);
        var entry = new LiveEditorEntry(
            editorId,
            fullPath,
            editor,
            languageId ?? editor.LanguageId ?? "plaintext",
            projectId,
            isReadOnly);

        void OnTextChanged(object? sender, EventArgs args)
        {
            var text = entry.Editor.GetText() ?? entry.Editor.Text ?? string.Empty;
            entry.BumpVersion(text, markDirty: true);
            EmitToListeners(
                "textEditor.contentChanged",
                new JsonObject
                {
                    ["editorId"] = entry.Id,
                    ["path"] = entry.Path,
                    ["version"] = entry.Version,
                    ["lineCount"] = entry.LineCount,
                    ["isDirty"] = entry.IsDirty,
                },
                coalesceScope: entry.Id);
        }

        entry.TextChangedHandler = OnTextChanged;
        editor.TextChanged += OnTextChanged;
        _editors[editorId] = entry;
        _bridge.RegisterEditor(editorId, editor);

        if (setActive || _activeEditorId is null)
        {
            SetActiveEditor(editorId);
        }

        EmitToListeners("textEditor.opened", BuildMetadataJson(entry));
        if (_managerAccessor() is { } manager)
        {
            _ = manager.FireAsync("onEditor");
        }
    }

    public void UnregisterEditor(string editorId)
    {
        if (!_editors.TryRemove(editorId, out var entry))
        {
            return;
        }

        if (entry.TextChangedHandler is not null)
        {
            entry.Editor.TextChanged -= entry.TextChangedHandler;
        }

        _bridge.UnregisterEditor(editorId);

        lock (_decorationLock)
        {
            foreach (var key in _entries.Keys.Where(k => string.Equals(k.EditorId, editorId, StringComparison.Ordinal)).ToList())
            {
                _entries.Remove(key);
            }

            foreach (var key in _viewZones.Keys.Where(k => string.Equals(k.EditorId, editorId, StringComparison.Ordinal)).ToList())
            {
                _viewZones.Remove(key);
            }
        }

        EmitToListeners(
            "textEditor.closed",
            new JsonObject
            {
                ["editorId"] = entry.Id,
                ["path"] = entry.Path,
            });

        if (string.Equals(_activeEditorId, editorId, StringComparison.Ordinal))
        {
            SetActiveEditor(_editors.Keys.FirstOrDefault());
        }
    }

    public void SetActiveEditor(string? editorId)
    {
        var resolved = editorId is not null && _editors.ContainsKey(editorId) ? editorId : null;
        if (string.Equals(_activeEditorId, resolved, StringComparison.Ordinal))
        {
            return;
        }

        _activeEditorId = resolved;
        _context.SetHost("editor.active", JsonValue.Create(resolved is not null));
        var payload = resolved is not null && _editors.TryGetValue(resolved, out var entry)
            ? BuildMetadataJson(entry)
            : null;
        EmitToListeners("textEditor.activeChanged", payload, coalesceScope: "active");
    }

    public void NotifyEditorSaved(string editorId)
    {
        if (!_editors.TryGetValue(editorId, out var entry))
        {
            return;
        }

        entry.MarkSaved();
        EmitToListeners("textEditor.saved", BuildMetadataJson(entry));
    }

    public void NotifyGutterClicked(string editorId, int line, bool isRightButton = false)
    {
        if (!_editors.TryGetValue(editorId, out var entry))
        {
            return;
        }

        List<(string PluginId, string TypeId, string? EntryId, JsonNode? Data)> hits = [];
        lock (_decorationLock)
        {
            foreach (var ((edId, pluginId, typeId), list) in _entries)
            {
                if (!string.Equals(edId, editorId, StringComparison.Ordinal))
                {
                    continue;
                }

                foreach (var dec in list)
                {
                    if (line >= dec.StartLine && line <= Math.Max(dec.StartLine, dec.EndLine))
                    {
                        hits.Add((pluginId, typeId, dec.EntryId, dec.Data?.DeepClone()));
                    }
                }
            }
        }

        foreach (var hit in hits)
        {
            var payload = new JsonObject
            {
                ["editorId"] = editorId,
                ["path"] = entry.Path,
                ["typeId"] = hit.TypeId,
                ["entryId"] = hit.EntryId,
                ["line"] = line,
                ["button"] = isRightButton ? "right" : "left",
                ["data"] = hit.Data,
            };
            EmitToPluginListeners("textEditor.gutterClicked", hit.PluginId, payload);
        }
    }

    public IReadOnlyList<AwPluginEditorViewZone> GetViewZones(string editorId)
    {
        lock (_decorationLock)
        {
            return _viewZones.Values
                .Where(z => string.Equals(z.EditorId, editorId, StringComparison.Ordinal))
                .ToArray();
        }
    }

    // ---------------------------------------------------------------- IPluginTextEditorBufferProvider

    public PluginTextEditorBufferSnapshot? TryReadBuffer(string editorId)
    {
        if (!_editors.TryGetValue(editorId, out var entry))
        {
            return null;
        }

        var text = entry.ReadText();
        return new PluginTextEditorBufferSnapshot(
            entry.Path,
            entry.Version,
            text,
            entry.IsDirty,
            IsRemote: false);
    }

    // ---------------------------------------------------------------- Plugin API

    public void Subscribed(PluginHost plugin, PluginSubscription subscription)
    {
        if (!IsTextEditorEvent(subscription.Event))
        {
            return;
        }

        if (subscription.Event == "textEditor.selectionChanged")
        {
            if (!plugin.Grants.Has("textEditor.read"))
            {
                return;
            }
        }
        else if (!HasMetadataPermission(plugin))
        {
            return;
        }

        _listeners[(subscription.Event, plugin)] = 0;
    }

    public void Unsubscribed(PluginHost plugin, PluginSubscription subscription)
    {
        if (IsTextEditorEvent(subscription.Event))
        {
            _listeners.TryRemove((subscription.Event, plugin), out _);
        }
    }

    public string ReadActiveSync(PluginHost plugin)
    {
        if (!HasMetadataPermission(plugin))
        {
            return "null";
        }

        var id = _activeEditorId;
        return id is not null && _editors.TryGetValue(id, out var entry)
            ? BuildMetadataJson(entry).ToJsonString()
            : "null";
    }

    public JsonArray ListEditors(PluginHost plugin)
    {
        RequireMetadataPermission(plugin);
        var array = new JsonArray();
        foreach (var entry in _editors.Values)
        {
            array.Add((JsonNode)BuildMetadataJson(entry));
        }

        return array;
    }

    public JsonObject GetText(PluginHost plugin, string editorId)
    {
        plugin.Grants.Require("textEditor.read");
        var entry = RequireEditor(editorId);
        return new JsonObject
        {
            ["version"] = entry.Version,
            ["text"] = entry.ReadText(),
        };
    }

    public JsonObject GetLines(PluginHost plugin, string editorId, int startLine, int endLine)
    {
        plugin.Grants.Require("textEditor.read");
        if (startLine < 1 || endLine < startLine)
        {
            throw PluginApiException.Invalid("startLine must be >= 1 and endLine >= startLine.");
        }

        var entry = RequireEditor(editorId);
        var normalized = entry.ReadText().Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var allLines = normalized.Split('\n');
        var from = Math.Clamp(startLine, 1, Math.Max(1, allLines.Length));
        var to = Math.Clamp(Math.Min(endLine, from + MaxGetLinesCount - 1), from, Math.Max(1, allLines.Length));
        var array = new JsonArray();
        for (var i = from - 1; i < to && i < allLines.Length; i++)
        {
            AwPluginLiveHelpers.AddString(array, allLines[i]);
        }

        return new JsonObject
        {
            ["version"] = entry.Version,
            ["startLine"] = from,
            ["endLine"] = to,
            ["lines"] = array,
        };
    }

    public void RevealLine(PluginHost plugin, string editorId, int line, int? column)
    {
        RequireMetadataPermission(plugin);
        var entry = RequireEditor(editorId);
        var clamped = Math.Clamp(line, 1, Math.Max(1, entry.LineCount));
        entry.SetCursor(clamped, Math.Max(1, column ?? 1));
        LineRevealRequested?.Invoke(this, (editorId, clamped, column));
    }

    public void SetSelections(PluginHost plugin, string editorId, JsonArray? selections)
    {
        RequireMetadataPermission(plugin);
        var entry = RequireEditor(editorId);
        if (selections is { Count: > 0 } && selections[0] is JsonObject first)
        {
            var startLine = Math.Max(1, AwPluginLiveHelpers.Int(first, "startLine") ?? 1);
            var startCol = Math.Max(1, AwPluginLiveHelpers.Int(first, "startColumn") ?? 1);
            entry.SetCursor(startLine, startCol);
        }
    }

    public JsonObject ApplyEdits(
        PluginHost plugin,
        string editorId,
        JsonArray? edits,
        int? expectedVersion)
    {
        plugin.Grants.Require("textEditor.write");
        var entry = RequireEditor(editorId);
        if (entry.IsReadOnly)
        {
            return new JsonObject
            {
                ["applied"] = false,
                ["version"] = entry.Version,
                ["reason"] = "readOnly",
            };
        }

        if (expectedVersion is { } expected && expected != entry.Version)
        {
            return new JsonObject
            {
                ["applied"] = false,
                ["version"] = entry.Version,
                ["reason"] = "versionMismatch",
            };
        }

        if (edits is null || edits.Count == 0)
        {
            return new JsonObject
            {
                ["applied"] = true,
                ["version"] = entry.Version,
            };
        }

        var current = entry.ReadText();
        var updated = ApplyRangeEdits(current, edits);
        entry.ApplyText(updated);
        EmitToListeners(
            "textEditor.contentChanged",
            new JsonObject
            {
                ["editorId"] = entry.Id,
                ["path"] = entry.Path,
                ["version"] = entry.Version,
                ["lineCount"] = entry.LineCount,
                ["isDirty"] = entry.IsDirty,
            },
            coalesceScope: entry.Id);

        return new JsonObject
        {
            ["applied"] = true,
            ["version"] = entry.Version,
        };
    }

    public void CreateDecorationType(PluginHost plugin, string typeId, JsonObject? options)
    {
        if (!plugin.Grants.Has("textEditor.decorate"))
        {
            plugin.Write(PluginLogLevel.Warn, "textEditor.createDecorationType requires \"textEditor.decorate\".");
            return;
        }

        var gutterObj = options?["gutter"] as JsonObject;
        var position = AwPluginLiveHelpers.Str(gutterObj, "position") ?? "afterLineNumbers";
        var shape = AwPluginLiveHelpers.Str(gutterObj, "shape") ?? "bar";
        var color = AwPluginLiveHelpers.Str(gutterObj, "color") ?? "accent";
        var isBreakpoint = string.Equals(position, "beforeLineNumbers", StringComparison.OrdinalIgnoreCase)
            || shape is "dot" or "circle" or "glyph";

        var gitKind = shape.Equals("arrow", StringComparison.OrdinalIgnoreCase) || color.Equals("danger", StringComparison.OrdinalIgnoreCase)
            ? CodeEditorGitChangeKind.Deleted
            : color.Equals("success", StringComparison.OrdinalIgnoreCase)
                ? CodeEditorGitChangeKind.Added
                : CodeEditorGitChangeKind.Modified;

        lock (_decorationLock)
        {
            var count = _types.Keys.Count(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal));
            if (count >= MaxDecorationTypesPerPlugin && !_types.ContainsKey((plugin.Id, typeId)))
            {
                return;
            }

            _types[(plugin.Id, typeId)] = new DecorationTypeSpec(plugin.Id, typeId, isBreakpoint, gitKind);
        }
    }

    public void DisposeDecorationType(PluginHost plugin, string typeId)
    {
        var affectedEditors = new HashSet<string>(StringComparer.Ordinal);
        lock (_decorationLock)
        {
            _types.Remove((plugin.Id, typeId));
            foreach (var key in _entries.Keys.Where(k =>
                         string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal)
                         && string.Equals(k.TypeId, typeId, StringComparison.Ordinal)).ToList())
            {
                _entries.Remove(key);
                affectedEditors.Add(key.EditorId);
            }
        }

        foreach (var edId in affectedEditors)
        {
            PushPluginDecorationsToBridge(edId, plugin.Id);
        }
    }

    public void SetDecorations(PluginHost plugin, string editorId, string typeId, JsonArray? rawEntries)
    {
        if (!plugin.Grants.Has("textEditor.decorate"))
        {
            return;
        }

        List<DecorationEntrySpec> parsed = [];
        if (rawEntries is not null)
        {
            for (var i = 0; i < rawEntries.Count && parsed.Count < MaxEntriesPerTypePerEditor; i++)
            {
                if (rawEntries[i] is not JsonObject obj)
                {
                    continue;
                }

                var startLine = Math.Max(1, AwPluginLiveHelpers.Int(obj, "startLine") ?? AwPluginLiveHelpers.Int(obj, "line") ?? 1);
                var endLine = Math.Max(startLine, AwPluginLiveHelpers.Int(obj, "endLine") ?? startLine);
                var entryId = AwPluginLiveHelpers.Str(obj, "id");
                var hoverText = AwPluginLiveHelpers.Str(obj, "hoverText") ?? AwPluginLiveHelpers.Str(obj, "tooltip");
                var data = obj["data"]?.DeepClone();
                parsed.Add(new DecorationEntrySpec(startLine, endLine, entryId, hoverText, data));
            }
        }

        lock (_decorationLock)
        {
            if (parsed.Count == 0)
            {
                _entries.Remove((editorId, plugin.Id, typeId));
            }
            else
            {
                _entries[(editorId, plugin.Id, typeId)] = parsed;
            }
        }

        PushPluginDecorationsToBridge(editorId, plugin.Id);
    }

    public void ClearDecorations(PluginHost plugin, string? editorId)
    {
        var affectedEditors = new HashSet<string>(StringComparer.Ordinal);
        lock (_decorationLock)
        {
            foreach (var key in _entries.Keys.Where(k =>
                         string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal)
                         && (editorId is null || string.Equals(k.EditorId, editorId, StringComparison.Ordinal))).ToList())
            {
                _entries.Remove(key);
                affectedEditors.Add(key.EditorId);
            }
        }

        if (editorId is null)
        {
            _bridge.ClearPluginDecorations(plugin.Id);
            return;
        }

        foreach (var edId in affectedEditors)
        {
            PushPluginDecorationsToBridge(edId, plugin.Id);
        }

        if (affectedEditors.Count == 0)
        {
            _bridge.SetGitGutterDecorations(editorId, plugin.Id, []);
            _bridge.SetBreakpointDecorations(editorId, plugin.Id, []);
        }
    }

    public void SetViewZone(
        PluginHost plugin,
        string editorId,
        string zoneId,
        string instanceId,
        int afterLine,
        double? heightInLines,
        JsonNode? tree)
    {
        if (!plugin.Grants.Has("textEditor.decorate"))
        {
            return;
        }

        var sink = _surfaces.CreateEventSink(plugin, instanceId);
        var zone = new AwPluginEditorViewZone(
            plugin.Id,
            editorId,
            zoneId,
            instanceId,
            afterLine,
            heightInLines,
            tree?.DeepClone(),
            sink);

        lock (_decorationLock)
        {
            var key = (plugin.Id, editorId, zoneId);
            if (!_viewZones.ContainsKey(key))
            {
                var count = _viewZones.Keys.Count(k =>
                    string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal)
                    && string.Equals(k.EditorId, editorId, StringComparison.Ordinal));
                if (count >= MaxViewZonesPerPluginPerEditor)
                {
                    return;
                }
            }

            _viewZones[key] = zone;
        }

        ViewZoneChanged?.Invoke(this, zone);
    }

    public void RemoveViewZone(PluginHost plugin, string editorId, string zoneId)
    {
        AwPluginEditorViewZone? removed;
        lock (_decorationLock)
        {
            _viewZones.Remove((plugin.Id, editorId, zoneId), out removed);
        }

        if (removed is not null)
        {
            ViewZoneChanged?.Invoke(this, removed with { Tree = null });
        }
    }

    public void RegisterWillSave(PluginHost plugin, string hookId, string handlerKey)
    {
        if (!plugin.Grants.Has("textEditor.write"))
        {
            return;
        }

        _willSaveHooks[(plugin.Id, hookId)] = handlerKey;
    }

    public void UnregisterWillSave(PluginHost plugin, string hookId) =>
        _willSaveHooks.TryRemove((plugin.Id, hookId), out _);

    public void Reset(PluginHost plugin)
    {
        foreach (var key in _listeners.Keys.Where(k => ReferenceEquals(k.Plugin, plugin)).ToList())
        {
            _listeners.TryRemove(key, out _);
        }

        foreach (var key in _willSaveHooks.Keys.Where(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal)).ToList())
        {
            _willSaveHooks.TryRemove(key, out _);
        }

        lock (_decorationLock)
        {
            foreach (var key in _types.Keys.Where(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal)).ToList())
            {
                _types.Remove(key);
            }

            foreach (var key in _entries.Keys.Where(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal)).ToList())
            {
                _entries.Remove(key);
            }

            foreach (var key in _viewZones.Keys.Where(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal)).ToList())
            {
                _viewZones.Remove(key);
            }
        }

        _bridge.ClearPluginDecorations(plugin.Id);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _bridge.GutterLineClicked -= OnBridgeGutterLineClicked;
        foreach (var editorId in _editors.Keys.ToList())
        {
            UnregisterEditor(editorId);
        }
    }

    private void OnBridgeGutterLineClicked(string editorId, int line) =>
        NotifyGutterClicked(editorId, line, isRightButton: false);

    private void PushPluginDecorationsToBridge(string editorId, string pluginId)
    {
        List<AwPluginGutterChange> gitChanges = [];
        List<AwPluginBreakpointDecoration> breakpoints = [];

        lock (_decorationLock)
        {
            foreach (var ((edId, pid, typeId), list) in _entries)
            {
                if (!string.Equals(edId, editorId, StringComparison.Ordinal)
                    || !string.Equals(pid, pluginId, StringComparison.Ordinal))
                {
                    continue;
                }

                var hasSpec = _types.TryGetValue((pid, typeId), out var spec);
                foreach (var entry in list)
                {
                    if (hasSpec && spec!.IsBreakpoint)
                    {
                        breakpoints.Add(new AwPluginBreakpointDecoration(
                            entry.StartLine,
                            CodeEditorBreakpointVisualState.Verified,
                            entry.HoverText));
                    }
                    else
                    {
                        var kind = ResolveGitChangeKind(entry.Data, hasSpec ? spec!.GitKind : CodeEditorGitChangeKind.Modified);
                        gitChanges.Add(new AwPluginGutterChange(entry.StartLine, entry.EndLine, kind, entry.EntryId));
                    }
                }
            }
        }

        _bridge.SetGitGutterDecorations(editorId, pluginId, gitChanges);
        _bridge.SetBreakpointDecorations(editorId, pluginId, breakpoints);
    }

    private static CodeEditorGitChangeKind ResolveGitChangeKind(JsonNode? data, CodeEditorGitChangeKind fallback)
    {
        if (data is JsonObject obj && obj["hunk"] is JsonObject hunk && AwPluginLiveHelpers.Str(hunk, "kind") is { } kind)
        {
            return kind.ToLowerInvariant() switch
            {
                "added" => CodeEditorGitChangeKind.Added,
                "deleted" => CodeEditorGitChangeKind.Deleted,
                "modified" => CodeEditorGitChangeKind.Modified,
                _ => fallback,
            };
        }

        return fallback;
    }

    private LiveEditorEntry RequireEditor(string editorId) =>
        _editors.TryGetValue(editorId, out var entry)
            ? entry
            : throw new PluginApiException("NotFound", $"Editor \"{editorId}\" is not open.");

    private void EmitToListeners(string eventName, JsonNode? payload, string? coalesceScope = null)
    {
        foreach (var (evt, plugin) in _listeners.Keys)
        {
            if (!string.Equals(evt, eventName, StringComparison.Ordinal) || plugin.State != PluginHostState.Running)
            {
                continue;
            }

            if (coalesceScope is not null)
            {
                plugin.EmitCoalesced(eventName, payload?.DeepClone(), coalesceScope: coalesceScope);
            }
            else
            {
                plugin.Emit(eventName, payload?.DeepClone());
            }
        }
    }

    private void EmitToPluginListeners(string eventName, string pluginId, JsonNode? payload)
    {
        foreach (var (evt, plugin) in _listeners.Keys)
        {
            if (string.Equals(evt, eventName, StringComparison.Ordinal)
                && string.Equals(plugin.Id, pluginId, StringComparison.Ordinal)
                && plugin.State == PluginHostState.Running)
            {
                plugin.Emit(eventName, payload?.DeepClone());
            }
        }
    }

    private static bool HasMetadataPermission(PluginHost plugin) =>
        plugin.Grants.Has("textEditor.decorate") || plugin.Grants.Has("textEditor.read");

    private static void RequireMetadataPermission(PluginHost plugin)
    {
        if (!HasMetadataPermission(plugin))
        {
            plugin.Grants.Require("textEditor.decorate");
        }
    }

    private static bool IsTextEditorEvent(string eventName) =>
        eventName is "textEditor.opened" or "textEditor.closed" or "textEditor.activeChanged"
            or "textEditor.contentChanged" or "textEditor.saved" or "textEditor.selectionChanged"
            or "textEditor.gutterClicked";

    private static JsonObject BuildMetadataJson(LiveEditorEntry entry)
    {
        var selections = new JsonArray();
        selections.Add((JsonNode)new JsonObject
        {
            ["startLine"] = entry.CursorLine,
            ["startColumn"] = entry.CursorColumn,
            ["endLine"] = entry.CursorLine,
            ["endColumn"] = entry.CursorColumn,
        });

        return new JsonObject
        {
            ["id"] = entry.Id,
            ["projectId"] = entry.ProjectId,
            ["path"] = entry.Path,
            ["languageId"] = entry.LanguageId,
            ["version"] = entry.Version,
            ["lineCount"] = entry.LineCount,
            ["isDirty"] = entry.IsDirty,
            ["isReadOnly"] = entry.IsReadOnly,
            ["isRemote"] = false,
            ["selections"] = selections,
        };
    }

    private static string ApplyRangeEdits(string text, JsonArray edits)
    {
        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var parsed = new List<(int StartLine, int StartCol, int EndLine, int EndCol, string Replacement)>(edits.Count);
        foreach (var item in edits)
        {
            if (item is not JsonObject editObj || editObj["range"] is not JsonObject rangeObj)
            {
                continue;
            }

            var sl = Math.Max(1, AwPluginLiveHelpers.Int(rangeObj, "startLine") ?? 1);
            var sc = Math.Max(1, AwPluginLiveHelpers.Int(rangeObj, "startColumn") ?? 1);
            var el = Math.Max(sl, AwPluginLiveHelpers.Int(rangeObj, "endLine") ?? sl);
            var ec = Math.Max(1, AwPluginLiveHelpers.Int(rangeObj, "endColumn") ?? sc);
            var replacement = AwPluginLiveHelpers.Str(editObj, "text") ?? string.Empty;
            parsed.Add((sl, sc, el, ec, replacement));
        }

        // Apply from bottom-right to top-left so earlier offsets stay valid.
        parsed.Sort(static (a, b) =>
        {
            var cmp = b.StartLine.CompareTo(a.StartLine);
            return cmp != 0 ? cmp : b.StartCol.CompareTo(a.StartCol);
        });

        var current = normalized;
        foreach (var edit in parsed)
        {
            var startOffset = ToOffset(current, edit.StartLine, edit.StartCol);
            var endOffset = ToOffset(current, edit.EndLine, edit.EndCol);
            if (endOffset < startOffset)
            {
                endOffset = startOffset;
            }

            current = string.Concat(current.AsSpan(0, startOffset), edit.Replacement, current.AsSpan(endOffset));
        }

        return current;
    }

    private static int ToOffset(string text, int line, int column)
    {
        var currentLine = 1;
        var index = 0;
        while (currentLine < line && index < text.Length)
        {
            if (text[index] == '\n')
            {
                currentLine++;
            }

            index++;
        }

        var lineStart = index;
        var lineEnd = text.IndexOf('\n', lineStart);
        if (lineEnd < 0)
        {
            lineEnd = text.Length;
        }

        return Math.Min(lineStart + Math.Max(0, column - 1), lineEnd);
    }

    private sealed record DecorationTypeSpec(string PluginId, string TypeId, bool IsBreakpoint, CodeEditorGitChangeKind GitKind);

    private sealed record DecorationEntrySpec(int StartLine, int EndLine, string? EntryId, string? HoverText, JsonNode? Data);

    private sealed class LiveEditorEntry
    {
        private readonly Lock _gate = new();
        private string _cachedText;

        public LiveEditorEntry(
            string id,
            string path,
            CodeEditor editor,
            string languageId,
            string? projectId,
            bool isReadOnly)
        {
            Id = id;
            Path = path;
            Editor = editor;
            LanguageId = languageId;
            ProjectId = projectId;
            IsReadOnly = isReadOnly;
            _cachedText = editor.GetText() ?? editor.Text ?? string.Empty;
            Version = 1;
            LineCount = CountLines(_cachedText);
        }

        public string Id { get; }

        public string Path { get; }

        public CodeEditor Editor { get; }

        public string LanguageId { get; }

        public string? ProjectId { get; }

        public bool IsReadOnly { get; }

        public int Version { get; private set; }

        public int LineCount { get; private set; }

        public bool IsDirty { get; private set; }

        public int CursorLine { get; private set; } = 1;

        public int CursorColumn { get; private set; } = 1;

        public EventHandler? TextChangedHandler { get; set; }

        public string ReadText()
        {
            lock (_gate)
            {
                var live = Editor.GetText();
                if (live is not null)
                {
                    _cachedText = live;
                    LineCount = CountLines(live);
                }

                return _cachedText;
            }
        }

        public void BumpVersion(string nextText, bool markDirty)
        {
            lock (_gate)
            {
                _cachedText = nextText;
                Version++;
                LineCount = CountLines(nextText);
                if (markDirty)
                {
                    IsDirty = true;
                }
            }
        }

        public void ApplyText(string nextText)
        {
            lock (_gate)
            {
                _cachedText = nextText;
                Version++;
                LineCount = CountLines(nextText);
                IsDirty = true;
            }

            Editor.SetText(nextText);
        }

        public void MarkSaved()
        {
            lock (_gate)
            {
                IsDirty = false;
            }
        }

        public void SetCursor(int line, int column)
        {
            lock (_gate)
            {
                CursorLine = Math.Max(1, line);
                CursorColumn = Math.Max(1, column);
            }
        }

        private static int CountLines(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return 1;
            }

            var lines = 1;
            foreach (var ch in text)
            {
                if (ch == '\n')
                {
                    lines++;
                }
            }

            return lines;
        }
    }
}

/// <summary>
/// Manages plugin-contributed custom WebView sessions (<c>webview.postMessage</c> / <c>view.webview.message</c>)
/// and constructs <see cref="AwPluginWebviewHost"/> controls with <c>AutoFreezeOnOverlay = true</c>.
/// </summary>
public sealed class AwPluginWebviewBridge
{
    private readonly ConcurrentDictionary<(string PluginId, string InstanceId), AwPluginWebviewSession> _sessions = new();

    public int ActiveSessionCount => _sessions.Count;

    public AwPluginWebviewSession CreateSession(
        PluginHost plugin,
        string viewId,
        string instanceId,
        string? entryRelativePath,
        WebViewBackend? backend = null)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        ArgumentException.ThrowIfNullOrWhiteSpace(viewId);
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);

        var html = ResolveEntryHtml(plugin, entryRelativePath);
        var baseUri = new Uri($"https://{plugin.Id.ToLowerInvariant()}.plugin.local/");
        var session = new AwPluginWebviewSession(this, plugin, viewId, instanceId, html, baseUri, backend);
        _sessions[(plugin.Id, instanceId)] = session;
        return session;
    }

    public AwPluginWebviewSession? Find(string pluginId, string instanceId) =>
        _sessions.GetValueOrDefault((pluginId, instanceId));

    public void PostMessageFromPlugin(string pluginId, string instanceId, JsonNode? message)
    {
        if (_sessions.TryGetValue((pluginId, instanceId), out var session))
        {
            session.DeliverMessageFromPlugin(message);
        }
    }

    public void RemoveSession(string pluginId, string instanceId) =>
        _sessions.TryRemove((pluginId, instanceId), out _);

    public void RemoveAll(string pluginId)
    {
        foreach (var key in _sessions.Keys.Where(k => string.Equals(k.PluginId, pluginId, StringComparison.Ordinal)).ToList())
        {
            if (_sessions.TryRemove(key, out var session))
            {
                session.MarkDisposed();
            }
        }
    }

    private static string? ResolveEntryHtml(PluginHost plugin, string? entryRelativePath)
    {
        if (string.IsNullOrWhiteSpace(entryRelativePath))
        {
            return null;
        }

        var packageRoot = Path.GetFullPath(plugin.Package.Directory);
        var candidate = Path.GetFullPath(Path.Combine(packageRoot, entryRelativePath));
        var rootWithSep = packageRoot.EndsWith(Path.DirectorySeparatorChar)
            ? packageRoot
            : packageRoot + Path.DirectorySeparatorChar;
        if (!candidate.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase) || !File.Exists(candidate))
        {
            return null;
        }

        return File.ReadAllText(candidate, Encoding.UTF8);
    }
}

/// <summary>Live bidirectional message channel backing an <see cref="AwPluginWebviewHost"/>.</summary>
public sealed class AwPluginWebviewSession : IAsyncDisposable
{
    private readonly AwPluginWebviewBridge _bridge;
    private readonly List<string> _messagesToWebview = [];
    private readonly Lock _gate = new();
    private bool _disposed;

    internal AwPluginWebviewSession(
        AwPluginWebviewBridge bridge,
        PluginHost plugin,
        string viewId,
        string instanceId,
        string? html,
        Uri baseUri,
        WebViewBackend? backend)
    {
        _bridge = bridge;
        Plugin = plugin;
        ViewId = viewId;
        InstanceId = instanceId;
        Html = html;
        BaseUri = baseUri;
        Backend = backend;
        Controller = new WebViewController { AutoFreezeOnOverlay = true };
    }

    public PluginHost Plugin { get; }

    public string PluginId => Plugin.Id;

    public string ViewId { get; }

    public string InstanceId { get; }

    public string? Html { get; }

    public Uri BaseUri { get; }

    public string BaseUrl => BaseUri.AbsoluteUri.TrimEnd('/');

    public WebViewController Controller { get; }

    public WebViewBackend? Backend { get; set; }

    public IReadOnlyList<string> MessagesToWebview
    {
        get { lock (_gate) return _messagesToWebview.ToArray(); }
    }

    public event EventHandler<string>? MessageFromPlugin;

    public AwPluginWebviewHost CreateWebviewHost(WebViewBackend? backendOverride = null) => new()
    {
        PluginId = PluginId,
        ViewId = ViewId,
        Html = Html,
        HtmlBaseUri = BaseUri,
        Controller = Controller,
        Backend = backendOverride ?? Backend,
        OnMessageFromWebview = ForwardMessageToPlugin,
    };

    /// <summary>Forwards a JSON payload sent by webview JavaScript into the plugin's <c>webview.onDidReceiveMessage</c>.</summary>
    public void ForwardMessageToPlugin(string jsonMessage)
    {
        if (_disposed || Plugin.State != PluginHostState.Running)
        {
            return;
        }

        JsonNode? payload;
        try
        {
            payload = string.IsNullOrWhiteSpace(jsonMessage) ? null : JsonNode.Parse(jsonMessage);
        }
        catch (System.Text.Json.JsonException)
        {
            payload = JsonValue.Create(jsonMessage);
        }

        Plugin.Emit(
            "view.webview.message",
            payload,
            matches: args => string.Equals(AwPluginLiveHelpers.Str(args as JsonObject, "instanceId"), InstanceId, StringComparison.Ordinal));
    }

    internal void DeliverMessageFromPlugin(JsonNode? message)
    {
        var json = message?.ToJsonString() ?? "null";
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _messagesToWebview.Add(json);
        }

        Controller.PostWebMessage(json);
        MessageFromPlugin?.Invoke(this, json);
    }

    internal void MarkDisposed()
    {
        lock (_gate)
        {
            _disposed = true;
        }
    }

    public async ValueTask DisposeAsync()
    {
        MarkDisposed();
        _bridge.RemoveSession(PluginId, InstanceId);
        if (Plugin.State == PluginHostState.Running)
        {
            try
            {
                await Plugin.InvokeAsync(
                    "view.close",
                    AwPluginLiveHelpers.CreateArgs(JsonValue.Create(InstanceId)),
                    TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (Exception e) when (e is PluginInvokeException or TimeoutException)
            {
            }
        }
    }
}

/// <summary>
/// Manages plugin-contributed custom file editors (<c>contributes.editors</c>, <c>editors.register</c>, <c>document.*</c>)
/// and produces live <see cref="AwPluginCustomEditorView"/> components.
/// </summary>
public sealed class AwPluginCustomEditorHost : IDisposable
{
    public const long DefaultMaxDocumentBytes = 10 * 1024 * 1024;

    private readonly PluginManager _manager;
    private readonly AwPluginSurfaceHub _surfaces;
    private readonly AwPluginWebviewBridge _webviews;
    private readonly ISettingsStore _settings;
    private readonly IPluginProjectContext _projects;
    private readonly ConcurrentDictionary<(string PluginId, string InstanceId), ScopedDocument> _documents = new();
    private volatile IReadOnlyList<AwPluginCustomEditorDescriptor> _editors = [];
    private int _nextInstance;
    private bool _disposed;

    public AwPluginCustomEditorHost(
        PluginManager manager,
        AwPluginSurfaceHub surfaces,
        AwPluginWebviewBridge webviews,
        ISettingsStore settings,
        IPluginProjectContext projects)
    {
        _manager = manager;
        _surfaces = surfaces;
        _webviews = webviews;
        _settings = settings;
        _projects = projects;
        _manager.HostChanged += OnHostsChanged;
        _manager.RegistrationsChanged += OnHostsChanged;
        Rebuild();
    }

    public IReadOnlyList<AwPluginCustomEditorDescriptor> Editors => _editors;

    public event EventHandler? Changed;

    public AwPluginCustomEditorDescriptor? Find(string editorId) =>
        _editors.FirstOrDefault(e => string.Equals(e.Id, editorId, StringComparison.Ordinal));

    public IReadOnlyList<AwPluginCustomEditorDescriptor> MatchFile(string filePath)
    {
        var fileName = Path.GetFileName(filePath);
        return _editors
            .Where(e => e.Contribution.Selector.Any(glob => Glob.IsMatch(glob, fileName) || Glob.IsMatch(glob, filePath.Replace('\\', '/'))))
            .ToArray();
    }

    public async Task<AwPluginCustomEditorSession> OpenCustomEditorAsync(
        string editorId,
        string filePath,
        WebViewBackend? webviewBackend = null,
        CancellationToken cancellationToken = default)
    {
        var descriptor = Find(editorId)
            ?? throw new PluginApiException("NotFound", $"Custom editor \"{editorId}\" is not contributed by an enabled plugin.");
        var plugin = await _manager.EnsureActiveAsync(descriptor.PluginId, waitForActivation: true, cancellationToken).ConfigureAwait(false)
            ?? throw new PluginApiException("Unavailable", $"Plugin \"{descriptor.PluginId}\" is not running.");
        await AwPluginPanelsHost.WaitForProviderAsync(plugin, "editor", editorId, cancellationToken).ConfigureAwait(false);

        var fullPath = Path.GetFullPath(filePath);
        var info = new FileInfo(fullPath);
        var maxSize = descriptor.Contribution.MaxSize ?? DefaultMaxDocumentBytes;
        if (info.Exists && info.Length > maxSize)
        {
            throw new PluginApiException("TooLarge", $"File exceeds maximum size ({maxSize} bytes) for custom editor \"{editorId}\".");
        }

        var seq = Interlocked.Increment(ref _nextInstance);
        var instanceId = $"editor:{editorId}:{seq}";
        var doc = new ScopedDocument(fullPath, descriptor.Contribution.Access, maxSize);
        _documents[(plugin.Id, instanceId)] = doc;

        AwPluginWebviewSession? webviewSession = null;
        var currentProject = _projects.Current;
        var ctx = new JsonObject
        {
            ["instanceId"] = instanceId,
            ["visible"] = true,
            ["document"] = new JsonObject
            {
                ["path"] = fullPath,
                ["name"] = Path.GetFileName(fullPath),
                ["size"] = info.Exists ? info.Length : 0L,
                ["isBinary"] = descriptor.Contribution.Binary,
            },
            ["project"] = currentProject is null
                ? null
                : new JsonObject
                {
                    ["id"] = currentProject.Id,
                    ["name"] = currentProject.Name,
                    ["path"] = currentProject.Path,
                },
        };

        if (descriptor.Contribution.Renderer == ViewRendererKind.Webview)
        {
            webviewSession = _webviews.CreateSession(plugin, editorId, instanceId, descriptor.Contribution.Entry, webviewBackend);
            ctx["webview"] = new JsonObject
            {
                ["supported"] = true,
                ["baseUrl"] = webviewSession.BaseUrl,
            };
        }

        var json = await plugin.InvokeAsync(
            "view.open",
            AwPluginLiveHelpers.CreateArgs(
                JsonValue.Create("editor"),
                JsonValue.Create(editorId),
                ctx),
            TimeSpan.FromSeconds(10),
            cancellationToken).ConfigureAwait(false);

        var parsed = string.IsNullOrWhiteSpace(json) ? null : JsonNode.Parse(json) as JsonObject;
        var canSave = AwPluginLiveHelpers.Bool(parsed, "canSave") ?? false;
        var surface = new AwPluginLiveSurface(_surfaces, plugin, editorId, instanceId, descriptor.DisplayTitle, parsed?["tree"], canSave);
        return new AwPluginCustomEditorSession(this, descriptor, fullPath, surface, webviewSession);
    }

    public async Task<string> ReadTextAsync(PluginHost plugin, string instanceId, CancellationToken cancellationToken)
    {
        var doc = RequireDocument(plugin, instanceId);
        return File.Exists(doc.Path)
            ? await File.ReadAllTextAsync(doc.Path, Encoding.UTF8, cancellationToken).ConfigureAwait(false)
            : string.Empty;
    }

    public async Task<string> ReadBytesBase64Async(
        PluginHost plugin,
        string instanceId,
        long? offset,
        int? length,
        CancellationToken cancellationToken)
    {
        var doc = RequireDocument(plugin, instanceId);
        if (!File.Exists(doc.Path))
        {
            return string.Empty;
        }

        var bytes = await File.ReadAllBytesAsync(doc.Path, cancellationToken).ConfigureAwait(false);
        var start = (int)Math.Clamp(offset ?? 0, 0, bytes.Length);
        var count = Math.Clamp(length ?? (bytes.Length - start), 0, bytes.Length - start);
        return Convert.ToBase64String(bytes, start, count);
    }

    public async Task WriteTextAsync(PluginHost plugin, string instanceId, string text, CancellationToken cancellationToken)
    {
        var doc = RequireDocument(plugin, instanceId);
        if (doc.Access != FileAccessKind.ReadWrite)
        {
            throw PluginApiException.Denied("editor.write", canRequest: false, doc.Path);
        }

        await File.WriteAllTextAsync(doc.Path, text, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
    }

    public async Task WriteBytesBase64Async(PluginHost plugin, string instanceId, string base64, CancellationToken cancellationToken)
    {
        var doc = RequireDocument(plugin, instanceId);
        if (doc.Access != FileAccessKind.ReadWrite)
        {
            throw PluginApiException.Denied("editor.write", canRequest: false, doc.Path);
        }

        var bytes = string.IsNullOrEmpty(base64) ? [] : Convert.FromBase64String(base64);
        await File.WriteAllBytesAsync(doc.Path, bytes, cancellationToken).ConfigureAwait(false);
    }

    public void RemoveDocument(string pluginId, string instanceId) =>
        _documents.TryRemove((pluginId, instanceId), out _);

    public void RemoveAll(PluginHost plugin)
    {
        foreach (var key in _documents.Keys.Where(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal)).ToList())
        {
            _documents.TryRemove(key, out _);
        }
    }

    public void Rebuild()
    {
        var lang = AwPluginLiveHelpers.LanguageOf(_settings);
        _editors = _manager.Hosts
            .Where(static h => h.State is not (PluginHostState.Failed or PluginHostState.Stopped))
            .SelectMany(h => h.Manifest.Contributes.Editors.Select(e => new AwPluginCustomEditorDescriptor(
                h,
                e,
                AwPluginLiveHelpers.EditorTitleOf(e, lang),
                AwPluginLiveHelpers.NormalizeIconName(e.Icon))))
            .OrderBy(static e => e.PluginId, StringComparer.Ordinal)
            .ThenBy(static e => e.Id, StringComparer.Ordinal)
            .ToArray();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _manager.HostChanged -= OnHostsChanged;
        _manager.RegistrationsChanged -= OnHostsChanged;
        _documents.Clear();
    }

    private void OnHostsChanged(object? sender, PluginHost host) => Rebuild();

    private ScopedDocument RequireDocument(PluginHost plugin, string instanceId) =>
        _documents.TryGetValue((plugin.Id, instanceId), out var doc)
            ? doc
            : throw new PluginApiException("NotFound", $"No open custom editor document for instance \"{instanceId}\".");

    private sealed record ScopedDocument(string Path, FileAccessKind Access, long MaxSize);
}

/// <summary>Live custom editor instance bridging a plugin editor to <see cref="AwPluginCustomEditorView"/>.</summary>
public sealed class AwPluginCustomEditorSession : IAsyncDisposable
{
    private readonly AwPluginCustomEditorHost _host;

    internal AwPluginCustomEditorSession(
        AwPluginCustomEditorHost host,
        AwPluginCustomEditorDescriptor descriptor,
        string filePath,
        AwPluginLiveSurface surface,
        AwPluginWebviewSession? webview)
    {
        _host = host;
        Descriptor = descriptor;
        FilePath = filePath;
        Surface = surface;
        Webview = webview;
    }

    public AwPluginCustomEditorDescriptor Descriptor { get; }

    public string FilePath { get; }

    public AwPluginLiveSurface Surface { get; }

    public AwPluginWebviewSession? Webview { get; }

    public AwPluginCustomEditorView CreateView() => new()
    {
        PluginId = Descriptor.PluginId,
        EditorType = Descriptor.Id,
        Location = AwFileLocation.Of(FilePath),
        IsReadOnly = Descriptor.Contribution.Access != FileAccessKind.ReadWrite,
        HasUnsavedChanges = Surface.IsDirty,
        DeclarativeTree = Webview is null ? Surface.Tree : null,
        EventSink = Surface.EventSink,
        WebviewHtml = Webview?.Html,
        WebviewController = Webview?.Controller,
        WebviewBackend = Webview?.Backend,
        OnWebviewMessage = Webview is null ? null : Webview.ForwardMessageToPlugin,
        OnSave = Surface.CanSave ? () => _ = Surface.SaveAsync() : null,
    };

    public async ValueTask DisposeAsync()
    {
        _host.RemoveDocument(Descriptor.PluginId, Surface.InstanceId);
        if (Webview is not null)
        {
            await Webview.DisposeAsync().ConfigureAwait(false);
        }

        await Surface.DisposeAsync().ConfigureAwait(false);
    }
}

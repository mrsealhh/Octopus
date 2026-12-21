using System.Collections.Concurrent;
using AwA.Arc;
using AwA.Arc.Editor.Lsp;

namespace Octopus.App.Plugins;

/// <summary>One plugin-contributed git-gutter change mapped onto <see cref="CodeEditor.SetGitLineChanges"/> (#356).</summary>
public sealed record AwPluginGutterChange(
    int StartLine,
    int EndLine,
    CodeEditorGitChangeKind Kind,
    string? EntryId = null);

/// <summary>One plugin-contributed breakpoint / glyph marker mapped onto <see cref="CodeEditor.SetBreakpointMarkers"/> (#356).</summary>
public sealed record AwPluginBreakpointDecoration(
    int LineNumber,
    CodeEditorBreakpointVisualState State = CodeEditorBreakpointVisualState.Verified,
    string? Tooltip = null);

/// <summary>
/// Bridges plugin text-editor decorations (<c>git-gutter</c>, breakpoint glyph markers) and LSP language
/// clients directly onto live <see cref="CodeEditor"/> controls (#356).
/// </summary>
public sealed class AwPluginTextEditorBridge : IDisposable
{
    private readonly Lock _gate = new();
    private readonly ConcurrentDictionary<string, EditorRegistration> _editors = new(StringComparer.Ordinal);
    private readonly Dictionary<(string EditorId, string PluginId), IReadOnlyList<AwPluginGutterChange>> _gitChanges = [];
    private readonly Dictionary<(string EditorId, string PluginId), IReadOnlyList<AwPluginBreakpointDecoration>> _breakpoints = [];
    private readonly Dictionary<string, IDisposable> _lspBindings = new(StringComparer.Ordinal);
    private bool _disposed;

    public event Action<string, int>? GutterLineClicked;

    public int RegisteredEditorCount => _editors.Count;

    public void RegisterEditor(string editorId, CodeEditor editor)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(editorId);
        ArgumentNullException.ThrowIfNull(editor);

        UnregisterEditor(editorId);

        void OnGutterClick(CodeEditorGutterClickEventArgs args) => GutterLineClicked?.Invoke(editorId, args.LineNumber);
        editor.GutterLineClicked += OnGutterClick;
        _editors[editorId] = new EditorRegistration(editor, OnGutterClick);

        PushDecorationsToEditor(editorId);
    }

    public void UnregisterEditor(string editorId)
    {
        if (_editors.TryRemove(editorId, out var reg))
        {
            reg.Editor.GutterLineClicked -= reg.GutterClickHandler;
        }

        lock (_gate)
        {
            if (_lspBindings.Remove(editorId, out var binding))
            {
                binding.Dispose();
            }

            foreach (var key in _gitChanges.Keys.Where(k => string.Equals(k.EditorId, editorId, StringComparison.Ordinal)).ToList())
            {
                _gitChanges.Remove(key);
            }

            foreach (var key in _breakpoints.Keys.Where(k => string.Equals(k.EditorId, editorId, StringComparison.Ordinal)).ToList())
            {
                _breakpoints.Remove(key);
            }
        }
    }

    /// <summary>Updates <c>git-gutter</c> line changes from <paramref name="pluginId"/> for <paramref name="editorId"/>.</summary>
    public void SetGitGutterDecorations(string editorId, string pluginId, IReadOnlyList<AwPluginGutterChange> changes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(editorId);
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        ArgumentNullException.ThrowIfNull(changes);

        lock (_gate)
        {
            if (changes.Count == 0)
            {
                _gitChanges.Remove((editorId, pluginId));
            }
            else
            {
                _gitChanges[(editorId, pluginId)] = changes;
            }
        }

        PushDecorationsToEditor(editorId);
    }

    /// <summary>Updates glyph-margin breakpoint/annotation markers from <paramref name="pluginId"/> for <paramref name="editorId"/>.</summary>
    public void SetBreakpointDecorations(string editorId, string pluginId, IReadOnlyList<AwPluginBreakpointDecoration> markers)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(editorId);
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        ArgumentNullException.ThrowIfNull(markers);

        lock (_gate)
        {
            if (markers.Count == 0)
            {
                _breakpoints.Remove((editorId, pluginId));
            }
            else
            {
                _breakpoints[(editorId, pluginId)] = markers;
            }
        }

        PushDecorationsToEditor(editorId);
    }

    /// <summary>Removes all decorations contributed by <paramref name="pluginId"/> across open editors.</summary>
    public void ClearPluginDecorations(string pluginId)
    {
        var affectedEditors = new HashSet<string>(StringComparer.Ordinal);
        lock (_gate)
        {
            foreach (var key in _gitChanges.Keys.Where(k => string.Equals(k.PluginId, pluginId, StringComparison.Ordinal)).ToList())
            {
                _gitChanges.Remove(key);
                affectedEditors.Add(key.EditorId);
            }

            foreach (var key in _breakpoints.Keys.Where(k => string.Equals(k.PluginId, pluginId, StringComparison.Ordinal)).ToList())
            {
                _breakpoints.Remove(key);
                affectedEditors.Add(key.EditorId);
            }
        }

        foreach (var editorId in affectedEditors)
        {
            PushDecorationsToEditor(editorId);
        }
    }

    /// <summary>Attaches a <see cref="LanguageClient"/> to a registered <see cref="CodeEditor"/> via AwA.Arc LSP extensions.</summary>
    public IDisposable? AttachLanguageClient(
        string editorId,
        LanguageClient client,
        Uri documentUri,
        string? languageId = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(documentUri);

        if (!_editors.TryGetValue(editorId, out var reg))
        {
            return null;
        }

        var binding = reg.Editor.AttachLanguageClient(client, documentUri, languageId);
        lock (_gate)
        {
            if (_lspBindings.Remove(editorId, out var previous))
            {
                previous.Dispose();
            }

            _lspBindings[editorId] = binding;
        }

        return binding;
    }

    private void PushDecorationsToEditor(string editorId)
    {
        if (!_editors.TryGetValue(editorId, out var reg))
        {
            return;
        }

        List<CodeEditorGitLineChange> compiledGit;
        List<CodeEditorBreakpointMarker> compiledBreakpoints;
        lock (_gate)
        {
            compiledGit = [];
            foreach (var (key, list) in _gitChanges)
            {
                if (!string.Equals(key.EditorId, editorId, StringComparison.Ordinal))
                {
                    continue;
                }

                foreach (var entry in list)
                {
                    var start = Math.Max(1, entry.StartLine);
                    var end = Math.Max(start, entry.EndLine);
                    compiledGit.Add(new CodeEditorGitLineChange(start, end, entry.Kind));
                }
            }

            compiledBreakpoints = [];
            foreach (var (key, list) in _breakpoints)
            {
                if (!string.Equals(key.EditorId, editorId, StringComparison.Ordinal))
                {
                    continue;
                }

                foreach (var marker in list)
                {
                    compiledBreakpoints.Add(new CodeEditorBreakpointMarker(
                        Math.Max(1, marker.LineNumber),
                        marker.State,
                        marker.Tooltip));
                }
            }
        }

        if (compiledGit.Count == 0)
        {
            reg.Editor.ClearGitLineChanges();
        }
        else
        {
            reg.Editor.SetGitLineChanges(compiledGit);
        }

        reg.Editor.ShowGlyphMargin = compiledBreakpoints.Count > 0;
        reg.Editor.SetBreakpointMarkers(compiledBreakpoints.Count == 0 ? null : compiledBreakpoints);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var editorId in _editors.Keys.ToList())
        {
            UnregisterEditor(editorId);
        }
    }

    private sealed record EditorRegistration(CodeEditor Editor, Action<CodeEditorGutterClickEventArgs> GutterClickHandler);
}

using Octopus.Core.Common;
using Octopus.Remote.Protocol;

namespace Octopus.App.Remote;

/// <summary>
/// Read-only allowlist of non-project files that remote clients may view on a host: known agent artifact/plan
/// directories (such as Antigravity's <c>~/.gemini/antigravity-cli/brain</c> and Claude's <c>~/.claude/plans</c>),
/// host session upload directories, and exact regular file paths explicitly referenced by ACP conversations on this
/// host (Markdown images/links, plan blocks, image blocks, and tool call targets).
/// Write, delete, rename, list, watch, and git operations remain strictly limited to registered project folders.
/// </summary>
public sealed class HostReadablePaths
{
    private const int MaxReferencedFiles = 1024;

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    private readonly string _userProfile;
    private readonly List<string> _artifactRoots;
    private readonly List<string> _explicitRoots;
    private readonly List<string> _sensitiveRoots;
    private readonly List<string> _sensitiveFiles;
    private readonly Lock _gate = new();
    private readonly HashSet<string> _referencedFiles = new(PathComparer);
    private readonly HashSet<string> _knownRawPaths = new(PathComparer);
    private readonly Queue<(string RawPath, string? RealPath)> _referencedOrder = new();
    private List<string>? _resolvedArtifactRoots;
    private List<string>? _resolvedExplicitRoots;
    private List<string>? _resolvedSensitiveRoots;
    private HashSet<string>? _resolvedSensitiveFiles;
    private Func<string, string>? _cachedResolver;

    public HostReadablePaths(IEnumerable<string>? extraReadOnlyRoots = null, string? userProfile = null)
    {
        _userProfile = string.IsNullOrWhiteSpace(userProfile)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : userProfile.Trim();

        _artifactRoots = BuildDefaultArtifactRoots(_userProfile);
        _explicitRoots = [];
        if (extraReadOnlyRoots is not null)
        {
            foreach (var root in extraReadOnlyRoots)
            {
                if (string.IsNullOrWhiteSpace(root)) continue;
                try { _explicitRoots.Add(Path.GetFullPath(root.Trim())); }
                catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { }
            }
        }

        (_sensitiveRoots, _sensitiveFiles) = BuildSensitiveBoundaries(_userProfile);
    }

    /// <summary>
    /// Returns true when <paramref name="realFullPath"/> (already symlink-resolved) is permitted for read-only access
    /// as an agent artifact, uploaded attachment, or conversation-referenced file.
    /// </summary>
    public bool IsReadOnlyAllowed(string realFullPath, Func<string, string> resolveRealPath)
    {
        if (string.IsNullOrWhiteSpace(realFullPath)) return false;

        var (explicitRoots, artifactRoots, sensitiveRoots, sensitiveFiles) = GetResolvedBoundaries(resolveRealPath);

        // Explicit upload roots are always allowed for read-only viewing (even if under temp or app data).
        for (var i = 0; i < explicitRoots.Count; i++)
        {
            if (IsWithin(explicitRoots[i], realFullPath))
            {
                return true;
            }
        }

        if (IsSensitivePath(realFullPath, sensitiveRoots, sensitiveFiles))
        {
            return false;
        }

        for (var i = 0; i < artifactRoots.Count; i++)
        {
            if (IsWithin(artifactRoots[i], realFullPath))
            {
                return true;
            }
        }

        lock (_gate)
        {
            return _referencedFiles.Contains(realFullPath);
        }
    }

    /// <summary>Records any file paths referenced in a conversation snapshot.</summary>
    public void RecordFromSnapshot(AcpSnapshotMessage? snapshot, string? workingDirectory, Func<string, string> resolveRealPath)
    {
        if (snapshot?.Entries is not { Count: > 0 } entries) return;
        for (var i = 0; i < entries.Count; i++)
        {
            RecordFromEntry(entries[i], workingDirectory, resolveRealPath);
        }
    }

    /// <summary>Records any file paths referenced in a paginated conversation history response.</summary>
    public void RecordFromHistory(AcpHistoryMessage? history, string? workingDirectory, Func<string, string> resolveRealPath)
    {
        if (history?.Entries is not { Count: > 0 } entries) return;
        for (var i = 0; i < entries.Count; i++)
        {
            RecordFromEntry(entries[i], workingDirectory, resolveRealPath);
        }
    }

    /// <summary>Records any file paths referenced in a live conversation update.</summary>
    public void RecordFromUpdate(AcpUpdateMessage? update, string? workingDirectory, Func<string, string> resolveRealPath)
    {
        if (update is null) return;
        if (update.Upserts is { Count: > 0 } upserts)
        {
            for (var i = 0; i < upserts.Count; i++)
            {
                RecordFromEntry(upserts[i], workingDirectory, resolveRealPath);
            }
        }

        var hasDeltas = update.BlockDeltas is { Count: > 0 };
        var deltaMayCompleteLink = false;
        if (hasDeltas)
        {
            var deltas = update.BlockDeltas!;
            for (var i = 0; i < deltas.Count; i++)
            {
                var delta = deltas[i];
                if (!string.IsNullOrWhiteSpace(delta.AppendText)
                    && delta.Kind is AcpBlockKinds.Markdown or AcpBlockKinds.Plan)
                {
                    if (delta.AppendText.IndexOfAny([')', '>']) >= 0)
                    {
                        deltaMayCompleteLink = true;
                        RecordFromMarkdown(delta.AppendText, workingDirectory, resolveRealPath);
                    }
                }
            }
        }

        // LegacyFallbackUpserts carries the full accumulated entry on every token delta; only rescan it when no
        // BlockDeltas were sent or when a delta contains ')' or '>' that could have closed a split link/image tag.
        if (update.LegacyFallbackUpserts is { Count: > 0 } fallback && (!hasDeltas || deltaMayCompleteLink))
        {
            for (var i = 0; i < fallback.Count; i++)
            {
                RecordFromEntry(fallback[i], workingDirectory, resolveRealPath);
            }
        }
    }

    /// <summary>Records any file paths referenced in a single timeline entry.</summary>
    public void RecordFromEntry(AcpEntryMessage? entry, string? workingDirectory, Func<string, string> resolveRealPath)
    {
        if (entry is null) return;

        if (!string.IsNullOrWhiteSpace(entry.Text))
        {
            RecordFromMarkdown(entry.Text, workingDirectory, resolveRealPath);
        }
        if (entry.Notes is { Count: > 0 } notes)
        {
            for (var i = 0; i < notes.Count; i++)
            {
                if (!string.IsNullOrWhiteSpace(notes[i].Text))
                {
                    RecordFromMarkdown(notes[i].Text, workingDirectory, resolveRealPath);
                }
            }
        }
        if (entry.Blocks is { Count: > 0 } blocks)
        {
            for (var i = 0; i < blocks.Count; i++)
            {
                var block = blocks[i];
                if (block.Kind is AcpBlockKinds.Markdown or AcpBlockKinds.Plan && !string.IsNullOrWhiteSpace(block.Text))
                {
                    RecordFromMarkdown(block.Text, workingDirectory, resolveRealPath);
                }
                else if (block.Kind == AcpBlockKinds.Image && !string.IsNullOrWhiteSpace(block.Image?.FilePath))
                {
                    RecordCandidate(block.Image.FilePath, workingDirectory, resolveRealPath);
                }
            }
        }
        if (entry.Tools is { Count: > 0 } tools)
        {
            for (var i = 0; i < tools.Count; i++)
            {
                if (!string.IsNullOrWhiteSpace(tools[i].Path))
                {
                    RecordCandidate(tools[i].Path, workingDirectory, resolveRealPath);
                }
            }
        }
    }

    /// <summary>Records any file paths found in Markdown links, Markdown images, or HTML img/a tags.</summary>
    public void RecordFromMarkdown(string markdown, string? workingDirectory, Func<string, string> resolveRealPath)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return;
        foreach (var rawTarget in ExtractMarkdownLinkTargets(markdown))
        {
            RecordCandidate(rawTarget, workingDirectory, resolveRealPath);
        }
    }

    /// <summary>Records a single candidate file path for read-only access if it resolves to a safe regular file.</summary>
    public void RecordCandidate(string? rawTarget, string? workingDirectory, Func<string, string> resolveRealPath)
    {
        var resolved = RemoteMarkdownImageUri.ResolveRemotePath(rawTarget, workingDirectory);
        if (string.IsNullOrWhiteSpace(resolved)) return;

        var expanded = ExpandHome(resolved, _userProfile);
        string full;
        try { full = Path.GetFullPath(expanded); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return; }

        lock (_gate)
        {
            if (_knownRawPaths.Contains(full)) return;
        }

        string realFull;
        try { realFull = resolveRealPath(full); }
        catch { return; }

        if (Directory.Exists(realFull)) return;
        var (_, _, sensitiveRoots, sensitiveFiles) = GetResolvedBoundaries(resolveRealPath);
        if (IsSensitivePath(realFull, sensitiveRoots, sensitiveFiles)) return;

        lock (_gate)
        {
            if (!_knownRawPaths.Add(full)) return;
            var addedReal = _referencedFiles.Add(realFull);
            _referencedOrder.Enqueue((full, addedReal ? realFull : null));
            while (_referencedOrder.Count > MaxReferencedFiles)
            {
                var (evictedRaw, evictedReal) = _referencedOrder.Dequeue();
                _knownRawPaths.Remove(evictedRaw);
                if (evictedReal is not null)
                {
                    _referencedFiles.Remove(evictedReal);
                }
            }
        }
    }

    /// <summary>
    /// Extracts link and image destinations from Markdown (<c>[text](dest)</c>, <c>![alt](dest)</c>,
    /// <c>&lt;img src="..."&gt;</c>, <c>&lt;a href="..."&gt;</c>) outside fenced code blocks.
    /// </summary>
    public static IEnumerable<string> ExtractMarkdownLinkTargets(string markdown)
    {
        if (string.IsNullOrEmpty(markdown)) yield break;
        if (!markdown.Contains("](", StringComparison.Ordinal)
            && !markdown.Contains("<img", StringComparison.OrdinalIgnoreCase)
            && !markdown.Contains("<a", StringComparison.OrdinalIgnoreCase))
        {
            yield break;
        }

        var i = 0;
        var atLineStart = true;
        string? activeFence = null;
        var inlineCodeTicks = 0;

        while (i < markdown.Length)
        {
            var ch = markdown[i];

            if (atLineStart && inlineCodeTicks == 0)
            {
                var lineStart = i;
                var ws = i;
                while (ws < markdown.Length && (markdown[ws] == ' ' || markdown[ws] == '\t')) ws++;
                if (ws - lineStart <= 3 && ws + 2 < markdown.Length && (markdown[ws] == '`' || markdown[ws] == '~'))
                {
                    var fenceChar = markdown[ws];
                    var fenceLen = 0;
                    while (ws + fenceLen < markdown.Length && markdown[ws + fenceLen] == fenceChar) fenceLen++;
                    if (fenceLen >= 3)
                    {
                        var lineEnd = markdown.IndexOf('\n', ws + fenceLen);
                        var sliceEnd = lineEnd < 0 ? markdown.Length : lineEnd + 1;
                        if (activeFence is null)
                        {
                            activeFence = new string(fenceChar, fenceLen);
                        }
                        else if (activeFence[0] == fenceChar && fenceLen >= activeFence.Length
                            && markdown.AsSpan(ws + fenceLen, (lineEnd < 0 ? markdown.Length : lineEnd) - (ws + fenceLen)).Trim().Length == 0)
                        {
                            activeFence = null;
                        }
                        i = sliceEnd;
                        atLineStart = true;
                        continue;
                    }
                }
            }

            if (activeFence is not null)
            {
                atLineStart = ch == '\n';
                i++;
                continue;
            }

            if (ch == '`')
            {
                var ticks = 0;
                while (i + ticks < markdown.Length && markdown[i + ticks] == '`') ticks++;
                if (inlineCodeTicks == 0) inlineCodeTicks = ticks;
                else if (inlineCodeTicks == ticks) inlineCodeTicks = 0;
                i += ticks;
                atLineStart = false;
                continue;
            }

            if (inlineCodeTicks > 0)
            {
                atLineStart = ch == '\n';
                i++;
                continue;
            }

            if (ch == ']' && i + 1 < markdown.Length && markdown[i + 1] == '('
                && TryReadParenDestination(markdown, i + 2, out var target, out var nextIdx))
            {
                if (target.Length > 0) yield return target;
                i = nextIdx;
                atLineStart = false;
                continue;
            }

            if (ch == '<' && i + 2 < markdown.Length)
            {
                if (TryReadHtmlAttribute(markdown, i, "img", "src", out var src, out var imgNext))
                {
                    if (src.Length > 0) yield return src;
                    i = imgNext;
                    atLineStart = false;
                    continue;
                }
                if (TryReadHtmlAttribute(markdown, i, "a", "href", out var href, out var aNext))
                {
                    if (href.Length > 0) yield return href;
                    i = aNext;
                    atLineStart = false;
                    continue;
                }
            }

            atLineStart = ch == '\n';
            i++;
        }
    }

    private static bool TryReadParenDestination(string text, int start, out string destination, out int nextIndex)
    {
        destination = "";
        nextIndex = start;
        var destStart = start;
        while (destStart < text.Length && text[destStart] is ' ' or '\t') destStart++;
        if (destStart >= text.Length) return false;

        int urlStart;
        int urlEnd;
        int afterUrl;
        if (text[destStart] == '<')
        {
            urlStart = destStart + 1;
            var closeAngle = text.IndexOf('>', urlStart);
            if (closeAngle < 0) return false;
            urlEnd = closeAngle;
            afterUrl = closeAngle + 1;
        }
        else
        {
            urlStart = destStart;
            var depth = 0;
            var j = urlStart;
            while (j < text.Length)
            {
                var c = text[j];
                if (c == '\\' && j + 1 < text.Length) { j += 2; continue; }
                if (c == '(') { depth++; j++; continue; }
                if (c == ')')
                {
                    if (depth == 0) break;
                    depth--;
                    j++;
                    continue;
                }
                if (char.IsWhiteSpace(c)) break;
                j++;
            }
            urlEnd = j;
            afterUrl = j;
        }

        var closeParen = -1;
        for (var j = afterUrl; j < text.Length; j++)
        {
            if (text[j] == '\n') return false;
            if (text[j] == ')') { closeParen = j; break; }
        }
        if (closeParen < 0 || urlEnd <= urlStart) return false;

        destination = text[urlStart..urlEnd].Trim();
        nextIndex = closeParen + 1;
        return true;
    }

    private static bool TryReadHtmlAttribute(
        string text,
        int start,
        string tagName,
        string attrName,
        out string value,
        out int nextIndex)
    {
        value = "";
        nextIndex = start;
        var afterName = start + 1 + tagName.Length;
        if (afterName >= text.Length) return false;
        if (!text.AsSpan(start + 1, tagName.Length).Equals(tagName, StringComparison.OrdinalIgnoreCase)) return false;
        if (!char.IsWhiteSpace(text[afterName]) && text[afterName] != '/') return false;

        var closeAngle = text.IndexOf('>', afterName);
        if (closeAngle < 0) return false;

        var i = afterName;
        while (i < closeAngle)
        {
            while (i < closeAngle && char.IsWhiteSpace(text[i])) i++;
            var nameStart = i;
            while (i < closeAngle && (char.IsLetterOrDigit(text[i]) || text[i] is '-' or '_')) i++;
            var nameSpan = text.AsSpan(nameStart, i - nameStart);
            while (i < closeAngle && char.IsWhiteSpace(text[i])) i++;
            if (i >= closeAngle || text[i] != '=')
            {
                if (i == nameStart) i++;
                continue;
            }
            i++;
            while (i < closeAngle && char.IsWhiteSpace(text[i])) i++;
            if (i >= closeAngle) break;

            int vStart;
            int vEnd;
            if (text[i] is '"' or '\'')
            {
                var quote = text[i++];
                vStart = i;
                var closeQuote = text.IndexOf(quote, vStart);
                if (closeQuote < 0 || closeQuote > closeAngle) break;
                vEnd = closeQuote;
                i = closeQuote + 1;
            }
            else
            {
                vStart = i;
                while (i < closeAngle && !char.IsWhiteSpace(text[i]) && text[i] is not ('>' or '/')) i++;
                vEnd = i;
            }

            if (nameSpan.Equals(attrName, StringComparison.OrdinalIgnoreCase))
            {
                value = text[vStart..vEnd].Trim();
                nextIndex = closeAngle + 1;
                return true;
            }
        }
        return false;
    }

    private (List<string> ExplicitRoots, List<string> ArtifactRoots, List<string> SensitiveRoots, HashSet<string> SensitiveFiles)
        GetResolvedBoundaries(Func<string, string> resolveRealPath)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_cachedResolver, resolveRealPath)
                && _resolvedExplicitRoots is not null
                && _resolvedArtifactRoots is not null
                && _resolvedSensitiveRoots is not null
                && _resolvedSensitiveFiles is not null)
            {
                return (_resolvedExplicitRoots, _resolvedArtifactRoots, _resolvedSensitiveRoots, _resolvedSensitiveFiles);
            }
        }

        var resolvedExplicit = ResolveAll(_explicitRoots, resolveRealPath);
        var resolvedArtifacts = ResolveAll(_artifactRoots, resolveRealPath);
        var resolvedSensitiveRoots = ResolveAll(_sensitiveRoots, resolveRealPath);
        var resolvedSensitiveFiles = new HashSet<string>(PathComparer);
        for (var i = 0; i < _sensitiveFiles.Count; i++)
        {
            var raw = _sensitiveFiles[i];
            resolvedSensitiveFiles.Add(Path.TrimEndingDirectorySeparator(raw));
            try
            {
                resolvedSensitiveFiles.Add(Path.TrimEndingDirectorySeparator(resolveRealPath(raw)));
            }
            catch { }
        }

        lock (_gate)
        {
            _cachedResolver = resolveRealPath;
            _resolvedExplicitRoots = resolvedExplicit;
            _resolvedArtifactRoots = resolvedArtifacts;
            _resolvedSensitiveRoots = resolvedSensitiveRoots;
            _resolvedSensitiveFiles = resolvedSensitiveFiles;
        }
        return (resolvedExplicit, resolvedArtifacts, resolvedSensitiveRoots, resolvedSensitiveFiles);
    }

    private static List<string> ResolveAll(List<string> paths, Func<string, string> resolveRealPath)
    {
        var result = new List<string>(paths.Count);
        for (var i = 0; i < paths.Count; i++)
        {
            try { result.Add(resolveRealPath(paths[i])); }
            catch { result.Add(paths[i]); }
        }
        return result;
    }

    private static bool IsSensitivePath(string realFullPath, List<string> sensitiveRoots, HashSet<string> sensitiveFiles)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(realFullPath);
        if (sensitiveFiles.Contains(trimmed))
        {
            return true;
        }
        for (var i = 0; i < sensitiveRoots.Count; i++)
        {
            if (IsWithin(sensitiveRoots[i], trimmed))
            {
                return true;
            }
        }
        return false;
    }

    private static List<string> BuildDefaultArtifactRoots(string userProfile)
    {
        var roots = new List<string>();
        if (string.IsNullOrWhiteSpace(userProfile)) return roots;

        AddNormalized(roots, Path.Combine(userProfile, ".gemini", "antigravity-cli", "brain"));
        AddNormalized(roots, Path.Combine(userProfile, ".gemini", "antigravity", "brain"));
        AddNormalized(roots, Path.Combine(userProfile, ".gemini", "tmp"));
        AddNormalized(roots, Path.Combine(userProfile, ".claude", "plans"));
        AddNormalized(roots, Path.Combine(userProfile, ".codex", "plans"));
        return roots;
    }

    private static (List<string> Roots, List<string> Files) BuildSensitiveBoundaries(string userProfile)
    {
        var roots = new List<string>();
        var files = new List<string>();

        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            AddNormalized(roots, Path.Combine(userProfile, ".ssh"));
            AddNormalized(roots, Path.Combine(userProfile, ".aws"));
            AddNormalized(roots, Path.Combine(userProfile, ".azure"));
            AddNormalized(roots, Path.Combine(userProfile, ".gnupg"));
            AddNormalized(roots, Path.Combine(userProfile, ".kube"));
            AddNormalized(roots, Path.Combine(userProfile, ".docker"));
            AddNormalized(roots, Path.Combine(userProfile, ".octopus"));
            AddNormalized(roots, Path.Combine(userProfile, ".config", "gcloud"));
            AddNormalized(roots, Path.Combine(userProfile, ".config", "gh"));
            AddNormalized(files, Path.Combine(userProfile, ".git-credentials"));
            AddNormalized(files, Path.Combine(userProfile, ".netrc"));
            AddNormalized(files, Path.Combine(userProfile, ".npmrc"));
            AddNormalized(files, Path.Combine(userProfile, ".pypirc"));
        }

        if (!OperatingSystem.IsWindows())
        {
            AddNormalized(roots, "/etc/ssh");
            AddNormalized(files, "/etc/passwd");
            AddNormalized(files, "/etc/shadow");
            AddNormalized(files, "/etc/sudoers");
            AddNormalized(files, "/private/etc/passwd");
            AddNormalized(files, "/private/etc/shadow");
            AddNormalized(files, "/private/etc/sudoers");
        }

        return (roots, files);
    }

    private static void AddNormalized(List<string> list, string path)
    {
        try { list.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { }
    }

    private static bool IsWithin(string root, string candidate)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(root);
        var fullCandidate = Path.TrimEndingDirectorySeparator(candidate);
        if (string.Equals(fullCandidate, fullRoot, PathComparison)) return true;
        var prefix = fullRoot.EndsWith(Path.DirectorySeparatorChar) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;
        return fullCandidate.Length > prefix.Length && fullCandidate.StartsWith(prefix, PathComparison);
    }

    private static string ExpandHome(string path, string userProfile) =>
        path == "~" ? userProfile
        : path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal)
            ? Path.Combine(userProfile, path[2..])
        : path;
}

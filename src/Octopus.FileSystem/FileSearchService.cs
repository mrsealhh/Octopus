using System.Buffers;
using System.Collections.Frozen;
using System.IO.Enumeration;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace Octopus.FileSystem;

/// <summary>Recursive name and content search (with regex, whole-word, case sensitivity, globs, and cross-file replace).</summary>
public sealed class FileSearchService(TimeProvider? timeProvider = null) : IFileSearchService, IDisposable
{
    public const int MaxNameResults = 500;
    internal const int MaxMatchesPerFile = 20;
    internal const int MaxMatchesTotal = 1000;
    internal const int MaxLineLength = 300;
    internal const long MaxFileSize = 1024 * 1024;
    private const int BinaryProbeSize = 8192;
    private const string ManifestFileName = "manifest.tsv";
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly UTF8Encoding Utf8WithBom = new(encoderShouldEmitUTF8Identifier: true);
    private static readonly UTF8Encoding Utf8Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    private static readonly FrozenSet<string> SkippedDirectories = new[]
    {
        ".git", "node_modules", "bin", "obj", ".vs", ".idea", "dist", "build", "target", ".next", "__pycache__",
        ".gradle", ".venv", ".svn", ".hg",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> SkippedDirectoriesLookup =
        SkippedDirectories.GetAlternateLookup<ReadOnlySpan<char>>();

    private static readonly EnumerationOptions Options = new()
    {
        IgnoreInaccessible = true,
        RecurseSubdirectories = false,
        AttributesToSkip = 0,
    };

    private readonly FileContentIndex _contentIndex = new(timeProvider ?? TimeProvider.System);

    public bool HasIndexedContentSearch(string root, string query, ContentSearchOptions options) =>
        CanIndexQuery(query, options) && _contentIndex.IsReady(root);

    private static bool CanIndexQuery(string query, ContentSearchOptions options) =>
        !options.UseRegex && !options.WholeWord && ContentTrigrams.CanFilter(query);

    public void Dispose() => _contentIndex.Dispose();

    public async IAsyncEnumerable<FileEntry> SearchNamesAsync(
        string root, string query, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(query)) yield break;
        // Best matches first needs the whole walk: collect on a worker, then order.
        var found = await Task.Run(() => CollectNames(root, query, cancellationToken), cancellationToken).ConfigureAwait(false);
        foreach (var entry in found)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return entry;
        }
    }

    private static List<FileEntry> CollectNames(string root, string query, CancellationToken token)
    {
        var matches = new List<(FileEntry Entry, int Rank)>();
        foreach (var (entry, _) in Walk(root, inspectFileLinks: false, token))
        {
            var index = entry.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase);
            if (index < 0) continue;
            var rank = entry.Name.Equals(query, StringComparison.OrdinalIgnoreCase) ? 0 : index == 0 ? 1 : 2;
            matches.Add((entry, rank));
        }
        return matches
            .OrderBy(m => m.Rank)
            .ThenBy(m => m.Entry.FullPath.Length)
            .ThenBy(m => m.Entry.FullPath, StringComparer.OrdinalIgnoreCase)
            .Take(MaxNameResults)
            .Select(m => m.Entry)
            .ToList();
    }

    public IAsyncEnumerable<ContentMatch> SearchContentAsync(
        string root, string query, CancellationToken cancellationToken = default) =>
        SearchContentAsync(root, query, new ContentSearchOptions(), onTruncated: null, cancellationToken);

    public async IAsyncEnumerable<ContentMatch> SearchContentAsync(
        string root,
        string query,
        ContentSearchOptions options,
        Action<bool>? onTruncated = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(query)) yield break;
        cancellationToken.ThrowIfCancellationRequested();

        var useLiteralFastPath = !options.UseRegex && !options.WholeWord;
        var literalComparison = options.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var asciiQueryBytes = useLiteralFastPath ? TryBuildAsciiQueryBytes(query, options.CaseSensitive) : null;
        var matcher = useLiteralFastPath ? null : CompileMatcher(query, options);
        var includeGlobs = ParseGlobs(options.IncludeGlob);
        var excludeGlobs = ParseGlobs(options.ExcludeGlob);
        var canUseIndex = CanIndexQuery(query, options);
        var searchedIndex = 0;
        var truncated = false;

        var workerCount = Math.Clamp(Environment.ProcessorCount, 2, 8);
        var maxInFlight = workerCount * 16;
        using var searchCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var searchToken = searchCts.Token;
        using var inFlight = new SemaphoreSlim(maxInFlight, maxInFlight);
        var workChannel = Channel.CreateBounded<(int Seq, string Path)>(
            new BoundedChannelOptions(maxInFlight) { SingleWriter = true, SingleReader = false });
        var resultChannel = Channel.CreateUnbounded<(int Seq, List<ContentMatch>? Matches, bool FileTruncated)>(
            new UnboundedChannelOptions { SingleWriter = false, SingleReader = true });

        var pipelineTask = Task.Run(async () =>
        {
            Exception? error = null;
            try
            {
                var producerTask = Task.Run(async () =>
                {
                    Exception? producerError = null;
                    try
                    {
                        var candidates = canUseIndex ? _contentIndex.FindCandidates(root, query, searchToken) : null;
                        Volatile.Write(ref searchedIndex, candidates is not null ? 1 : 0);
                        var seq = 0;
                        foreach (var path in candidates ?? EnumerateFiles(root, includeGlobs, excludeGlobs, searchToken))
                        {
                            searchToken.ThrowIfCancellationRequested();
                            if (!MatchesPathFilters(root, path, includeGlobs, excludeGlobs)) continue;
                            await inFlight.WaitAsync(searchToken).ConfigureAwait(false);
                            try
                            {
                                await workChannel.Writer.WriteAsync((seq++, path), searchToken).ConfigureAwait(false);
                            }
                            catch
                            {
                                inFlight.Release();
                                throw;
                            }
                        }
                    }
                    catch (OperationCanceledException) when (searchToken.IsCancellationRequested)
                    {
                    }
                    catch (Exception e)
                    {
                        producerError = e;
                    }
                    finally
                    {
                        workChannel.Writer.TryComplete(producerError);
                    }
                }, CancellationToken.None);

                var workers = new Task[workerCount];
                for (var w = 0; w < workerCount; w++)
                {
                    workers[w] = Task.Run(async () =>
                    {
                        try
                        {
                            await foreach (var (seq, path) in workChannel.Reader.ReadAllAsync(searchToken).ConfigureAwait(false))
                            {
                                var fileMatches = useLiteralFastPath
                                    ? SearchFileLiteral(path, query, literalComparison, asciiQueryBytes, out var fileTruncated, searchToken)
                                    : SearchFile(path, matcher!, out fileTruncated, searchToken);
                                resultChannel.Writer.TryWrite((seq, fileMatches, fileTruncated));
                            }
                        }
                        catch (OperationCanceledException) when (searchToken.IsCancellationRequested)
                        {
                        }
                        catch
                        {
                            searchCts.Cancel();
                            throw;
                        }
                    }, CancellationToken.None);
                }

                await producerTask.ConfigureAwait(false);
                await Task.WhenAll(workers).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (searchToken.IsCancellationRequested)
            {
            }
            catch (Exception e)
            {
                error = e;
            }
            finally
            {
                resultChannel.Writer.TryComplete(error);
            }
        }, CancellationToken.None);

        var total = 0;
        var nextSeq = 0;
        var reachedLimit = false;
        var pending = new Dictionary<int, (List<ContentMatch>? Matches, bool FileTruncated)>();
        try
        {
            await foreach (var item in resultChannel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                pending[item.Seq] = (item.Matches, item.FileTruncated);
                while (pending.Remove(nextSeq, out var ready))
                {
                    nextSeq++;
                    inFlight.Release();
                    if (ready.Matches is { Count: > 0 } fileMatches)
                    {
                        if (ready.FileTruncated) truncated = true;
                        foreach (var match in fileMatches)
                        {
                            yield return match;
                            if (++total >= MaxMatchesTotal)
                            {
                                truncated = true;
                                reachedLimit = true;
                                break;
                            }
                        }
                        if (reachedLimit) break;
                    }
                }
                if (reachedLimit)
                {
                    searchCts.Cancel();
                    break;
                }
            }
            if (!reachedLimit)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
        finally
        {
            searchCts.Cancel();
            await pipelineTask.ConfigureAwait(false);
            if (canUseIndex && Volatile.Read(ref searchedIndex) == 0 && !cancellationToken.IsCancellationRequested)
            {
                _ = Task.Run(() => _contentIndex.Warm(root), cancellationToken);
            }
            onTruncated?.Invoke(truncated);
        }
    }

    public Task<FileReplaceSummary> ReplaceInFilesAsync(
        string root,
        string query,
        string replacement,
        ContentSearchOptions options,
        IReadOnlyCollection<string>? targetFiles = null,
        IReadOnlySet<string>? dirtyFiles = null,
        string? backupRootDirectory = null,
        bool dryRun = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(query))
        {
            return Task.FromResult(new FileReplaceSummary(0, 0, [], []));
        }
        var matcher = CompileMatcher(query, options);
        var includeGlobs = ParseGlobs(options.IncludeGlob);
        var excludeGlobs = ParseGlobs(options.ExcludeGlob);
        var comparer = PathGlob.PlatformIgnoresCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        HashSet<string>? targetSet = null;
        if (targetFiles is { Count: > 0 })
        {
            targetSet =
            [
                with(comparer),
                ..targetFiles,
            ];
        }
        HashSet<string>? dirtySet = null;
        if (dirtyFiles is { Count: > 0 })
        {
            dirtySet =
            [
                with(comparer),
                ..dirtyFiles,
            ];
        }

        return Task.Run(() =>
        {
            var modified = new List<string>();
            var skippedDirty = new List<string>();
            var totalReplacements = 0;
            string? backupDir = null;
            var backupIndex = 0;
            StreamWriter? manifest = null;

            var candidates = targetSet is not null
                ? targetSet
                : EnumerateFiles(root, includeGlobs, excludeGlobs, cancellationToken).Where(path => MatchesPathFilters(root, path, includeGlobs, excludeGlobs));

            try
            {
                foreach (var filePath in candidates)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!File.Exists(filePath)) continue;
                    var info = new FileInfo(filePath);
                    if (info.Length > MaxFileSize) continue;

                    byte[] rawBytes;
                    try
                    {
                        rawBytes = File.ReadAllBytes(filePath);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        continue;
                    }
                    if (IsBinary(rawBytes)) continue;

                    var hasUtf8Bom = rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF;
                    string originalText;
                    try
                    {
                        originalText = hasUtf8Bom
                            ? Utf8Strict.GetString(rawBytes, 3, rawBytes.Length - 3)
                            : Utf8Strict.GetString(rawBytes);
                    }
                    catch (DecoderFallbackException)
                    {
                        continue;
                    }

                    var (updatedText, count) = ReplaceText(originalText, matcher, replacement, options.UseRegex);
                    if (count == 0 || string.Equals(updatedText, originalText, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (dirtySet is not null && dirtySet.Contains(filePath))
                    {
                        skippedDirty.Add(filePath);
                        continue;
                    }

                    if (!dryRun)
                    {
                        if (!string.IsNullOrWhiteSpace(backupRootDirectory))
                        {
                            if (backupDir is null)
                            {
                                backupDir = Path.Combine(backupRootDirectory, DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss-fff"));
                                Directory.CreateDirectory(backupDir);
                                // One row per file, flushed as it is written: a failure mid-run can still undo.
                                manifest = new StreamWriter(Path.Combine(backupDir, ManifestFileName), append: false, Utf8NoBom) { AutoFlush = true };
                            }
                            var backupName = $"{backupIndex:D4}.bak";
                            File.WriteAllBytes(Path.Combine(backupDir, backupName), rawBytes);
                            // The manifest row lands before the file does: whatever was already replaced stays undoable.
                            manifest!.WriteLine(ManifestLine(backupName, filePath, TryGetUnixFileMode(filePath)));
                            backupIndex++;
                        }

                        var outEncoding = hasUtf8Bom ? Utf8WithBom : Utf8NoBom;
                        var updatedBytes = outEncoding.GetBytes(updatedText);
                        WriteAtomic(filePath, updatedBytes);
                        _contentIndex.PathReplaced(filePath);
                    }
                    modified.Add(filePath);
                    totalReplacements += count;
                }
            }
            finally
            {
                manifest?.Dispose();
            }

            return new FileReplaceSummary(modified.Count, totalReplacements, modified, skippedDirty, backupDir);
        }, cancellationToken);
    }

    public Task<int> RestoreReplaceBackupAsync(string backupDirectory, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            if (string.IsNullOrWhiteSpace(backupDirectory)) return 0;
            var manifestPath = Path.Combine(backupDirectory, ManifestFileName);
            if (!File.Exists(manifestPath)) return 0;
            var restored = 0;
            foreach (var line in File.ReadAllLines(manifestPath, Encoding.UTF8))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (ParseManifestLine(line) is not { } entry) continue;
                var bakPath = Path.Combine(backupDirectory, entry.BackupName);
                if (!File.Exists(bakPath)) continue;
                WriteAtomic(entry.OriginalPath, File.ReadAllBytes(bakPath));
                _contentIndex.PathReplaced(entry.OriginalPath);
                if (entry.Mode is { } mode)
                {
                    TrySetUnixFileMode(entry.OriginalPath, mode);
                }
                restored++;
            }
            return restored;
        }, cancellationToken);

    /// <summary>One manifest row: "name&lt;TAB&gt;path" or "name&lt;TAB&gt;path&lt;TAB&gt;mode" ("-" when there are no permission bits to keep).</summary>
    private static string ManifestLine(string backupName, string originalPath, UnixFileMode? mode) =>
        mode is { } m
            ? $"{backupName}\t{originalPath}\t{(int)m}"
            : $"{backupName}\t{originalPath}\t-";

    private static (string BackupName, string OriginalPath, UnixFileMode? Mode)? ParseManifestLine(string line)
    {
        var first = line.IndexOf('\t');
        if (first <= 0) return null;
        var rest = line[(first + 1)..];
        var last = rest.LastIndexOf('\t');
        if (last >= 0)
        {
            var tail = rest[(last + 1)..];
            if (tail == "-") return (line[..first], rest[..last], null);
            if (int.TryParse(tail, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var mode))
            {
                return (line[..first], rest[..last], (UnixFileMode)mode);
            }
        }
        return rest.Length > 0 ? (line[..first], rest, null) : null;
    }

    /// <summary>The file's Unix mode bits at backup time; null on Windows or when they cannot be read.</summary>
    private static UnixFileMode? TryGetUnixFileMode(string path)
    {
        if (OperatingSystem.IsWindows()) return null;
        try
        {
            return File.GetUnixFileMode(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return null;
        }
    }

    /// <summary>The content is already back by the time the mode is applied: the bits are a best effort.</summary>
    private static void TrySetUnixFileMode(string path, UnixFileMode mode)
    {
        if (OperatingSystem.IsWindows()) return;
        try
        {
            File.SetUnixFileMode(path, mode);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // The restore of the bytes still counts.
        }
    }

    private static Regex CompileMatcher(string query, ContentSearchOptions options)
    {
        var pattern = options.UseRegex ? query : Regex.Escape(query);
        if (options.WholeWord)
        {
            pattern = $@"(?<![\p{{L}}\p{{N}}_])(?:{pattern})(?![\p{{L}}\p{{N}}_])";
        }
        var regexOptions = RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Multiline;
        if (!options.CaseSensitive)
        {
            regexOptions |= RegexOptions.IgnoreCase;
        }
        return new Regex(pattern, regexOptions, RegexTimeout);
    }

    private static (string Updated, int Count) ReplaceText(string text, Regex matcher, string replacement, bool useRegex)
    {
        var count = 0;
        var updated = matcher.Replace(text, m =>
        {
            count++;
            return useRegex ? m.Result(replacement) : replacement;
        });
        return (updated, count);
    }

    private static List<PathGlob> ParseGlobs(string? raw)
    {
        var globs = new List<PathGlob>();
        if (string.IsNullOrWhiteSpace(raw)) return globs;
        foreach (var part in raw.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.Length > 0)
            {
                globs.Add(new PathGlob(part, PathGlob.PlatformIgnoresCase));
            }
        }
        return globs;
    }

    private static bool MatchesPathFilters(string root, string fullPath, List<PathGlob> includeGlobs, List<PathGlob> excludeGlobs)
    {
        if (includeGlobs.Count == 0 && excludeGlobs.Count == 0) return true;
        var relative = Path.GetRelativePath(root, fullPath);
        if (includeGlobs.Count > 0)
        {
            var matched = false;
            for (var i = 0; i < includeGlobs.Count; i++)
            {
                if (includeGlobs[i].IsMatch(relative))
                {
                    matched = true;
                    break;
                }
            }
            if (!matched) return false;
        }
        for (var i = 0; i < excludeGlobs.Count; i++)
        {
            if (excludeGlobs[i].IsMatch(relative)) return false;
        }
        return true;
    }

    private static bool ShouldTraverseDirectory(string root, string fullPath, List<PathGlob>? includeGlobs, List<PathGlob>? excludeGlobs)
    {
        var hasInclude = includeGlobs is { Count: > 0 };
        var hasExclude = excludeGlobs is { Count: > 0 };
        if (!hasInclude && !hasExclude) return true;
        var relative = Path.GetRelativePath(root, fullPath).AsSpan();
        if (includeGlobs is { Count: > 0 })
        {
            var couldMatch = false;
            for (var i = 0; i < includeGlobs.Count; i++)
            {
                if (includeGlobs[i].CouldMatchInside(relative))
                {
                    couldMatch = true;
                    break;
                }
            }
            if (!couldMatch) return false;
        }
        if (excludeGlobs is { Count: > 0 })
        {
            for (var i = 0; i < excludeGlobs.Count; i++)
            {
                if (excludeGlobs[i].MatchesAllInside(relative)) return false;
            }
        }
        return true;
    }

    private static byte[]? TryBuildAsciiQueryBytes(string query, bool caseSensitive)
    {
        var bytes = new byte[query.Length];
        for (var i = 0; i < query.Length; i++)
        {
            var c = query[i];
            if (c > 0x7F) return null;
            bytes[i] = !caseSensitive && c is >= 'A' and <= 'Z' ? (byte)(c | 0x20) : (byte)c;
        }
        return bytes;
    }

    private static bool ContainsAsciiIgnoreCase(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> lowerNeedle)
    {
        var needleLen = lowerNeedle.Length;
        if (needleLen == 0) return true;
        if (haystack.Length < needleLen) return false;

        var firstLower = lowerNeedle[0];
        var firstUpper = firstLower is >= (byte)'a' and <= (byte)'z' ? (byte)(firstLower - 32) : firstLower;
        var limit = haystack.Length - needleLen;
        var offset = 0;

        while (offset <= limit)
        {
            var slice = haystack.Slice(offset, limit - offset + 1);
            var idx = firstLower == firstUpper
                ? slice.IndexOf(firstLower)
                : slice.IndexOfAny(firstLower, firstUpper);
            if (idx < 0) return false;
            offset += idx;

            var matched = true;
            for (var i = 1; i < needleLen; i++)
            {
                var b = haystack[offset + i];
                var n = lowerNeedle[i];
                if (b == n) continue;
                if (n is >= (byte)'a' and <= (byte)'z' && (b | 0x20) == n) continue;
                matched = false;
                break;
            }
            if (matched) return true;
            offset++;
        }
        return false;
    }

    private static bool IsBinary(byte[] bytes) =>
        Array.IndexOf(bytes, (byte)0, 0, Math.Min(bytes.Length, BinaryProbeSize)) >= 0;

    /// <summary>
    /// Replaces a file's content without ever leaving it half written: the new bytes go into a temporary file beside
    /// it, which then takes its place. A link is followed (the file it points to is replaced, the link stays), and on
    /// systems that have them the file's permission bits are kept — the same contract as the app layer's
    /// <c>AtomicFileWriter</c>, duplicated here because Octopus.FileSystem cannot depend on Octopus.App.
    /// </summary>
    private static void WriteAtomic(string path, byte[] bytes)
    {
        var target = path;
        try
        {
            if (new FileInfo(path).ResolveLinkTarget(returnFinalTarget: true) is { } linked)
            {
                target = linked.FullName;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Not a link we can follow: the path itself is written.
        }
        var directory = Path.GetDirectoryName(Path.GetFullPath(target));
        var temp = Path.Combine(string.IsNullOrEmpty(directory) ? "." : directory, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            KeepPermissions(target, temp);
            File.Move(temp, target, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            throw;
        }
    }

    /// <summary>The replacement keeps the permissions of the file it replaces (an edited script stays runnable), minus set-id bits.</summary>
    private static void KeepPermissions(string original, string replacement)
    {
        if (OperatingSystem.IsWindows()) return;
        try
        {
            File.SetUnixFileMode(replacement, File.GetUnixFileMode(original) & ~(UnixFileMode.SetUser | UnixFileMode.SetGroup));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // No permission bits to keep, or none this process may set: the new file keeps the default mode.
        }
    }

    private static List<ContentMatch>? SearchFileLiteral(
        string path,
        string query,
        StringComparison comparison,
        byte[]? asciiQueryBytes,
        out bool truncated,
        CancellationToken token)
    {
        truncated = false;
        List<ContentMatch>? matches = null;
        byte[]? rentedBytes = null;
        char[]? rentedChars = null;
        try
        {
            var rawSpan = ReadLiteralBytes(path, ref rentedBytes);
            if (rawSpan.IsEmpty) return null;

            // Fast UTF-8 byte-level whole-file reject for pure ASCII queries before decoding to UTF-16.
            if (asciiQueryBytes is not null)
            {
                var found = comparison == StringComparison.Ordinal
                    ? rawSpan.IndexOf(asciiQueryBytes) >= 0
                    : ContainsAsciiIgnoreCase(rawSpan, asciiQueryBytes);
                if (!found) return null;
            }

            var maxChars = Encoding.UTF8.GetMaxCharCount(rawSpan.Length);
            rentedChars = ArrayPool<char>.Shared.Rent(maxChars);
            var charCount = Encoding.UTF8.GetChars(rawSpan, rentedChars);
            var textSpan = rentedChars.AsSpan(0, charCount);
            var querySpan = query.AsSpan();

            // Fast whole-file reject: ~98% of files do not contain the literal query and exit with 0 string allocations.
            if (asciiQueryBytes is null && textSpan.IndexOf(querySpan, comparison) < 0)
            {
                return null;
            }

            var pos = 0;
            var lineNumber = 0;
            while (pos < textSpan.Length)
            {
                lineNumber++;
                if ((lineNumber & 0xFF) == 0) token.ThrowIfCancellationRequested();

                var remaining = textSpan[pos..];
                var nl = remaining.IndexOfAny('\n', '\r');
                ReadOnlySpan<char> lineSpan;
                if (nl < 0)
                {
                    lineSpan = remaining;
                    pos = textSpan.Length;
                }
                else
                {
                    lineSpan = remaining[..nl];
                    pos += nl + 1;
                    if (remaining[nl] == '\r' && pos < textSpan.Length && textSpan[pos] == '\n')
                    {
                        pos++;
                    }
                }

                var idx = lineSpan.IndexOf(querySpan, comparison);
                if (idx < 0) continue;

                var previewSpan = lineSpan.Length > MaxLineLength ? lineSpan[..MaxLineLength] : lineSpan;
                (matches ??= []).Add(new ContentMatch(path, lineNumber, idx, new string(previewSpan), query.Length));
                if (matches.Count >= MaxMatchesPerFile)
                {
                    truncated = true;
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // Unreadable file: no matches.
        }
        finally
        {
            if (rentedChars is not null) ArrayPool<char>.Shared.Return(rentedChars);
            if (rentedBytes is not null) ArrayPool<byte>.Shared.Return(rentedBytes);
        }
        return matches;
    }

    internal static ReadOnlySpan<byte> ReadLiteralBytes(string path, ref byte[]? buffer)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
        var length = stream.Length;
        if (length == 0 || length > MaxFileSize) return [];

        buffer = ArrayPool<byte>.Shared.Rent((int)length);
        var totalRead = 0;
        while (totalRead < length)
        {
            var read = stream.Read(buffer.AsSpan(totalRead, (int)length - totalRead));
            if (read == 0) break;
            totalRead += read;
        }
        var bytes = buffer.AsSpan(0, totalRead);
        if (bytes[..Math.Min(bytes.Length, BinaryProbeSize)].Contains((byte)0)) return [];
        return bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? bytes[3..] : bytes;
    }

    private static List<ContentMatch>? SearchFile(string path, Regex matcher, out bool truncated, CancellationToken token)
    {
        truncated = false;
        List<ContentMatch>? matches = null;
        try
        {
            var info = new FileInfo(path);
            if (info.Length > MaxFileSize) return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var probeLen = Math.Min(BinaryProbeSize, (int)Math.Min(info.Length, BinaryProbeSize));
            if (probeLen > 0)
            {
                var probe = ArrayPool<byte>.Shared.Rent(probeLen);
                try
                {
                    var read = stream.Read(probe, 0, probeLen);
                    if (Array.IndexOf(probe, (byte)0, 0, read) >= 0) return null;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(probe);
                }
            }
            stream.Position = 0;
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var number = 0;
            while (reader.ReadLine() is { } line)
            {
                number++;
                if ((number & 0xFF) == 0) token.ThrowIfCancellationRequested();
                Match m;
                try
                {
                    m = matcher.Match(line);
                }
                catch (RegexMatchTimeoutException)
                {
                    continue;
                }
                if (!m.Success) continue;
                var text = line;
                if (text.Length > MaxLineLength) text = text[..MaxLineLength];
                (matches ??= []).Add(new ContentMatch(path, number, m.Index, text, m.Length));
                if (matches.Count >= MaxMatchesPerFile)
                {
                    truncated = true;
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // Unreadable file: no matches.
        }
        return matches;
    }

    private static IEnumerable<string> EnumerateFiles(
        string root,
        List<PathGlob>? includeGlobs,
        List<PathGlob>? excludeGlobs,
        CancellationToken cancellationToken) =>
        Walk(root, inspectFileLinks: false, cancellationToken, includeGlobs, excludeGlobs)
            .Where(item => !item.Entry.IsDirectory)
            .Select(item => item.Entry.FullPath);

    internal static IEnumerable<(string Path, bool IsLink)> EnumerateContentFiles(string root, CancellationToken cancellationToken) =>
        Walk(root, inspectFileLinks: true, cancellationToken).Where(item => !item.Entry.IsDirectory)
            .Select(item => (item.Entry.FullPath, item.IsLink));

    internal static bool IsSkippedDirectory(ReadOnlySpan<char> name) => SkippedDirectoriesLookup.Contains(name);

    /// <summary>Every file and folder below <paramref name="root"/>, breadth-first so shallow matches come early.</summary>
    private static IEnumerable<(FileEntry Entry, bool IsLink)> Walk(
        string root,
        bool inspectFileLinks,
        CancellationToken cancellationToken,
        List<PathGlob>? includeGlobs = null,
        List<PathGlob>? excludeGlobs = null)
    {
        var queue = new Queue<string>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = queue.Dequeue();
            IEnumerable<(FileEntry Entry, bool IsLink)> children;
            try
            {
                // The enumerator's own entry data, not a lookup per entry: a search walks the whole tree on every pause in
                // typing, and on a large repository that lookup was most of the time.
                children = new FileSystemEnumerable<(FileEntry, bool)>(directory, (ref FileSystemEntry e) =>
                {
                    var name = e.FileName.ToString();
                    var isDirectory = e.IsDirectory;
                    var isLink = (isDirectory || inspectFileLinks) && (e.Attributes & FileAttributes.ReparsePoint) != 0;
                    return (new FileEntry(name, e.ToFullPath(), isDirectory, name.StartsWith('.') || e.IsHidden), isLink);
                }, Options)
                {
                    ShouldIncludePredicate = static (ref FileSystemEntry e) => !(e.IsDirectory && IsSkippedDirectory(e.FileName)),
                };
            }
            catch (Exception)
            {
                continue;
            }
            using var enumerator = children.GetEnumerator();
            while (true)
            {
                (FileEntry Entry, bool IsLink) child;
                try
                {
                    if (!enumerator.MoveNext()) break;
                    child = enumerator.Current;
                }
                catch (Exception)
                {
                    break;
                }
                yield return child;
                if (child.Entry.IsDirectory
                    && !child.IsLink
                    && ShouldTraverseDirectory(root, child.Entry.FullPath, includeGlobs, excludeGlobs))
                {
                    queue.Enqueue(child.Entry.FullPath);
                }
            }
        }
    }
}

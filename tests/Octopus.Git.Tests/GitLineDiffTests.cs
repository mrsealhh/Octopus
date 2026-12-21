using System.Diagnostics;
using Octopus.Platform;

namespace Octopus.Git.Tests;

public sealed class GitLineDiffTests : IDisposable
{
    private sealed class FixedEnvironment : ILoginEnvironment
    {
        public Task<IReadOnlyDictionary<string, string>> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>
            {
                ["PATH"] = Environment.GetEnvironmentVariable("PATH") ?? "",
            });
    }

    private readonly string _dir = Directory.CreateTempSubdirectory("octopus-git-linediff-").FullName;
    private readonly string? _git;
    private readonly GitService _service;

    public GitLineDiffTests()
    {
        var locator = new Octopus.Platform.Unix.UnixExecutableLocator();
        _git = locator.FindAll("git", Environment.GetEnvironmentVariable("PATH")).FirstOrDefault();
        _service = new GitService(new ProcessRunner(), locator, new FixedEnvironment());
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private void Git(params string[] args)
    {
        Assert.NotNull(_git);
        var result = new ProcessRunner().RunAsync(_git, ["-C", _dir, "-c", "commit.gpgsign=false", .. args]).GetAwaiter().GetResult();
        Assert.True(result.Succeeded, result.StandardError);
    }

    [Fact]
    public void ComputeHunks_IdenticalText_ReturnsEmpty()
    {
        var text = "line1\nline2\nline3\n";
        Assert.Empty(GitLineDiff.ComputeHunks(text, text));
    }

    [Fact]
    public void ComputeHunks_CrlfVsLfOnly_ReturnsEmpty()
    {
        Assert.Empty(GitLineDiff.ComputeHunks("a\r\nb\r\nc\r\n", "a\nb\nc\n"));
    }

    [Fact]
    public void ComputeHunks_NullBase_MarksAllLinesAdded()
    {
        var hunks = GitLineDiff.ComputeHunks(null, "one\ntwo\nthree\n");
        var hunk = Assert.Single(hunks);
        Assert.Equal(GitLineHunkKind.Added, hunk.Kind);
        Assert.Equal(1, hunk.StartLine);
        Assert.Equal(3, hunk.EndLine);
    }

    [Fact]
    public void ComputeHunks_AddedModifiedAndDeletedInOneFile_ReportsExactLineRanges()
    {
        var oldText = string.Join('\n', "1", "2", "3", "4", "5", "6", "7", "8", "9", "10") + "\n";
        var newText = string.Join('\n', "1", "2", "4", "5", "6-mod", "6-mod-2", "7", "8", "8-add", "9", "10") + "\n";

        var hunks = GitLineDiff.ComputeHunks(oldText, newText, includeRemovedLines: true);
        Assert.Equal(3, hunks.Count);

        // Line "3" deleted after line 2.
        Assert.Equal(GitLineHunkKind.Deleted, hunks[0].Kind);
        Assert.Equal(2, hunks[0].StartLine);
        Assert.Equal(2, hunks[0].EndLine);
        Assert.Equal(3, hunks[0].OldStartLine);
        Assert.Equal(3, hunks[0].OldEndLine);
        Assert.Equal(["3"], hunks[0].RemovedLines);

        // Line "6" replaced by two lines at new lines 5..6.
        Assert.Equal(GitLineHunkKind.Modified, hunks[1].Kind);
        Assert.Equal(5, hunks[1].StartLine);
        Assert.Equal(6, hunks[1].EndLine);
        Assert.Equal(6, hunks[1].OldStartLine);
        Assert.Equal(6, hunks[1].OldEndLine);
        Assert.Equal(["6"], hunks[1].RemovedLines);

        // Line "8-add" inserted at new line 9.
        Assert.Equal(GitLineHunkKind.Added, hunks[2].Kind);
        Assert.Equal(9, hunks[2].StartLine);
        Assert.Equal(9, hunks[2].EndLine);
        Assert.Null(hunks[2].RemovedLines);
    }

    [Fact]
    public void ComputeHunks_DeletedBeforeFirstLine_AnchorsAtZero()
    {
        var hunks = GitLineDiff.ComputeHunks("removed\nkeep1\nkeep2\n", "keep1\nkeep2\n", includeRemovedLines: true);
        var hunk = Assert.Single(hunks);
        Assert.Equal(GitLineHunkKind.Deleted, hunk.Kind);
        Assert.Equal(0, hunk.StartLine);
        Assert.Equal(0, hunk.EndLine);
        Assert.Equal(["removed"], hunk.RemovedLines);
    }

    [Fact]
    public void ComputeHunks_LargeFileSingleLineEdit_IsFastAndExact()
    {
        var lines = Enumerable.Range(1, 5000).Select(i => $"public int Value{i} => {i};").ToArray();
        var oldText = string.Join('\n', lines) + "\n";
        lines[2499] = "public int Value2500 => 999999;";
        var newText = string.Join('\n', lines) + "\n";

        var sw = Stopwatch.StartNew();
        var hunks = GitLineDiff.ComputeHunks(oldText, newText, includeRemovedLines: true);
        sw.Stop();

        var hunk = Assert.Single(hunks);
        Assert.Equal(GitLineHunkKind.Modified, hunk.Kind);
        Assert.Equal(2500, hunk.StartLine);
        Assert.Equal(2500, hunk.EndLine);
        Assert.True(sw.ElapsedMilliseconds < 250, $"Expected trimmed diff to be fast, took {sw.ElapsedMilliseconds} ms.");
    }

    [Fact]
    public void ComputeHunks_ExceedingEditDistanceBudget_FallsBackCleanly()
    {
        var oldText = string.Join('\n', Enumerable.Range(0, 1200).Select(i => $"old-{i}")) + "\n";
        var newText = string.Join('\n', Enumerable.Range(0, 1200).Select(i => $"new-{i}")) + "\n";

        var hunks = GitLineDiff.ComputeHunks(oldText, newText, includeRemovedLines: true, maxRemovedLinesPerHunk: 10);
        var hunk = Assert.Single(hunks);
        Assert.Equal(GitLineHunkKind.Modified, hunk.Kind);
        Assert.Equal(1, hunk.StartLine);
        Assert.Equal(1200, hunk.EndLine);
        Assert.NotNull(hunk.RemovedLines);
        Assert.Equal(10, hunk.RemovedLines.Count);
    }

    [Fact]
    public async Task ReadObjectTextAsync_ValidatesSpecAndReadsHeadAndIndex()
    {
        if (_git is null) return;
        var ct = TestContext.Current.CancellationToken;
        Git("init", "-q");
        Git("config", "user.name", "Tester");
        Git("config", "user.email", "t@example.com");
        File.WriteAllText(Path.Combine(_dir, "sample.txt"), "head-1\nhead-2\n");
        File.WriteAllBytes(Path.Combine(_dir, "bin.dat"), [0x01, 0x00, 0x02, 0x03]);
        Git("add", ".");
        Git("commit", "-q", "-m", "init");

        File.WriteAllText(Path.Combine(_dir, "sample.txt"), "index-1\nhead-2\n");
        Git("add", "sample.txt");

        var head = await _service.ReadObjectTextAsync(_dir, "HEAD", "sample.txt", cancellationToken: ct);
        Assert.Equal(GitObjectReadStatus.Found, head.Status);
        Assert.Equal("head-1\nhead-2\n", head.Text);

        var index = await _service.ReadObjectTextAsync(_dir, "INDEX", "sample.txt", cancellationToken: ct);
        Assert.Equal(GitObjectReadStatus.Found, index.Status);
        Assert.Equal("index-1\nhead-2\n", index.Text);

        var missing = await _service.ReadObjectTextAsync(_dir, "HEAD", "does-not-exist.txt", cancellationToken: ct);
        Assert.Equal(GitObjectReadStatus.NotFound, missing.Status);

        var binary = await _service.ReadObjectTextAsync(_dir, "HEAD", "bin.dat", cancellationToken: ct);
        Assert.Equal(GitObjectReadStatus.Binary, binary.Status);

        var invalidRef = await _service.ReadObjectTextAsync(_dir, "--exec=bad", "sample.txt", cancellationToken: ct);
        Assert.Equal(GitObjectReadStatus.InvalidSpec, invalidRef.Status);

        var traversal = await _service.ReadObjectTextAsync(_dir, "HEAD", "../escape.txt", cancellationToken: ct);
        Assert.Equal(GitObjectReadStatus.InvalidSpec, traversal.Status);
    }

    [Fact]
    public async Task StagePatchAsync_StagesOnlySecondHunkEvenWhenFirstHunkShiftedLines()
    {
        if (_git is null) return;
        var ct = TestContext.Current.CancellationToken;
        Git("init", "-q");
        Git("config", "user.name", "Tester");
        Git("config", "user.email", "t@example.com");

        var original = "l1\nl2\nl3\nl4\nl5\nl6\nl7\nl8\n";
        File.WriteAllText(Path.Combine(_dir, "multi.txt"), original);
        Git("add", ".");
        Git("commit", "-q", "-m", "init");

        // Hunk 1 inserts 2 lines near top; Hunk 2 modifies line 7 (now line 9 in working tree).
        var working = "l1\nextraA\nextraB\nl2\nl3\nl4\nl5\nl6\nl7-changed\nl8\n";
        File.WriteAllText(Path.Combine(_dir, "multi.txt"), working);

        var patch = GitLineDiff.BuildSingleHunkPatch("multi.txt", original, working, 9, 9);
        Assert.NotNull(patch);

        var result = await _service.StagePatchAsync(_dir, patch, ct);
        Assert.True(result.Succeeded, result.Error);

        var staged = await _service.ReadObjectTextAsync(_dir, "INDEX", "multi.txt", cancellationToken: ct);
        Assert.Equal(GitObjectReadStatus.Found, staged.Status);
        Assert.Equal("l1\nl2\nl3\nl4\nl5\nl6\nl7-changed\nl8\n", staged.Text);
    }
}

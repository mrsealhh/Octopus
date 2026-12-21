using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Octopus.App.Files;

/// <summary>
/// NativeAOT-safe pull request review submission helper backed by the GitHub CLI (<c>gh pr review</c>),
/// producing delegates compatible with <see cref="AwDiffTabState.SubmitPrReviewHandler"/>.
/// </summary>
public static class AwPrReviewSubmitter
{
    private const int MaxInlineBodyLength = 16_000;

    /// <summary>
    /// Creates an async review-submission handler compatible with <see cref="AwDiffTabState.SubmitPrReviewHandler"/>.
    /// </summary>
    /// <param name="repoRoot">Local Git repository root used as the working directory for <c>gh</c>.</param>
    /// <param name="pullRequestNumber">Optional pull request number; when omitted, <c>gh</c> targets the current branch's PR.</param>
    /// <param name="processRunner">
    /// Optional process runner delegate <c>(fileName, args, workingDirectory, ct) =&gt; (ExitCode, StdOut, StdErr)</c>
    /// for testing or custom execution environments.
    /// </param>
    public static Func<AwPrReviewVerdict, string, IReadOnlyList<AwPrReviewComment>, CancellationToken, Task> CreateHandler(
        string repoRoot,
        int? pullRequestNumber = null,
        Func<string, string[], string, CancellationToken, Task<(int ExitCode, string StdOut, string StdErr)>>? processRunner = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoRoot);
        if (pullRequestNumber is <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(pullRequestNumber),
                pullRequestNumber,
                "Pull request number must be a positive integer.");
        }

        var workingDirectory = repoRoot.Trim();
        var runner = processRunner ?? RunProcessAsync;
        var useBodyFileForLargePayload = processRunner is null;

        return async (verdict, summary, comments, ct) =>
        {
            ct.ThrowIfCancellationRequested();

            var body = FormatReviewBody(summary, comments);
            if (string.IsNullOrWhiteSpace(body) && verdict is AwPrReviewVerdict.Comment or AwPrReviewVerdict.RequestChanges)
            {
                throw new InvalidOperationException(
                    "A review summary or at least one review comment is required when commenting or requesting changes.");
            }

            string? tempBodyFile = null;
            try
            {
                string[] args;
                if (useBodyFileForLargePayload && body.Length > MaxInlineBodyLength)
                {
                    tempBodyFile = Path.Combine(Path.GetTempPath(), $"octopus-pr-review-{Guid.NewGuid():N}.md");
                    await File.WriteAllTextAsync(tempBodyFile, body, Encoding.UTF8, ct).ConfigureAwait(false);
                    args = BuildReviewArguments(verdict, formattedBody: null, pullRequestNumber, bodyFilePath: tempBodyFile);
                }
                else
                {
                    args = BuildReviewArguments(verdict, body, pullRequestNumber);
                }

                var (exitCode, stdOut, stdErr) = await runner("gh", args, workingDirectory, ct).ConfigureAwait(false);
                if (exitCode != 0)
                {
                    var detail = !string.IsNullOrWhiteSpace(stdErr)
                        ? stdErr.Trim()
                        : !string.IsNullOrWhiteSpace(stdOut)
                            ? stdOut.Trim()
                            : string.Create(CultureInfo.InvariantCulture, $"gh pr review exited with code {exitCode}.");
                    throw new InvalidOperationException(detail);
                }
            }
            finally
            {
                if (tempBodyFile is not null)
                {
                    try
                    {
                        if (File.Exists(tempBodyFile))
                        {
                            File.Delete(tempBodyFile);
                        }
                    }
                    catch (IOException)
                    {
                    }
                    catch (UnauthorizedAccessException)
                    {
                    }
                }
            }
        };
    }

    /// <summary>Maps an <see cref="AwPrReviewVerdict"/> to its corresponding <c>gh pr review</c> flag.</summary>
    public static string MapVerdictFlag(AwPrReviewVerdict verdict) => verdict switch
    {
        AwPrReviewVerdict.Approve => "--approve",
        AwPrReviewVerdict.RequestChanges => "--request-changes",
        AwPrReviewVerdict.Comment => "--comment",
        _ => throw new ArgumentOutOfRangeException(nameof(verdict), verdict, "Unsupported PR review verdict."),
    };

    /// <summary>Builds the <c>gh pr review</c> argument list for the given verdict, body, and optional PR number.</summary>
    public static string[] BuildReviewArguments(
        AwPrReviewVerdict verdict,
        string? formattedBody,
        int? pullRequestNumber = null,
        string? bodyFilePath = null)
    {
        var args = new List<string>(6)
        {
            "pr",
            "review",
        };

        if (pullRequestNumber is > 0)
        {
            args.Add(pullRequestNumber.Value.ToString(CultureInfo.InvariantCulture));
        }

        args.Add(MapVerdictFlag(verdict));

        if (!string.IsNullOrWhiteSpace(bodyFilePath))
        {
            args.Add("--body-file");
            args.Add(bodyFilePath);
        }
        else if (!string.IsNullOrWhiteSpace(formattedBody))
        {
            args.Add("--body");
            args.Add(formattedBody);
        }

        return [.. args];
    }

    /// <summary>
    /// Formats the review summary and inline file/line comments into a Markdown review body.
    /// When <paramref name="comments"/> mixes pending and already-submitted comments, only pending comments are included.
    /// </summary>
    public static string FormatReviewBody(string? summary, IReadOnlyList<AwPrReviewComment>? comments)
    {
        var trimmedSummary = summary?.Trim() ?? string.Empty;
        var selectedComments = SelectCommentsToSubmit(comments);

        if (trimmedSummary.Length == 0 && selectedComments.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(256);
        if (trimmedSummary.Length > 0)
        {
            sb.Append(trimmedSummary);
        }

        if (selectedComments.Count > 0)
        {
            if (sb.Length > 0)
            {
                sb.Append("\n\n");
            }

            sb.Append("### Review Comments");
            foreach (var comment in selectedComments)
            {
                var locationLabel = FormatCommentLocation(comment);
                var body = comment.Body.Trim().Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
                sb.Append('\n');
                sb.Append("- **").Append(locationLabel).Append("**");
                if (!string.IsNullOrWhiteSpace(comment.Author))
                {
                    sb.Append(" (`").Append(comment.Author.Trim()).Append("`)");
                }

                if (body.Contains('\n', StringComparison.Ordinal))
                {
                    sb.Append(":\n  ").Append(body.Replace("\n", "\n  ", StringComparison.Ordinal));
                }
                else
                {
                    sb.Append(": ").Append(body);
                }
            }
        }

        return sb.ToString();
    }

    private static List<AwPrReviewComment> SelectCommentsToSubmit(IReadOnlyList<AwPrReviewComment>? comments)
    {
        if (comments is not { Count: > 0 })
        {
            return [];
        }

        var hasPending = false;
        for (var i = 0; i < comments.Count; i++)
        {
            if (comments[i].IsPending && !string.IsNullOrWhiteSpace(comments[i].Body))
            {
                hasPending = true;
                break;
            }
        }

        var selected = new List<AwPrReviewComment>(comments.Count);
        for (var i = 0; i < comments.Count; i++)
        {
            var comment = comments[i];
            if (string.IsNullOrWhiteSpace(comment.Body))
            {
                continue;
            }

            if (hasPending && !comment.IsPending)
            {
                continue;
            }

            selected.Add(comment);
        }

        return selected;
    }

    private static string FormatCommentLocation(AwPrReviewComment comment)
    {
        var location = comment.Location?.Trim() ?? string.Empty;
        if (comment.LineNumber is > 0)
        {
            var lineToken = string.Create(CultureInfo.InvariantCulture, $"L{comment.LineNumber.Value}");
            if (location.Length == 0)
            {
                return lineToken;
            }

            if (location.Contains(comment.LineNumber.Value.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
            {
                return location;
            }

            return $"{location}:{lineToken}";
        }

        return location.Length > 0 ? location : "File";
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunProcessAsync(
        string fileName,
        string[] args,
        string workingDirectory,
        CancellationToken ct)
    {
        if (!Directory.Exists(workingDirectory))
        {
            throw new DirectoryNotFoundException($"Repository directory not found: {workingDirectory}");
        }

        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.Environment["GH_PROMPT_DISABLED"] = "1";

        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = psi };
        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException($"Failed to start `{fileName}` process.");
            }
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException(
                "GitHub CLI (gh) is not installed or not found on PATH. Install `gh` and run `gh auth login` to submit PR reviews.",
                ex);
        }

        var stdOutTask = process.StandardOutput.ReadToEndAsync(ct);
        var stdErrTask = process.StandardError.ReadToEndAsync(ct);

        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            await Task.WhenAll(stdOutTask, stdErrTask).ConfigureAwait(false);
            return (process.ExitCode, stdOutTask.Result, stdErrTask.Result);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception e) when (e is InvalidOperationException or Win32Exception)
            {
            }

            throw;
        }
    }
}

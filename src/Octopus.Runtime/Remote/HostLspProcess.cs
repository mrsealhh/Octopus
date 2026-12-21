using System.Diagnostics;
using Octopus.Platform;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;

namespace Octopus.Runtime.Remote;

/// <summary>
/// Spawns an allowlisted stdio Language Server Protocol process on the host and pumps stdout/stdin for a remote client.
/// </summary>
public sealed class HostLspProcess : ILspProcessAttachment
{
    private static readonly HashSet<string> AllowedExecutables = new(StringComparer.OrdinalIgnoreCase)
    {
        "csharp-ls",
        "typescript-language-server",
        "pyright-langserver",
        "pylsp",
        "rust-analyzer",
        "gopls",
        "clangd",
        "vscode-json-language-server",
        "vscode-css-language-server",
        "vscode-html-language-server",
        "yaml-language-server",
        "bash-language-server",
    };

    private readonly Process _process;
    private readonly SemaphoreSlim _stdinGate = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private int _disposed;

    private HostLspProcess(
        string sessionId,
        string executablePath,
        Process process,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> onStdout,
        Action onClosed)
    {
        SessionId = sessionId;
        ExecutablePath = executablePath;
        _process = process;
        _ = Task.Run(() => PumpStdoutAsync(onStdout, onClosed));
    }

    public string SessionId { get; }
    public string ExecutablePath { get; }

    public static bool IsAllowedExecutable(string? executable)
    {
        if (string.IsNullOrWhiteSpace(executable)) return false;
        var trimmed = executable.Trim();
        if (trimmed.Contains('/') || trimmed.Contains('\\') || trimmed.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }
        return AllowedExecutables.Contains(trimmed);
    }

    public static Task<HostLspProcess> StartAsync(
        LspStartMessage request,
        string validatedWorkingDirectory,
        IExecutableLocator locator,
        ILoginEnvironment loginEnvironment,
        Action<ReadOnlyMemory<byte>> onStdout,
        Action onClosed,
        CancellationToken cancellationToken = default) =>
        StartAsync(
            request,
            validatedWorkingDirectory,
            locator,
            loginEnvironment,
            (data, _) =>
            {
                onStdout(data);
                return ValueTask.CompletedTask;
            },
            onClosed,
            cancellationToken);

    public static async Task<HostLspProcess> StartAsync(
        LspStartMessage request,
        string validatedWorkingDirectory,
        IExecutableLocator locator,
        ILoginEnvironment loginEnvironment,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> onStdout,
        Action onClosed,
        CancellationToken cancellationToken = default)
    {
        if (!IsAllowedExecutable(request.Executable))
        {
            throw new RemoteException(RemoteMethods.NotAllowed, $"Language server '{request.Executable}' is not allowlisted on this host.");
        }
        if (request.Arguments.Count > 16 || request.Arguments.Any(static a => a is null || a.Length > 256 || a.Any(char.IsControl)))
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, "Invalid language server arguments.");
        }

        var env = await loginEnvironment.GetAsync(cancellationToken).ConfigureAwait(false);
        var searchPath = env.TryGetValue("PATH", out var p) && !string.IsNullOrWhiteSpace(p)
            ? p
            : Environment.GetEnvironmentVariable("PATH") ?? "";
        var executablePath = locator.FindAll(request.Executable.Trim(), searchPath).FirstOrDefault();
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            throw new RemoteException(RemoteMethods.NotFound, $"Language server '{request.Executable}' is not installed on this host.");
        }

        var start = new ProcessStartInfo(executablePath)
        {
            WorkingDirectory = Directory.Exists(validatedWorkingDirectory) ? validatedWorkingDirectory : Path.GetTempPath(),
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in request.Arguments) start.ArgumentList.Add(arg);
        foreach (var (k, v) in env) start.Environment[k] = v;
        if (!string.IsNullOrWhiteSpace(searchPath)) start.Environment["PATH"] = searchPath;

        var process = Process.Start(start)
            ?? throw new RemoteException(RemoteMethods.StartFailed, $"Could not start language server '{request.Executable}'.");
        process.BeginErrorReadLine();

        return new HostLspProcess(Guid.NewGuid().ToString("N"), executablePath, process, onStdout, onClosed);
    }

    public async ValueTask WriteStdinAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0 || data.IsEmpty) return;
        await _stdinGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            var stream = _process.StandardInput.BaseStream;
            await stream.WriteAsync(data, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _stdinGate.Release();
        }
    }

    private async Task PumpStdoutAsync(Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> onStdout, Action onClosed)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            var stream = _process.StandardOutput.BaseStream;
            while (!_cts.IsCancellationRequested)
            {
                var read = await stream.ReadAsync(buffer, _cts.Token).ConfigureAwait(false);
                if (read <= 0) break;
                await onStdout(buffer.AsMemory(0, read), _cts.Token).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
        }
        finally
        {
            onClosed();
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return ValueTask.CompletedTask;
        _cts.Cancel();
        try { _process.StandardInput.Close(); } catch (Exception) { }
        try
        {
            if (!_process.HasExited) _process.Kill(entireProcessTree: true);
        }
        catch (Exception)
        {
        }
        try { _process.Dispose(); } catch (Exception) { }
        _cts.Dispose();
        _stdinGate.Dispose();
        return ValueTask.CompletedTask;
    }
}

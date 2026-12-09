using System.Diagnostics;

namespace Octopus.Platform;

public sealed partial class OwnedProcess : IDisposable
{
    private readonly IOwnedProcessBackend _backend;
    private int _disposed;

    private OwnedProcess(IOwnedProcessBackend backend)
    {
        _backend = backend;
        _backend.Exited += () => Exited?.Invoke();
    }

    public static OwnedProcess Start(ProcessStartInfo startInfo)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        if (!string.IsNullOrEmpty(startInfo.Arguments))
        {
            throw new ArgumentException("OwnedProcess requires ProcessStartInfo.ArgumentList; ProcessStartInfo.Arguments is not supported.", nameof(startInfo));
        }
        if (!startInfo.RedirectStandardInput || !startInfo.RedirectStandardOutput || !startInfo.RedirectStandardError)
        {
            throw new ArgumentException("Owned processes require redirected standard input, output, and error.", nameof(startInfo));
        }

        IOwnedProcessBackend backend;
        if (OperatingSystem.IsWindows())
        {
            backend = WindowsOwnedProcessBackend.Start(startInfo);
        }
        else
        {
            backend = UnixOwnedProcessBackend.TryStart(startInfo) ?? SystemProcessBackend.Start(startInfo);
        }
        return new OwnedProcess(backend);
    }

    public event Action? Exited;

    public int Id => _backend.Id;
    public Stream StandardInput => _backend.StandardInput;
    public Stream StandardOutput => _backend.StandardOutput;
    public Stream StandardError => _backend.StandardError;
    public bool HasExited => _backend.HasExited;
    public int? ExitCode => _backend.ExitCode;
    public int? ExitSignal => _backend.ExitSignal;

    public Task WaitForExitAsync(CancellationToken cancellationToken = default) =>
        _backend.WaitForExitAsync(cancellationToken);

    public Task TerminateGroupAsync(TimeSpan gracePeriod, CancellationToken cancellationToken = default) =>
        _backend.TerminateGroupAsync(gracePeriod, cancellationToken);

    public void CloseStandardInput() => _backend.CloseStandardInput();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _backend.Dispose();
    }

    private static TimeSpan BoundedExitWaitTimeout(TimeSpan gracePeriod)
    {
        const int maximumCancellationMilliseconds = int.MaxValue - 1;
        var maximumGrace = TimeSpan.FromMilliseconds(maximumCancellationMilliseconds - 500);
        var grace = gracePeriod < TimeSpan.Zero ? TimeSpan.Zero : gracePeriod;
        if (grace > maximumGrace)
        {
            return TimeSpan.FromMilliseconds(maximumCancellationMilliseconds);
        }
        return grace + TimeSpan.FromMilliseconds(500);
    }

    private interface IOwnedProcessBackend : IDisposable
    {
        event Action? Exited;
        int Id { get; }
        Stream StandardInput { get; }
        Stream StandardOutput { get; }
        Stream StandardError { get; }
        bool HasExited { get; }
        int? ExitCode { get; }
        int? ExitSignal { get; }
        Task WaitForExitAsync(CancellationToken cancellationToken);
        Task TerminateGroupAsync(TimeSpan gracePeriod, CancellationToken cancellationToken);
        void CloseStandardInput();
    }

    private sealed class SystemProcessBackend : IOwnedProcessBackend
    {
        private readonly System.Diagnostics.Process _process;
        private int _disposeStarted;

        private SystemProcessBackend(ProcessStartInfo startInfo)
        {
            _process = new System.Diagnostics.Process
            {
                StartInfo = startInfo,
                EnableRaisingEvents = true,
            };
            _process.Exited += (_, _) => Exited?.Invoke();
        }

        public static SystemProcessBackend Start(ProcessStartInfo startInfo)
        {
            var backend = new SystemProcessBackend(startInfo);
            backend.StartProcess();
            return backend;
        }

        private void StartProcess()
        {
            try
            {
                if (!_process.Start())
                {
                    throw new InvalidOperationException($"Failed to start process '{_process.StartInfo.FileName}'.");
                }
            }
            catch
            {
                _process.Dispose();
                throw;
            }
        }

        public event Action? Exited;
        public int Id => _process.Id;
        public Stream StandardInput => _process.StandardInput.BaseStream;
        public Stream StandardOutput => _process.StandardOutput.BaseStream;
        public Stream StandardError => _process.StandardError.BaseStream;

        public bool HasExited
        {
            get
            {
                try { return _process.HasExited; }
                catch { return true; }
            }
        }

        public int? ExitCode
        {
            get
            {
                if (!HasExited) return null;
                try { return _process.ExitCode; }
                catch { return null; }
            }
        }

        public int? ExitSignal => null;

        public Task WaitForExitAsync(CancellationToken cancellationToken) =>
            _process.WaitForExitAsync(cancellationToken);

        public async Task TerminateGroupAsync(TimeSpan gracePeriod, CancellationToken cancellationToken)
        {
            KillProcessTree();
            using var timeout = new CancellationTokenSource(BoundedExitWaitTimeout(gracePeriod));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
            try { await _process.WaitForExitAsync(linked.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }

        public void CloseStandardInput()
        {
            try { _process.StandardInput.Close(); } catch { }
        }

        private void KillProcessTree()
        {
            try { _process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException or ObjectDisposedException) { }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposeStarted, 1) != 0) return;
            try
            {
                if (!HasExited)
                {
                    KillProcessTree();
                }
            }
            catch { }
            try { _process.StandardInput.Dispose(); } catch { }
            try { _process.StandardOutput.Dispose(); } catch { }
            try { _process.StandardError.Dispose(); } catch { }
            _process.Dispose();
        }
    }
}

using System.Runtime.InteropServices;

namespace Octopus.Platform;

internal sealed class UnixFd : IDisposable
{
    private int _fd;

    private UnixFd(int fd)
    {
        _fd = fd;
    }

    public int Fd => _fd;

    public static UnixFd Adopt(int fd) => new(fd);

    public void ReleaseOwnership() => _fd = -1;

    public void Dispose()
    {
        if (_fd < 0) return;
        UnixCloseOnExecPipe.CloseIgnoringErrors(_fd);
        _fd = -1;
    }
}

internal static partial class UnixCloseOnExecPipe
{
    private const int FdCloexec = 1;
    private const int FGetFd = 1;
    private const int FSetFd = 2;
    private const int LinuxOCloexec = 0x80000;
    private const int MacOCloexec = 0x01000000;

    public static void CreatePipePair(
        bool usePipe2,
        IList<UnixFd> lowFds,
        out UnixFd readFd,
        out UnixFd writeFd,
        int minimumAllowedFd = 3)
    {
        var maxAttempts = Math.Max(4, minimumAllowedFd + 2);
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            CreatePipeOnce(usePipe2, out var rawRead, out var rawWrite);
            if (rawRead >= minimumAllowedFd && rawWrite >= minimumAllowedFd)
            {
                readFd = UnixFd.Adopt(rawRead);
                writeFd = UnixFd.Adopt(rawWrite);
                return;
            }

            RetainLowOrClose(rawRead, minimumAllowedFd, lowFds);
            RetainLowOrClose(rawWrite, minimumAllowedFd, lowFds);
        }

        throw new InvalidOperationException("Unable to create a Unix pipe above the standard descriptor range.");
    }

    private static void RetainLowOrClose(int fd, int minimumAllowedFd, IList<UnixFd> lowFds)
    {
        if (fd < minimumAllowedFd)
        {
            lowFds.Add(UnixFd.Adopt(fd));
        }
        else
        {
            CloseIgnoringErrors(fd);
        }
    }

    private static void CreatePipeOnce(bool usePipe2, out int readFd, out int writeFd)
    {
        unsafe
        {
            var fds = stackalloc int[2];
            if (usePipe2)
            {
                if (UnixPipe2(fds, CloseOnExecFlag) != 0)
                {
                    var error = Marshal.GetLastPInvokeError();
                    throw new System.ComponentModel.Win32Exception(error, "pipe2() failed.");
                }
            }
            else
            {
                if (UnixPipe(fds) != 0)
                {
                    var error = Marshal.GetLastPInvokeError();
                    throw new System.ComponentModel.Win32Exception(error, "pipe() failed.");
                }
                try
                {
                    SetCloseOnExecVerified(fds[0]);
                    SetCloseOnExecVerified(fds[1]);
                }
                catch
                {
                    CloseIgnoringErrors(fds[0]);
                    CloseIgnoringErrors(fds[1]);
                    throw;
                }
            }
            readFd = fds[0];
            writeFd = fds[1];
        }
    }

    private static int CloseOnExecFlag => OperatingSystem.IsMacOS() ? MacOCloexec : LinuxOCloexec;

    private static void SetCloseOnExecVerified(int fd)
    {
        var result = OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? UnixFcntlSetFdMacArm64(fd, FSetFd, 0, 0, 0, 0, 0, 0, FdCloexec)
            : UnixFcntlSetFd(fd, FSetFd, FdCloexec);
        if (result < 0)
        {
            var error = Marshal.GetLastPInvokeError();
            throw new System.ComponentModel.Win32Exception(error, $"fcntl({fd}, F_SETFD, FD_CLOEXEC) failed.");
        }

        var flags = UnixFcntlGetFd(fd, FGetFd);
        if (flags < 0)
        {
            var error = Marshal.GetLastPInvokeError();
            throw new System.ComponentModel.Win32Exception(error, $"fcntl({fd}, F_GETFD) failed.");
        }
        if ((flags & FdCloexec) != FdCloexec)
        {
            throw new InvalidOperationException($"fcntl({fd}, F_SETFD, FD_CLOEXEC) did not set FD_CLOEXEC.");
        }
    }

    public static void CloseIgnoringErrors(int fd)
    {
        try { UnixClose(fd); }
        catch { }
    }

    [LibraryImport("libc", EntryPoint = "pipe2", SetLastError = true)]
    private static unsafe partial int UnixPipe2(int* fds, int flags);

    [LibraryImport("libc", EntryPoint = "pipe", SetLastError = true)]
    private static unsafe partial int UnixPipe(int* fds);

    [LibraryImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static partial int UnixFcntlGetFd(int fd, int command);

    [LibraryImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static partial int UnixFcntlSetFd(int fd, int command, int value);

    [LibraryImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static partial int UnixFcntlSetFdMacArm64(
        int fd,
        int command,
        nint padding2,
        nint padding3,
        nint padding4,
        nint padding5,
        nint padding6,
        nint padding7,
        nint value);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    private static partial int UnixClose(int fd);
}

using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Octopus.Host;
using Octopus.Remote.Relay;
using Xunit;

namespace Octopus.App.Tests;

public class CloudHostUpdaterTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private static (byte[] Bytes, string Sha256) CreateRuntimeTarGz(params (string Name, string Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        using (var writer = new TarWriter(gz, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var data = Encoding.UTF8.GetBytes(content);
                var entry = new PaxTarEntry(TarEntryType.RegularFile, name)
                {
                    DataStream = new MemoryStream(data, writable: false),
                };
                writer.WriteEntry(entry);
            }
        }

        var bytes = ms.ToArray();
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        return (bytes, sha);
    }

    [Fact]
    public async Task ApplyUpdate_StagesVerifiesFlipsSymlinkAndRequestsHotReload()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"octo-updater-test-{Guid.NewGuid():N}");
        try
        {
            var (archiveBytes, sha) = CreateRuntimeTarGz(
                ("octopus-host", "#!/bin/sh\necho new-host\n"),
                ("octopus-signal", "#!/bin/sh\necho new-signal\n"));

            var statuses = new List<(string State, string? Version, string? Error)>();
            var hotReloadCalled = false;
            using var http = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(archiveBytes),
            }));

            using var updater = new CloudHostUpdater(
                runtimeDir: tempRoot,
                relayUrl: "https://octoterm.si",
                reportStatus: (state, ver, err, _) =>
                {
                    statuses.Add((state, ver, err));
                    return Task.CompletedTask;
                },
                requestHotReload: () => hotReloadCalled = true,
                httpClient: http,
                currentVersionOverride: "1.0.3016",
                hotUpdateSupportedOverride: true,
                baseImageVersionOverride: "2026.12.04");

            await updater.ApplyUpdateAsync(
                new RelayHostUpdateRequest("1.0.3020", "https://octoterm.si/releases/download/v1.0.3020/Octopus-Host-1.0.3020-linux-x64.tar.gz", sha, archiveBytes.Length),
                CancellationToken.None);

            Assert.True(hotReloadCalled);
            Assert.True(updater.HotReloadRequested);
            Assert.Contains(statuses, s => s.State == "downloading" && s.Version == "1.0.3020");
            Assert.Contains(statuses, s => s.State == "restarting" && s.Version == "1.0.3020");

            var currentLink = Path.Combine(tempRoot, "current");
            Assert.True(Directory.Exists(currentLink));
            Assert.True(File.Exists(Path.Combine(currentLink, "octopus-host")));
            Assert.Equal("1.0.3020", File.ReadAllText(Path.Combine(currentLink, "version.txt")).Trim());
            Assert.True(File.Exists(Path.Combine(tempRoot, "pending-validation")));

            // Confirming boot health clears pending-validation sentinel.
            updater.MarkBootHealthy();
            Assert.False(File.Exists(Path.Combine(tempRoot, "pending-validation")));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ApplyUpdate_RejectsChecksumMismatchWithoutRestarting()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"octo-updater-badsha-{Guid.NewGuid():N}");
        try
        {
            var (archiveBytes, _) = CreateRuntimeTarGz(("octopus-host", "payload"));
            var statuses = new List<(string State, string? Version, string? Error)>();
            var hotReloadCalled = false;
            using var http = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(archiveBytes),
            }));

            using var updater = new CloudHostUpdater(
                runtimeDir: tempRoot,
                relayUrl: "https://octoterm.si",
                reportStatus: (state, ver, err, _) =>
                {
                    statuses.Add((state, ver, err));
                    return Task.CompletedTask;
                },
                requestHotReload: () => hotReloadCalled = true,
                httpClient: http,
                currentVersionOverride: "1.0.3016",
                hotUpdateSupportedOverride: true);

            await updater.ApplyUpdateAsync(
                new RelayHostUpdateRequest("1.0.3020", "https://octoterm.si/releases/download/v1.0.3020/Octopus-Host-1.0.3020-linux-x64.tar.gz", new string('0', 64)),
                CancellationToken.None);

            Assert.False(hotReloadCalled);
            Assert.Contains(statuses, s => s.State == "failed" && s.Error == "sha256_mismatch");
            Assert.False(Directory.Exists(Path.Combine(tempRoot, "current")));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ApplyUpdate_RejectsPathTraversalInArchive()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"octo-updater-traversal-{Guid.NewGuid():N}");
        try
        {
            var (archiveBytes, sha) = CreateRuntimeTarGz(("../escaped.txt", "pwned"));
            var statuses = new List<(string State, string? Version, string? Error)>();
            var hotReloadCalled = false;
            using var http = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(archiveBytes),
            }));

            using var updater = new CloudHostUpdater(
                runtimeDir: tempRoot,
                relayUrl: "https://octoterm.si",
                reportStatus: (state, ver, err, _) =>
                {
                    statuses.Add((state, ver, err));
                    return Task.CompletedTask;
                },
                requestHotReload: () => hotReloadCalled = true,
                httpClient: http,
                currentVersionOverride: "1.0.3016",
                hotUpdateSupportedOverride: true);

            await updater.ApplyUpdateAsync(
                new RelayHostUpdateRequest("1.0.3020", "https://octoterm.si/releases/download/v1.0.3020/Octopus-Host-1.0.3020-linux-x64.tar.gz", sha),
                CancellationToken.None);

            Assert.False(hotReloadCalled);
            Assert.Contains(statuses, s => s.State == "failed" && (s.Error?.Contains("escapes", StringComparison.OrdinalIgnoreCase) ?? false));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    private static (byte[] Bytes, string Sha256) CreateRuntimeTarGzBytes(params (string Name, byte[] Data)[] entries)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        using (var writer = new TarWriter(gz, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var (name, data) in entries)
            {
                var entry = new PaxTarEntry(TarEntryType.RegularFile, name)
                {
                    DataStream = new MemoryStream(data, writable: false),
                };
                writer.WriteEntry(entry);
            }
        }

        var bytes = ms.ToArray();
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        return (bytes, sha);
    }

    private static byte[] MakeMinimalElf(ushort machineLittleEndian)
    {
        var elf = new byte[64];
        elf[0] = 0x7F;
        elf[1] = (byte)'E';
        elf[2] = (byte)'L';
        elf[3] = (byte)'F';
        elf[4] = 2; // 64-bit
        elf[5] = 1; // little-endian
        elf[18] = (byte)(machineLittleEndian & 0xFF);
        elf[19] = (byte)(machineLittleEndian >> 8);
        return elf;
    }

    [Fact]
    public async Task ApplyUpdate_RejectsMismatchedElfArchitecture_AndAcceptsMatchingArm64Elf()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"octo-updater-arch-{Guid.NewGuid():N}");
        try
        {
            var (x64Archive, x64Sha) = CreateRuntimeTarGzBytes(("octopus-host", MakeMinimalElf(0x003E)));
            var (arm64Archive, arm64Sha) = CreateRuntimeTarGzBytes(("octopus-host", MakeMinimalElf(0x00B7)));

            var statuses = new List<(string State, string? Version, string? Error)>();
            var hotReloadCalled = false;
            using var http = new HttpClient(new StubHandler(req =>
            {
                var payload = req.RequestUri!.AbsolutePath.Contains("arm64", StringComparison.Ordinal)
                    ? arm64Archive
                    : x64Archive;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
            }));

            using var updater = new CloudHostUpdater(
                runtimeDir: tempRoot,
                relayUrl: "https://octoterm.si",
                reportStatus: (state, ver, err, _) =>
                {
                    statuses.Add((state, ver, err));
                    return Task.CompletedTask;
                },
                requestHotReload: () => hotReloadCalled = true,
                httpClient: http,
                currentVersionOverride: "1.0.3037",
                hotUpdateSupportedOverride: true,
                hostArchOverride: "arm64");

            Assert.Equal("arm64", updater.HostArch);

            await updater.ApplyUpdateAsync(
                new RelayHostUpdateRequest("1.0.3038", "https://octoterm.si/releases/download/v1.0.3038/Octopus-Host-1.0.3038-linux-x64.tar.gz", x64Sha),
                CancellationToken.None);

            Assert.False(hotReloadCalled);
            Assert.Contains(statuses, s => s.State == "failed" && s.Error == "arch_mismatch:expected_arm64_got_x64");
            Assert.False(File.Exists(Path.Combine(tempRoot, "current")));

            statuses.Clear();
            await updater.ApplyUpdateAsync(
                new RelayHostUpdateRequest("1.0.3038", "https://octoterm.si/releases/download/v1.0.3038/Octopus-Host-1.0.3038-linux-arm64.tar.gz", arm64Sha),
                CancellationToken.None);

            Assert.True(hotReloadCalled);
            Assert.Contains(statuses, s => s.State == "restarting" && s.Version == "1.0.3038");
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }
}

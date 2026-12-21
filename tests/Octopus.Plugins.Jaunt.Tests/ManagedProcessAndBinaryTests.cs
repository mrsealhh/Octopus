using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Octopus.Core.Plugins;
using Octopus.Platform;
using Octopus.Plugins.Manifests;
using Octopus.Plugins.Runtime.Modules;
using Xunit;

namespace Octopus.Plugins.Jaunt.Tests;

public sealed class ManagedProcessAndBinaryTests
{
    private sealed class FakeLocator : IExecutableLocator
    {
        public IReadOnlyList<string> FindAll(string name, string? path = null)
        {
            var list = new List<string>();
            if (File.Exists(name)) list.Add(name);
            foreach (var dir in (path ?? Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var candidate = Path.Combine(dir, name);
                if (File.Exists(candidate)) list.Add(candidate);
            }
            return list;
        }
    }

    private sealed class FakeLoginEnv : ILoginEnvironment
    {
        public Task<IReadOnlyDictionary<string, string>> GetAsync(CancellationToken cancellationToken = default)
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["PATH"] = Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin:/bin",
                ["HOME"] = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            };
            return Task.FromResult<IReadOnlyDictionary<string, string>>(map);
        }
    }

    private sealed class MockHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private static byte[] BuildTarGz(string entryName, string content)
    {
        using var gzOut = new MemoryStream();
        using (var gzip = new GZipStream(gzOut, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: true))
        {
            var bytes = Encoding.UTF8.GetBytes(content);
            var entry = new PaxTarEntry(TarEntryType.RegularFile, entryName)
            {
                DataStream = new MemoryStream(bytes),
            };
            tar.WriteEntry(entry);
        }
        return gzOut.ToArray();
    }

    private static string Sha256Hex(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    [Fact]
    public void ManifestReader_ParsesBinariesAndProcessPermissions()
    {
        var json = """
        {
          "schema": 1,
          "id": "acme.douyin",
          "name": "Douyin",
          "version": "1.0.0",
          "engines": { "api": 0 },
          "main": "main.js",
          "permissions": {
            "net": { "hosts": ["open.douyin.com", "lf-aihub.douyinpic.com"] },
            "process": {
              "binaries": ["douyin-open-cli"],
              "spawn": ["douyin-open-cli"]
            }
          },
          "contributes": {
            "binaries": [
              {
                "id": "douyin-open-cli",
                "title": "Douyin Open CLI",
                "source": {
                  "type": "version-manifest",
                  "versionUrl": "https://open.douyin.com/api/douyin/v1/cli/version/",
                  "versionField": "data.latest_version",
                  "baseUrl": "https://lf-aihub.douyinpic.com/obj/developer/douyin-open-cli/",
                  "checksumFile": "SHA256SUMS-{version}",
                  "targets": {
                    "darwin-arm64": {
                      "archive": "douyin-open-cli-{version}-darwin-arm64.tar.gz",
                      "format": "tar.gz",
                      "entry": "douyin-open-cli"
                    }
                  }
                }
              }
            ]
          }
        }
        """;

        var result = PluginManifestReader.Parse(json, packageDirectory: null, PluginSource.File);
        Assert.True(result.IsValid, string.Join("\n", result.Issues));
        var manifest = result.Manifest!;
        var bin = Assert.Single(manifest.Contributes.Binaries);
        Assert.Equal("douyin-open-cli", bin.Id);
        Assert.Equal("version-manifest", bin.Source.Type);
        Assert.Equal("data.latest_version", bin.Source.VersionField);
        Assert.True(bin.Source.Targets.ContainsKey("darwin-arm64"));

        Assert.Contains(manifest.Permissions.Requests, r => r.Key == "process.binaries" && r.Risk == PermissionRisk.High && r.Details.Contains("douyin-open-cli"));
        Assert.Contains(manifest.Permissions.Requests, r => r.Key == "process.spawn" && r.Risk == PermissionRisk.High && r.Details.Contains("douyin-open-cli"));
        Assert.Equal(PermissionRisk.High, PermissionRiskCatalog.RiskOfDeclaredCapability("process.binaries"));
        Assert.Equal(PermissionRisk.High, PermissionRiskCatalog.RiskOfDeclaredCapability("process.spawn"));
    }

    [Fact]
    public void ManifestReader_RejectsUnsafeBinaryDeclarations()
    {
        var json = """
        {
          "schema": 1,
          "id": "acme.badbin",
          "name": "Bad Bin",
          "version": "1.0.0",
          "engines": { "api": 0 },
          "main": "main.js",
          "contributes": {
            "binaries": [
              {
                "id": "bad-bin",
                "title": "Bad",
                "source": {
                  "type": "static",
                  "version": "1.0.0",
                  "baseUrl": "http://insecure.example.com/",
                  "targets": {
                    "darwin-arm64": {
                      "archive": "pkg.tar.gz",
                      "format": "tar.gz",
                      "entry": "../escape"
                    }
                  }
                }
              }
            ]
          }
        }
        """;

        var result = PluginManifestReader.Parse(json, packageDirectory: null, PluginSource.File);
        Assert.False(result.IsValid);
    }

    [Fact]
    public async Task ManagedBinary_DownloadsVerifiesSha256_AndRunsThroughProcessModule()
    {
        if (OperatingSystem.IsWindows()) return;

        var script = "#!/bin/sh\necho \"hello-from-binary:$1:$DEMO_ENV\"\n";
        var archive = BuildTarGz("demo-cli", script);
        var sha = Sha256Hex(archive);

        using var http = new HttpClient(new MockHttpHandler(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url == "https://updates.example.com/version.json")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":{"latest_version":"1.2.3"}}""", Encoding.UTF8, "application/json"),
                };
            }
            if (url == "https://cdn.example.com/releases/SHA256SUMS-1.2.3")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"{sha}  demo-cli-1.2.3-darwin-arm64.tar.gz\n", Encoding.UTF8, "text/plain"),
                };
            }
            if (url == "https://cdn.example.com/releases/demo-cli-1.2.3-darwin-arm64.tar.gz")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(archive),
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        using var binManager = new ManagedBinaryManager(http, platformResolver: () => "darwin-arm64");
        using var processModule = new ProcessModule(new FakeLocator(), new FakeLoginEnv(), binaries: binManager);

        await using var harness = new Harness();
        harness.ExtraModules.Add(processModule);

        harness.Plugin(
            "acme.bintool",
            """
            import * as octopus from 'octopus';
            export async function activate() {
              octopus.commands.register('acme.bintool.run', async () => {
                const before = await octopus.process.binaryStatus('demo-cli');
                const installed = await octopus.process.ensureBinary('demo-cli');
                const res = await octopus.process.runBinary('demo-cli', ['world'], { env: { DEMO_ENV: 'ok', OCTOPUS_SECRET: 'blocked' } });
                return { before, installed, res };
              });
            }
            """,
            """
            "activation": ["onCommand:acme.bintool.run"],
            "permissions": {
              "net": { "hosts": ["updates.example.com", "cdn.example.com"] },
              "process": { "binaries": ["demo-cli"] }
            },
            "contributes": {
              "commands": [{ "id": "acme.bintool.run", "title": "Run" }],
              "binaries": [
                {
                  "id": "demo-cli",
                  "title": "Demo CLI",
                  "source": {
                    "type": "version-manifest",
                    "versionUrl": "https://updates.example.com/version.json",
                    "versionField": "data.latest_version",
                    "baseUrl": "https://cdn.example.com/releases/",
                    "checksumFile": "SHA256SUMS-{version}",
                    "targets": {
                      "darwin-arm64": {
                        "archive": "demo-cli-{version}-darwin-arm64.tar.gz",
                        "format": "tar.gz",
                        "entry": "demo-cli"
                      }
                    }
                  }
                }
              ]
            }
            """);

        var manager = await harness.StartAsync();
        var obj = (await manager.ExecuteCommandAsync("acme.bintool.run", cancellationToken: TestContext.Current.CancellationToken))!.AsObject();
        Assert.False(obj["before"]!["installed"]!.GetValue<bool>());
        Assert.True(obj["installed"]!["installed"]!.GetValue<bool>());
        Assert.Equal("1.2.3", obj["installed"]!["version"]!.GetValue<string>());
        Assert.Equal(0, obj["res"]!["exitCode"]!.GetValue<int>());
        Assert.Equal("hello-from-binary:world:ok\n", obj["res"]!["stdout"]!.GetValue<string>());
    }

    [Fact]
    public async Task ManagedBinary_RejectsTamperedSha256()
    {
        var archive = BuildTarGz("demo-cli", "#!/bin/sh\necho hi\n");
        var wrongSha = new string('0', 64);

        using var http = new HttpClient(new MockHttpHandler(req =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(archive) }));

        using var binManager = new ManagedBinaryManager(http, platformResolver: () => "darwin-arm64");
        using var processModule = new ProcessModule(new FakeLocator(), new FakeLoginEnv(), binaries: binManager);

        await using var harness = new Harness();
        harness.ExtraModules.Add(processModule);

        harness.Plugin(
            "acme.tampered",
            """
            import * as octopus from 'octopus';
            export async function activate() {
              octopus.commands.register('acme.tampered.install', async () => {
                try {
                  await octopus.process.ensureBinary('demo-cli');
                  return { ok: true };
                } catch (e) {
                  return { ok: false, code: e.code, message: e.message };
                }
              });
            }
            """,
            $$"""
            "activation": ["onCommand:acme.tampered.install"],
            "permissions": {
              "net": { "hosts": ["cdn.example.com"] },
              "process": { "binaries": ["demo-cli"] }
            },
            "contributes": {
              "commands": [{ "id": "acme.tampered.install", "title": "Install" }],
              "binaries": [
                {
                  "id": "demo-cli",
                  "title": "Demo CLI",
                  "source": {
                    "type": "static",
                    "version": "1.0.0",
                    "baseUrl": "https://cdn.example.com/",
                    "targets": {
                      "darwin-arm64": {
                        "archive": "demo.tar.gz",
                        "format": "tar.gz",
                        "entry": "demo-cli",
                        "sha256": "{{wrongSha}}"
                      }
                    }
                  }
                }
              ]
            }
            """);

        var manager = await harness.StartAsync();
        var obj = (await manager.ExecuteCommandAsync("acme.tampered.install", cancellationToken: TestContext.Current.CancellationToken))!.AsObject();
        Assert.False(obj["ok"]!.GetValue<bool>());
        Assert.Equal("Integrity", obj["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task ManagedSpawn_StreamsStdio_AndCleansUpOnPluginDeactivate()
    {
        if (OperatingSystem.IsWindows()) return;

        using var processModule = new ProcessModule(new FakeLocator(), new FakeLoginEnv());
        await using var harness = new Harness();
        harness.ExtraModules.Add(processModule);

        harness.Plugin(
            "acme.sidecar",
            """
            import * as octopus from 'octopus';
            let proc = null;
            let output = '';
            export async function activate() {
              octopus.commands.register('acme.sidecar.start', async () => {
                proc = await octopus.process.spawn('sh', ['-c', 'while IFS= read -r line; do echo "ECHO:$line"; done']);
                proc.onStdout(chunk => { output += chunk; });
                await proc.write('ping\n');
                await new Promise(r => setTimeout(r, 200));
                const running = await octopus.process.list();
                return { id: proc.id, pid: proc.pid, output, count: running.length };
              });
            }
            """,
            """
            "activation": ["onCommand:acme.sidecar.start"],
            "permissions": {
              "process": { "spawn": ["sh"] }
            },
            "contributes": {
              "commands": [{ "id": "acme.sidecar.start", "title": "Start" }]
            }
            """);

        var manager = await harness.StartAsync();
        var obj = (await manager.ExecuteCommandAsync("acme.sidecar.start", cancellationToken: TestContext.Current.CancellationToken))!.AsObject();
        var host = manager.Find("acme.sidecar")!;
        var pid = obj["pid"]!.GetValue<int>();
        Assert.True(pid > 0);
        Assert.Equal(1, obj["count"]!.GetValue<int>());
        Assert.Contains("ECHO:ping", obj["output"]!.GetValue<string>());

        // Disabling the plugin must terminate its managed process via ProcessModule.Reset(host).
        await manager.SetEnabledAsync("acme.sidecar", false);
        await Harness.WaitUntil(() => processModule.ListForPlugin(host).Count == 0, timeoutMs: 5_000);
        Assert.Empty(processModule.ListForPlugin(host));
    }

    [Fact]
    public async Task ManagedSpawn_EnforcesConcurrencyLimit_AndRestartsOnFailure()
    {
        if (OperatingSystem.IsWindows()) return;

        using var processModule = new ProcessModule(new FakeLocator(), new FakeLoginEnv());
        await using var harness = new Harness();
        harness.ExtraModules.Add(processModule);

        harness.Plugin(
            "acme.supervisor",
            """
            import * as octopus from 'octopus';
            export async function activate() {
              octopus.commands.register('acme.supervisor.test', async () => {
                // 1) Test crash restart
                let restarts = 0;
                const flakey = await octopus.process.spawn('sh', ['-c', 'exit 1'], { restart: 'on-failure' });
                flakey.onExit(ev => { if (ev.restarting) restarts++; });
                await new Promise(r => setTimeout(r, 1500));
                await flakey.stop();

                // 2) Test concurrency cap
                const procs = [];
                let limitCode = null;
                try {
                  for (let i = 0; i < 6; i++) {
                    procs.push(await octopus.process.spawn('sh', ['-c', 'sleep 30']));
                  }
                } catch (e) {
                  limitCode = e.code;
                } finally {
                  for (const p of procs) await p.stop();
                }
                return { restarts, limitCode, spawnedCount: procs.length };
              });
            }
            """,
            """
            "activation": ["onCommand:acme.supervisor.test"],
            "permissions": {
              "process": { "spawn": ["sh"] }
            },
            "contributes": {
              "commands": [{ "id": "acme.supervisor.test", "title": "Test Supervisor" }]
            }
            """);

        var manager = await harness.StartAsync();
        var obj = (await manager.ExecuteCommandAsync("acme.supervisor.test", cancellationToken: TestContext.Current.CancellationToken))!.AsObject();
        Assert.True(obj["restarts"]!.GetValue<int>() >= 1);
        Assert.Equal("Limit", obj["limitCode"]!.GetValue<string>());
        Assert.Equal(ProcessModule.MaxManagedProcessesPerPlugin, obj["spawnedCount"]!.GetValue<int>());
    }

    [Fact]
    public void Sibling_DouyinPlugin_Manifest_IsValidWithoutErrorsOrWarnings()
    {
        var pluginDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..", "Octopus-Plugins", "octopus.douyin"));
        if (!Directory.Exists(pluginDir)) return;

        var result = PluginManifestReader.ReadPackage(pluginDir, PluginSource.File, requireDirectoryName: true);
        Assert.True(result.IsValid, string.Join("\n", result.Issues));
        Assert.Empty(result.Issues);
        var manifest = result.Manifest!;
        Assert.Equal("octopus.douyin", manifest.Id);
        Assert.Equal(">=2.6.0", manifest.Engines.Engine);
        var bin = Assert.Single(manifest.Contributes.Binaries);
        Assert.Equal("douyin-open-cli", bin.Id);
        Assert.Equal(5, bin.Source.Targets.Count);
        Assert.Equal(11, manifest.Contributes.McpTools.Count);
        Assert.Single(manifest.Contributes.Skills);
        Assert.Null(PluginCompatibility.Check(manifest, PluginHostInfo.Current(new SemanticVersion(1, 0, 0))));
    }
}

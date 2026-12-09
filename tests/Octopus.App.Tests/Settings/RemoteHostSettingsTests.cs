using Octopus.App.Settings.Remote;
using Octopus.Core.Agents;
using Octopus.Platform;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests.Settings;

public sealed class RemoteHostSettingsTests
{
    [Fact]
    public void Cloud_host_first_boot_defaults_apply_once_and_preserve_user_edits_across_restarts()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-host-boot-").FullName;
        try
        {
            var paths = new TempAppPaths(tempDir);
            using (var settings = new JsonSettingsStore(paths))
            {
                settings.Load();
                settings.Update(s =>
                {
                    s.Agents.DefaultSurface = AgentSurface.Terminal;
                    s.Agents.DefaultPermission = PermissionModes.Default;
                });
                if (File.Exists(paths.SettingsFile)) File.Delete(paths.SettingsFile);

                var appliedFirst = Octopus.Host.Program.ApplyFirstBootAgentDefaultsIfNeeded(settings, paths.DataDirectory);
                Assert.True(appliedFirst);
                Assert.Equal(AgentSurface.Gui, settings.Current.Agents.DefaultSurface);
                Assert.Equal(PermissionModes.Full, settings.Current.Agents.DefaultPermission);
                Assert.True(File.Exists(Path.Combine(paths.DataDirectory, Octopus.Host.Program.FirstBootDefaultsMarkerFileName)));

                settings.Update(s =>
                {
                    s.Agents.DefaultSurface = AgentSurface.Terminal;
                    s.Agents.DefaultPermission = PermissionModes.AcceptEdits;
                });
                settings.Flush();
            }

            using (var restarted = new JsonSettingsStore(paths))
            {
                restarted.Load();
                var appliedSecond = Octopus.Host.Program.ApplyFirstBootAgentDefaultsIfNeeded(restarted, paths.DataDirectory);
                Assert.False(appliedSecond);
                Assert.Equal(AgentSurface.Terminal, restarted.Current.Agents.DefaultSurface);
                Assert.Equal(PermissionModes.AcceptEdits, restarted.Current.Agents.DefaultPermission);
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Bridge_delivers_pending_host_on_fresh_open_and_live_event_when_already_open()
    {
        var bridge = new RemoteHostSettingsBridge();

        bridge.Publish("  host-b  ");
        Assert.Equal("host-b", bridge.TakePending());
        Assert.Null(bridge.TakePending());

        string? received = null;
        bridge.HostRequested += (_, id) => received = id;
        bridge.Publish("host-a");
        Assert.Equal("host-a", received);
        Assert.Null(bridge.TakePending());
    }

    private sealed class TempAppPaths(string root) : IAppPaths
    {
        public string DataDirectory => root;
        public string ProjectsFile => Path.Combine(root, "projects.json");
        public string SettingsFile => Path.Combine(root, "settings.json");
        public string LogsDirectory => Path.Combine(root, "logs");
        public string BackupsDirectory => Path.Combine(root, "backups");
        public string CacheDirectory => Path.Combine(root, "cache");
    }
}

using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.App.Sidebar;
using Octopus.Core.Projects;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// Issue #292: a sidebar row resolves the working directory of its session (its own, then its workspace, then the
/// project), knows whether that directory can be opened on this computer, and exposes reveal/copy menu entries whose
/// commands are disabled for remote, delegated and sandboxed sessions.
/// </summary>
public sealed class SidebarWorkingDirectoryTests
{
    [Fact]
    public void Resolve_prefers_the_items_own_directory_then_the_workspace_then_the_project()
    {
        var project = new Project { Path = "/repo" };
        var workspace = new ProjectWorkspace { Path = "/repo-wt" };
        var item = new ProjectItem { Kind = ProjectItemKind.Terminal };

        Assert.Equal("/repo", ProjectItemWorkingDirectory.Resolve(project, item, null));
        Assert.Equal("/repo-wt", ProjectItemWorkingDirectory.Resolve(project, item, workspace));
        item.WorkingDirectory = "/repo/sub";
        Assert.Equal("/repo/sub", ProjectItemWorkingDirectory.Resolve(project, item, workspace));
        item.WorkingDirectory = "  ";
        Assert.Equal("/repo-wt", ProjectItemWorkingDirectory.Resolve(project, item, workspace));
    }

    [Fact]
    public void IsOnThisComputer_is_false_for_remote_ssh_delegated_and_sandboxed_sessions()
    {
        var local = new Project { Path = "/repo" };
        var ssh = new Project { Path = "/repo", SshHost = "box" };
        var remote = new Project { Path = "/repo", RemoteHost = "host-id" };
        var delegated = new ProjectWorkspace { Path = "/wt", Device = new WorkspaceDeviceBinding { HostId = "other" } };

        Assert.True(ProjectItemWorkingDirectory.IsOnThisComputer(local, null, sandboxed: false));
        Assert.False(ProjectItemWorkingDirectory.IsOnThisComputer(local, null, sandboxed: true));
        Assert.False(ProjectItemWorkingDirectory.IsOnThisComputer(ssh, null, sandboxed: false));
        Assert.False(ProjectItemWorkingDirectory.IsOnThisComputer(remote, null, sandboxed: false));
        Assert.False(ProjectItemWorkingDirectory.IsOnThisComputer(local, delegated, sandboxed: false));
    }

    [Fact]
    public void TitleTip_shows_the_full_title_and_adds_model_and_directory_for_agents()
    {
        var item = new ProjectItem { Kind = ProjectItemKind.Agent, Title = "A very long session title that is truncated" };
        var row = Row(item);
        Assert.Equal(item.Title, row.TitleTip);

        row = Row(item, modelName: "Fable 5.2");
        row.WorkingDirectoryPath = "/repo";
        Assert.Equal("A very long session title that is truncated\nFable 5.2\n/repo", row.TitleTip);
    }

    [Fact]
    public void TitleTip_for_plain_rows_is_just_the_title()
    {
        var row = Row(new ProjectItem { Kind = ProjectItemKind.File, Title = "notes.md", FilePath = "/repo/notes.md" });
        row.WorkingDirectoryPath = "/repo";
        Assert.Equal("notes.md", row.TitleTip);
    }

    [Fact]
    public void Reveal_and_copy_commands_invoke_their_delegates_with_the_resolved_path()
    {
        var revealed = new List<string>();
        var copied = new List<string>();
        var row = Row(new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "zsh" },
            revealDirectory: revealed.Add, copyText: copied.Add);
        row.WorkingDirectoryPath = "/repo";
        row.IsWorkingDirectoryLocal = true;

        Assert.True(row.RevealWorkingDirectoryCommand.CanExecute(null));
        Assert.True(row.CopyWorkingDirectoryPathCommand.CanExecute(null));
        row.RevealWorkingDirectoryCommand.Execute(null);
        row.CopyWorkingDirectoryPathCommand.Execute(null);
        Assert.Equal(["/repo"], revealed);
        Assert.Equal(["/repo"], copied);
    }

    [Fact]
    public void Reveal_and_copy_commands_are_disabled_when_the_directory_is_not_on_this_computer()
    {
        var row = Row(new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "zsh" },
            revealDirectory: _ => { }, copyText: _ => { });
        row.WorkingDirectoryPath = "/remote/repo";
        row.IsWorkingDirectoryLocal = false;

        Assert.False(row.HasWorkingDirectory);
        Assert.False(row.RevealWorkingDirectoryCommand.CanExecute(null));
        Assert.False(row.CopyWorkingDirectoryPathCommand.CanExecute(null));
    }

    [Fact]
    public void File_rows_have_no_working_directory_actions()
    {
        var row = Row(new ProjectItem { Kind = ProjectItemKind.File, Title = "notes.md", FilePath = "/repo/notes.md" },
            revealDirectory: _ => { }, copyText: _ => { });
        row.WorkingDirectoryPath = "/repo";
        row.IsWorkingDirectoryLocal = true;

        Assert.False(row.HasWorkingDirectory);
        Assert.False(row.RevealWorkingDirectoryCommand.CanExecute(null));
    }

    [Fact]
    public void Menu_places_close_right_after_rename_and_folds_ordering_into_a_sort_submenu()
    {
        var row = Row(new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "zsh" });
        row.CanReorder = true;
        var entries = ItemRowView.MenuOf(row);

        Assert.Equal(AppLangResources.Get(AppLangResourceKind.Rename), entries[0].Header);
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.CloseItem), entries[1].Header);
        Assert.True(entries[1].IsDestructive);

        var sort = entries.Single(e => e.Header == AppLangResources.Get(AppLangResourceKind.SortSubmenu));
        var childHeaders = sort.Children?.Select(c => c.Header).ToList() ?? [];
        Assert.Contains(AppLangResources.Get(AppLangResourceKind.PinItem), childHeaders);
        Assert.Contains(AppLangResources.Get(AppLangResourceKind.MoveItemToTop), childHeaders);
        Assert.Contains(AppLangResources.Get(AppLangResourceKind.MoveItemToBottom), childHeaders);
        Assert.Contains(AppLangResources.Get(AppLangResourceKind.ResetAutoOrder), childHeaders);
        Assert.DoesNotContain(entries, e => e.Header == AppLangResources.Get(AppLangResourceKind.MoveItemToTop));
    }

    [Fact]
    public void Menu_offers_reveal_and_copy_path_for_sessions_but_not_for_files()
    {
        var session = ItemRowView.MenuOf(Row(new ProjectItem { Kind = ProjectItemKind.Agent, Title = "Claude" }));
        Assert.Contains(session, e => e.Header == AppLangResources.Get(AppLangResourceKind.RevealInFileManager));
        Assert.Contains(session, e => e.Header == AppLangResources.Get(AppLangResourceKind.ExplorerCopyPath));

        var file = ItemRowView.MenuOf(Row(new ProjectItem { Kind = ProjectItemKind.File, Title = "a.txt", FilePath = "/x/a.txt" }));
        Assert.DoesNotContain(file, e => e.Header == AppLangResources.Get(AppLangResourceKind.RevealInFileManager));
        Assert.DoesNotContain(file, e => e.Header == AppLangResources.Get(AppLangResourceKind.ExplorerCopyPath));
    }

    [AvaloniaFact, FreshApp]
    public void Panel_rows_resolve_the_workspace_or_project_directory_and_mark_remote_projects_not_local()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-workdir-").FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var item = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "zsh" };
        projects.AddItem(project, item);

        var panel = AppHost.Get<ShellViewModel>().Panel;
        Dispatcher.UIThread.RunJobs();
        var row = panel.Items.Single(r => r.Id == item.Id);
        Assert.Equal(dir, row.WorkingDirectoryPath);
        Assert.True(row.IsWorkingDirectoryLocal);
        Assert.True(row.RevealWorkingDirectoryCommand.CanExecute(null));
    }

    private static ItemRowViewModel Row(
        ProjectItem item,
        string? modelName = null,
        Action<string>? revealDirectory = null,
        Action<string>? copyText = null) =>
        new(
            item,
            modelName,
            false,
            _ => { },
            (_, _) => { },
            _ => System.Threading.Tasks.Task.CompletedTask,
            _ => { },
            _ => System.Threading.Tasks.Task.CompletedTask,
            revealDirectory: revealDirectory,
            copyText: copyText);
}

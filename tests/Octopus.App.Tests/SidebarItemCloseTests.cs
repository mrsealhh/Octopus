using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.Agents.Signals;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.App.Sidebar;
using Octopus.Core.Projects;
using TKCode.Arc;
using TKCode.Arc.DesignTokens;
using TKCode.Arc.Icons.Lucide;
using Xunit;
using Button = Avalonia.Controls.Button;

namespace Octopus.App.Tests;

/// <summary>Session rows reveal their close action on hover or keyboard focus alongside status indicators and interactive buttons.</summary>
public sealed class SidebarItemCloseTests
{
    [AvaloniaTheory]
    [InlineData(ArcAppearance.Light)]
    [InlineData(ArcAppearance.Dark)]
    public void Hovering_a_session_reveals_close_alongside_status_and_clicking_closes_only_that_session(ArcAppearance appearance)
    {
        ArcTheme.Apply(b => b.Appearance(appearance));
        var dir = Directory.CreateTempSubdirectory("octopus-row-close-").FullName;
        var window = new MainWindow();
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(dir);
            var target = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "Closable" };
            var keeper = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "Keeper" };
            projects.AddItem(project, target, activate: false);
            projects.AddItem(project, keeper, activate: true);
            Frames.Pump();
            Assert.Equal(keeper.Id, project.ActiveItemId);

            var panel = AppHost.Get<ShellViewModel>().Panel;
            ItemRowView FindRow(string id) => window.GetVisualDescendants().OfType<ItemRowView>()
                .Single(v => v.DataContext is ItemRowViewModel { IsTopLevel: true } vm && vm.Id == id);
            var targetRow = FindRow(target.Id);
            var keeperRow = FindRow(keeper.Id);
            var rowButton = targetRow.FindControl<Button>("RowButton")!;
            var closeButton = targetRow.FindControl<Button>("CloseItemButton")!;
            var popoutButton = targetRow.FindControl<Button>("PopoutItemButton")!;
            var statusIndicators = targetRow.FindControl<StackPanel>("StatusIndicators")!;
            var keeperCloseButton = keeperRow.FindControl<Button>("CloseItemButton")!;

            // Nothing is hovered yet: the close action stays invisible and non-hit-testable while status stays visible.
            Assert.True(closeButton.IsVisible);
            Assert.Equal(0d, closeButton.Opacity);
            Assert.False(closeButton.IsHitTestVisible);
            Assert.Equal(1d, statusIndicators.Opacity);
            Assert.True(statusIndicators.IsHitTestVisible);

            window.MouseMove(PointInRowBody(rowButton, window));
            Assert.True(Frames.Until(() => rowButton.IsPointerOver
                && closeButton.IsHitTestVisible
                && Math.Abs(closeButton.Opacity - 0.85) < 0.01));

            Assert.Equal(popoutButton.Width, closeButton.Width);
            Assert.Equal(popoutButton.Height, closeButton.Height);
            Assert.Equal(popoutButton.CornerRadius, closeButton.CornerRadius);
            Assert.Equal(popoutButton.FocusAdorner, closeButton.FocusAdorner);
            Assert.Equal(1d, statusIndicators.Opacity);
            Assert.True(statusIndicators.IsHitTestVisible);
            Assert.Equal(0d, keeperCloseButton.Opacity);
            Assert.False(keeperCloseButton.IsHitTestVisible);

            // Subtle transparent resting background (matching item-popout-btn) with theme-aware danger hover/press states.
            Assert.Equal(Colors.Transparent, Assert.IsAssignableFrom<ISolidColorBrush>(closeButton.Background).Color);
            AssertThemeColor(closeButton.Foreground, ArcDesignTokenKind.TextMuted, appearance);
            var closeBackground = closeButton.GetVisualDescendants().OfType<Border>()
                .Single(b => b.Name == "PART_CloseBackground");
            var closeIcon = Assert.Single(closeButton.GetVisualDescendants().OfType<LucideIcon>());
            Assert.Equal(LucideIconKind.X, closeIcon.Kind);
            Assert.Equal(11.5, closeIcon.Size);
            Assert.Empty(closeButton.GetVisualDescendants().OfType<TextBlock>());

            ((IPseudoClasses)closeButton.Classes).Set(":pointerover", true);
            Assert.True(Frames.Until(() => Math.Abs(closeButton.Opacity - 1d) < 0.01));
            AssertThemeColor(closeButton.Foreground, ArcDesignTokenKind.Danger, appearance);
            AssertThemeColor(closeBackground.Background, ArcDesignTokenKind.DangerSubtle, appearance);
            Assert.Equal(0, closeBackground.BorderThickness.Left);

            ((IPseudoClasses)closeButton.Classes).Set(":pressed", true);
            Frames.Pump();
            Assert.Equal(1d, closeButton.Opacity, precision: 2);
            AssertThemeColor(closeButton.Foreground, ArcDesignTokenKind.Danger, appearance);
            AssertThemeColor(closeBackground.Background, ArcDesignTokenKind.DangerSubtle, appearance);
            ((IPseudoClasses)closeButton.Classes).Set(":pressed", false);
            ((IPseudoClasses)closeButton.Classes).Set(":pointerover", false);

            // Dragging hides the close action so it never competes with reorder visuals.
            targetRow.SetDragging(true);
            Assert.True(Frames.Until(() => !closeButton.IsHitTestVisible && closeButton.Opacity <= 0.01));
            targetRow.SetDragging(false);
            Assert.True(Frames.Until(() => closeButton.IsHitTestVisible && Math.Abs(closeButton.Opacity - 0.85) < 0.01));

            // Hovering another row hides this close action and only reveals the hovered row's action.
            window.MouseMove(PointInRowBody(keeperRow.FindControl<Button>("RowButton")!, window));
            Assert.True(Frames.Until(() => !closeButton.IsHitTestVisible
                && closeButton.Opacity <= 0.01
                && keeperCloseButton.IsHitTestVisible
                && Math.Abs(keeperCloseButton.Opacity - 0.85) < 0.01));
            Assert.Equal(1d, statusIndicators.Opacity);
            Assert.True(statusIndicators.IsHitTestVisible);

            // Coming back reveals it again; the real pointer press on the nested button must not
            // activate the row or start a drag (both are handled by ShouldIgnoreDragStart).
            window.MouseMove(PointInRowBody(rowButton, window));
            Assert.True(Frames.Until(() => closeButton.IsHitTestVisible && Math.Abs(closeButton.Opacity - 0.85) < 0.01));
            var closeCenter = CenterInWindow(closeButton, window);
            window.MouseMove(closeCenter);
            Frames.Pump();
            window.MouseDown(closeCenter, MouseButton.Left);
            Frames.Pump();
            Assert.All(window.GetVisualDescendants().OfType<ItemRowView>(), row => Assert.False(row.IsDragging));
            window.MouseUp(closeCenter, MouseButton.Left);
            Frames.Pump();

            Assert.DoesNotContain(project.Items, item => item.Id == target.Id);
            Assert.Contains(project.Items, item => item.Id == keeper.Id);
            Assert.DoesNotContain(panel.Items, row => row.Id == target.Id);
            Assert.Contains(panel.Items, row => row.Id == keeper.Id);
            Assert.Equal(keeper.Id, project.ActiveItemId);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
            Directory.Delete(dir, recursive: true);
        }
    }

    [AvaloniaFact]
    public void Hovering_keeps_interactive_buttons_visible_and_hit_testable_and_supports_keyboard_focus_and_double_tap_guard()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-row-close-coexist-").FullName;
        var window = new MainWindow();
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(dir);
            var parent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Lead" };
            var child = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Worker", ParentItemId = parent.Id };
            projects.AddItem(project, parent, activate: true);
            projects.AddItem(project, child, activate: false);

            var hub = AppHost.Get<ISignalHub>();
            var transcript = Path.Combine(dir, "session.jsonl");
            void Send(string channel, object payload) =>
                hub.Publish(new AgentSignal("claude", channel, parent.Id, "", 0, 0, JsonSerializer.Serialize(payload)));
            Send("subagent-launch", new
            {
                tool_name = "Agent",
                tool_use_id = "toolu_coexist",
                tool_input = new
                {
                    description = "Inspect sidebar",
                    subagent_type = "Explore",
                },
            });
            Send("subagent-start", new
            {
                agent_id = "sub1",
                agent_type = "Explore",
                transcript_path = transcript,
            });
            Frames.Pump();

            var parentRow = window.GetVisualDescendants().OfType<ItemRowView>()
                .Single(v => v.DataContext is ItemRowViewModel { IsTopLevel: true } vm && vm.Id == parent.Id);
            var parentVm = Assert.IsType<ItemRowViewModel>(parentRow.DataContext);
            var rowButton = parentRow.FindControl<Button>("RowButton")!;
            var statusIndicators = parentRow.FindControl<StackPanel>("StatusIndicators")!;
            var spawnedChildrenButton = parentRow.FindControl<Button>("SpawnedChildrenToggleButton")!;
            var subagentsButton = parentRow.FindControl<Button>("SubagentsToggleButton")!;
            var popoutButton = statusIndicators.GetVisualDescendants().OfType<Button>()
                .Single(b => b.Classes.Contains("item-popout-btn"));
            var closeButton = parentRow.FindControl<Button>("CloseItemButton")!;
            var closeIcon = Assert.Single(closeButton.GetVisualDescendants().OfType<LucideIcon>());

            Assert.True(spawnedChildrenButton.IsVisible);
            Assert.True(subagentsButton.IsVisible);
            Assert.True(popoutButton.IsVisible);

            // Hovering the row reveals both close and pop-out without hiding interactive buttons or status indicators.
            window.MouseMove(PointInRowBody(rowButton, window));
            Assert.True(Frames.Until(() => rowButton.IsPointerOver
                && closeButton.IsHitTestVisible
                && Math.Abs(closeButton.Opacity - 0.85) < 0.01
                && Math.Abs(popoutButton.Opacity - 0.85) < 0.01));

            Assert.Equal(1d, statusIndicators.Opacity);
            Assert.True(statusIndicators.IsHitTestVisible);
            Assert.True(spawnedChildrenButton.IsVisible);
            Assert.True(spawnedChildrenButton.IsHitTestVisible);
            Assert.Equal(1d, spawnedChildrenButton.Opacity);
            Assert.True(subagentsButton.IsVisible);
            Assert.True(subagentsButton.IsHitTestVisible);
            Assert.Equal(1d, subagentsButton.Opacity);
            Assert.True(popoutButton.IsVisible);
            Assert.True(popoutButton.IsHitTestVisible);
            Assert.InRange(popoutButton.Opacity, 0.84, 1d);

            // Keyboard focus on the row or close button reveals the close action even when not hovered.
            window.MouseMove(new Point(0, 0));
            Assert.True(Frames.Until(() => !rowButton.IsPointerOver && !closeButton.IsHitTestVisible && closeButton.Opacity <= 0.01));

            rowButton.Focus(NavigationMethod.Tab);
            Assert.True(Frames.Until(() => closeButton.IsHitTestVisible && Math.Abs(closeButton.Opacity - 0.85) < 0.01));

            closeButton.Focus(NavigationMethod.Tab);
            Assert.True(Frames.Until(() => closeButton.IsFocused
                && closeButton.IsHitTestVisible
                && Math.Abs(closeButton.Opacity - 1d) < 0.01));

            // Double-tapping any nested button must not trigger inline rename, whereas the outer row button still does.
            Assert.True(parentRow.ShouldIgnoreDoubleTap(closeButton));
            Assert.True(parentRow.ShouldIgnoreDoubleTap(closeIcon));
            Assert.True(parentRow.ShouldIgnoreDoubleTap(popoutButton));
            Assert.True(parentRow.ShouldIgnoreDoubleTap(spawnedChildrenButton));
            Assert.True(parentRow.ShouldIgnoreDoubleTap(subagentsButton));
            Assert.False(parentRow.ShouldIgnoreDoubleTap(rowButton));

            var childrenCenter = CenterInWindow(spawnedChildrenButton, window);
            window.MouseMove(childrenCenter);
            Frames.Pump();
            window.MouseDown(childrenCenter, MouseButton.Left);
            window.MouseUp(childrenCenter, MouseButton.Left);
            window.MouseDown(childrenCenter, MouseButton.Left);
            window.MouseUp(childrenCenter, MouseButton.Left);
            Frames.Pump();
            Assert.False(parentVm.IsRenaming);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
            Directory.Delete(dir, recursive: true);
        }
    }

    private static void AssertThemeColor(IBrush? actual, ArcDesignTokenKind kind, ArcAppearance appearance)
    {
        var app = Application.Current!;
        var variant = appearance == ArcAppearance.Dark ? ThemeVariant.Dark : ThemeVariant.Light;
        Assert.True(app.TryGetResource(ArcDesignTokens.Key(kind), variant, out var value));
        var expected = value is Color color ? color : Assert.IsAssignableFrom<ISolidColorBrush>(value).Color;
        Assert.Equal(expected, Assert.IsAssignableFrom<ISolidColorBrush>(actual).Color);
    }

    private static Point PointInRowBody(Control rowButton, Window window)
    {
        window.UpdateLayout();
        var point = rowButton.TranslatePoint(new Point(Math.Min(40, rowButton.Bounds.Width * 0.25), rowButton.Bounds.Height / 2), window);
        Assert.NotNull(point);
        return point!.Value;
    }

    private static Point CenterInWindow(Control control, Window window)
    {
        window.UpdateLayout();
        var center = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window);
        Assert.NotNull(center);
        return center!.Value;
    }
}

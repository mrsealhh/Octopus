using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Media;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Plugins;
using Octopus.App.Plugins.Rendering;
using Octopus.App.Services;
using Octopus.App.Settings.Sandboxes;
using Octopus.App.Shell;
using TKCode.Arc;
using TKCode.Arc.Icons.Lucide;
using TKCode.Arc.Motion;

namespace Octopus.App.Sidebar;

public partial class ProjectChipView : UserControl
{
    private ProjectChipViewModel? _chip;
    private MotionValue<double>? _ringProgress;
    private ScaleTransform? _ringScale;
    private int _ringGeneration;
    private bool _ringAnimateScale;
    private bool _isRingAnimating;
    private string _lastAccessibleName = "";
    private string _lastHelpText = "";

    public ProjectChipView() => InitializeComponent();

    /// <summary>Shows where a dragged square would go: into a group with this one, or before or after it.</summary>
    public void ShowDropMark(DropMark mark)
    {
        IntoMark.IsVisible = mark == DropMark.Into;
        BeforeLine.IsVisible = mark == DropMark.Before;
        AfterLine.IsVisible = mark == DropMark.After;
    }

    public void FocusChip() => ChipButton.Focus();

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        var current = _chip?.IsCurrent == true;
        _ringProgress = new MotionValue<double>(this, current ? 1.0 : 0.0, MotionVectors.Double);
        _ringProgress.Changed += ApplyRingFrame;
        RestRing(current);
        if (_chip is not null)
        {
            _chip.PropertyChanged -= OnChipPropertyChanged;
            _chip.PropertyChanged += OnChipPropertyChanged;
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _ringGeneration++;
        _isRingAnimating = false;
        if (_ringProgress is not null)
        {
            _ringProgress.Changed -= ApplyRingFrame;
            _ringProgress.Dispose();
            _ringProgress = null;
        }
        RestRing(_chip?.IsCurrent == true);
        _chip?.PropertyChanged -= OnChipPropertyChanged;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _chip?.PropertyChanged -= OnChipPropertyChanged;
        _chip = DataContext as ProjectChipViewModel;
        if (_chip is not { } chip)
        {
            _ringGeneration++;
            _isRingAnimating = false;
            _ringProgress?.Jump(0.0);
            RestRing(false);
            return;
        }
        _lastAccessibleName = chip.AccessibleName;
        _lastHelpText = chip.AccessibleHelpText;
        chip.PropertyChanged += OnChipPropertyChanged;
        if (chip.IconKind is { } kind)
        {
            ChipIcon.Kind = kind;
        }
        MenuFactory.Attach(ChipButton, ContextMenuEntriesOf(chip));
        _ringGeneration++;
        _isRingAnimating = false;
        _ringProgress?.Jump(chip.IsCurrent ? 1.0 : 0.0);
        RestRing(chip.IsCurrent);
    }

    private void OnChipPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_chip is null) return;
        if (e.PropertyName == nameof(ProjectChipViewModel.IsCurrent))
        {
            AnimateRing(_chip.IsCurrent);
        }
        if (e.PropertyName is nameof(ProjectChipViewModel.AccessibleName)
            or nameof(ProjectChipViewModel.AccessibleHelpText)
            or nameof(ProjectChipViewModel.ActivityStatusText))
        {
            var peer = ControlAutomationPeer.FromElement(ChipButton) ?? ControlAutomationPeer.CreatePeerForElement(ChipButton);
            var nextName = _chip.AccessibleName;
            if (!string.Equals(_lastAccessibleName, nextName, StringComparison.Ordinal))
            {
                var prev = _lastAccessibleName;
                _lastAccessibleName = nextName;
                peer?.RaisePropertyChangedEvent(AutomationElementIdentifiers.NameProperty, prev, nextName);
            }
            var nextHelp = _chip.AccessibleHelpText;
            if (!string.Equals(_lastHelpText, nextHelp, StringComparison.Ordinal))
            {
                var prev = _lastHelpText;
                _lastHelpText = nextHelp;
                peer?.RaisePropertyChangedEvent(AutomationElementIdentifiers.HelpTextProperty, prev, nextHelp);
            }
        }
        if (e.PropertyName is nameof(ProjectChipViewModel.CanMoveUp) or nameof(ProjectChipViewModel.CanMoveDown))
        {
            MenuFactory.Attach(ChipButton, ContextMenuEntriesOf(_chip));
        }
    }

    private async void AnimateRing(bool current)
    {
        var level = ArcMotion.GetEffectiveLevel(this);
        if (_ringProgress is not { } progress || level == ArcMotionLevel.Off)
        {
            _ringGeneration++;
            _isRingAnimating = false;
            _ringProgress?.Jump(current ? 1.0 : 0.0);
            RestRing(current);
            return;
        }

        var full = level == ArcMotionLevel.Full;
        _ringAnimateScale = full;
        ActiveRing.IsVisible = true;
        if (full)
        {
            _ringScale ??= new ScaleTransform(1, 1);
            ActiveRing.RenderTransform = _ringScale;
        }
        else
        {
            ActiveRing.RenderTransform = null;
        }

        _isRingAnimating = true;
        ApplyRingFrame(progress.Value);
        var generation = ++_ringGeneration;
        var spec = full
            ? MotionSpec.Spring(current ? ArcSpring.Snappy : ArcSpring.Quick)
            : MotionSpec.Tween(ProjectSwitchMotion.ReducedDuration, ArcEasings.Enter);
        var arrived = await progress.AnimateTo(current ? 1.0 : 0.0, spec);
        if (arrived && generation == _ringGeneration)
        {
            _isRingAnimating = false;
            RestRing(current);
        }
    }

    private void ApplyRingFrame(double value)
    {
        if (!_isRingAnimating)
        {
            return;
        }
        var opacity = Math.Clamp(value, 0.0, 1.0);
        ActiveRing.Opacity = opacity;
        if (_ringAnimateScale && _ringScale is not null)
        {
            var scale = 0.86 + 0.14 * value;
            _ringScale.ScaleX = scale;
            _ringScale.ScaleY = scale;
        }
    }

    private void RestRing(bool current)
    {
        ActiveRing.IsVisible = current;
        ActiveRing.Opacity = current ? 1.0 : 0.0;
        ActiveRing.RenderTransform = null;
        if (_ringScale is not null)
        {
            _ringScale.ScaleX = 1.0;
            _ringScale.ScaleY = 1.0;
        }
    }

    public static List<MenuFactory.Entry> ContextMenuEntriesOf(ProjectChipViewModel chip)
    {
        var layout = AppHost.Services.GetService(typeof(WorkbenchLayoutService)) as WorkbenchLayoutService;
        bool Allowed(string id) => layout?.IsProjectMenuItemVisible(id) ?? true;

        var entries = new List<MenuFactory.Entry>();
        if (chip.CanEditMetadata && Allowed(WorkbenchLayoutService.ProjectMenuEdit))
        {
            entries.Add(new(AppLangResources.Get(AppLangResourceKind.RenameProject), chip.RenameCommand, Glyph: ArcIcons.Pencil));
            entries.Add(new(AppLangResources.Get(AppLangResourceKind.ChangeProjectIcon), chip.ChangeIconCommand, Glyph: ArcIcons.Image));
            if (chip.CanRelocate)
            {
                entries.Add(new(AppLangResources.Get(AppLangResourceKind.RelocateProject), chip.RelocateCommand, Glyph: Lucide.Geometry(LucideIconKind.FolderSync)));
            }
        }
        if (Allowed(WorkbenchLayoutService.ProjectMenuGroup))
        {
            entries.Add(new(AppLangResources.Get(AppLangResourceKind.MoveToGroup), null, Glyph: ArcIcons.Folder) { Children = GroupMenuOf(chip) });
        }
        if (!chip.IsHidden && (chip.CanMoveUp || chip.CanMoveDown))
        {
            entries.Add(new(ProjectRailAccessibilityText.Get("上移", "Move Up"), chip.MoveUpCommand, SeparatorBefore: entries.Count > 0, Glyph: Lucide.Geometry(LucideIconKind.ArrowUp)));
            entries.Add(new(ProjectRailAccessibilityText.Get("下移", "Move Down"), chip.MoveDownCommand, Glyph: Lucide.Geometry(LucideIconKind.ArrowDown)));
        }
        if (chip.CanConfigureSandbox)
        {
            entries.Add(new(SandboxText.Get("沙盒配置…", "Sandbox…"), chip.ConfigureSandboxCommand, Glyph: Lucide.Geometry(LucideIconKind.Box)));
        }
        if (chip.CanExportTeamConfig)
        {
            entries.Add(new(AppLangResources.Get(AppLangResourceKind.TeamConfigExportAction), chip.ExportTeamConfigCommand, Glyph: Lucide.Geometry(LucideIconKind.Share2)));
        }
        if (chip.HasAgentAccounts)
        {
            entries.Add(new(AppLangResources.Get(AppLangResourceKind.ProjectAgentAccountsMenu), null, Glyph: ArcIcons.Sparkles)
            {
                Children = AgentAccountsMenuOf(chip),
            });
        }
        if (Allowed(WorkbenchLayoutService.ProjectMenuOpenFolder))
        {
            entries.Add(new(AppLangResources.Get(AppLangResourceKind.RevealInFileManager), chip.RevealCommand, Glyph: ArcIcons.FolderOpen));
        }
        if (chip.CanToggleHidden && Allowed(WorkbenchLayoutService.ProjectMenuHide))
        {
            entries.Add(new(
                AppLangResources.Get(chip.IsHidden ? AppLangResourceKind.UnhideProject : AppLangResourceKind.HideProject),
                chip.ToggleHiddenCommand,
                Glyph: Lucide.Geometry(chip.IsHidden ? LucideIconKind.Eye : LucideIconKind.EyeOff)));
        }

        if (AppHost.Services.GetService(typeof(PluginMenus)) is PluginMenus pluginMenus)
        {
            var projectService = AppHost.Services.GetService(typeof(IProjectService)) as IProjectService;
            var project = projectService?.Projects.FirstOrDefault(p => p.Id == chip.Id);
            var firstPlugin = true;
            foreach (var entry in pluginMenus.GetEntries(PluginMenus.SidebarProjectContext))
            {
                if (!Allowed(entry.FullId)) continue;
                var captured = entry;
                var iconKind = UiIcons.Parse(captured.Icon) ?? LucideIconKind.Puzzle;
                entries.Add(new MenuFactory.Entry(
                    captured.Title,
                    new RelayCommand(() => pluginMenus.Execute(captured, project)),
                    SeparatorBefore: firstPlugin && entries.Count > 0,
                    Glyph: Lucide.Geometry(iconKind)));
                firstPlugin = false;
            }
        }

        if (chip.CanRemove && Allowed(WorkbenchLayoutService.ProjectMenuRemove))
        {
            entries.Add(new(AppLangResources.Get(AppLangResourceKind.RemoveProject), chip.RemoveCommand, IsDestructive: true, SeparatorBefore: entries.Count > 0, Glyph: ArcIcons.Trash2));
        }
        return entries;
    }

    public static List<MenuFactory.Entry> AgentAccountsMenuOf(ProjectChipViewModel chip)
    {
        return chip.AgentAccounts.Select(agent => new MenuFactory.Entry(agent.AgentName, null, Glyph: ArcIcons.Sparkles)
        {
            Children = agent.Options.Select((opt, idx) => new MenuFactory.Entry(
                opt.Label,
                chip.SetAgentAccountCommand,
                SeparatorBefore: opt.SeparatorBefore || idx == 1)
            {
                CommandParameter = new ProjectAgentAccountSelection(agent.AgentId, opt.AccountId),
                IsChecked = opt.IsChecked,
            }).ToList(),
        }).ToList();
    }

    /// <summary>"No group", every group (the project's own one checked), then "New group…".</summary>
    public static List<MenuFactory.Entry> GroupMenuOf(ProjectChipViewModel chip)
    {
        var entries = new List<MenuFactory.Entry>
        {
            new(AppLangResources.Get(AppLangResourceKind.NoGroup), chip.MoveToGroupCommand) { IsChecked = chip.GroupId is null },
        };
        entries.AddRange(chip.Groups.Select(g =>
            new MenuFactory.Entry(g.Name, chip.MoveToGroupCommand) { CommandParameter = g.Id, IsChecked = g.Id == chip.GroupId }));
        entries.Add(new(AppLangResources.Get(AppLangResourceKind.NewGroupMenu), chip.NewGroupCommand, SeparatorBefore: true, Glyph: ArcIcons.Plus));
        return entries;
    }
}

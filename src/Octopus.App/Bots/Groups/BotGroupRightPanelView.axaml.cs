using System.Linq.Expressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.VisualTree;
using Octopus.App.Explorer;
using TKCode.Arc;
using TKCode.Arc.DesignTokens;
using TKCode.Arc.Icons.Lucide;
using TKCode.Arc.Localization;

namespace Octopus.App.Bots.Groups;

public partial class BotGroupRightPanelView : UserControl
{
    public static readonly StyledProperty<double> TrailingInsetProperty =
        AvaloniaProperty.Register<BotGroupRightPanelView, double>(nameof(TrailingInset), 44);

    private BotGroupRightPanelViewModel? _model;
    private Window? _window;
    private bool _trailingInsetScheduled;

    static BotGroupRightPanelView()
    {
        TrailingInsetProperty.Changed.AddClassHandler<BotGroupRightPanelView>((view, _) => view.ApplyTrailingInset());
    }

    public BotGroupRightPanelView()
    {
        InitializeComponent();
        SizeChanged += (_, _) => ApplyTrailingInset();
        Tabs.SizeChanged += (_, _) =>
        {
            if (!Tabs.IsLabelAnimating)
            {
                ApplyTrailingInset();
            }
        };
        Tabs.LabelsSettled += ScheduleTrailingInset;
    }

    private void OnLanguageChanged(object? sender, EventArgs e) => BuildTabs();

    public double TrailingInset
    {
        get => GetValue(TrailingInsetProperty);
        set => SetValue(TrailingInsetProperty, value);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _model = DataContext as BotGroupRightPanelViewModel;
        BuildTabs();
        ApplyTrailingInset();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _window = this.FindAncestorOfType<Window>();
        ArcLanguage.Changed -= OnLanguageChanged;
        ArcLanguage.Changed += OnLanguageChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ArcLanguage.Changed -= OnLanguageChanged;
        _window = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnTopBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && _window is not null)
        {
            _window.BeginMoveDrag(e);
        }
    }

    private void BuildTabs()
    {
        if (_model is null)
        {
            return;
        }
        var wanted = new List<ToggleGroupOption>
        {
            TabOption("team", LucideIconKind.Users, _model.TeamTabLabel, m => m.IsTeamTab, m => m.MemberCountShortText, m => m.HasMembersCount, ArcDesignTokenKind.TextMuted),
            TabOption("files", LucideIconKind.FileDiff, _model.FilesTabLabel, m => m.IsFilesTab, m => m.ImpactedFilesCountText, m => m.HasImpactedFiles, ArcDesignTokenKind.AccentStrong),
            TabOption("settings", LucideIconKind.SlidersHorizontal, _model.SettingsTabLabel, m => m.IsSettingsTab),
        };
        Tabs.ReplaceOptions(wanted, _model.TabKey);
        ScheduleTrailingInset();
    }

    private ToggleGroupOption TabOption(
        string value,
        LucideIconKind icon,
        string name,
        Expression<Func<BotGroupRightPanelViewModel, bool>> isSelected,
        Expression<Func<BotGroupRightPanelViewModel, string>>? count = null,
        Expression<Func<BotGroupRightPanelViewModel, bool>>? hasCount = null,
        ArcDesignTokenKind countColor = ArcDesignTokenKind.TextMuted)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 0 };
        content.Children.Add(new LucideIcon { Kind = icon, Size = 15, VerticalAlignment = VerticalAlignment.Center });
        content.Children.Add(new TabLabelReveal
        {
            VerticalAlignment = VerticalAlignment.Center,
            [!TabLabelReveal.IsExpandedProperty] = CompiledBinding.Create(isSelected, source: _model!),
            Child = new TextBlock
            {
                Text = name,
                VerticalAlignment = VerticalAlignment.Center,
            },
        });
        if (count is not null && hasCount is not null)
        {
            var number = new TextBlock
            {
                Margin = new Thickness(5, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                FontWeight = Avalonia.Media.FontWeight.SemiBold,
                [!TextBlock.TextProperty] = CompiledBinding.Create(count, source: _model!),
                [!TextBlock.IsVisibleProperty] = CompiledBinding.Create(hasCount, source: _model!),
            };
            ArcTokens.Bind(number, TextBlock.FontSizeProperty, ArcDesignTokenKind.TypeXS);
            ArcTokens.Bind(number, TextBlock.ForegroundProperty, countColor);
            content.Children.Add(number);
        }
        return new ToggleGroupOption { Value = value, Label = name, Title = name, Content = content };
    }

    private void ScheduleTrailingInset()
    {
        if (_trailingInsetScheduled)
        {
            return;
        }
        _trailingInsetScheduled = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            _trailingInsetScheduled = false;
            ApplyTrailingInset();
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    private void ApplyTrailingInset()
    {
        var tabsWidth = Tabs.ComputeMaxSettledWidth();
        var need = Tabs.Margin.Left + tabsWidth + 6;
        var available = Bounds.Width - TrailingInset;
        var isWrapped = Grid.GetRow(Tabs) == 1;
        var fits = Bounds.Width <= 0 || (isWrapped ? need + 8 <= available : need <= available);
        var row = fits ? 0 : 1;
        if (Grid.GetRow(Tabs) == row)
        {
            return;
        }
        Grid.SetRow(Tabs, row);
        Tabs.Margin = fits ? new Thickness(8, 0, 0, 0) : new Thickness(8, 0, 0, 6);
    }
}

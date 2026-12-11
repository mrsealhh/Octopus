using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.App.Common;
using Octopus.App.Localization;
using TKCode.Arc;
using TKCode.Arc.Icons.Lucide;
using TKCode.Arc.Localization;
using TKCode.Arc.Motion;

namespace Octopus.App.Sidebar;

/// <summary>
/// The rail. Project squares and group folders can be dragged.
/// <list type="bullet">
/// <item>A square on the upper or lower edge of another square goes right before or after it (into that square's
/// group, or out of any); on the middle of a square in no group the two make a new group; on a folder or an open
/// capsule it joins that group; on the rail below everything it leaves its group.</item>
/// <item>A folder on the upper or lower half of another folder goes right before or after it; on the rail below
/// everything it goes last. Folders stay after the squares in no group.</item>
/// </list>
/// </summary>
public partial class ProjectRailView : UserControl
{
    // Application formats, not in-process ones: on macOS Avalonia (12.1.5) leaves in-process formats off the
    // pasteboard, and AppKit aborts the whole app on a drag whose only item has no pasteboard type ("There are 0 items
    // on the pasteboard, but 1 drag images"). The payload is just an id, so exposing it to the pasteboard is harmless.
    private static readonly DataFormat<string> ProjectFormat = DataFormat.CreateStringApplicationFormat("octopus.project-square");
    private static readonly DataFormat<string> GroupFormat = DataFormat.CreateStringApplicationFormat("octopus.project-group");

    /// <summary>How far the pointer moves with the button down before a press becomes a drag.</summary>
    private const double DragThreshold = 6;

    /// <summary>On a square in no group: the share of its height at the top and at the bottom that places instead of grouping.</summary>
    private const double EdgeShare = 0.3;

    private PointerPressedEventArgs? _press;
    private Point _pressPoint;
    private (DataFormat<string> Format, string Id)? _pressed;
    private bool _dragging;
    private Control? _markView;
    private DropMark _mark;
    private DeviceSwitcherViewModel? _boundDevices;
    private ProjectRailViewModel? _boundModel;
    private readonly DispatcherTimer _overflowCloseTimer;
    private bool _overflowContextMenuOpen;
    private MotionValue<double>? _overflowOpenness;
    private double _overflowContentHeight;
    private int _overflowGeneration;
    private readonly TransformGroup _drawerTransform;
    private readonly ScaleTransform _drawerScale;
    private readonly TranslateTransform _drawerTranslate;
    private readonly TranslateTransform _activePillTranslate = new(0, 0);
    private MotionValue<double>? _activePillY;
    private bool _activePillPlaced;
    private bool _isPillGliding;
    private int _pillGeneration;
    private double _activePillTargetY;
    private string? _lastActiveSelectionKey;
    private bool _pillSyncPending;
    private string? _pendingFocusProjectId;
    private string? _pendingFocusGroupId;
    private string _lastAnnouncement = "";

    public ProjectRailView()
    {
        InitializeComponent();
        ActiveProjectPill.RenderTransform = _activePillTranslate;
        _drawerScale = new ScaleTransform(1, 1);
        _drawerTranslate = new TranslateTransform(0, 0);
        _drawerTransform = new TransformGroup { Children = [_drawerScale, _drawerTranslate] };
        OverflowDrawerContent.RenderTransform = _drawerTransform;
        _overflowCloseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        _overflowCloseTimer.Tick += OnOverflowCloseTick;
        OverflowDockHost.PointerEntered += OnOverflowPointerEntered;
        OverflowDockHost.PointerExited += OnOverflowPointerExited;
        OverflowDockHost.AddHandler(PointerPressedEvent, OnOverflowPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        RailEntriesHost.SizeChanged += OnRailHostSizeChanged;
        // Squares and folders are buttons that take the press themselves: listen on the way down.
        AddHandler(PointerPressedEvent, OnPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerMovedEvent, OnMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, (_, _) => _press = null, RoutingStrategies.Tunnel, handledEventsToo: true);
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, (_, _) => Mark(null, DropMark.None));
        AddHandler(DragDrop.DropEvent, OnDrop);
        AddHandler(KeyDownEvent, OnRailKeyDown, RoutingStrategies.Tunnel);
    }

    private ProjectRailViewModel? Model => DataContext as ProjectRailViewModel;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ArcLanguage.Changed -= OnLanguageChanged;
        ArcLanguage.Changed += OnLanguageChanged;
        var open = _boundModel?.IsOverflowOpen == true;
        _overflowOpenness = new MotionValue<double>(this, open ? 1 : 0, MotionVectors.Double);
        _overflowOpenness.Changed += ApplyOverflowFrame;
        RestOverflow(open);
        _activePillY = new MotionValue<double>(this, 0, MotionVectors.Double);
        _activePillY.Changed += y => _activePillTranslate.Y = y;
        _activePillPlaced = false;
        SchedulePillSync(animate: false);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        ArcLanguage.Changed -= OnLanguageChanged;
        _overflowGeneration++;
        _overflowCloseTimer.Stop();
        _overflowOpenness?.Dispose();
        _overflowOpenness = null;
        RestOverflow(_boundModel?.IsOverflowOpen == true);
        _pillGeneration++;
        _isPillGliding = false;
        _activePillY?.Dispose();
        _activePillY = null;
        _activePillPlaced = false;
        ActiveProjectPill.IsVisible = false;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _boundModel?.PropertyChanged -= OnModelPropertyChanged;
        _boundModel?.AccessibilityAnnouncementRequested -= OnAccessibilityAnnouncementRequested;
        _boundModel?.ActiveSelectionChanged -= OnActiveSelectionChanged;
        _boundModel?.Entries.CollectionChanged -= OnEntriesCollectionChanged;
        _boundDevices?.Changed -= OnDevicesChanged;
        _boundDevices = null;
        _boundModel = Model;
        if (_boundModel is not null)
        {
            _boundModel.PropertyChanged += OnModelPropertyChanged;
            _boundModel.AccessibilityAnnouncementRequested += OnAccessibilityAnnouncementRequested;
            _boundModel.ActiveSelectionChanged += OnActiveSelectionChanged;
            _boundModel.Entries.CollectionChanged += OnEntriesCollectionChanged;
            _lastAnnouncement = _boundModel.LiveAnnouncement;
            AttachMarketplaceMenus();
            _overflowOpenness?.Jump(_boundModel.IsOverflowOpen ? 1 : 0);
            RestOverflow(_boundModel.IsOverflowOpen);
            _activePillPlaced = false;
            SchedulePillSync(animate: false);
        }
        _boundDevices = Model?.Devices;
        if (_boundDevices is not null)
        {
            _boundDevices.Changed += OnDevicesChanged;
            AttachDeviceMenu();
        }
    }

    private void OnActiveSelectionChanged(object? sender, EventArgs e) => SchedulePillSync(animate: true);

    private void OnEntriesCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) =>
        SchedulePillSync(animate: false);

    private void OnRailHostSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (!this.IsAttachedToVisualTree()) return;
        SyncActivePill(animate: false);
    }

    private void SchedulePillSync(bool animate)
    {
        if (animate)
        {
            SyncActivePill(animate: true);
            return;
        }
        if (_pillSyncPending) return;
        _pillSyncPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _pillSyncPending = false;
            SyncActivePill(animate: false);
        }, DispatcherPriority.Loaded);
    }

    private void SyncActivePill(bool animate)
    {
        if (!this.IsAttachedToVisualTree() || _activePillY is not { } pillY)
        {
            return;
        }

        var target = FindActivePillTarget();
        if (target is null)
        {
            ActiveProjectPill.IsVisible = false;
            _activePillPlaced = false;
            _lastActiveSelectionKey = null;
            return;
        }

        var (control, key) = target.Value;
        if (control.Bounds.Height <= 0 || control.TranslatePoint(default, RailEntriesHost) is not { } origin)
        {
            return;
        }

        var targetY = origin.Y + (control.Bounds.Height - ActiveProjectPill.Height) / 2.0;
        var keyChanged = !string.Equals(_lastActiveSelectionKey, key, StringComparison.Ordinal);
        _lastActiveSelectionKey = key;
        ActiveProjectPill.IsVisible = true;

        var shouldGlide = (animate || keyChanged)
            && _activePillPlaced
            && Math.Abs(targetY - _activePillTargetY) > 0.5
            && ArcMotion.GetEffectiveLevel(this) == ArcMotionLevel.Full;

        _activePillTargetY = targetY;
        if (shouldGlide)
        {
            GlidePillTo(pillY, targetY);
        }
        else if (!_activePillPlaced || (Math.Abs(pillY.Value - targetY) > 0.5 && !_isPillGliding))
        {
            _pillGeneration++;
            _isPillGliding = false;
            pillY.Jump(targetY);
        }
        _activePillPlaced = true;
    }

    private async void GlidePillTo(MotionValue<double> pillY, double targetY)
    {
        var generation = ++_pillGeneration;
        _isPillGliding = true;
        var arrived = await pillY.AnimateTo(targetY, MotionSpec.Spring(ProjectSwitchMotion.SwitchSpring));
        if (arrived && generation == _pillGeneration)
        {
            _isPillGliding = false;
        }
    }

    private (Control Control, string Key)? FindActivePillTarget()
    {
        foreach (var chipView in RailEntriesHost.GetVisualDescendants().OfType<ProjectChipView>())
        {
            if (chipView.DataContext is ProjectChipViewModel { IsCurrent: true } chip && chipView.IsEffectivelyVisible)
            {
                return (chipView, "chip:" + chip.Id);
            }
        }
        foreach (var groupView in RailEntriesHost.GetVisualDescendants().OfType<ProjectGroupView>())
        {
            if (groupView.DataContext is ProjectGroupViewModel { HasCurrent: true } group && groupView.IsEffectivelyVisible)
            {
                var folder = groupView.FindControl<Grid>("Folder") ?? (Control)groupView;
                if (folder.IsEffectivelyVisible)
                {
                    return (folder, "group:" + group.Id);
                }
            }
        }
        return null;
    }

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e) =>
        UiContext.Run(AttachMarketplaceMenus);

    private void OnModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ProjectRailViewModel.IsPluginMarketplacePinned))
        {
            AttachMarketplaceMenus();
        }
        else if (e.PropertyName == nameof(ProjectRailViewModel.IsOverflowOpen) && _boundModel is not null)
        {
            AnimateOverflow(_boundModel.IsOverflowOpen);
        }
    }

    private void OnAccessibilityAnnouncementRequested(object? sender, string announcement)
    {
        var peer = ControlAutomationPeer.FromElement(LiveAnnouncementText) ?? ControlAutomationPeer.CreatePeerForElement(LiveAnnouncementText);
        var prev = _lastAnnouncement;
        _lastAnnouncement = announcement;
        peer?.RaisePropertyChangedEvent(AutomationElementIdentifiers.NameProperty, prev, announcement);
    }

    private void OnRailKeyDown(object? sender, KeyEventArgs e)
    {
        if (Model is not { } model) return;
        if (e.Key is not (Key.Up or Key.Down)) return;

        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Visual
            ?? e.Source as Visual;
        if (focused is null) return;

        var isReorder = e.KeyModifiers.HasFlag(KeyModifiers.Alt)
            || (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.KeyModifiers.HasFlag(KeyModifiers.Shift));
        var delta = e.Key == Key.Up ? -1 : 1;

        if (isReorder)
        {
            if (focused.FindAncestorOfType<ProjectChipView>(includeSelf: true)?.DataContext is ProjectChipViewModel chip)
            {
                _pendingFocusProjectId = chip.Id;
                _pendingFocusGroupId = null;
                if (model.MoveProjectStep(chip.Id, delta))
                {
                    ScheduleRestoreFocus();
                }
                else
                {
                    _pendingFocusProjectId = null;
                }
                e.Handled = true;
                return;
            }
            if (focused.FindAncestorOfType<ProjectGroupView>(includeSelf: true)?.DataContext is ProjectGroupViewModel group)
            {
                _pendingFocusGroupId = group.Id;
                _pendingFocusProjectId = null;
                if (model.MoveGroupStep(group.Id, delta))
                {
                    ScheduleRestoreFocus();
                }
                else
                {
                    _pendingFocusGroupId = null;
                }
                e.Handled = true;
                return;
            }
        }
        else if (e.KeyModifiers == KeyModifiers.None)
        {
            var buttons = this.GetVisualDescendants()
                .OfType<Avalonia.Controls.Button>()
                .Where(b => b.Focusable && b.IsEnabled && b.IsEffectivelyVisible)
                .ToList();
            var currentButton = focused as Avalonia.Controls.Button ?? focused.FindAncestorOfType<Avalonia.Controls.Button>();
            var index = currentButton is null ? -1 : buttons.IndexOf(currentButton);
            if (index >= 0)
            {
                var nextIndex = index + delta;
                if (nextIndex >= 0 && nextIndex < buttons.Count)
                {
                    buttons[nextIndex].Focus();
                    e.Handled = true;
                }
            }
        }
    }

    private void ScheduleRestoreFocus()
    {
        Dispatcher.UIThread.Post(RestorePendingFocus, DispatcherPriority.Loaded);
    }

    private void RestorePendingFocus()
    {
        if (_pendingFocusProjectId is { } projectId)
        {
            _pendingFocusProjectId = null;
            var view = this.GetVisualDescendants()
                .OfType<ProjectChipView>()
                .FirstOrDefault(v => v.DataContext is ProjectChipViewModel vm && vm.Id == projectId && v.IsEffectivelyVisible);
            view?.FocusChip();
        }
        else if (_pendingFocusGroupId is { } groupId)
        {
            _pendingFocusGroupId = null;
            var view = this.GetVisualDescendants()
                .OfType<ProjectGroupView>()
                .FirstOrDefault(v => v.DataContext is ProjectGroupViewModel vm && vm.Id == groupId && v.IsEffectivelyVisible);
            view?.FocusGroup();
        }
    }

    /// <summary>
    /// Springs the bottom-left overflow drawer upward (height + fade + subtle rise/scale) while keeping
    /// velocity continuous on mid-flight hover exits and respecting Arc's reduced-motion setting.
    /// </summary>
    private async void AnimateOverflow(bool open)
    {
        if (_overflowOpenness is not { } openness)
        {
            RestOverflow(open);
            return;
        }
        OverflowDrawerClip.IsVisible = true;
        OverflowDrawerClip.Height = double.NaN;
        OverflowDrawerClip.InvalidateMeasure();
        OverflowDrawerClip.Measure(new Size(44, double.PositiveInfinity));
        var measured = OverflowDrawerClip.DesiredSize.Height;
        if (measured > 0)
        {
            _overflowContentHeight = measured;
        }
        if (_overflowContentHeight <= 0)
        {
            RestOverflow(open);
            return;
        }
        ApplyOverflowFrame(openness.Value);
        var generation = ++_overflowGeneration;
        var spec = open ? MotionSpec.Spring(ArcSpring.Settle) : MotionSpec.Spring(ArcSpring.Smooth);
        var arrived = await openness.AnimateTo(open ? 1 : 0, spec);
        if (arrived && generation == _overflowGeneration)
        {
            RestOverflow(open);
        }
    }

    private void ApplyOverflowFrame(double value)
    {
        var t = Math.Clamp(value, 0, 1);
        OverflowDrawerClip.Height = Math.Max(0, _overflowContentHeight * value);
        // Slightly delayed fade-in so items emerge cleanly instead of looking squashed at tiny heights.
        OverflowDrawerContent.Opacity = Math.Clamp((t - 0.12) / 0.88, 0, 1);
        var scale = 0.90 + 0.10 * t;
        _drawerScale.ScaleX = scale;
        _drawerScale.ScaleY = scale;
        _drawerTranslate.Y = (1 - t) * 10;
        OverflowHandleButton.Opacity = 1.0 - 0.35 * t;
    }

    private void RestOverflow(bool open)
    {
        OverflowDrawerClip.IsVisible = open;
        OverflowDrawerClip.Height = open ? double.NaN : 0;
        OverflowDrawerContent.Opacity = open ? 1 : 0;
        _drawerScale.ScaleX = 1;
        _drawerScale.ScaleY = 1;
        _drawerTranslate.Y = 0;
        OverflowHandleButton.Opacity = open ? 0.65 : 1;
    }

    private void AttachMarketplaceMenus()
    {
        if (_boundModel is not { } model)
        {
            return;
        }
        var pinLabel = AppLangResources.Get(
            model.IsPluginMarketplacePinned ? AppLangResourceKind.UnpinPluginMarketplace : AppLangResourceKind.PinPluginMarketplace);
        var pinGlyph = Lucide.Geometry(model.IsPluginMarketplacePinned ? LucideIconKind.PinOff : LucideIconKind.Pin);
        MenuFactory.Entry[] entries =
        [
            new(pinLabel, model.TogglePluginMarketplacePinCommand, Glyph: pinGlyph),
        ];
        MenuFactory.Attach(OverflowMarketplaceButton, entries);
        MenuFactory.Attach(PinnedMarketplaceButton, entries);
    }

    private void OnOverflowPointerEntered(object? sender, PointerEventArgs e)
    {
        _overflowCloseTimer.Stop();
        if (Model is { ShowOverflowDock: true } model)
        {
            model.IsOverflowOpen = true;
        }
    }

    private void OnOverflowPointerExited(object? sender, PointerEventArgs e)
    {
        if (_overflowContextMenuOpen)
        {
            return;
        }
        _overflowCloseTimer.Stop();
        _overflowCloseTimer.Start();
    }

    private void OnOverflowPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsRightButtonPressed || e.Source is not Visual source)
        {
            return;
        }
        var menu = source.FindAncestorOfType<Avalonia.Controls.Button>(includeSelf: true)?.ContextMenu;
        if (menu is null)
        {
            return;
        }
        _overflowContextMenuOpen = true;
        _overflowCloseTimer.Stop();
        void OnClosed(object? s, RoutedEventArgs args)
        {
            menu.Closed -= OnClosed;
            _overflowContextMenuOpen = false;
            if (!OverflowDockHost.IsPointerOver)
            {
                _overflowCloseTimer.Stop();
                _overflowCloseTimer.Start();
            }
        }
        menu.Closed += OnClosed;
    }

    private void OnOverflowCloseTick(object? sender, EventArgs e)
    {
        _overflowCloseTimer.Stop();
        if (!_overflowContextMenuOpen && !OverflowDockHost.IsPointerOver && Model is { } model)
        {
            model.IsOverflowOpen = false;
        }
    }

    private void OnDevicesChanged(object? sender, EventArgs e) => AttachDeviceMenu();

    private void AttachDeviceMenu()
    {
        if (_boundDevices is not { } devices)
        {
            return;
        }
        var entries = new List<MenuFactory.Entry>
        {
            new(AppLangResources.Get(AppLangResourceKind.DeviceChangeIcon), devices.ChangeCurrentIconCommand, Glyph: ArcIcons.Image),
        };
        if (devices.CurrentDevice is { CanReconnect: true })
        {
            entries.Add(new(AppLangResources.Get(AppLangResourceKind.DeviceReconnect), devices.ReconnectCurrentCommand, Glyph: ArcIcons.RefreshCw));
        }
        entries.Add(new(AppLangResources.Get(AppLangResourceKind.DeviceManageRemoteHosts), devices.OpenRemoteHostsSettingsCommand, SeparatorBefore: true, Glyph: ArcIcons.Monitor));
        entries.Add(new(AppLangResources.Get(AppLangResourceKind.DeviceManageSshHosts), devices.OpenSshSettingsCommand, Glyph: ArcIcons.Server));
        MenuFactory.Attach(DeviceBadgeButton, entries);
    }

    private void OnDeviceBadgeClick(object? sender, RoutedEventArgs e) =>
        DeviceSwitcherRequest.Raise(DeviceBadgeButton);

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        _press = null;
        if (_dragging || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || e.Source is not Visual source)
        {
            return;
        }
        if (source.FindAncestorOfType<ProjectChipView>(includeSelf: true)?.DataContext is ProjectChipViewModel chip)
        {
            _pressed = (ProjectFormat, chip.Id);
        }
        else if (source.FindAncestorOfType<ProjectGroupView>(includeSelf: true)?.DataContext is ProjectGroupViewModel group
            && !group.IsRemoteHost)
        {
            _pressed = (GroupFormat, group.Id);
        }
        else
        {
            return;
        }
        _press = e;
        _pressPoint = e.GetPosition(this);
    }

    private async void OnMoved(object? sender, PointerEventArgs e)
    {
        if (_press is not { } press || _pressed is not { } pressed || _dragging)
        {
            return;
        }
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _press = null;
            return;
        }
        var delta = e.GetPosition(this) - _pressPoint;
        if (Math.Abs(delta.X) < DragThreshold && Math.Abs(delta.Y) < DragThreshold)
        {
            return;
        }
        _press = null;
        _dragging = true;
        try
        {
            var data = new DataTransfer();
            data.Add(DataTransferItem.Create(pressed.Format, pressed.Id));
            await DragDrop.DoDragDropAsync(press, data, DragDropEffects.Move);
        }
        finally
        {
            _dragging = false;
            Mark(null, DropMark.None);
        }
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        var plan = PlanOf(e);
        e.DragEffects = plan is null ? DragDropEffects.None : DragDropEffects.Move;
        Mark(plan?.View, plan?.Mark ?? DropMark.None);
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        Mark(null, DropMark.None);
        if (PlanOf(e) is not { } plan || Model is not { } model)
        {
            e.DragEffects = DragDropEffects.None;
            return;
        }
        e.DragEffects = DragDropEffects.Move;
        await plan.Apply(model);
    }

    private DropPlan? PlanOf(DragEventArgs e)
    {
        var source = e.Source as Visual;
        if (e.DataTransfer.TryGetValue(ProjectFormat) is { } projectId)
        {
            return PlanForSquare(e, source, projectId);
        }
        return e.DataTransfer.TryGetValue(GroupFormat) is { } groupId ? PlanForFolder(e, source, groupId) : null;
    }

    /// <summary>Where a dragged square would go; null over itself.</summary>
    private DropPlan? PlanForSquare(DragEventArgs e, Visual? source, string projectId)
    {
        var dragged = Model?.Chips.FirstOrDefault(c => c.Id == projectId);
        var isRemoteHost = dragged?.IsRemoteHost == true;
        for (var visual = source; visual is not null && !ReferenceEquals(visual, this); visual = visual.GetVisualParent())
        {
            if (ReferenceEquals(visual, OverflowDockHost))
            {
                return new(OverflowDockHost, DropMark.Into, m => Done(() => m.DropOnOverflowDock(projectId)));
            }
            switch (visual)
            {
                case ProjectChipView { DataContext: ProjectChipViewModel chip } view:
                {
                    if (chip.IsHidden)
                    {
                        return new(OverflowDockHost, DropMark.Into, m => Done(() => m.DropOnOverflowDock(projectId)));
                    }
                    if (chip.Id == projectId || chip.IsRemoteHost != isRemoteHost)
                    {
                        return null;
                    }
                    // Mirrored remote projects follow host order: only grouping (DropMark.Into) is supported on the client.
                    if (isRemoteHost)
                    {
                        return new(view, DropMark.Into, m => m.DropOnProjectAsync(projectId, chip.Id));
                    }
                    // In a group the halves place it; in no group the middle makes a group of the two.
                    var edge = chip.GroupId is null ? EdgeShare : 0.5;
                    var y = e.GetPosition(view).Y / Math.Max(1, view.Bounds.Height);
                    if (y < edge)
                    {
                        return new(view, DropMark.Before, m => Done(() => m.DropProjectNextTo(projectId, chip.Id, after: false)));
                    }
                    if (y > 1 - edge)
                    {
                        return new(view, DropMark.After, m => Done(() => m.DropProjectNextTo(projectId, chip.Id, after: true)));
                    }
                    return new(view, DropMark.Into, m => m.DropOnProjectAsync(projectId, chip.Id));
                }
                case ProjectGroupView { DataContext: ProjectGroupViewModel group } view:
                    if (group.IsRemoteHost != isRemoteHost)
                    {
                        return null;
                    }
                    return new(view, DropMark.Into, m => Done(() => m.DropOnGroup(projectId, group.Id)));
            }
        }
        if (isRemoteHost && dragged is { GroupId: null, IsHidden: false })
        {
            return null;
        }
        return new(null, DropMark.None, m => Done(() => m.DropOnRail(projectId)));
    }

    /// <summary>Where a dragged folder would go: among the folders only; null over itself or over a square in no group.</summary>
    private DropPlan? PlanForFolder(DragEventArgs e, Visual? source, string groupId)
    {
        if (Model?.Entries.OfType<ProjectGroupViewModel>().FirstOrDefault(g => g.Id == groupId)?.IsRemoteHost == true)
        {
            return null;
        }
        if (source?.FindAncestorOfType<ProjectGroupView>(includeSelf: true) is { DataContext: ProjectGroupViewModel target } view)
        {
            if (target.Id == groupId || target.IsRemoteHost)
            {
                return null;
            }
            var after = e.GetPosition(view).Y > view.Bounds.Height / 2;
            return new(view, after ? DropMark.After : DropMark.Before, m => Done(() => m.DropGroupNextTo(groupId, target.Id, after)));
        }
        if (source?.FindAncestorOfType<ProjectChipView>(includeSelf: true) is not null)
        {
            return null;
        }
        return new(null, DropMark.None, m => Done(() => m.DropGroupLast(groupId)));
    }

    private static Task Done(Action action)
    {
        action();
        return Task.CompletedTask;
    }

    private void Mark(Control? view, DropMark mark)
    {
        if (ReferenceEquals(view, _markView) && mark == _mark)
        {
            return;
        }
        SetMark(_markView, DropMark.None);
        _markView = view;
        _mark = mark;
        SetMark(_markView, mark);
    }

    private void SetMark(Control? view, DropMark mark)
    {
        switch (view)
        {
            case ProjectChipView chip:
                chip.ShowDropMark(mark);
                break;
            case ProjectGroupView group:
                group.ShowDropMark(mark);
                break;
            case Border border when ReferenceEquals(border, OverflowDockHost):
                OverflowDropMark.IsVisible = mark == DropMark.Into;
                break;
        }
    }

    /// <summary>A drop: the view to mark (null: the rail itself), the mark, and what dropping does.</summary>
    private sealed record DropPlan(Control? View, DropMark Mark, Func<ProjectRailViewModel, Task> Apply);
}

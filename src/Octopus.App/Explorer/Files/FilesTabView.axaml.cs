using Avalonia;
using Avalonia.Controls;
using Octopus.App.Localization;
using TKCode.Arc;

namespace Octopus.App.Explorer.Files;

/// <summary>The files tab: project name and folder actions, the search box, and the tree or the search results.</summary>
public partial class FilesTabView : UserControl
{
    private FileTreeViewModel? _files;
    private bool _subscribed;

    public FilesTabView()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_files is null && DataContext is ExplorerPanelViewModel panel)
        {
            _files = panel.Files;
        }
        SubscribeUploadNotification();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        UnsubscribeUploadNotification();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        UnsubscribeUploadNotification();
        _files = null;
        if (DataContext is not ExplorerPanelViewModel panel) return;
        _files = panel.Files;
        SubscribeUploadNotification();

        var more = new MenuSurface();
        more.Items.Add(new MenuEntry
        {
            Header = AppLangResources.Get(AppLangResourceKind.ExplorerUploadFilesMenu),
            Icon = ArcIcons.Upload,
            Command = panel.Files.UploadFilesToRootCommand,
        });
        more.Items.Add(new MenuEntry
        {
            Header = AppLangResources.Get(AppLangResourceKind.ExplorerUploadFoldersMenu),
            Icon = ArcIcons.FolderOpen,
            Command = panel.Files.UploadFoldersToRootCommand,
        });
        more.Items.Add(new MenuEntry
        {
            Header = AppLangResources.Get(AppLangResourceKind.ExplorerShowHidden),
            ToggleType = MenuEntryToggleType.CheckBox,
            IsChecked = panel.Files.ShowHidden,
            StaysOpenOnClick = false,
            Command = panel.Files.ToggleHiddenCommand,
            HasSeparatorBefore = true,
        });
        more.Items.Add(new MenuEntry
        {
            Header = AppLangResources.Get(AppLangResourceKind.ExplorerRevealProject),
            Icon = ArcIcons.FolderOpen,
            Command = panel.Files.RevealProjectCommand,
            HasSeparatorBefore = true,
        });
        DropdownMenu.SetMenu(MoreButton, more);
    }

    private void SubscribeUploadNotification()
    {
        if (_files is null || _subscribed) return;
        _files.UploadNotification += OnUploadNotification;
        _subscribed = true;
    }

    private void UnsubscribeUploadNotification()
    {
        if (_files is null || !_subscribed) return;
        _files.UploadNotification -= OnUploadNotification;
        _subscribed = false;
    }

    private void OnUploadNotification(object? sender, (string Message, bool IsError, bool IsWarning) notification)
    {
        if (TopLevel.GetTopLevel(this) is not Window window) return;
        var kind = notification.IsError ? ToastKind.Error : notification.IsWarning ? ToastKind.Warning : ToastKind.Success;
        Toast.Show(window, notification.Message, kind, null, null!, TimeSpan.FromSeconds(notification.IsError ? 6 : 4), "explorer-upload");
    }
}

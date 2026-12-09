using Avalonia.Controls;
using Octopus.App.AgentGui;
using Octopus.App.Composition;
using Octopus.App.Preview;
using Octopus.App.Services;

namespace Octopus.App.Explorer.Subagent;

public partial class SubagentPanelView : UserControl
{
    private SubagentPanelViewModel? _model;

    public SubagentPanelView()
    {
        InitializeComponent();
        SubagentTimeline.LinkTargetOpenRequested += OnLinkTargetOpenRequested;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _model?.ScrollToBottomRequested -= OnScrollToBottom;
        _model = DataContext as SubagentPanelViewModel;
        _model?.ScrollToBottomRequested += OnScrollToBottom;
    }

    private void OnScrollToBottom(object? sender, bool force) => SubagentTimeline.QueueScrollToBottom(force);

    private void OnLinkTargetOpenRequested(object? sender, ResolvedFileTarget target)
    {
        if (target.Line is null
            && PreviewUrlPolicy.IsHtmlFilePath(target.Path)
            && File.Exists(target.Path)
            && AppHost.Services.GetService(typeof(IItemOpener)) is IItemOpener opener
            && opener.OpenWebPreview(target.Path) is not null)
        {
            return;
        }
        _model?.RequestOpenFile(target.Path);
    }
}

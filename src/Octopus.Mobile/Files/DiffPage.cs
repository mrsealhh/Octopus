using AwA.Arc;
using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using MobileButton = AwA.Arc.Mobile.Button;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;

namespace Octopus.Mobile.Files;

/// <summary>
/// Colored line-by-line unified diff viewer for a single changed file in a remote project,
/// with added/removed/hunk highlighting and a line-wrap toggle.
/// </summary>
public sealed class DiffPage : Component
{
    private bool _wrapLines;

    public required RemoteProject Project { get; set; }
    public required RemoteChange Change { get; set; }
    public IRemoteWorkspace? Workspace { get; set; }
    public INavigator? Navigator { get; set; }
    public MobileSafeAreaState? SafeArea { get; set; }

    public bool WrapLines
    {
        get => _wrapLines;
        set
        {
            if (_wrapLines == value) return;
            _wrapLines = value;
            if (IsMounted) Invalidate();
        }
    }

    protected override void OnMount()
    {
        SafeArea?.SafeAreaChanged += OnSafeAreaChanged;
    }

    protected override void OnUnmount()
    {
        SafeArea?.SafeAreaChanged -= OnSafeAreaChanged;
    }

    private void OnSafeAreaChanged(AwAUI.Platform.Thickness _) { if (IsMounted) Invalidate(); }

    public static string ClassifyDiffLine(string line)
    {
        if (line.StartsWith("@@", StringComparison.Ordinal))
        {
            return "mob-diff-line mob-diff-hunk";
        }
        if (line.StartsWith('+') && !line.StartsWith("+++", StringComparison.Ordinal))
        {
            return "mob-diff-line mob-diff-added";
        }
        if (line.StartsWith('-') && !line.StartsWith("---", StringComparison.Ordinal))
        {
            return "mob-diff-line mob-diff-removed";
        }
        if (line.StartsWith('\\'))
        {
            return "mob-diff-line mob-diff-note";
        }

        return "mob-diff-line mob-diff-context";
    }

    protected override Node Build()
    {
        var fileName = Path.GetFileName(Change.Path);
        if (string.IsNullOrEmpty(fileName))
        {
            fileName = Change.Path;
        }

        var rawDiff = Change.DiffPreview ?? string.Empty;
        var wrapStyle = _wrapLines
            ? "white-space: pre-wrap; word-break: break-all;"
            : "white-space: pre;";

        var bodyChildren = new List<Node>
        {
            new Div
            {
                Class = "mob-card",
                Children =
                [
                    new Div
                    {
                        Class = "mob-row",
                        Children =
                        [
                            new Text(Change.Path) { Class = "mob-card-title mob-col" },
                            new Span { Class = "mob-pill mob-pill-accent", Children = [new Text(Change.Status)] },
                            new Span { Class = "mob-pill mob-pill-success", Children = [new Text($"+{Change.AddedLines}")] },
                            new Span { Class = "mob-pill mob-pill-danger", Children = [new Text($"-{Change.RemovedLines}")] },
                        ],
                    },
                    new Div
                    {
                        Class = "mob-row",
                        Children =
                        [
                            new MobileButton
                            {
                                Label = MobileLangResources.Get(MobileLangResourceKind.WrapLines),
                                Variant = _wrapLines ? MobileButtonVariant.Filled : MobileButtonVariant.Tinted,
                                Class = "mob-chip",
                                OnClick = _ =>
                                {
                                    _wrapLines = !_wrapLines;
                                    if (IsMounted) Invalidate();
                                },
                            },
                            new MobileButton
                            {
                                Label = fileName,
                                Icon = ArcIcons.FileCode,
                                Variant = MobileButtonVariant.Plain,
                                Class = "mob-chip",
                                OnClick = _ => Navigator?.ShowFile(Project, Change.Path),
                            },
                        ],
                    },
                ],
            },
        };

        if (string.IsNullOrWhiteSpace(rawDiff))
        {
            bodyChildren.Add(new Div
            {
                Class = "mob-card",
                Children = [new Text(MobileLangResources.Get(MobileLangResourceKind.DiffEmpty)) { Class = "mob-card-muted" }],
            });
        }
        else
        {
            var lines = rawDiff.Split('\n');
            var lineNodes = new List<Node>(lines.Length);
            foreach (var rawLine in lines)
            {
                var line = rawLine.TrimEnd('\r');
                var cls = ClassifyDiffLine(line);
                lineNodes.Add(new Div
                {
                    Class = cls,
                    Style = wrapStyle,
                    Children = [new Text(line.Length == 0 ? " " : line)],
                });
            }

            var diffBox = new Div
            {
                Class = "mob-diff-container",
                Style = _wrapLines ? null : "overflow-x: auto;",
                Children = [.. lineNodes],
            };
            diffBox.Attributes["data-testid"] = "diff-lines-container";
            bodyChildren.Add(diffBox);
        }

        return new Page
        {
            Title = fileName,
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            Scrollable = true,
            Header = new Navbar
            {
                Title = fileName,
                Subtitle = Project.Name,
                ShowBackButton = true,
                BackLabel = MobileLangResources.Get(MobileLangResourceKind.Back),
                OnBack = () => Navigator?.Back(),
            },
            Children = [new Div { Class = "mob-body", Children = [.. bodyChildren] }],
        };
    }
}

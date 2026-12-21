using AwA.Arc;
using AwA.Arc.Mobile;
using AwAUI.Media;
using AwAUI.UI;
using Octopus.App.Files.Images;
using Octopus.Mobile.Common;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using MobileButton = AwA.Arc.Mobile.Button;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;
using MobileTextArea = AwA.Arc.Mobile.TextArea;

namespace Octopus.Mobile.Files;

/// <summary>
/// Multi-format remote file viewer:
/// - Code / Text with async loading and edit &amp; save support.
/// - Markdown via <see cref="AwA.Arc.Markdown"/> + <see cref="StreamMark.Mermaid.MermaidPlugin"/>.
/// - Image preview decoded via <see cref="ImageSource"/> + <see cref="ImageProbe"/> header metadata.
/// - Video playback via cross-platform <see cref="AwAUI.Media.Video"/> (<see cref="MediaController"/>).
/// </summary>
public sealed class FileViewerPage : Component
{
    private RemoteFileContent? _content;
    private bool _loading = true;
    private bool _saving;
    private string? _error;
    private bool _isEditing;
    private string _editDraft = string.Empty;
    private CancellationTokenSource? _loadCts;
    private byte[]? _cachedImageBytes;
    private Uri? _cachedImageUri;
    private ImageSource? _cachedImageSource;

    public required RemoteProject Project { get; set; }
    public required string FilePath { get; set; }
    public bool InitialEditMode { get; set; }
    public IRemoteWorkspace? Workspace { get; set; }
    public INavigator? Navigator { get; set; }
    public MobileSafeAreaState? SafeArea { get; set; }
    public MediaBackend? MediaBackendOverride { get; set; }

    public RemoteFileContent? LoadedContent => _content;

    protected override void OnMount()
    {
        SafeArea?.SafeAreaChanged += OnSafeAreaChanged;
        _ = LoadFileAsync();
    }

    protected override void OnUnmount()
    {
        SafeArea?.SafeAreaChanged -= OnSafeAreaChanged;
        CancelLoad();
    }

    private void OnSafeAreaChanged(AwAUI.Platform.Thickness _) { if (IsMounted) Invalidate(); }

    private void CancelLoad()
    {
        var cts = Interlocked.Exchange(ref _loadCts, null);
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            cts.Dispose();
        }
    }

    private async Task LoadFileAsync()
    {
        CancelLoad();
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        var ct = cts.Token;

        _loading = true;
        _error = null;
        if (IsMounted) Invalidate();

        try
        {
            var workspace = Workspace ?? MobileHost.Workspace;
            var content = await workspace.ReadFileAsync(Project, FilePath, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return;

            MobileUiDispatcher.Post(() =>
            {
                if (!IsMounted || ct.IsCancellationRequested) return;
                _content = content;
                _editDraft = content.Text ?? string.Empty;
                _isEditing = InitialEditMode && content.Kind is RemoteFileKind.Text or RemoteFileKind.Markdown;
                _loading = false;
                _error = null;
                Invalidate();
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            MobileUiDispatcher.Post(() =>
            {
                if (!IsMounted || ct.IsCancellationRequested) return;
                _loading = false;
                _error = ex.Message;
                Invalidate();
            });
        }
    }

    private async Task SaveAsync(IRemoteWorkspace workspace, RemoteFileContent content)
    {
        if (_saving) return;
        _saving = true;
        _error = null;
        if (IsMounted) Invalidate();

        try
        {
            var draft = _editDraft;
            await workspace.SaveFileAsync(Project, content.Path, draft).ConfigureAwait(false);
            MobileUiDispatcher.Post(() =>
            {
                if (!IsMounted) return;
                _content = content with { Text = draft };
                _isEditing = false;
                _saving = false;
                Invalidate();
            });
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            MobileUiDispatcher.Post(() =>
            {
                if (!IsMounted) return;
                _saving = false;
                _error = ex.Message;
                Invalidate();
            });
        }
    }

    protected override Node Build()
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        var title = _content?.Name ?? Path.GetFileName(FilePath);
        if (string.IsNullOrEmpty(title))
        {
            title = FilePath;
        }

        var canEdit = _content is { Kind: RemoteFileKind.Text or RemoteFileKind.Markdown };

        Node body;
        if (_loading && _content is null)
        {
            body = new Div
            {
                Class = "mob-card",
                Children = [new Text(MobileLangResources.Get(MobileLangResourceKind.WorkspaceTaskLoading)) { Class = "mob-card-muted" }],
            };
        }
        else if (_error is not null && _content is null)
        {
            body = new Div
            {
                Class = "mob-card",
                Children =
                [
                    new Text(_error) { Class = "mob-card-muted" },
                    new MobileButton
                    {
                        Label = MobileLangResources.Get(MobileLangResourceKind.SessionLoadingRetry),
                        Icon = ArcIcons.RefreshCw,
                        Variant = MobileButtonVariant.Tinted,
                        FullWidth = true,
                        Class = "mob-btn-stretch",
                        OnClick = ev => _ = LoadFileAsync(),
                    },
                ],
            };
        }
        else
        {
            var content = _content!;
            body = content.Kind switch
            {
                RemoteFileKind.Markdown when !_isEditing => new Div
                {
                    Class = "mob-card",
                    Children = [MobileMarkdownRenderer.Build(content.Text ?? string.Empty)],
                },
                RemoteFileKind.Image => BuildImagePreview(content),
                RemoteFileKind.Video => BuildVideoPreview(content),
                _ when _isEditing => BuildEditor(workspace, content),
                _ => new Div
                {
                    Class = "mob-code-view",
                    Children = [new Text(content.Text ?? "(binary file)")],
                },
            };
        }

        return new Page
        {
            Title = title,
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            Scrollable = true,
            Header = new Navbar
            {
                Title = title,
                Subtitle = _content?.Path ?? FilePath,
                ShowBackButton = true,
                BackLabel = MobileLangResources.Get(MobileLangResourceKind.Back),
                OnBack = () => Navigator?.Back(),
                Trailing = canEdit
                    ? new IconButton
                    {
                        Icon = _isEditing ? ArcIcons.Eye : ArcIcons.Pencil,
                        Variant = IconButtonVariant.Plain,
                        AriaLabel = _isEditing ? "Preview" : "Edit",
                        OnClick = ev =>
                        {
                            _isEditing = !_isEditing;
                            if (IsMounted) Invalidate();
                        },
                    }
                    : null,
            },
            Children = [new Div { Class = "mob-body", Children = [body] }],
        };
    }

    private Node BuildEditor(IRemoteWorkspace workspace, RemoteFileContent content)
    {
        var items = new List<Node>
        {
            new MobileTextArea
            {
                Value = _editDraft,
                ValueChanged = v =>
                {
                    _editDraft = v;
                    if (IsMounted) Invalidate();
                },
                Rows = 12,
            },
            new MobileButton
            {
                Label = MobileLangResources.Get(MobileLangResourceKind.Save),
                Variant = MobileButtonVariant.Filled,
                FullWidth = true,
                Class = "mob-btn-stretch",
                Disabled = _saving,
                OnClick = ev => _ = SaveAsync(workspace, content),
            },
        };

        if (!string.IsNullOrWhiteSpace(_error))
        {
            items.Add(new Text(_error) { Class = "mob-pill mob-pill-danger" });
        }

        return new Div
        {
            Class = "mob-card",
            Children = [.. items],
        };
    }

    private Node BuildImagePreview(RemoteFileContent content)
    {
        var meta = "Image";
        if (content.Bytes is { Length: > 0 } bytes && ImageProbe.TryRead(bytes) is { } info)
        {
            meta = $"{ImageProbe.FormatName(info.Format)} · {info.Width} × {info.Height} px · {bytes.Length} B";
        }
        else if (content.Bytes is { Length: > 0 } raw)
        {
            meta = $"{content.MimeType ?? "image"} · {raw.Length} B";
        }

        var imageSource = ResolveImageSource(content);
        var children = new List<Node>
        {
            new Text(content.Name) { Class = "mob-card-title" },
        };

        if (imageSource is not null)
        {
            var img = new Image
            {
                Source = imageSource,
                Alt = content.Name,
                Class = "mob-image-preview",
            };
            img.Attributes["data-testid"] = "file-image-render";
            children.Add(img);
        }

        children.Add(new Text(meta) { Class = "mob-card-muted" });

        var card = new Div
        {
            Class = "mob-card",
            Style = "align-items: center;",
            Children = [.. children],
        };
        card.Attributes["data-testid"] = "file-image-preview";
        return card;
    }

    private ImageSource? ResolveImageSource(RemoteFileContent content)
    {
        if (content.Bytes is { Length: > 0 } bytes)
        {
            if (_cachedImageSource is not null && ReferenceEquals(_cachedImageBytes, bytes))
            {
                return _cachedImageSource;
            }

            try
            {
                _cachedImageSource = ImageSource.FromBytes(bytes, content.Path);
                _cachedImageBytes = bytes;
                _cachedImageUri = null;
                return _cachedImageSource;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return null;
            }
        }

        if (content.MediaUri is { } uri)
        {
            if (_cachedImageSource is not null && Equals(_cachedImageUri, uri))
            {
                return _cachedImageSource;
            }

            try
            {
                _cachedImageSource = ImageSource.FromUri(uri.AbsoluteUri);
                _cachedImageUri = uri;
                _cachedImageBytes = null;
                return _cachedImageSource;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return null;
            }
        }

        return null;
    }

    private Node BuildVideoPreview(RemoteFileContent content)
    {
        var source = content.MediaUri is not null
            ? MediaSource.FromUri(content.MediaUri)
            : MediaSource.FromFile(content.Path);

        var video = new Video
        {
            Source = source,
            Backend = MediaBackendOverride,
            ShowControls = true,
            AutoPlay = false,
            Stretch = VideoStretch.Uniform,
            Height = 220,
            AriaLabel = content.Name,
        };

        var card = new Div
        {
            Class = "mob-card",
            Children =
            [
                new Text(content.Name) { Class = "mob-card-title" },
                video,
                new Text(content.MimeType ?? "video/mp4") { Class = "mob-card-muted" },
            ],
        };
        card.Attributes["data-testid"] = "file-video-preview";
        return card;
    }
}

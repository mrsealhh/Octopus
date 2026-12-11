using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.App.Common;
using Octopus.App.Localization;
using TKCode.Arc;
using TKCode.Arc.Icons.Lucide;

namespace Octopus.App.AgentGui;

/// <summary>
/// Compact copy button for standalone conversation boxes (code blocks, blockquotes, tables, and tool outputs) (#218).
/// Matches <see cref="RichCopyButton"/> visually while supporting asynchronous full-content retrieval (such as
/// <see cref="ToolOutputSpillStore"/>-backed tool outputs), dual-format (TSV + rich HTML / text + HTML) or
/// plain-text clipboard writes, and brief <c>✓ / Copied</c> (or partial-output warning) confirmation feedback.
/// </summary>
public sealed class BlockCopyButton : TKCode.Arc.Button
{
    private static readonly TimeSpan CopiedResetDelay = TimeSpan.FromMilliseconds(1600);
    private static readonly TimeSpan PartialResetDelay = TimeSpan.FromMilliseconds(2600);

    public static readonly StyledProperty<ToolCallItemViewModel?> ToolCallProperty =
        AvaloniaProperty.Register<BlockCopyButton, ToolCallItemViewModel?>(nameof(ToolCall));

    public static readonly StyledProperty<LucideIconKind> IconKindProperty =
        AvaloniaProperty.Register<BlockCopyButton, LucideIconKind>(nameof(IconKind), LucideIconKind.Copy);

    public static readonly StyledProperty<double> IconSizeProperty =
        AvaloniaProperty.Register<BlockCopyButton, double>(nameof(IconSize), 11.5);

    public static readonly StyledProperty<string?> IdleLabelProperty =
        AvaloniaProperty.Register<BlockCopyButton, string?>(nameof(IdleLabel));

    private readonly LucideIcon _icon;
    private readonly TextBlock _label;
    private DispatcherTimer? _resetTimer;
    private bool _showingFeedback;
    private bool _lastCopiedWasPartial;
    private int _copyGeneration;

    protected override Type StyleKeyOverride => typeof(TKCode.Arc.Button);

    static BlockCopyButton()
    {
        IconKindProperty.Changed.AddClassHandler<BlockCopyButton>((b, _) => b.RefreshVisualState());
        IconSizeProperty.Changed.AddClassHandler<BlockCopyButton>((b, e) => b._icon.Size = e.GetNewValue<double>());
        IdleLabelProperty.Changed.AddClassHandler<BlockCopyButton>((b, _) => b.RefreshVisualState());
        ToolCallProperty.Changed.AddClassHandler<BlockCopyButton>((b, _) => b.ResetFeedback());
    }

    public BlockCopyButton()
    {
        Classes.Add("blockCopy");
        Variant = ButtonVariant.Ghost;
        Size = ControlSize.Small;
        Focusable = false;

        _icon = new LucideIcon
        {
            Kind = IconKind,
            Size = IconSize,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _label = new TextBlock
        {
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = false,
        };

        Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _icon, _label },
        };
    }

    /// <summary>Optional tool call whose full output (including spilled files) is copied on click.</summary>
    public ToolCallItemViewModel? ToolCall
    {
        get => GetValue(ToolCallProperty);
        set => SetValue(ToolCallProperty, value);
    }

    /// <summary>Idle icon shown before the checkmark confirmation.</summary>
    public LucideIconKind IconKind
    {
        get => GetValue(IconKindProperty);
        set => SetValue(IconKindProperty, value);
    }

    /// <summary>Icon pixel size.</summary>
    public double IconSize
    {
        get => GetValue(IconSizeProperty);
        set => SetValue(IconSizeProperty, value);
    }

    /// <summary>Optional compact text shown in idle state (e.g. a language badge or label).</summary>
    public string? IdleLabel
    {
        get => GetValue(IdleLabelProperty);
        set => SetValue(IdleLabelProperty, value);
    }

    /// <summary>Optional async provider returning the <see cref="StandaloneBlockCopyResult"/> to copy when clicked.</summary>
    public Func<Task<StandaloneBlockCopyResult?>>? CopyProvider { get; set; }

    /// <summary>True while the brief post-copy confirmation state is displayed.</summary>
    public bool IsShowingCopiedFeedback => _showingFeedback;

    /// <summary>True when the most recent copy feedback indicated partial-only output.</summary>
    public bool LastCopiedWasPartial => _lastCopiedWasPartial;

    /// <summary>Current feedback or idle label text displayed beside the icon.</summary>
    internal string CurrentLabelText => _label.Text ?? "";

    /// <summary>Raised after content has been written to the clipboard.</summary>
    public event EventHandler<StandaloneBlockCopyResult>? Copied;

    /// <summary>Raised when the brief post-copy feedback timer completes and returns the button to idle.</summary>
    public event EventHandler? FeedbackEnded;

    protected override void OnClick()
    {
        base.OnClick();
        _ = CopySafeAsync();
    }

    private async Task CopySafeAsync()
    {
        try
        {
            await CopyAsync();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
        }
    }

    /// <summary>Resolves the block payload, writes it to the clipboard, and triggers brief visual feedback.</summary>
    public async Task<StandaloneBlockCopyResult?> CopyAsync()
    {
        var generation = ++_copyGeneration;

        StandaloneBlockCopyResult? result;
        if (CopyProvider is { } provider)
        {
            result = await provider();
        }
        else if (ToolCall is { } tool)
        {
            result = await tool.ReadFullCopyableOutputAsync();
        }
        else
        {
            return null;
        }

        if (generation != _copyGeneration || !this.IsAttachedToVisualTree()) return null;
        if (result is null || !result.HasContent) return null;
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return null;

        if (!string.IsNullOrEmpty(result.HtmlFragment))
        {
            await RichClipboardWriter.WriteAsync(clipboard, result.ToRichTextPayload());
        }
        else
        {
            await RichClipboardWriter.WritePlainTextAsync(clipboard, result.PlainText);
        }

        if (generation != _copyGeneration || !this.IsAttachedToVisualTree()) return result;

        ShowCopiedFeedback(result.IsPartial);
        Copied?.Invoke(this, result);
        return result;
    }

    /// <summary>Displays the brief <c>✓ / Copied</c> (or partial-output) feedback state on the button.</summary>
    public void ShowCopiedFeedback(bool isPartial = false)
    {
        if (!this.IsAttachedToVisualTree()) return;
        _showingFeedback = true;
        _lastCopiedWasPartial = isPartial;
        RefreshVisualState();

        _resetTimer ??= new DispatcherTimer();
        _resetTimer.Interval = isPartial ? PartialResetDelay : CopiedResetDelay;
        _resetTimer.Tick -= OnResetTick;
        _resetTimer.Tick += OnResetTick;
        _resetTimer.Stop();
        _resetTimer.Start();
    }

    /// <summary>Resets any active post-copy feedback immediately (for example when switching hovered blocks).</summary>
    public void ResetFeedback()
    {
        _copyGeneration++;
        _resetTimer?.Stop();
        _showingFeedback = false;
        _lastCopiedWasPartial = false;
        RefreshVisualState();
    }

    /// <summary>Forces the active feedback timer to expire immediately (used by headless tests).</summary>
    internal void ExpireFeedbackForTest()
    {
        if (_showingFeedback)
        {
            OnResetTick(null, EventArgs.Empty);
        }
    }

    private void OnResetTick(object? sender, EventArgs e)
    {
        _resetTimer?.Stop();
        _showingFeedback = false;
        _lastCopiedWasPartial = false;
        RefreshVisualState();
        FeedbackEnded?.Invoke(this, EventArgs.Empty);
    }

    private void RefreshVisualState()
    {
        if (_showingFeedback)
        {
            _icon.Kind = LucideIconKind.Check;
            _label.Text = _lastCopiedWasPartial
                ? AppLangResources.Get(AppLangResourceKind.AgentGuiCopiedPartialOutput)
                : AppLangResources.Get(AppLangResourceKind.AgentGuiCopied);
            _label.IsVisible = true;
            Classes.Set("copied", true);
            Classes.Set("partial", _lastCopiedWasPartial);
        }
        else
        {
            _icon.Kind = IconKind;
            var idle = IdleLabel;
            _label.Text = idle ?? "";
            _label.IsVisible = !string.IsNullOrEmpty(idle);
            Classes.Set("copied", false);
            Classes.Set("partial", false);
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _copyGeneration++;
        if (_resetTimer is not null)
        {
            _resetTimer.Stop();
            _resetTimer.Tick -= OnResetTick;
        }
        _showingFeedback = false;
        _lastCopiedWasPartial = false;
        RefreshVisualState();
    }
}

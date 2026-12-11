using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Octopus.App.Localization;
using TKCode.Arc;
using TKCode.Arc.Icons.Lucide;

namespace Octopus.App.Common;

internal enum ClipboardPasteKind
{
    None,
    Text,
    Image,
}

/// <summary>
/// Reusable right-click context menu for chat composers and other text inputs: cut, copy, paste (text or image when
/// an image-paste callback is provided), and select all (#304).
/// </summary>
public static class TextInputContextMenu
{
    private static readonly TimeSpan ClipboardTimeout = TimeSpan.FromSeconds(2);

    private sealed class AttachState
    {
        public int Generation;
    }

    /// <summary>
    /// Attaches the context menu to <paramref name="box"/>. Pass <paramref name="onPasteImage"/> when the host input
    /// supports pasting clipboard bitmaps as image attachments.
    /// </summary>
    public static void Attach(TextBox box, Func<Task>? onPasteImage = null)
    {
        var state = new AttachState();
        box.AddHandler(
            InputElement.ContextRequestedEvent,
            (_, e) => OnContextRequested(box, e, onPasteImage, state),
            RoutingStrategies.Tunnel);
    }

    private static void OnContextRequested(
        TextBox box,
        ContextRequestedEventArgs e,
        Func<Task>? onPasteImage,
        AttachState state)
    {
        e.Handled = true;
        var point = e.TryGetPosition(box, out var position) ? position : (Point?)null;
        var generation = ++state.Generation;
        _ = ShowAsync(box, point, onPasteImage, state, generation);
    }

    private static async Task ShowAsync(
        TextBox box,
        Point? point,
        Func<Task>? onPasteImage,
        AttachState state,
        int generation)
    {
        try
        {
            var pasteKind = ClipboardPasteKind.None;
            if (!box.IsReadOnly && TopLevel.GetTopLevel(box)?.Clipboard is { } clipboard)
            {
                pasteKind = await DetectClipboardPasteKindAsync(clipboard, supportsImage: onPasteImage is not null);
            }

            // A newer right-click superseded this one, or the control detached while waiting on the OS clipboard.
            if (state.Generation != generation || TopLevel.GetTopLevel(box) is null)
            {
                return;
            }

            var menu = Build(box, pasteKind, onPasteImage);
            if (point is { } at)
            {
                menu.OpenAt(box, at, MenuOpenFocus.None);
            }
            else
            {
                menu.Open(box, MenuOpenFocus.First);
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Never leak an unobserved exception from a fire-and-forget context menu request.
        }
    }

    internal static MenuSurface Build(TextBox box, ClipboardPasteKind pasteKind, Func<Task>? onPasteImage = null)
    {
        var hasSelection = box.SelectionStart != box.SelectionEnd;
        var hasText = !string.IsNullOrEmpty(box.Text);
        var canEdit = !box.IsReadOnly;
        var canPaste = canEdit && (pasteKind == ClipboardPasteKind.Text
            || (pasteKind == ClipboardPasteKind.Image && onPasteImage is not null));

        var menu = new MenuSurface
        {
            Variant = MenuSurfaceVariant.Context,
            ClosesOnViewportChange = true,
        };

        menu.Items.Add(Row(
            AppLangResources.Get(AppLangResourceKind.TextMenuCut),
            hasSelection && canEdit,
            box.Cut,
            Lucide.Geometry(LucideIconKind.Scissors)));
        menu.Items.Add(Row(
            AppLangResources.Get(AppLangResourceKind.TextMenuCopy),
            hasSelection,
            box.Copy,
            ArcIcons.Copy));

        var paste = Row(
            AppLangResources.Get(AppLangResourceKind.TextMenuPaste),
            canPaste,
            pasteKind == ClipboardPasteKind.Image && onPasteImage is not null
                ? () => _ = InvokePasteImageSafeAsync(onPasteImage)
                : box.Paste,
            Lucide.Geometry(LucideIconKind.ClipboardPaste));
        paste.HasSeparatorBefore = true;
        menu.Items.Add(paste);

        menu.Items.Add(Row(
            AppLangResources.Get(AppLangResourceKind.TextMenuSelectAll),
            hasText,
            box.SelectAll,
            Lucide.Geometry(LucideIconKind.TextSelect)));

        return menu;
    }

    internal static async Task<ClipboardPasteKind> DetectClipboardPasteKindAsync(
        IClipboard clipboard,
        bool supportsImage,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ClipboardTimeout);

            var formats = await clipboard.GetDataFormatsAsync().WaitAsync(timeout.Token);
            if (supportsImage && formats.Contains(DataFormat.Bitmap))
            {
                return ClipboardPasteKind.Image;
            }
            if (formats.Contains(DataFormat.Text))
            {
                var text = await clipboard.TryGetTextAsync().WaitAsync(timeout.Token);
                if (!string.IsNullOrEmpty(text))
                {
                    return ClipboardPasteKind.Text;
                }
            }
            return ClipboardPasteKind.None;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return ClipboardPasteKind.None;
        }
    }

    private static async Task InvokePasteImageSafeAsync(Func<Task> onPasteImage)
    {
        try
        {
            await onPasteImage();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Ignore clipboard read failures from menu action.
        }
    }

    private static MenuEntry Row(string header, bool enabled, Action action, Geometry? icon)
    {
        var row = new MenuEntry { Header = header, IsEnabled = enabled, Icon = icon };
        row.Click += (_, _) => action();
        return row;
    }
}

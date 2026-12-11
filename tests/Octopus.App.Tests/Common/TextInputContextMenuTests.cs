using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Octopus.App.Common;
using Octopus.App.Localization;
using TKCode.Arc;
using Xunit;

namespace Octopus.App.Tests.Common;

public sealed class TextInputContextMenuTests
{
    [AvaloniaFact]
    public void Composer_menu_uses_context_surface_and_offers_cut_copy_paste_and_select_all()
    {
        var box = new TextBox { Text = "hello composer" };
        var menu = TextInputContextMenu.Build(box, ClipboardPasteKind.Text);

        var headers = menu.Items.OfType<MenuEntry>().Select(e => e.Header as string).ToList();
        Assert.Equal(
            [
                AppLangResources.Get(AppLangResourceKind.TextMenuCut),
                AppLangResources.Get(AppLangResourceKind.TextMenuCopy),
                AppLangResources.Get(AppLangResourceKind.TextMenuPaste),
                AppLangResources.Get(AppLangResourceKind.TextMenuSelectAll),
            ],
            headers);
        Assert.Equal(MenuSurfaceVariant.Context, menu.Variant);
        Assert.True(menu.ClosesOnViewportChange);
    }

    [AvaloniaFact]
    public void Menu_items_follow_selection_text_and_read_only_state()
    {
        var box = new TextBox { Text = "hello composer" };
        var unselected = TextInputContextMenu.Build(box, ClipboardPasteKind.Text).Items.OfType<MenuEntry>().ToList();
        Assert.False(unselected[0].IsEnabled);
        Assert.False(unselected[1].IsEnabled);
        Assert.True(unselected[2].IsEnabled);
        Assert.True(unselected[3].IsEnabled);

        box.SelectAll();
        var selected = TextInputContextMenu.Build(box, ClipboardPasteKind.Text).Items.OfType<MenuEntry>().ToList();
        Assert.True(selected[0].IsEnabled);
        Assert.True(selected[1].IsEnabled);

        box.IsReadOnly = true;
        var readOnly = TextInputContextMenu.Build(box, ClipboardPasteKind.Text).Items.OfType<MenuEntry>().ToList();
        Assert.False(readOnly[0].IsEnabled);
        Assert.True(readOnly[1].IsEnabled);
        Assert.False(readOnly[2].IsEnabled);
        Assert.True(readOnly[3].IsEnabled);

        box.IsReadOnly = false;
        box.Text = "";
        var cleared = TextInputContextMenu.Build(box, ClipboardPasteKind.None).Items.OfType<MenuEntry>().ToList();
        Assert.False(cleared[2].IsEnabled);
        Assert.False(cleared[3].IsEnabled);
    }

    [AvaloniaFact]
    public void Image_paste_requires_image_handler_and_disables_when_absent()
    {
        var box = new TextBox { Text = "hello" };

        var withoutHandler = TextInputContextMenu.Build(box, ClipboardPasteKind.Image, onPasteImage: null).Items.OfType<MenuEntry>().ToList();
        Assert.False(withoutHandler[2].IsEnabled);

        var withHandler = TextInputContextMenu.Build(box, ClipboardPasteKind.Image, onPasteImage: () => Task.CompletedTask).Items.OfType<MenuEntry>().ToList();
        Assert.True(withHandler[2].IsEnabled);
    }

    [AvaloniaFact]
    public async Task DetectClipboardPasteKind_distinguishes_empty_text_and_bitmap_clipboards()
    {
        var ct = TestContext.Current.CancellationToken;
        var window = new Window { Width = 320, Height = 200 };
        window.Show();
        try
        {
            var clipboard = window.Clipboard!;
            await clipboard.ClearAsync();
            Assert.Equal(ClipboardPasteKind.None, await TextInputContextMenu.DetectClipboardPasteKindAsync(clipboard, supportsImage: true, ct));

            await clipboard.SetTextAsync("");
            Assert.Equal(ClipboardPasteKind.None, await TextInputContextMenu.DetectClipboardPasteKindAsync(clipboard, supportsImage: true, ct));

            await clipboard.SetTextAsync("hello clipboard");
            Assert.Equal(ClipboardPasteKind.Text, await TextInputContextMenu.DetectClipboardPasteKindAsync(clipboard, supportsImage: true, ct));

            using var bitmap = new WriteableBitmap(
                new PixelSize(2, 2),
                new Vector(96, 96),
                Avalonia.Platform.PixelFormat.Bgra8888,
                Avalonia.Platform.AlphaFormat.Premul);
            using var transfer = new DataTransfer();
            var item = new DataTransferItem();
            item.Set(DataFormat.Bitmap, bitmap);
            transfer.Add(item);
            await clipboard.SetDataAsync(transfer);

            Assert.Equal(ClipboardPasteKind.Image, await TextInputContextMenu.DetectClipboardPasteKindAsync(clipboard, supportsImage: true, ct));
            Assert.Equal(ClipboardPasteKind.None, await TextInputContextMenu.DetectClipboardPasteKindAsync(clipboard, supportsImage: false, ct));
        }
        finally
        {
            window.Close();
        }
    }
}

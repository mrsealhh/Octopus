using System.Text;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.App.Composition;
using Octopus.App.Files;
using Octopus.App.Files.Code;
using Octopus.App.Settings.Shortcuts;
using Octopus.App.Shell.Keymap;
using Octopus.Core.Projects;
using Octopus.FileSystem;
using Octopus.Storage;
using TKCode.Arc.Editor;
using Xunit;

namespace Octopus.App.Tests.Files;

/// <summary>Regression tests for Issue #71 (editor multi-cursor, find/replace, go-to-line, shortcuts, non-UTF-8 conversion).</summary>
public sealed class CodeEditorFeaturesTests
{
    [AvaloniaFact]
    public async Task Issue71_FindReplace_MultiCursor_And_GoToLine_WorkInCodeViewer()
    {
        using var h = await FileTabHarness.OpenAsync(
            "var alpha = 1;\nvar beta = alpha + 2;\nvar gamma = alpha + 3;\n",
            "sample.cs");
        await FileTabHarness.WaitUntil(() => h.Code.IsEditing && h.Code.LoadId > 0);

        // 1) Multi-cursor: select first "alpha", invoke AddNextSelectionMatch -> 2 cursors, SelectAllOccurrences -> 3 cursors.
        CodeEditorInterop.SetSelection(h.CodeEditor, new TextSelection(1, 5, 1, 10), "test");
        Assert.True(h.CodeView.AddNextSelectionMatch());
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(2, CodeEditorInterop.GetSelections(h.CodeEditor).Count);
        Assert.Contains("2", h.Code.CursorStatusText);

        Assert.True(h.CodeView.SelectAllOccurrences());
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(3, CodeEditorInterop.GetSelections(h.CodeEditor).Count);
        Assert.Contains("3", h.Code.CursorStatusText);

        // 2) Go To Line (with optional :col) moves primary selection to the requested line/column.
        Assert.True(CodeViewerModel.TryParseGoToLine("3:5", out var parsedLine, out var parsedCol));
        Assert.Equal(3, parsedLine);
        Assert.Equal(5, parsedCol);

        h.Code.OpenGoToLineCommand.Execute(null);
        Assert.True(h.Code.IsGoToLineOpen);
        h.Code.GoToLineInput = "3:5";
        h.Code.SubmitGoToLineCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.False(h.Code.IsGoToLineOpen);
        var sel = CodeEditorInterop.GetSelection(h.CodeEditor);
        Assert.NotNull(sel);
        Assert.Equal(3, sel.Value.PositionLineNumber);
        Assert.Equal(5, sel.Value.PositionColumn);

        // 2b) Ranged navigation selects the matched text and focuses the editor.
        h.Code.NavigateToLine(2, 5, 4);
        Dispatcher.UIThread.RunJobs();
        var ranged = CodeEditorInterop.GetSelection(h.CodeEditor);
        Assert.NotNull(ranged);
        Assert.Equal(2, ranged.Value.StartLineNumber);
        Assert.Equal(5, ranged.Value.StartColumn);
        Assert.Equal(9, ranged.Value.EndColumn);
        Assert.True(h.CodeEditor.IsKeyboardFocusWithin);

        // 3) Find & Replace actions reveal the Monaco FindWidget.
        Assert.True(h.CodeView.OpenFind());
        Dispatcher.UIThread.RunJobs();
        Assert.True(CodeEditorInterop.IsFindWidgetRevealed(h.CodeEditor));

        Assert.True(h.CodeView.OpenReplace());
        Dispatcher.UIThread.RunJobs();
        Assert.True(CodeEditorInterop.IsFindReplaceVisible(h.CodeEditor));
    }

    [AvaloniaFact]
    public async Task Issue71_NonUtf8File_ShowsBannerAndCanConvertToUtf8AndSave()
    {
        // Latin-1 (ISO-8859-1) bytes: not valid UTF-8, so opens read-only with ConvertToUtf8 option.
        var nonUtf8Bytes = Encoding.Latin1.GetBytes("// café = 123\n");
        using var h = await FileTabHarness.OpenAsync(nonUtf8Bytes, "legacy.cs");
        await FileTabHarness.WaitUntil(() => h.Code.Banner == CodeBanner.ReadOnlyNotUtf8);

        Assert.True(h.Code.IsReadOnly);
        Assert.True(h.Code.CanConvertToUtf8);

        h.Code.ConvertToUtf8Command.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Frames.Pump();

        Assert.False(h.Code.IsReadOnly);
        Assert.True(h.Code.IsEditing);
        Assert.True(h.Code.IsDirty);
        Assert.Equal(CodeBanner.None, h.Code.Banner);
        Assert.Equal("// café = 123\n", h.CodeEditor.Text);

        Assert.True(await h.Code.SaveAsync());
        var savedBytes = h.Disk;
        Assert.Equal("// café = 123\n", Encoding.UTF8.GetString(savedBytes));
    }

    [Fact]
    public void Issue71_EditorShortcutsAreRegisteredInKeymapsAndCatalogWithoutStealingGlobalMatch()
    {
        var mac = new MacAppKeymap();
        var win = new DefaultAppKeymap();

        Assert.NotEmpty(mac.Combos(AppCommand.EditorFind));
        Assert.NotEmpty(mac.Combos(AppCommand.EditorReplace));
        Assert.NotEmpty(mac.Combos(AppCommand.EditorGoToLine));
        Assert.NotEmpty(mac.Combos(AppCommand.EditorAddNextOccurrence));
        Assert.NotEmpty(mac.Combos(AppCommand.EditorSelectAllOccurrences));

        Assert.NotEmpty(win.Combos(AppCommand.EditorFind));
        Assert.NotEmpty(win.Combos(AppCommand.EditorReplace));
        Assert.NotEmpty(win.Combos(AppCommand.EditorGoToLine));
        Assert.NotEmpty(win.Combos(AppCommand.EditorAddNextOccurrence));
        Assert.NotEmpty(win.Combos(AppCommand.EditorSelectAllOccurrences));

        var catalog = ShortcutCatalog.For(mac);
        Assert.True(catalog.Count >= 15);
    }

    [AvaloniaFact]
    public async Task Issue267_GoToLine_ScrollsLongFileViewportAndNavigateToLineWorks()
    {
        var longText = string.Join('\n', Enumerable.Range(1, 220).Select(i => $"var line_{i} = {i};")) + "\n";
        using var h = await FileTabHarness.OpenAsync(longText, "long.cs");
        await FileTabHarness.WaitUntil(() => h.Code.IsEditing && h.Code.LoadId > 0);
        Frames.Pump();

        // 1) Go To Line with line number only (no :col) moves caret AND scrolls viewport down.
        h.Code.OpenGoToLineCommand.Execute(null);
        h.Code.GoToLineInput = "160";
        h.Code.SubmitGoToLineCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Frames.Pump();

        var sel = CodeEditorInterop.GetSelection(h.CodeEditor);
        Assert.NotNull(sel);
        Assert.Equal(160, sel.Value.PositionLineNumber);
        var vBar = h.CodeView.FindScrollBar(Avalonia.Layout.Orientation.Vertical);
        Assert.NotNull(vBar);
        Assert.True(vBar.Value > 0, $"Expected vertical scrollbar to move when jumping to line 160, got {vBar.Value}");

        // 2) NavigateToLine (used when clicking a Markdown file link with #L or :line) jumps to another line/col.
        h.Code.NavigateToLine(190, 5);
        Dispatcher.UIThread.RunJobs();
        Frames.Pump();

        var sel2 = CodeEditorInterop.GetSelection(h.CodeEditor);
        Assert.NotNull(sel2);
        Assert.Equal(190, sel2.Value.PositionLineNumber);
        Assert.Equal(5, sel2.Value.PositionColumn);
    }

    [AvaloniaFact]
    public async Task Issue276_PendingMatchNavigation_SelectsMatchedRange_FocusesEditor_AndGuardsClampedLine()
    {
        const string content = "first();\n    // find the Needle here\nlast();\n";
        var dir = Directory.CreateTempSubdirectory("octopus-search-nav-").FullName;
        var path = Path.Combine(dir, "search-hit.cs");
        await File.WriteAllTextAsync(path, content, TestContext.Current.CancellationToken);

        var item = new ProjectItem { Kind = ProjectItemKind.File, FilePath = path, Title = "search-hit.cs" };
        // Enqueue pending navigation BEFORE tab creation & visual tree attachment (the exact search-click flow).
        FileLineNavigation.Request(item.Id, line: 2, column: 17, length: 6);

        var tab = new FileTabViewModel(item, AppHost.Get<IFileTreeService>(), AppHost.Get<ISettingsStore>(), dir);
        var view = new FileTabView { DataContext = tab };
        var window = new Avalonia.Controls.Window { Width = 1100, Height = 760, Content = view };
        try
        {
            window.Show();
            var code = Assert.IsType<CodeViewerModel>(tab.Viewer);
            await FileTabHarness.WaitUntil(() => code.IsEditing && code.LoadId > 0);
            Dispatcher.UIThread.RunJobs();
            Frames.Pump();

            var codeView = Assert.IsType<CodeViewerView>(view.Content);
            var sel = CodeEditorInterop.GetSelection(codeView.EditorControl);
            Assert.NotNull(sel);
            Assert.Equal(2, sel.Value.StartLineNumber);
            Assert.Equal(17, sel.Value.StartColumn);
            Assert.Equal(2, sel.Value.EndLineNumber);
            Assert.Equal(23, sel.Value.EndColumn);
            Assert.True(codeView.EditorControl.IsKeyboardFocusWithin);

            // When the file has fewer lines than requested, clamp to the last line without applying a stale column range.
            code.NavigateToLine(999, 17, 6);
            Dispatcher.UIThread.RunJobs();
            var clamped = CodeEditorInterop.GetSelection(codeView.EditorControl);
            Assert.NotNull(clamped);
            Assert.Equal(code.LineCount, clamped.Value.PositionLineNumber);
            Assert.Equal(clamped.Value.StartColumn, clamped.Value.EndColumn);
        }
        finally
        {
            window.Close();
            tab.Dispose();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}

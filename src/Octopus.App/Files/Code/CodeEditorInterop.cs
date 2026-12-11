using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using TKCode.Arc;
using TKCode.Arc.Editor;

namespace Octopus.App.Files.Code;

/// <summary>
/// NativeAOT-safe accessors for Arc's internal Monaco <see cref="CodeEditor"/> actions, cursor selections,
/// find widget state, go-to-line helper, gutter columns, and model decorations (using .NET 10/11
/// <see cref="UnsafeAccessorTypeAttribute"/> with zero reflection).
/// </summary>
internal static class CodeEditorInterop
{
    internal const string ActionStartFind = "actions.find";
    internal const string ActionStartFindReplace = "editor.action.startFindReplaceAction";
    internal const string ActionAddSelectionToNextFindMatch = "editor.action.addSelectionToNextFindMatch";
    internal const string ActionSelectAllOccurrences = "editor.action.selectHighlights";
    internal const string ActionInsertCursorAbove = "editor.action.insertCursorAbove";
    internal const string ActionInsertCursorBelow = "editor.action.insertCursorBelow";

    /// <summary>Stable decoration owner id reserved for Octopus debug paused-line decorations.</summary>
    internal const int DebugDecorationOwnerId = 9072;

    /// <summary>Stable decoration owner id reserved for Octopus inline AI ghost-text decorations.</summary>
    internal const int InlineCompletionDecorationOwnerId = 9073;

    /// <summary>Gutter column id for Octopus debug breakpoints.</summary>
    internal const string BreakpointGutterColumnId = "octopus.debug.breakpoints";

    /// <summary>Order below 0 places the column before line numbers (<c>IsBeforeLineNumbers == true</c>).</summary>
    internal const double BreakpointGutterColumnOrder = -150;

    internal const double BreakpointGutterColumnWidth = 18;

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GetAction")]
    [return: UnsafeAccessorType("TKCode.Arc.CodeEditorAction, TKCode.Arc.Editor.Controls")]
    private static extern object? GetActionCore(CodeEditor editor, string id);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "Run")]
    private static extern Task RunActionCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditorAction, TKCode.Arc.Editor.Controls")] object action,
        object? args);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GetSelection")]
    internal static extern TextSelection? GetSelection(CodeEditor editor);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GetSelections")]
    internal static extern IReadOnlyList<TextSelection> GetSelections(CodeEditor editor);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "SetSelection")]
    internal static extern void SetSelection(CodeEditor editor, TextSelection selection, string source);

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    [return: UnsafeAccessorType("TKCode.Arc.Editor.Commands.ReplaceCommand, TKCode.Arc.Editor")]
    private static extern object CreateReplaceCommandCore(TextRange range, string? text, bool insertsAutoWhitespace);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "ExecuteCommand")]
    private static extern void ExecuteActionHostCommandCore(
        [UnsafeAccessorType("TKCode.Arc.Editor.Contrib.EditorActionHostExtensions, TKCode.Arc.Editor")] object? target,
        [UnsafeAccessorType("TKCode.Arc.Editor.Contrib.IEditorActionHost, TKCode.Arc.Editor")] object host,
        string source,
        [UnsafeAccessorType("TKCode.Arc.Editor.Commands.ICommand, TKCode.Arc.Editor")] object command);

    internal static bool ExecuteSingleEdit(
        CodeEditor editor,
        string source,
        TextRange range,
        string? text)
    {
        if (editor.IsReadOnly) return false;
        var command = CreateReplaceCommandCore(range, text, insertsAutoWhitespace: false);
        ExecuteActionHostCommandCore(null, editor, source, command);
        return true;
    }

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "GoToLine")]
    private static extern void GoToLineCore(
        [UnsafeAccessorType("TKCode.Arc.FoldingActions, TKCode.Arc.Editor.Controls")] object? target,
        CodeEditor editor,
        int? lineNumber);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "Get")]
    [return: UnsafeAccessorType("TKCode.Arc.FindController, TKCode.Arc.Editor.Controls")]
    private static extern object? GetFindControllerCore(
        [UnsafeAccessorType("TKCode.Arc.FindController, TKCode.Arc.Editor.Controls")] object? target,
        CodeEditor editor);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Widget")]
    [return: UnsafeAccessorType("TKCode.Arc.CodeEditorFindWidget, TKCode.Arc.Editor.Controls")]
    private static extern object? GetFindWidgetCore(
        [UnsafeAccessorType("TKCode.Arc.FindController, TKCode.Arc.Editor.Controls")] object controller);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_IsRevealed")]
    private static extern bool IsWidgetRevealedCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditorFindWidget, TKCode.Arc.Editor.Controls")] object widget);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_IsReplaceVisible")]
    private static extern bool IsWidgetReplaceVisibleCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditorFindWidget, TKCode.Arc.Editor.Controls")] object widget);

    // ---- Gutter column & view hit-testing accessors ------------------------------------------------------------

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Gutter")]
    [return: UnsafeAccessorType("TKCode.Arc.CodeEditorGutter, TKCode.Arc.Editor.Controls")]
    private static extern object GetGutterCore(CodeEditor editor);

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    [return: UnsafeAccessorType("TKCode.Arc.CodeEditorGutterColumn, TKCode.Arc.Editor.Controls")]
    private static extern object CreateGutterColumnCore(string id, double order, double width, bool isVisible);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "Add")]
    private static extern IDisposable AddGutterColumnCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditorGutter, TKCode.Arc.Editor.Controls")] object gutter,
        [UnsafeAccessorType("TKCode.Arc.CodeEditorGutterColumn, TKCode.Arc.Editor.Controls")] object column);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_IsBeforeLineNumbers")]
    private static extern bool GetGutterColumnIsBeforeLineNumbersCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditorGutterColumn, TKCode.Arc.Editor.Controls")] object column);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Width")]
    private static extern double GetGutterColumnWidthCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditorGutterColumn, TKCode.Arc.Editor.Controls")] object column);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_IsVisible")]
    private static extern void SetGutterColumnIsVisibleCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditorGutterColumn, TKCode.Arc.Editor.Controls")] object column,
        bool value);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_IsVisible")]
    private static extern bool GetGutterColumnIsVisibleCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditorGutterColumn, TKCode.Arc.Editor.Controls")] object column);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_Cursor")]
    private static extern void SetGutterColumnCursorCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditorGutterColumn, TKCode.Arc.Editor.Controls")] object column,
        Cursor? value);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "Invalidate")]
    private static extern void InvalidateGutterColumnCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditorGutterColumn, TKCode.Arc.Editor.Controls")] object column);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_View")]
    [return: UnsafeAccessorType("TKCode.Arc.CodeEditorView, TKCode.Arc.Editor.Controls")]
    private static extern Control? GetEditorViewCore(CodeEditor editor);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_GutterLeadingPadding")]
    private static extern double GetGutterLeadingPaddingCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditorView, TKCode.Arc.Editor.Controls")] Control view);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GetMouseTargetAt")]
    [return: UnsafeAccessorType("TKCode.Arc.CodeEditorMouseTarget, TKCode.Arc.Editor.Controls")]
    private static extern object GetMouseTargetAtCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditorView, TKCode.Arc.Editor.Controls")] Control view,
        Point point);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Detail")]
    private static extern string? GetMouseTargetDetailCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditorMouseTarget, TKCode.Arc.Editor.Controls")] object target);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Position")]
    private static extern TextPosition? GetMouseTargetPositionCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditorMouseTarget, TKCode.Arc.Editor.Controls")] object target);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GetScrolledVisiblePosition")]
    private static extern (double Top, double Left, double Height)? GetScrolledVisiblePositionCore(CodeEditor editor, TextPosition position);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "add_DidLayoutChange")]
    private static extern void AddDidLayoutChangeCore(CodeEditor editor, Action<Size> handler);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "remove_DidLayoutChange")]
    private static extern void RemoveDidLayoutChangeCore(CodeEditor editor, Action<Size> handler);

    // ---- TextModel decoration accessors ------------------------------------------------------------------------

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Model")]
    [return: UnsafeAccessorType("TKCode.Arc.Editor.Model.TextModel, TKCode.Arc.Editor")]
    private static extern object? GetModelCore(CodeEditor editor);

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    [return: UnsafeAccessorType("TKCode.Arc.Editor.Model.TextModel+ModelDecorationsChangeAccessor, TKCode.Arc.Editor")]
    private static extern object CreateDecorationsAccessorCore(
        [UnsafeAccessorType("TKCode.Arc.Editor.Model.TextModel, TKCode.Arc.Editor")] object model,
        int ownerId);

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    [return: UnsafeAccessorType("TKCode.Arc.Editor.Model.ModelDecorationOptions, TKCode.Arc.Editor")]
    private static extern object CreateDecorationOptionsCore(string description);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_IsWholeLine")]
    private static extern void SetDecorationIsWholeLineCore(
        [UnsafeAccessorType("TKCode.Arc.Editor.Model.ModelDecorationOptions, TKCode.Arc.Editor")] object options,
        bool value);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_ClassName")]
    private static extern void SetDecorationClassNameCore(
        [UnsafeAccessorType("TKCode.Arc.Editor.Model.ModelDecorationOptions, TKCode.Arc.Editor")] object options,
        string? value);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "AddDecoration")]
    private static extern string AddDecorationCore(
        [UnsafeAccessorType("TKCode.Arc.Editor.Model.TextModel+ModelDecorationsChangeAccessor, TKCode.Arc.Editor")] object accessor,
        TextRange range,
        [UnsafeAccessorType("TKCode.Arc.Editor.Model.ModelDecorationOptions, TKCode.Arc.Editor")] object options);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "RemoveAllDecorationsWithOwnerId")]
    private static extern void RemoveAllDecorationsWithOwnerIdCore(
        [UnsafeAccessorType("TKCode.Arc.Editor.Model.TextModel, TKCode.Arc.Editor")] object model,
        int ownerId);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GetDecorationRange")]
    private static extern TextRange? GetDecorationRangeCore(
        [UnsafeAccessorType("TKCode.Arc.Editor.Model.TextModel, TKCode.Arc.Editor")] object model,
        string decorationId);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GetLineContent")]
    private static extern string GetLineContentCore(
        [UnsafeAccessorType("TKCode.Arc.Editor.Model.TextModel, TKCode.Arc.Editor")] object model,
        int lineNumber);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GetLineCount")]
    private static extern int GetLineCountCore(
        [UnsafeAccessorType("TKCode.Arc.Editor.Model.TextModel, TKCode.Arc.Editor")] object model);

    // ---- Ghost-text & context-key accessors (Issue #73 P1) -----------------------------------------------------

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    [return: UnsafeAccessorType("TKCode.Arc.GhostTextView, TKCode.Arc.Editor.Controls")]
    private static extern object CreateGhostTextViewCore(CodeEditor editor);

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    [return: UnsafeAccessorType("TKCode.Arc.Editor.Model.ModelDecorationInjectedTextOptions, TKCode.Arc.Editor")]
    private static extern object CreateInjectedTextOptionsCore(string content);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_InlineClassName")]
    private static extern void SetInjectedInlineClassNameCore(
        [UnsafeAccessorType("TKCode.Arc.Editor.Model.ModelDecorationInjectedTextOptions, TKCode.Arc.Editor")] object options,
        string? value);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_After")]
    private static extern void SetDecorationAfterCore(
        [UnsafeAccessorType("TKCode.Arc.Editor.Model.ModelDecorationOptions, TKCode.Arc.Editor")] object options,
        [UnsafeAccessorType("TKCode.Arc.Editor.Model.ModelDecorationInjectedTextOptions, TKCode.Arc.Editor")] object? value);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_ShowIfCollapsed")]
    private static extern void SetDecorationShowIfCollapsedCore(
        [UnsafeAccessorType("TKCode.Arc.Editor.Model.ModelDecorationOptions, TKCode.Arc.Editor")] object options,
        bool value);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_InlineClassName")]
    private static extern void SetDecorationInlineClassNameCore(
        [UnsafeAccessorType("TKCode.Arc.Editor.Model.ModelDecorationOptions, TKCode.Arc.Editor")] object options,
        string? value);

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    [return: UnsafeAccessorType("TKCode.Arc.GhostTextLinesControl, TKCode.Arc.Editor.Controls")]
    private static extern object CreateGhostTextLinesControlCore(
        CodeEditor editor,
        IReadOnlyList<string> lines,
        string? originalSuffix);

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    [return: UnsafeAccessorType("TKCode.Arc.CodeEditorViewZone, TKCode.Arc.Editor.Controls")]
    private static extern object CreateViewZoneCore();

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_AfterLineNumber")]
    private static extern void SetViewZoneAfterLineNumberCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditorViewZone, TKCode.Arc.Editor.Controls")] object zone,
        int value);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_HeightInLines")]
    private static extern void SetViewZoneHeightInLinesCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditorViewZone, TKCode.Arc.Editor.Controls")] object zone,
        double? value);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_Control")]
    private static extern void SetViewZoneControlCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditorViewZone, TKCode.Arc.Editor.Controls")] object zone,
        Control? value);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_ShowInHiddenAreas")]
    private static extern void SetViewZoneShowInHiddenAreasCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditorViewZone, TKCode.Arc.Editor.Controls")] object zone,
        bool value);

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    [return: UnsafeAccessorType("TKCode.Arc.CodeEditor+ZoneAccessor, TKCode.Arc.Editor.Controls")]
    private static extern object CreateZoneAccessorCore(CodeEditor editor);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "AddZone")]
    private static extern string AddZoneCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditor+ZoneAccessor, TKCode.Arc.Editor.Controls")] object accessor,
        [UnsafeAccessorType("TKCode.Arc.CodeEditorViewZone, TKCode.Arc.Editor.Controls")] object zone);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "RemoveZone")]
    private static extern void RemoveZoneCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditor+ZoneAccessor, TKCode.Arc.Editor.Controls")] object accessor,
        string id);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ApplyViewZones")]
    private static extern void ApplyViewZonesCore(CodeEditor editor);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "LayoutWidgets")]
    private static extern void LayoutWidgetsCore(CodeEditor editor);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_ContextKeyService")]
    [return: UnsafeAccessorType("TKCode.Arc.Editor.Platform.ContextKeyService, TKCode.Arc.Editor")]
    private static extern object? GetContextKeyServiceCore(CodeEditor editor);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GetContextKeyValue")]
    private static extern object? GetContextKeyValueCore(
        [UnsafeAccessorType("TKCode.Arc.Editor.Platform.AbstractContextKeyService, TKCode.Arc.Editor")] object service,
        string key);

    // ---- Public internal wrappers ------------------------------------------------------------------------------

    internal static bool RunAction(CodeEditor editor, string actionId)
    {
        var action = GetActionCore(editor, actionId);
        if (action is null) return false;
        _ = RunActionCore(action, null);
        return true;
    }

    internal static void GoToLine(CodeEditor editor, int lineNumber) =>
        GoToLineCore(null, editor, lineNumber);

    internal static bool IsFindWidgetRevealed(CodeEditor editor)
    {
        var controller = GetFindControllerCore(null, editor);
        if (controller is null) return false;
        var widget = GetFindWidgetCore(controller);
        return widget is not null && IsWidgetRevealedCore(widget);
    }

    internal static bool IsFindReplaceVisible(CodeEditor editor)
    {
        var controller = GetFindControllerCore(null, editor);
        if (controller is null) return false;
        var widget = GetFindWidgetCore(controller);
        return widget is not null && IsWidgetReplaceVisibleCore(widget);
    }

    internal static GutterColumnHandle RegisterBreakpointGutterColumn(CodeEditor editor, bool isVisible)
    {
        var gutter = GetGutterCore(editor);
        var column = CreateGutterColumnCore(
            BreakpointGutterColumnId,
            BreakpointGutterColumnOrder,
            BreakpointGutterColumnWidth,
            isVisible);
        SetGutterColumnCursorCore(column, new Cursor(StandardCursorType.Hand));
        var registration = AddGutterColumnCore(gutter, column);
        return new GutterColumnHandle(column, registration);
    }

    internal static Control? GetEditorView(CodeEditor editor) => GetEditorViewCore(editor);

    internal static double GetGutterLeadingPadding(CodeEditor editor)
    {
        var view = GetEditorViewCore(editor);
        return view is null ? 0 : GetGutterLeadingPaddingCore(view);
    }

    internal static bool TryHitTestBreakpointGutter(CodeEditor editor, PointerEventArgs e, out int modelLineNumber)
    {
        modelLineNumber = 0;
        var view = GetEditorViewCore(editor);
        if (view is null) return false;
        var point = e.GetPosition(view);
        var target = GetMouseTargetAtCore(view, point);
        if (!string.Equals(GetMouseTargetDetailCore(target), BreakpointGutterColumnId, StringComparison.Ordinal))
        {
            return false;
        }
        var position = GetMouseTargetPositionCore(target);
        if (position is not { LineNumber: >= 1 } pos) return false;
        modelLineNumber = pos.LineNumber;
        return true;
    }

    internal static (double Top, double Left, double Height)? GetScrolledLinePosition(CodeEditor editor, int lineNumber)
    {
        if (lineNumber < 1) return null;
        try
        {
            return GetScrolledVisiblePositionCore(editor, new TextPosition(lineNumber, 1));
        }
        catch (Exception)
        {
            return null;
        }
    }

    internal static void SubscribeDidLayoutChange(CodeEditor editor, Action<Size> handler) =>
        AddDidLayoutChangeCore(editor, handler);

    internal static void UnsubscribeDidLayoutChange(CodeEditor editor, Action<Size> handler) =>
        RemoveDidLayoutChangeCore(editor, handler);

    internal static string? SetPausedLineDecoration(CodeEditor editor, int? lineNumber)
    {
        var model = GetModelCore(editor);
        if (model is null) return null;
        RemoveAllDecorationsWithOwnerIdCore(model, DebugDecorationOwnerId);
        if (lineNumber is not { } line || line < 1) return null;

        var options = CreateDecorationOptionsCore("octopus-debug-paused-line");
        SetDecorationIsWholeLineCore(options, true);
        SetDecorationClassNameCore(options, "octopus-debug-paused-line");
        var accessor = CreateDecorationsAccessorCore(model, DebugDecorationOwnerId);
        return AddDecorationCore(accessor, new TextRange(line, 1, line, 1), options);
    }

    internal static TextRange? GetDecorationRange(CodeEditor editor, string? decorationId)
    {
        if (string.IsNullOrEmpty(decorationId)) return null;
        var model = GetModelCore(editor);
        return model is null ? null : GetDecorationRangeCore(model, decorationId);
    }

    internal static bool HasInlineCompletionWidgetConflict(CodeEditor editor)
    {
        var contextKeys = GetContextKeyServiceCore(editor);
        if (contextKeys is null) return false;
        return IsContextKeyTrue(contextKeys, "suggestWidgetVisible")
            || IsContextKeyTrue(contextKeys, "inSnippetMode")
            || IsContextKeyTrue(contextKeys, "renameInputVisible")
            || IsContextKeyTrue(contextKeys, "findWidgetVisible")
            || IsContextKeyTrue(contextKeys, "codeActionMenuVisible")
            || IsContextKeyTrue(contextKeys, "parameterHintsVisible");
    }

    private static bool IsContextKeyTrue(object contextKeys, string key) =>
        GetContextKeyValueCore(contextKeys, key) is true;

    internal static GhostTextHost CreateGhostTextHost(CodeEditor editor) => new(editor);

    internal sealed class GhostTextHost : IDisposable
    {
        private readonly CodeEditor _editor;
        private readonly IDisposable _styleRegistration;
        private string? _zoneId;
        private int _disposed;

        public GhostTextHost(CodeEditor editor)
        {
            _editor = editor;
            // Constructing GhostTextView registers "ghost-text-decoration" and "ghost-text-hidden"
            // using Arc's active theme tokens and disposes them cleanly when this host is disposed.
            _styleRegistration = (IDisposable)CreateGhostTextViewCore(editor);
        }

        public void Show(int lineNumber, int column, string? text)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            Clear();
            if (string.IsNullOrEmpty(text) || lineNumber < 1 || column < 1) return;

            var model = GetModelCore(_editor);
            if (model is null) return;
            var lineCount = GetLineCountCore(model);
            if (lineNumber > lineCount) return;

            var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
            var lines = normalized.Split('\n');
            var lineContent = GetLineContentCore(model, lineNumber);
            var clampedCol = Math.Clamp(column, 1, lineContent.Length + 1);
            var accessor = CreateDecorationsAccessorCore(model, InlineCompletionDecorationOwnerId);

            if (lines[0].Length > 0)
            {
                var injected = CreateInjectedTextOptionsCore(lines[0]);
                SetInjectedInlineClassNameCore(injected, "ghost-text-decoration");
                var opts = CreateDecorationOptionsCore("octopus-inline-completion");
                SetDecorationAfterCore(opts, injected);
                SetDecorationShowIfCollapsedCore(opts, true);
                AddDecorationCore(accessor, new TextRange(lineNumber, clampedCol, lineNumber, clampedCol), opts);
            }

            if (lines.Length > 1)
            {
                string? originalSuffix = null;
                if (clampedCol <= lineContent.Length)
                {
                    originalSuffix = lineContent[(clampedCol - 1)..];
                    var hideOpts = CreateDecorationOptionsCore("octopus-inline-completion-hidden");
                    SetDecorationInlineClassNameCore(hideOpts, "ghost-text-hidden");
                    AddDecorationCore(accessor, new TextRange(lineNumber, clampedCol, lineNumber, lineContent.Length + 1), hideOpts);
                }

                var extraLines = new string[lines.Length - 1];
                Array.Copy(lines, 1, extraLines, 0, extraLines.Length);
                var linesControl = (Control)CreateGhostTextLinesControlCore(_editor, extraLines, originalSuffix);
                var zone = CreateViewZoneCore();
                SetViewZoneAfterLineNumberCore(zone, lineNumber);
                SetViewZoneHeightInLinesCore(zone, extraLines.Length);
                SetViewZoneControlCore(zone, linesControl);
                SetViewZoneShowInHiddenAreasCore(zone, true);

                var zoneAccessor = CreateZoneAccessorCore(_editor);
                _zoneId = AddZoneCore(zoneAccessor, zone);
                ApplyViewZonesCore(_editor);
                LayoutWidgetsCore(_editor);
            }
        }

        public void Clear()
        {
            var model = GetModelCore(_editor);
            if (model is not null)
            {
                RemoveAllDecorationsWithOwnerIdCore(model, InlineCompletionDecorationOwnerId);
            }
            if (_zoneId is { } zoneId)
            {
                _zoneId = null;
                var zoneAccessor = CreateZoneAccessorCore(_editor);
                RemoveZoneCore(zoneAccessor, zoneId);
                ApplyViewZonesCore(_editor);
                LayoutWidgetsCore(_editor);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { Clear(); } catch (Exception) { }
            _styleRegistration.Dispose();
        }
    }

    internal sealed class GutterColumnHandle(object column, IDisposable registration) : IDisposable
    {
        private int _disposed;

        public bool IsBeforeLineNumbers => GetGutterColumnIsBeforeLineNumbersCore(column);
        public double Width => GetGutterColumnWidthCore(column);
        public bool IsVisible
        {
            get => GetGutterColumnIsVisibleCore(column);
            set
            {
                if (GetGutterColumnIsVisibleCore(column) != value)
                {
                    SetGutterColumnIsVisibleCore(column, value);
                }
            }
        }

        public void Invalidate() => InvalidateGutterColumnCore(column);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            registration.Dispose();
        }
    }
}

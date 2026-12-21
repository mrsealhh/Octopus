# AwAUI 0.2.26 + AwAUI.Arc 0.1.15 API Survey & M0 Probe Report

> Verified against NuGet packages `AwAUI.* 0.2.26` and `AwAUI.Arc.* 0.1.15` (`net11.0`) via assembly metadata inspection, compile-time verification in [`tools/awaui-poc/Octopus.AwAUI.Poc.csproj`](Octopus.AwAUI.Poc.csproj), `awaui check`, and `osx-arm64` NativeAOT publish.
>
> Intended as an authoritative anti-hallucination lookup table for Wave 2 / Wave 3 parallel migration teams. **All UI stays on `AwAUI.Arc` (no `AwAUI.Shadcn`).**

---

## 0. Critical Gotchas & Gaps (Read First!)

1. **Package Name vs C# Namespace**:
   - NuGet packages are named `AwAUI.Arc.*`, but compiled assemblies and C# namespaces are **`AwA.Arc.*`** and **`StreamMark.*`** (NOT `AwAUI.Arc.*`).
   - Core AwAUI packages (`AwAUI.Desktop`, `AwAUI.UI`, `AwAUI.WebView`, `AwAUI.Media`, `AwAUI.Mvvm`, `AwAUI.Icons.Lucide`) use **`AwAUI.*`**.
2. **Never include `.AwAUI` in `<RootNamespace>`**:
   - `AwAUI.Markup.Generator` emits `using AwAUI.UI;` **inside** the component's `namespace` block. If `<RootNamespace>` contains a segment named `AwAUI` (e.g., `Octopus.App`), C# resolves `AwAUI.UI` relative to `Octopus.App` and fails with `CS0234`.
   - Set `<RootNamespace>Octopus.App</RootNamespace>` (or `Octopus.Poc`, `Octopus.Mobile`) in `.csproj`, and **do not** repeat `@using AwAUI.UI` in `_Imports.awaui` (`CS0105`).
3. **Explicit Registration for Extension Packages**:
   - `AwA.Arc.ArcBundleControls` and `AwA.Arc.ArcEditorControls` self-register via `[ModuleInitializer]` into `ArcThemeManager`.
   - `ArcDockControls.Register()`, `ArcTerminalControls.Register()`, `ArcVideoControls.Register()`, and `ArcMobileControls.Register()` do **not** have `[ModuleInitializer]` and **must** be called explicitly in `Application.Initialize()` alongside `ArcTheme.Register()`.
4. **NativeAOT + `netstandard2.0` Source Generator (`NETSDK1207`)**:
   - Passing `-p:PublishAot=true` as a global CLI property propagates into `ProjectReference` analyzers (`Octopus.Localization.Generator`, `netstandard2.0`) during NuGet restore and fails with `NETSDK1207`.
   - Mirror `Octopus.App.csproj` and `AwAUI.Desktop.props`: enable `<PublishAot>true</PublishAot>` conditionally inside the app `.csproj` (`Condition="'$(RuntimeIdentifier)' != '' And '$(Configuration)' == 'Release'"`) and invoke `dotnet publish -c Release -r <rid>` (or `-p:NativeAot=true`).
5. **No `[LanguageCatalog]` in `AwAUI.Arc.Core 0.1.15`**:
   - Confirmed via `AwA.Arc.Core.dll` metadata: only `AwA.Arc.ArcCulture` exists; there is no `.xlf` generator.
   - Resolved by `src/Octopus.Localization.Generator` (zero-reflection, NativeAOT-safe `IIncrementalGenerator`, verified on all 3,199 App + 1,579 Mobile units with 0 diagnostics).
6. **Desktop Platform Backend Packaging Gaps (`0.2.26` NuGet)**:
   - `AwAUI.Desktop 0.2.26` is platform-neutral and requires pairing with `AwAUI.Desktop.macOS`, `AwAUI.Desktop.Windows`, or `AwAUI.Desktop.Linux` for real OS windowing/GPU backends.
   - `AwAUI.Media.Desktop 0.2.26` `.nuspec` only depends on `AwAUI.Media.Linux` (packed on Linux). `AwAUI.Media.MacOS 0.2.26` and `AwAUI.Media.Win32 0.2.26` exist on NuGet (HTTP 200) and must be added per platform/RID in `Directory.Packages.props` and host `.csproj`.
   - `AwAUI.WebView.Desktop 0.2.26` `.nuspec` only depends on `AwAUI.WebView.Linux` + `AwAUI.Linux.Gtk`. `AwAUI.WebView.MacOS 0.2.26` and `AwAUI.WebView.Win32 0.2.26` exist on NuGet (HTTP 200) and must be added per platform/RID.
7. **Icons Coverage (`AwAUI.Icons.Lucide` vs `AwA.Arc.ArcIcons`)**:
   - `AwAUI.Icons.Lucide 0.2.26` contains **34** hardcoded `SvgDocument` properties and has no source generator / `<LucideIconsIncludeAll>`.
   - `AwA.Arc.ArcIcons` (`AwAUI.Arc.Core 0.1.15`) contains **224** Lucide `SvgDocument` properties (Octopus Desktop currently references 34 distinct `ArcIcons.*` names). For any icon not in those 224, construct `SvgDocument` from SVG path data via `AwAUI.Svg`.
8. **Cross-Platform Video Backend (`AwA.Arc.Video` vs `AwAUI.Media`)**:
   - `AwA.Arc.Video.ArcVideo.UseNativeBackend()` only implements macOS (`MacAvVideoBackend`) and falls back to `SimulatedVideoBackend` on Windows/Linux.
   - Use **`AwAUI.Media`** (`<Video>`, `<Audio>`, `AudioPlayer`, `MediaController`) + `AwAUI.Media.{Win32,MacOS,Linux}` for cross-platform desktop playback, or bridge `AwAUI.Media` into `AwA.Arc.Video.IVideoBackend`.
9. **MVVM NativeAOT Bridge (`AwAUI.Mvvm`)**:
   - `ObservableStateAdapter.For<T>(INotifyPropertyChanged, string)` is marked `[RequiresUnreferencedCode]`.
   - Always use the delegate overload: `ObservableStateAdapter.For(vm, nameof(vm.Prop), static x => x.Prop, static (x, v) => x.Prop = v)` and call `Dispose()` in `OnUnmount()`.
10. **`[State]` Field Analyzer (`AW1010`)**:
    - Inside `.awaui` `@code`, never read or write `[State]` backing fields (`_foo`); always access the generated property (`Foo`).
11. **`SkiaSharp.Skottie` / `Svg.Skia` Audit**:
    - Only **2** C# files in the entire repository use them:
      - `src/Octopus.App/Files/Images/ImageDecoders.cs` (`Svg.Skia` `SKSvg` → replace with `AwAUI.Svg`).
      - `src/Octopus.App/Appearance/ThemeMascotOverlay.cs` (`SkiaSharp.Skottie` Lottie mascot renderer → replace with `DrawingSurface` vector/frame renderer or keep isolated Skia-free/Avalonia-free renderer).

---

## 1. `AwAUI.Arc.Core` & `AwAUI.Arc` (Theme, Fonts, Corners, Controls)

### Assemblies & Namespaces

| NuGet Package | Assembly | Primary Namespaces |
|---|---|---|
| `AwAUI.Arc.Core` | `AwA.Arc.Core.dll` | `AwA.Arc`, `AwA.Arc.Motion`, `AwA.Arc.Gestures`, `AwA.Arc.Primitives` |
| `AwAUI.Arc.Primitives` | `AwA.Arc.Primitives.dll` | `AwA.Arc` |
| `AwAUI.Arc` | `AwA.Arc.dll` | `AwA.Arc` (`ArcBundleControls`) |
| `AwAUI.Arc.Fonts` | `AwA.Arc.Fonts.dll` | `AwA.Arc.Fonts` |
| `AwAUI.Arc.Themes.Corners` | `AwA.Arc.Themes.Corners.dll` | `AwA.Arc.Themes.Corners` |

### Theme Registration & Configuration

```csharp
// In Program.cs (AwAppBuilder)
AwAppBuilder.Create()
    .UsePlatformDetect()
    .UseGpuRenderer(preferGpu)
    .UseDefaultTextEngine()
    .ConfigureFonts(static fonts => fonts.UseArcFonts())
    .ConfigureHost((host, ctx) =>
    {
        ArcTheme.Attach(host.Root);
        var panel = DevToolsPanel.Attach(host, ctx.Platform, ctx.Renderer, ctx.TextEngine);
    })
    .Run<MyApplication>(args);

// In Application.Initialize()
ArcTheme.Register();
ArcBundleControls.Register();
ArcEditorControls.Register();
ArcDockControls.Register();
ArcTerminalControls.Register();
ArcVideoControls.Register();

ArcTheme.Apply(builder => builder
    .Dark(true)
    .Accent(ArcAccentPreset.Blue) // Neutral, Violet, Blue, Green, Amber, Orange, Coral, Rose
    .Density(ArcDensity.Default)  // or .Compact(true)
    .Motion(ArcMotionLevel.Full)
    .Corners(ArcCornerStyle.Half) // or .SquareCorners() / .CornerScale(double?)
    .UseArcFonts()
    .CssVariable("--custom-token", "#123456"));
```

### Key Types & Signatures

- **`AwA.Arc.ArcTheme`**: `Current` (`ArcThemeState`), `Tokens` (`ArcDesignTokens`), `Register()`, `Attach(UIRoot)`, `Apply(Action<ArcThemeBuilder>)`, `Apply(ArcThemeState)`, `SetDark(UIRoot, bool)`.
- **`AwA.Arc.ArcThemeManager`**: `Current`, `Appearance`, `MotionLevel`, `Tokens`, `Peek()`, `PeekTokens()`, `Changed` (`event Action<ArcThemeState>?`), `AddStyleRegistrar(Action)`, `RegisterStyles()`, `Attach(UIRoot|Element)`, `ApplyToElement(Element, ArcThemeState)`.
- **`AwA.Arc.ArcThemeBuilder`**: `Appearance(ArcAppearance)`, `Dark(bool)`, `Light()`, `Accent(ArcAccentPreset|Color|string)`, `Density(ArcDensity)`, `Compact(bool)`, `Motion(ArcMotionLevel)`, `CornerScale(double?)`, `CssVariable(string, string)`, `ClearCssVariables()`, `Build()`.
- **`AwA.Arc.ArcAccentPreset`**: `Neutral`, `Violet`, `Blue`, `Green`, `Amber`, `Orange`, `Coral`, `Rose` (1:1 match with Octopus accents).
- **`AwA.Arc.Themes.Corners.ArcCornersThemeExtensions`**: `Corners(ArcCornerStyle)`, `SquareCorners()`, `HalfCorners()`.
- **`AwA.Arc.Fonts.ArcFontRegistrationExtensions`**: `UseArcFonts()` on `FontManager`, `FontCollection`, `TextEngine`, `RenderPipeline`, `UIRoot`, `ArcThemeBuilder`; `HasArcFonts(FontManager)`. Bundles `Geist` and `GeistMono`.
- **Core Controls (`AwA.Arc`, from `AwA.Arc.Primitives.dll`)**:
  - `Button` (`Variant: ButtonVariant`, `Size: ControlSize`, `IsLoading`, `Disabled`, `OnClick: Action<PointerEvent>?`, `Class`, `Children`)
  - `Badge` (`Variant: BadgeVariant`, `ShowDot`, `Class`, `Children`)
  - `Card` / `CardHeader` / `CardTitle` / `CardDescription` / `CardContent` / `CardFooter`
  - `Tabs` (`Value`, `DefaultValue`, `ValueChanged`, `Variant: TabsVariant`), `TabsList`, `TabsTrigger` (`Value`, `Disabled`, `Icon: SvgDocument?`), `TabsContent` (`Value`, `ForceMount`)
  - `Dialog` (+ `Trigger`/`Close`/`Content`/`Header`/`Title`/`Description`/`Footer`), `Drawer`, `BottomSheet`, `Popover`, `HoverCard`, `Tooltip`, `ContextMenu`, `DropdownMenu`, `RadialMenu`, `ToastStack` / `ToastStore` / `Toast`
  - `ArcWindow`, `TitleBar`, `WindowCaptionButtons`, `ResizablePanels`, `ScrollArea`, `Accordion`, `ExpandableCard`, `Breadcrumb`, `FluidTabControl`, `Pagination`, `Stepper`
  - Inputs: `Select`, `Combobox`, `MorphSelect`, `MultiSelect`, `TreeSelect`, `Cascader`, `ChipGroup`, `Slider`, `ElasticSlider`, `RulerSlider`, `MentionInput`, `TokenTextEditor`, `ShortcutRecorder`, `NumberField`, `ColorPicker`, `DatePicker`, `DateRangePicker`, `TimePicker`, `TagInput`
  - Feedback/Data: `Alert`, `Progress`, `ProgressRing`, `Skeleton`, `EmptyState`, `MetricCard`, `MetricTicker`, `AnimatedCounter`, `UsageMeter`, `CodeBlock`, `OnboardingChecklist`

---

## 2. `AwAUI.Arc.Markdown` & `AwAUI.Arc.StreamMark` (+ `Mermaid` / `RaTeX`)

### Assemblies & Namespaces

| NuGet Package | Assembly | Primary Namespaces |
|---|---|---|
| `AwAUI.Arc.Markdown` | `AwA.Arc.Markdown.dll` | `AwA.Arc` |
| `AwAUI.Arc.StreamMark` | `AwA.Arc.StreamMark.dll` | `StreamMark.AwAUI`, `StreamMark.AwAUI.Extensions`, `StreamMark.AwAUI.Plugins`, `StreamMark.AwAUI.Rendering`, `StreamMark.AwAUI.Selection`, `StreamMark.AwAUI.Transcript`, `StreamMark.Core.*` |
| `AwAUI.Arc.StreamMark.Mermaid` | `AwA.Arc.StreamMark.Mermaid.dll` | `StreamMark.Mermaid` |
| `AwAUI.Arc.StreamMark.RaTeX` | `AwA.Arc.StreamMark.RaTeX.dll` | `StreamMark.RaTeX` |

### Key Types & Signatures

- **`AwA.Arc.Markdown`** (high-level Arc wrapper around `MarkdownView` with Monarch syntax highlighting auto-wired):
  - Props: `Text`, `Stream` (`MarkdownStream?`), `Services` (`MarkdownServices?`), `StyleOverride`, `ImageBaseUri`, `ImageMaxSize`, `FontSize` (14.0), `FontFamily`, `MonospaceFontFamily`, `LineHeight`, `Leading` (1.6), `BlockSpacing` (12.0), `OpensLinks` (true), `UseMonarchHighlighting` (true), `IsTaskInteractionEnabled`, `StreamReveal` (`StreamRevealOptions?`), `ShowStreamCaret` (true), `RevealFadeDuration`, `RevealFadeInReducedMotion`, `IsPaced` (true), `Class`, `InlineStyle`.
  - Callbacks & Events: `OnReady`, `OnLinkClicked`/`LinkClicked`, `OnTaskToggleRequested`/`TaskToggleRequested`, `OnDocumentReady`/`DocumentReady`, `OnSearchChanged`/`SearchChanged`, `OnSelectionChanged`/`SelectionChanged`.
  - Methods: `Append(string?)`, `Complete()`, plus `View` (`MarkdownView?`), `IsStreaming`, `HasSelection`, `MatchCount`.
- **`StreamMark.AwAUI.MarkdownView`** (lower-level StreamMark component, implements `ISelectionHost`):
  - Props: `Markdown`, `Document` (`StreamingDocument?`), `Stream` (`MarkdownStream?`), `Services`, `Style`, `Theme` (`StreamMarkTheme?`), `ImageBaseUri`, `ImageMaxSize`, `IsTaskInteractionEnabled`, `Class`, `InlineStyle`.
  - Selection/Search/Navigation: `Selection` (`SelectionModel`), `SelectionController`, `Search` (`SearchModel`), `GetOutline()`, `ScrollToPoint(TextPoint)`, `ScrollToBlock(int)`, `ScrollToSourceOffset(int)`, `CaptureAnchor()` / `RestoreAnchor(ReadingAnchor)`.
- **`StreamMark.AwAUI.Extensions.MarkdownServices`**:
  - Init props: `Plugins` (`IReadOnlyList<IMarkdownPlugin>`), `Math` (`IMathRenderer?`), `Highlighter` (`ISyntaxHighlighter?`), `Diagrams` (`IReadOnlyList<IDiagramRenderer>`), `HtmlColors`, `Links` (`LinkPolicy`), `Sources` (`ISourceProvider?`), `ContextMenu` (true), `MenuText`, `CodeBlocks` (`CodeBlockOptions`), `Images` (`ImagePipeline`).
  - Factory methods: `CreateDocument()`, `CreateStream(StreamPacerOptions?, bool smooth = true, TimeSpan? fadeDuration = null)`, `CreateEntry(string, object?)`, `CreateDeferredEntry(string, object?)`.
  - Context providers: `MarkdownServices.Provide(services, child)`, `ProvideImageBaseUri(...)`, `ProvideImageMaxSize(...)`.
- **`StreamMark.AwAUI.MarkdownStream`**: `Push(string)`, `Complete()`, `Flush()`, `Dispose()`, `Document`, `State`, `RevealOptions`, `ShowCaret`, `Completed` event.
- **Plugins**:
  - `new AwA.Arc.MarkdownHighlightPlugin()` — Monarch syntax highlighting for code blocks.
  - `new StreamMark.Mermaid.MermaidPlugin(MermaidDiagramRenderer? renderer = null)` — registers Mermaid diagram renderer (`Name => "mermaid"`).
  - `new StreamMark.RaTeX.RaTeXPlugin(RaTeXMathRenderer? renderer = null)` — registers native KaTeX/RaTeX math layout & rendering.
- **Transcript virtualization**: `StreamMark.AwAUI.Transcript.TranscriptView` / `TranscriptPanel` / `MarkdownEntry` / `ContentEntry` exist for multi-entry chat transcripts.

---

## 3. `AwAUI.Arc.Editor.Controls` (`CodeEditor`, `DiffEditor`) & `Lsp`

### Assemblies & Namespaces

| NuGet Package | Assembly | Primary Namespaces |
|---|---|---|
| `AwAUI.Arc.Editor` | `AwA.Arc.Editor.dll` | `AwA.Arc.Editor` |
| `AwAUI.Arc.Editor.Controls` | `AwA.Arc.Editor.Controls.dll` | `AwA.Arc` |
| `AwAUI.Arc.Editor.Lsp` | `AwA.Arc.Editor.Lsp.dll` | `AwA.Arc.Editor.Lsp` |
| `AwAUI.Arc.Editor.Controls.Lsp` | `AwA.Arc.Editor.Controls.Lsp.dll` | `AwA.Arc` |

### Key Types & Signatures

- **`AwA.Arc.CodeEditor`** (`sealed class : Component`):
  - Core Props: `Document` (`EditorDocument?`, getter), `Text`, `LanguageId` (`"plaintext"`), `IsReadOnly`, `TabSize` (4), `InsertSpaces` (true), `WordWrap`, `ShowLineNumbers`, `LineNumbersMode`, `ShowMinimap` (true), `ShowCodeLens`, `ShowIndentGuides` (true), `SmoothScrolling`, `StickyScroll`, `BracketPairColorizationEnabled`, `HoverEnabled`, `QuickSuggestions`, `ColorDecorators` (true), `SemanticHighlighting` (true), `Borderless`, `FontSize` (13.5), `FontFamily`, `Class`, `InlineStyle`.
  - Callbacks & Events: `OnReady`, `OnTextChanged`/`TextChanged`, `OnCursorPositionChanged`/`CursorPositionChanged`, `OnCursorSelectionChanged`/`CursorSelectionChanged`, `OnUndoRedoStateChanged`/`UndoRedoStateChanged`, `GutterLineClicked`, `GitChangeClicked`, `TextFocusChanged`, `SuggestVisibilityChanged`, `ExternalWorkspaceEditHandler`, `ExternalCommandHandler`, `OnNavigateLocation`, `OnShowReferences`, `OnPeekLocations`.
  - Gutter & Git Decorations (for `git-gutter` / plugin slot parity):
    - `SetGitLineChanges(IReadOnlyList<CodeEditorGitLineChange>?)`, `ClearGitLineChanges()`, `GetGitLineChanges()`, where `CodeEditorGitLineChange(int StartLineNumber, int EndLineNumber, CodeEditorGitChangeKind Kind)`.
    - `ShowGlyphMargin`, `SetBreakpointMarkers(IReadOnlyList<CodeEditorBreakpointMarker>?)`, `SetDebugFrameMarker(CodeEditorDebugFrameMarker?)`.
    - Extensible gutter model: `CodeEditorGutter`, `CodeEditorGutterColumn`, `CodeEditorDecorationStyle`, `CodeEditorViewZone`, `CodeEditorGhostText`.
  - Editing & LSP Actions: `GetText()` / `SetText(string)`, `FocusEditor()`, `Undo()` / `Redo()`, `ShowFind()` / `ShowFindReplace()` / `CloseFind()`, `FoldAll()` / `UnfoldAll()` / `ToggleFoldAtCursor()`, `CaptureViewState()` / `RestoreViewState(CodeEditorViewState)`, `TriggerSuggestAsync()`, `ShowHoverAsync()`, `GoToDefinitionAsync(bool peek = false)`, `FindReferencesAsync()`, `TriggerCodeActionAsync()`, `TriggerRenameAsync()`, `RefreshInlayHintsAsync()`, `RefreshCodeLensesAsync()`, `TrimMemoryCaches()`.
- **`AwA.Arc.DiffEditor`** (`sealed class : Component`):
  - Props: `OriginalText`, `ModifiedText`, `LanguageId`, `RenderSideBySide` (true), `HideUnchangedRegions`, `IgnoreTrimWhitespace` (true), `IsReadOnly`, `FontSize` (13.5), `Class`, `InlineStyle`.
  - Events/Callbacks: `OnReady`, `OnModifiedTextChanged`, `OnDiffComputed` / `DiffComputed`.
  - Methods: `GoToNextDiff()`, `GoToPreviousDiff()`, `RevertChange(int? modifiedLineNumber = null)`, `ExpandAllUnchangedRegions()`, `ComputeDiffNow()`.
- **`AwA.Arc.CodeEditorLanguageClientExtensions`** (from `AwA.Arc.Editor.Controls.Lsp.dll`):
  - `editor.AttachLanguageClient(LanguageClient client, Uri documentUri, string? languageId = null)` → `IDisposable`
  - `document.AttachLanguageClient(LanguageClient client, Uri? documentUri = null, string? languageId = null)` → `ILspDocumentBinding`
  - Direct LSP requests on `EditorDocument`: `RequestDefinitionAsync`, `RequestCompletionsAsync`, `RequestHoverAsync`, `RequestSignatureHelpAsync`, `RequestCodeActionsAsync`, `RequestPrepareRenameAsync`, `RequestRenameAsync`, `RequestReferencesAsync`, `RequestDocumentSymbolsAsync`, `RequestFormattingAsync`, `RequestDiagnosticsAsync`, `GetDiagnostics(string? owner = null)`.
  - `AwA.Arc.Editor.Lsp.LanguageClient` exposes server capability flags (`IsRunning`, `SupportsCompletion`, `SupportsHover`, `SupportsDefinition`, `SupportsPullDiagnostics`, `NegotiatedPositionEncoding`, etc.) and `ShowMessage` / `LogMessage` events.

---

## 4. `AwAUI.Arc.Dock`

- **Assembly**: `AwA.Arc.Dock.dll` · **Namespace**: `AwA.Arc.Dock`
- **Registration**: Call **`ArcDockControls.Register()`** in `Application.Initialize()`.

### Key Types & Signatures

- **`DockLayout`** (`sealed class : Component`):
  - Props: `Workspace` (`DockWorkspace?`), `FloatingMode` (`DockFloatingMode.Overlay` default), `IsLocked`, `ShowDockIndicators` (true), `EmptyDocumentContent` (`Node?`), `OnActivePaneChanged` (`Action<DockPane?>?`), `OnLayoutChanged`, `DragSession`, `Class`, `Rest`.
  - Methods: `SaveLayout()` (JSON via NativeAOT-safe `DockJsonContext`), `LoadLayout(string json, Func<string, DockPane?>? paneFactory = null, IReadOnlyDictionary<string, DockPane>? existingPanes = null)`, `OpenPaneSwitcher(int initialIndex = 1)`, `ClosePaneSwitcher()`.
- **`DockWorkspace`** (`sealed class`):
  - Props: `Root` (`DockNode?`, settable), `DocumentArea` (`DockDocumentArea?`, **read-only**, resolved from tree), `Floats`, `LeftAutoHide`/`RightAutoHide`/`TopAutoHide`/`BottomAutoHide`, `ExpandedFlyout`, `ActivePaneId`, `ActivePane`, `MaximizedPaneId`, `IsMaximized`, `ActivationHistory`, `Version`.
  - Events: `Changed`, `ActivePaneChanged`, `PaneClosing` (cancellable), `PaneClosed`.
  - Operations: `BeginBatch()`, `DockPane(...)`, `DockPaneToEdge(...)`, `SplitGroup(...)`, `MovePane(...)`, `MoveGroup(...)`, `ReorderTab(...)`, `ResizeSplit(...)`, `ClosePane(...)`, `FloatPane(...)`, `FloatGroup(...)`, `RedockFloat(...)`, `AutoHidePane(...)`, `PinPane(...)`, `MaximizePane(...)`, `ToggleMaximizeGroup(...)`, `ActivatePane(...)`, `FindPane(id)`, `AllPanes()`, `AllGroups()`, `GetMruPanes()`, `Normalize()`, `Clear()`.
- **`DockPane`**: `new DockPane(string id, string title, Func<Node>? contentFactory = null)` or `new DockPane(id, title, Node? content)`. Props: `Id`, `Title`, `Icon` (`SvgDocument?`), `CanClose`, `CanFloat`, `CanAutoHide`, `CanMaximize`, `CanMove`, `CanDockAsDocument`, `IsPinned`, `IsDirty`, `IsModified`, `PreferredEdge`, `PreferredSize`, `Metadata` (`IDictionary<string, string>`).
- **Tree Nodes**: `DockGroup(DockGroupKind kind, params DockPane[] panes)`, `DockDocumentArea(DockNode? root)`, `DockSplit(DockOrientation orientation, params DockNode[] children)`.

---

## 5. `AwAUI.Arc.Terminal`

- **Assembly**: `AwA.Arc.Terminal.dll` · **Namespace**: `AwA.Arc.Terminal`
- **Registration**: Call **`ArcTerminalControls.Register()`** in `Application.Initialize()`.

### Key Types & Signatures

- **`TerminalView`** (`sealed class : Component`):
  - Props: `Backend` (`ITerminalBackend?`), `FontSize` (13f), `FontFamily`, `LineHeight` (1.25), `BoldIsBright`, `TextBlink` (true), `CustomGlyphs` (true), `MinimumContrastRatio` (1.0), `CursorBlink` (`TerminalCursorBlink.Program`), `UnfocusedCursorStyle` (`Hollow`), `CursorBarWidth` (2f), `CursorTextColor`, `HoveredLink` (`IReadOnlyList<CellSpan>?`), `LinkForeground`, `IsFocused`, `ImeCompositionText`, `Width` (720f), `Height` (400f), `Padding` (8f), `ShowHeader`, `ShowBorder` (true), `FillContainer`, `Class`, `Rest`.
  - Callbacks: `OnViewportSizeChanged` (`Action<int, int>?`), `OnData` (`Action<byte[]>?`), `OnTitleChanged` (`Action<string>?`), `OnBell` (`Action?`), `OnLinkClick` (`Action<string>?`).
  - Methods: `FocusTerminal()`, `HandleKeyInput(TerminalKeyEvent)` → `byte[]`, `UpdateImeComposition(string?)`, `CommitImeText(string)` → `byte[]`; exposes `RowCache`, `ActiveBackend`, `Metrics` (`CellMetrics`).
- **`ITerminalBackend : IDisposable`**:
  - Props: `Columns`, `Rows`, `Title`, `BracketedPasteMode`, `ApplicationCursorKeys`, `IsAlternateScreen`, `Palette` (`TerminalPalette`).
  - Events: `FrameChanged`, `Bell`, `TitleChanged`, `OutputReady`.
  - Methods: `Feed(ReadOnlySpan<byte>)`, `Feed(string)`, `Resize(int cols, int rows)`, `Reset()`, `Scroll(ViewportScroll)`, `Select(SelectionRequest)`, `ClearSelection()`, `GetSelectedText(TextFormat = Plain)`, `Search(string?)`, `NextMatch()`, `PreviousMatch()`, `EncodeKey(TerminalKeyEvent)`, `CaptureFrame()` → `FrameSnapshot`.
- **`ManagedVtBackend : ITerminalBackend`**: Built-in managed VT100/xterm backend (`new ManagedVtBackend(columns: 80, rows: 24, maxScrollback: 4000)`). For Octopus `Octopus.Terminal.AwAUI`, implement `ITerminalBackend` bridging `Octopus.Terminal` (`TerminalScreen`) + `Octopus.Terminal.MiniPty` directly to `TerminalView`!

---

## 6. `AwAUI.Arc.Video` & `AwAUI.Media`

### Assemblies & Namespaces

| NuGet Package | Assembly | Primary Namespaces | Notes |
|---|---|---|---|
| `AwAUI.Arc.Video` | `AwA.Arc.Video.dll` | `AwA.Arc.Video` | Call `ArcVideoControls.Register()`. Native backend is **macOS-only** (`MacAvVideoBackend`); Windows/Linux fall back to `SimulatedVideoBackend`. |
| `AwAUI.Media` | `AwAUI.Media.dll` | `AwAUI.Media` | Cross-platform `<Video>`, `<Audio>`, `AudioPlayer`, `MediaController`, `MediaSource`, `HeadlessMediaBackend`. |
| `AwAUI.Media.Desktop` | `AwAUI.Media.Desktop.dll` | `AwAUI.Media.Desktop` | `builder.UseMedia(Action<DesktopMediaOptions>?)`. **Gap**: `0.2.26` nuspec only pulls `AwAUI.Media.Linux`; add `AwAUI.Media.MacOS` / `AwAUI.Media.Win32` per OS/RID. |

### Key Types & Signatures

- **`AwAUI.Media.Video`** (`sealed class : Component`):
  - Props: `Source` (`MediaSource?` via `MediaSource.FromUri`/`FromFile`/`FromStream`), `Controller` (`MediaController?`), `CreationOptions`, `Backend`, `AutoPlay`, `Loop`, `Muted`, `Volume`, `PlaybackRate`, `Stretch` (`VideoStretch?`), `Poster` (`Bitmap?`), `ShowControls`, `SuppressNativeView`, `Width`, `Height`, `Class`, `Style`.
  - Callbacks: `OnStateChanged`, `OnPositionChanged`, `OnDurationChanged`, `OnBufferingChanged`, `OnVideoSizeChanged`, `OnTracksChanged`, `OnCompleted`, `OnError`.
- **`AwA.Arc.Video.VideoPlayer`** (`sealed class : Component`):
  - Props: `Player` (`IVideoPlayer?`), `Source` (`VideoSource?`: `UriVideoSource`/`BytesVideoSource`), `Poster`, `Title`, `TextTracks` (`IReadOnlyList<VideoTextTrack>?`, with `SrtParser`/`WebVttParser`), `Stretch` (`VideoStretchMode`), `Width` (680f), `Height` (382f), `ShowControls` (true), `IsLooping`, `CaptionFontScale`, `CaptionBackgroundOpacity`, `OnStateChanged`, `Class`.
  - Methods: `Play()`, `Pause()`, `Seek(TimeSpan, VideoSeekMode = Accurate)`, `NextChapter()`, `PreviousChapter()`, `SelectCaptionTrack(int)`.

---

## 7. `AwAUI.WebView` (`AutoFreezeOnOverlay`)

- **Assemblies**: `AwAUI.WebView.dll`, `AwAUI.WebView.Desktop.dll` (+ platform `AwAUI.WebView.{MacOS,Win32,Linux}`)
- **Namespaces**: `AwAUI.WebView`, `AwAUI.WebView.Desktop`
- **Bootstrap**: `AwAppBuilder.Create()...UseWebView(Action<DesktopWebViewOptions>? configure = null)`

### Key Types & Signatures

- **`AwAUI.WebView.WebView`** (`sealed class : Component`):
  - Props: **`AutoFreezeOnOverlay`** (`bool`, default **`true`** — automatically snapshots & hides native child view when overlays/portals/menus open!), `SuppressNativeView`, `Source` (`Uri?`), `Html` (`string?`), `HtmlBaseUri` (`Uri?`), `ZoomFactor` (`double?`), `Controller` (`WebViewController?`), `CreationOptions` (`WebViewCreationOptions?`), `Backend` (`WebViewBackend?`), `Width`, `Height`, `Class`, `Style`, `Id`, `AriaLabel`, `TabIndex`.
  - Callbacks: `OnStateChanged`, `OnInitializationFailed`, `OnNavigationStarting`, `OnNavigationCompleted`, `OnWebMessageReceived`, `OnNewWindowRequested`, `OnPermissionRequested`, `OnScriptDialogRequested`, `OnDownloadRequested`, `OnProcessTerminated`, `OnTitleChanged`.
  - Methods: `EffectiveController`, `CaptureSnapshotAsync(CancellationToken ct = default)` → `Task<Bitmap?>`.
- **Resource & Cookie APIs**: `StaticFolderResourceHandler`, `EmbeddedAssemblyResourceHandler`, `WebViewCookieManager`, `HeadlessWebViewBackend` (for CI tests).

---

## 8. `AwAUI.Arc.Mobile` (Metadata Scan)

- **Package / Assembly**: `AwAUI.Arc.Mobile 0.1.15` → `AwA.Arc.Mobile.dll` · **Namespace**: `AwA.Arc.Mobile`
- **Registration**: Call **`ArcMobileControls.Register()`** in mobile `Application.Initialize()`.
- **Navigation & Layout**:
  - `Page` (`Title`, `Header`, `Footer`, `Overlay`, `SafeAreaTop`, `SafeAreaBottom`, `KeyboardInset`, `KeyboardSource: KeyboardInsetSource?`, `Scrollable`, `Children`)
  - `NavigationStack` (`Root`, `IsSwipeBackEnabled`, `Push(Node)`, `Pop()`, `PopToRoot()`, `CanGoBack`, `Depth`, `Top`, `OnNavigated`/`Navigated`)
  - `Navbar` (`Title`, `Subtitle`, `LargeTitle`, `ShowBackButton`, `BackLabel`, `OnBack`, `Leading`, `Trailing`)
  - `Tabbar` (`Items: IReadOnlyList<TabbarItem>?`, `ActiveId`, `DefaultActiveId`, `ActiveIdChanged`), `Toolbar`, `SideDrawer`
  - `MobileBackNavigation` (`Register(MobileBackPriority, Func<bool>)`, `DispatchBack()`)
- **Touch Controls & Overlays**:
  - `Sheet` (`Open`, `OpenChanged`, `Title`, `Detents: double[]?`, `ActiveDetentIndex`, `ShowGrabber`, `DismissOnBackdrop`, `SnapTo(int)`, `Expand()`, `Collapse()`)
  - `ModalPage`, `ActionSheet`, `Dialog`, `BannerNotification`, `Toast`
  - `SwipeableRow` (`LeadingActions`, `TrailingActions`, `AllowFullSwipe`, `OnActionInvoked`, `OpenLeading()`, `OpenTrailing()`, `Close()`)
  - `PullToRefresh`, `InfiniteScroll`, `CarouselPager`, `ListGroup` / `ListItem` / `ListCell`
  - Inputs: `Button`, `IconButton`, `TextField`, `TextArea`, `Searchbar`, `PinInput`, `Switch`, `Checkbox`, `Radio`, `RadioCard`/`RadioCards`, `Segmented`, `TouchSlider`, `NumberStepper`, `Picker`, `WheelPicker`, `DateWheelPicker`
  - Platform hooks: `Haptics` (`IHapticsPlatform`), `TextEditMenu` (`ITextEditMenuPlatform`).

---

## 9. `Octopus.Localization.Generator` (UI-Agnostic Compile-Time `.xlf` Generator)

- **Project**: `src/Octopus.Localization.Generator/Octopus.Localization.Generator.csproj` (`netstandard2.0`, `IIncrementalGenerator`, zero reflection, NativeAOT-safe).
- **Attribute**: `[Octopus.Localization.LanguageCatalog]` (auto-emitted via `RegisterPostInitializationOutput`; optional `SourceLanguage`, `DefaultLanguage`, `ResourceClassName`). Also accepts `TKCode.Arc.Localization.LanguageCatalogAttribute` during migration.
- **Generated API** (e.g. `AppLangResources` from `AppLangResourceKind`):
  - `Get(AppLangResourceKind key)` — lock-free O(1) array lookup via `volatile` immutable state snapshot.
  - `Get(AppLangResourceKind key, string language)` — explicit-language lookup with source-language fallback.
  - `Format(AppLangResourceKind key, params object?[] args)` — formats with `CurrentCulture`.
  - `Format(AppLangResourceKind key, string language, params object?[] args)`
  - `CurrentLanguage`, `CurrentCulture`, `SourceLanguage`, `SupportedLanguages`
  - `SetLanguage(string language)` / `TrySetLanguage(string? language)` — BCP 47 normalization (`zh_cn` → `zh-CN`), parent & prefix fallback (`zh` → `zh-CN`), deduplicated `LanguageChanged` (`EventHandler<string>?`) raised outside lock.
- **Compile-Time Diagnostics**:
  - `OCTOL101` (Error): Missing `<unit id>` in an `.xlf` file (equivalent to legacy `ARCF021`), reported at the missing enum member.
  - `OCTOL102` (Error): Missing `<source>` or `<target>` element inside `<unit>`.
  - `OCTOL103` (Error): Invalid/malformed `.xlf` XML.
  - `OCTOL104` (Error): No `.xlf` files matched a `[LanguageCatalog]` enum.
  - `OCTOL105` (Warning): Duplicate `<unit id>` in `.xlf`.
  - `OCTOL106` (Warning): Unknown/orphan `<unit id>` not present in the enum.
- **Verification**: `tests/Octopus.Localization.Generator.Tests` passes 12/12 tests in Release, including live compilation of all 3,199 `AppLangResourceKind` units and all 1,579 `MobileLangResourceKind` units with 0 diagnostics.

---

## 10. NativeAOT Verification (`tools/awaui-poc`, `osx-arm64`)

| Check | Command | Result |
|---|---|---|
| Markup static check | `awaui check tools/awaui-poc` | **PASS** (0 diagnostics) |
| Release JIT build | `dotnet build tools/awaui-poc/Octopus.AwAUI.Poc.csproj -c Release` | **PASS** (0 warnings, 0 errors, ~0.19s) |
| NativeAOT publish | `dotnet publish tools/awaui-poc/Octopus.AwAUI.Poc.csproj -c Release -r osx-arm64 -p:NativeAot=true` | **PASS** (**16.08s**, **0 IL2xxx / IL3xxx / CS / AW warnings**) |
| Binary size (`osx-arm64`, stripped) | `tools/awaui-poc/bin/Release/net11.0/osx-arm64/publish/Octopus.AwAUI.Poc` | **37,399,184 bytes (~35.7 MiB / 36 MB)** (includes Desktop, DevTools, WebView, Media, Arc, Geist/GeistMono fonts, StreamMark+Mermaid+RaTeX, Editor+LSP, Dock, Terminal, Video, Localization) |
| macOS minimum OS stamp | `otool -l .../Octopus.AwAUI.Poc \| grep -A 4 LC_BUILD_VERSION` | **`minos 13.0`** (verified with `Directory.Build.targets` Swift compat shim) |

### Recommended `Directory.Packages.props` Additions for Wave 2

When Wave 2 wires real multi-OS desktop heads (`Octopus.App`), add these `0.2.26` platform backend packages to `Directory.Packages.props` and reference them conditionally by OS / `RuntimeIdentifier`:

- `AwAUI.Desktop.macOS`, `AwAUI.Desktop.Windows`, `AwAUI.Desktop.Linux`
- `AwAUI.Media.MacOS`, `AwAUI.Media.Win32`, `AwAUI.Media.Linux`
- `AwAUI.WebView.MacOS`, `AwAUI.WebView.Win32`, `AwAUI.WebView.Linux`

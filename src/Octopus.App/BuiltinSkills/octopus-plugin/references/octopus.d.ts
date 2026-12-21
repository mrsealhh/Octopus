// Official TypeScript definitions for the Octopus Plugin Host SDK (API v0).
// Place a /// <reference path=".../octopus.d.ts" /> or include in tsconfig.json for full editor type checking.

declare module 'octopus' {
  export interface Disposable {
    dispose(): void;
  }

  export type EventListener<T> = (listener: (event: T) => void) => Disposable;

  export interface Memento {
    get<T = unknown>(key: string, fallback?: T): Promise<T | undefined>;
    set(key: string, value: unknown): Promise<void>;
    delete(key: string): Promise<void>;
    keys(): Promise<string[]>;
  }

  export interface PluginContext {
    readonly id: string;
    readonly version: string;
    readonly pluginPath: string;
    readonly dataPath: string;
    readonly tmpPath: string;
    readonly subscriptions: Disposable[];
    readonly globalState: Memento;
    projectState(projectId: string): Memento;
    readonly log: Console;
  }

  export const env: Readonly<{
    readonly appVersion: string;
    readonly apiVersion: number;
    readonly engineVersion: string;
    readonly platform: 'macos' | 'windows' | 'linux';
    readonly language: string;
    readonly isDev: boolean;
    readonly capabilities: readonly string[];
    hasCapability(name: string): boolean;
    onDidChangeLanguage: EventListener<string>;
  }>;

  export const l10n: Readonly<{
    t(key: string, args?: Record<string, string | number>): string;
  }>;

  export const permissions: Readonly<{
    has(permission: string): boolean;
    request(permission: string, reason?: string): Promise<boolean>;
    onDidChange: EventListener<void>;
  }>;

  export const commands: Readonly<{
    register(id: string, handler: (...args: unknown[]) => unknown): Disposable;
    execute<T = unknown>(id: string, ...args: unknown[]): Promise<T>;
    list(): Promise<string[]>;
  }>;

  export const config: Readonly<{
    get<T = unknown>(key: string): T | undefined;
    set(key: string, value: unknown): Promise<void>;
    runCommand(key: string): Promise<{ exitCode: number; stdout: string; stderr: string; timedOut: boolean; elapsedMs: number }>;
    onDidChange: EventListener<{ key?: string }>;
  }>;

  export interface UiNode {
    t: string;
    k?: string;
    p?: Record<string, unknown>;
    c?: UiNode[];
  }

  export interface CommonUiProps {
    key?: string;
    visible?: boolean;
    disabled?: boolean;
    width?: number | 'fill';
    height?: number | 'fill';
    minWidth?: number;
    maxWidth?: number;
    minHeight?: number;
    maxHeight?: number;
    grow?: number;
    alignSelf?: 'start' | 'center' | 'end' | 'stretch';
    opacity?: number;
    cursor?: 'default' | 'pointer' | 'text' | 'move' | 'crosshair';
    margin?: number | [number, number];
    padding?: number | [number, number];
    tooltip?: string;
  }

  export interface FlexProps extends CommonUiProps {
    gap?: number;
    align?: 'start' | 'center' | 'end' | 'stretch';
    justify?: 'start' | 'center' | 'end' | 'between';
    wrap?: boolean;
    background?: 'surface' | 'surfaceMuted' | 'surfaceRaised' | string;
    border?: 'subtle' | 'default' | 'strong' | string;
    radius?: number;
    onClick?: () => void;
    command?: string;
    args?: unknown[];
  }

  export interface ButtonProps extends CommonUiProps {
    label?: string;
    icon?: string;
    variant?: 'primary' | 'secondary' | 'ghost' | 'danger';
    size?: 'sm' | 'md' | 'lg';
    loading?: boolean;
    onClick?: () => void;
    command?: string;
    args?: unknown[];
  }

  export interface ServerRackUnitProps {
    id: string;
    name: string;
    role?: string;
    kind?: 'server' | 'switch' | 'storage';
    size?: 1 | 2;
    load?: number;
    memory?: number;
    network?: number;
    status?: 'healthy' | 'error' | 'restarting';
    issue?: string;
    uptimeDays?: number;
  }

  export interface ServerRackProps extends CommonUiProps {
    title?: string;
    location?: string;
    openUnitId?: string | null;
    defaultOpenUnitId?: string | null;
    autoOpenFault?: boolean;
    restartDurationMs?: number;
    speed?: number;
    isPaused?: boolean;
    accentColor?: string;
    label?: string;
    hintText?: string;
    units?: ServerRackUnitProps[];
    onOpenUnitChange?: (unitId: string | null) => void;
    onPowerCycle?: (unitId: string) => void;
    onUnitStatusChange?: (unitId: string, status: string) => void;
  }

  export interface CanvasPointerEvent {
    x: number;
    y: number;
    width: number;
    height: number;
    button?: 'left' | 'right' | 'middle';
  }

  export interface CanvasProps extends CommonUiProps {
    coords?: 'pixels' | 'relative';
    ops?: CanvasDrawOp[];
    onClick?: (e: CanvasPointerEvent) => void;
    onHover?: (e: CanvasPointerEvent) => void;
  }

  export interface TreeNodeAction {
    icon?: string;
    tooltip?: string;
    command?: string;
    args?: unknown[];
    onClick?: () => void;
  }

  export interface TreeNodeItem {
    id: string;
    title: string;
    icon?: string;
    detail?: string;
    subtitle?: string;
    badge?: string;
    color?: 'default' | 'accent' | 'success' | 'warning' | 'danger' | string;
    trailing?: TreeNodeAction[];
    tooltip?: string;
    expanded?: boolean;
    children?: TreeNodeItem[];
  }

  export const ui: Readonly<{
    node(type: string, props?: Record<string, unknown>, children?: UiNode[]): UiNode;
    state<T>(initial: T): { get(): T; set(value: T): void };
    column(props?: FlexProps, children?: UiNode[]): UiNode;
    row(props?: FlexProps, children?: UiNode[]): UiNode;
    grid(props?: CommonUiProps & { columns?: number; gap?: number }, children?: UiNode[]): UiNode;
    stack(props?: CommonUiProps, children?: UiNode[]): UiNode;
    scroll(props?: CommonUiProps, child?: UiNode): UiNode;
    card(props?: CommonUiProps & { title?: string; description?: string; onClick?: () => void; command?: string }, children?: UiNode[]): UiNode;
    section(props?: CommonUiProps & { title?: string; icon?: string; badge?: string; color?: string; expanded?: boolean; onToggle?: (expanded: boolean) => void }, children?: UiNode[]): UiNode;
    toolbar(props?: FlexProps, children?: UiNode[]): UiNode;
    tabs(props?: CommonUiProps & { tabs?: Array<{ id: string; title: string }>; selected?: string; onSelect?: (id: string) => void }, content?: UiNode): UiNode;
    split(props?: CommonUiProps & { direction?: 'horizontal' | 'vertical'; sizes?: number[] }, children?: UiNode[]): UiNode;
    divider(): UiNode;
    spacer(): UiNode;
    text(value: string, props?: CommonUiProps & { variant?: 'title' | 'heading' | 'body' | 'caption' | 'mono'; color?: string; align?: 'start' | 'center' | 'end'; selectable?: boolean; truncate?: boolean }): UiNode;
    markdown(source: string, props?: CommonUiProps): UiNode;
    code(source: string, props?: CommonUiProps & { language?: string }): UiNode;
    icon(ref: string, props?: CommonUiProps & { size?: 'xs' | 'sm' | 'md' | 'lg' | number; color?: string }): UiNode;
    avatar(props?: CommonUiProps & { name?: string; size?: 'xs' | 'sm' | 'md' | 'lg' | number; color?: string; icon?: string }): UiNode;
    image(src: string, props?: CommonUiProps): UiNode;
    qrCode(value: string, props?: CommonUiProps & { size?: number }): UiNode;
    badge(text: string, props?: CommonUiProps & { color?: 'default' | 'accent' | 'success' | 'warning' | 'danger' }): UiNode;
    kbd(keys: string | string[], props?: CommonUiProps): UiNode;
    progress(props?: CommonUiProps & { value?: number; max?: number; label?: string; level?: 'default' | 'accent' | 'success' | 'warning' | 'danger'; tone?: string; height?: number; indeterminate?: boolean }): UiNode;
    spinner(props?: CommonUiProps & { size?: number }): UiNode;
    skeleton(props?: CommonUiProps): UiNode;
    alert(props?: CommonUiProps & { title?: string; description?: string; kind?: 'info' | 'success' | 'warning' | 'danger'; icon?: string; actions?: Array<{ label: string; onClick?: () => void; command?: string }> }): UiNode;
    emptyState(props?: CommonUiProps & { title?: string; description?: string; icon?: string }): UiNode;
    link(props?: CommonUiProps & { label: string; href?: string; onClick?: () => void }): UiNode;
    tooltip(props: { text: string }, child: UiNode): UiNode;
    meter(props?: CommonUiProps & { value: number; max?: number; label?: string; level?: string }): UiNode;
    ring(props?: CommonUiProps & { value: number; min?: number; max?: number; label?: string; detail?: string; level?: string; size?: 'sm' | 'md' | 'lg' | number }): UiNode;
    countdown(props?: CommonUiProps & { to?: number; label?: string }): UiNode;
    relativeTime(props?: CommonUiProps & { at?: number }): UiNode;
    stat(props?: CommonUiProps & { label: string; value: string; detail?: string; delta?: string; color?: string; level?: string }): UiNode;
    barChart(props?: CommonUiProps & Record<string, unknown>): UiNode;
    lineChart(props?: CommonUiProps & Record<string, unknown>): UiNode;
    sparkline(props?: CommonUiProps & { values: number[]; secondaryValues?: number[]; labels?: string[]; color?: string; secondaryColor?: string; level?: string; min?: number; max?: number; threshold?: number; unit?: string; area?: boolean; curve?: string; height?: number; interactive?: boolean }): UiNode;
    jsonView(props?: CommonUiProps & { value: unknown }): UiNode;
    canvas(props?: CanvasProps): UiNode;
    button(props: ButtonProps): UiNode;
    iconButton(props: ButtonProps): UiNode;
    input(props?: CommonUiProps & { label?: string; value?: string; rev?: string | number; placeholder?: string; onChange?: (value: string) => void; onSubmit?: (value: string) => void }): UiNode;
    textarea(props?: CommonUiProps & { label?: string; value?: string; rev?: string | number; placeholder?: string; rows?: number; onChange?: (value: string) => void }): UiNode;
    password(props?: CommonUiProps & { label?: string; value?: string; rev?: string | number; onChange?: (value: string) => void }): UiNode;
    search(props?: CommonUiProps & { value?: string; rev?: string | number; placeholder?: string; onChange?: (value: string) => void }): UiNode;
    numberField(props?: CommonUiProps & { label?: string; value?: number; rev?: string | number; min?: number; max?: number; step?: number; onChange?: (value: number) => void }): UiNode;
    select(props?: CommonUiProps & { label?: string; value?: string; rev?: string | number; options?: Array<{ value: string; label: string; description?: string }>; onChange?: (value: string) => void }): UiNode;
    combobox(props?: CommonUiProps & { label?: string; value?: string; rev?: string | number; options?: Array<{ value: string; label: string; description?: string }>; onChange?: (value: string) => void }): UiNode;
    checkbox(props?: CommonUiProps & { label?: string; description?: string; value?: boolean; rev?: string | number; onChange?: (value: boolean) => void }): UiNode;
    switch(props?: CommonUiProps & { label?: string; description?: string; value?: boolean; rev?: string | number; onChange?: (value: boolean) => void }): UiNode;
    radioGroup(props?: CommonUiProps & { value?: string; rev?: string | number; options?: Array<{ value: string; label: string }>; onChange?: (value: string) => void }): UiNode;
    segmented(props?: CommonUiProps & { value?: string; rev?: string | number; options?: Array<{ value: string; label: string }>; onChange?: (value: string) => void }): UiNode;
    slider(props?: CommonUiProps & { value?: number; rev?: string | number; min?: number; max?: number; step?: number; onChange?: (value: number) => void }): UiNode;
    datePicker(props?: CommonUiProps & { value?: string; rev?: string | number; onChange?: (value: string) => void }): UiNode;
    tagInput(props?: CommonUiProps & { value?: string[]; rev?: string | number; onChange?: (value: string[]) => void }): UiNode;
    pathPicker(props?: CommonUiProps & { label?: string; value?: string; rev?: string | number; folder?: boolean; onChange?: (value: string) => void }): UiNode;
    form(props?: FlexProps, children?: UiNode[]): UiNode;
    field(props?: FlexProps, children?: UiNode[]): UiNode;
    list(props?: CommonUiProps & { items?: Array<Record<string, unknown>>; selected?: string; rev?: string | number; emptyText?: string; onSelect?: (id: string) => void; onActivate?: (id: string) => void }): UiNode;
    tree(props?: CommonUiProps & { items?: TreeNodeItem[]; selected?: string; expandedIds?: string[]; emptyText?: string; onSelect?: (id: string) => void; onActivate?: (id: string) => void; onExpand?: (id: string) => void; onCollapse?: (id: string) => void }): UiNode;
    table(props?: CommonUiProps & { columns?: Array<Record<string, unknown>>; rows?: Array<Record<string, unknown>>; emptyText?: string; caption?: string; cellPadding?: number; activateOnClick?: boolean; onSelect?: (id: unknown) => void; onActivate?: (id: unknown) => void; onSort?: (key: string, direction: string) => void }): UiNode;
    serverRack(props?: ServerRackProps): UiNode;
    menu(props: { items: Array<Record<string, unknown>> }, child: UiNode): UiNode;
    popover(props: CommonUiProps, trigger: UiNode, content: UiNode): UiNode;
    toast(message: string, options?: { kind?: 'info' | 'success' | 'warning' | 'danger' | 'error'; durationMs?: number; persistent?: boolean; id?: string; actions?: Array<{ label: string; command?: string; onClick?: () => void }> }): void;
    confirm(options: { title: string; message?: string; confirmLabel?: string; cancelLabel?: string; danger?: boolean }): Promise<boolean>;
    prompt(options: { title: string; message?: string; placeholder?: string; defaultValue?: string; validate?: (value: string) => string | undefined }): Promise<string | undefined>;
    pick<T extends { id: string; label: string; description?: string }>(items: T[], options?: { title?: string; placeholder?: string }): Promise<T | undefined>;
    /**
     * Opens a modal dialog backed by a plugin UI tree.
     * - `width`: optional panel width in px (clamped to 320–1600), overriding the `size` preset width.
     * - `height`: optional explicit content height in px (clamped to 240–1600), sizing the content host even when content is short.
     * - `maxHeight`: optional maximum content height in px (clamped to 240–1600, default 640); when both `height` and `maxHeight` are given, `height` is capped by `maxHeight`.
     */
    showDialog<T = unknown>(options: { title: string; size?: 'sm' | 'md' | 'lg'; width?: number; height?: number; maxHeight?: number; render: (dialog: { close(result?: T): void; invalidate(): void }) => UiNode }): Promise<T | undefined>;
    withProgress<T>(options: { title: string; cancellable?: boolean }, task: (progress: { report(value?: number, message?: string): void; signal: AbortSignal }) => Promise<T>): Promise<T>;
  }>;

  export interface IndicatorHandle extends Disposable {
    onClick?: () => void;
    popover?: { render(): UiNode };
    update(state: { visible?: boolean; icon?: string; text?: string; level?: 'default' | 'accent' | 'success' | 'warning' | 'danger' | 'muted'; tooltip?: string }): void;
  }

  export const indicators: Readonly<{
    create(id: string): IndicatorHandle;
  }>;

  export const statusBar: Readonly<{
    create(id: string): IndicatorHandle;
  }>;

  export interface ComposerSnowEffect {
    enabled?: boolean;
    density?: number;
    fallSpeed?: number;
    driftHeight?: number;
    skyHeight?: number;
    frostIntensity?: number;
    wind?: number;
    opacity?: number;
    snowColor?: string;
    frostColor?: string;
  }

  export interface ThemeDefinition {
    name?: string;
    appearance?: 'light' | 'dark';
    accent?: string;
    corners?: number;
    density?: 'compact' | 'standard' | 'comfortable';
    fontScale?: number;
    colors?: Record<string, string>;
    workbench?: Record<string, string>;
    controls?: Record<string, Record<string, string>>;
    terminal?: { foreground?: string; background?: string; cursor?: string; selection?: string; ansi?: string[] };
    syntax?: Record<string, string>;
    app?: Record<string, string>;
    fonts?: { ui?: string; mono?: string };
    chrome?: Record<string, unknown>;
    effects?: {
      inputGlow?: Record<string, unknown>;
      chromeGlow?: Record<string, unknown>;
      ambientGrid?: { pattern?: 'grid' | 'dots'; opacity?: number };
      hudCorners?: boolean;
      glass?: Record<string, unknown>;
      mascot?: Record<string, unknown>;
      composerSnow?: ComposerSnowEffect;
    };
  }

  export const theme: Readonly<{
    readonly current: { appearance: 'light' | 'dark' };
    onDidChange: EventListener<{ appearance: 'light' | 'dark' }>;
    register(id: string, definition: ThemeDefinition): Disposable;
    setOverrides(partial: ThemeDefinition): Disposable;
  }>;

  export type OverlayAnchor = 'composer.above' | 'composer.inside' | 'composer.border' | 'workspace.background';

  export type CanvasDrawOp =
    | { op: 'circle'; x: number; y: number; radius: number; fill?: string; stroke?: string; strokeWidth?: number; opacity?: number }
    | { op: 'rect'; x: number; y: number; width: number; height: number; radius?: number; fill?: string; stroke?: string; strokeWidth?: number; opacity?: number }
    | { op: 'line'; x1: number; y1: number; x2: number; y2: number; color: string; strokeWidth?: number; opacity?: number }
    | { op: 'path'; d: string; fill?: string; stroke?: string; strokeWidth?: number; opacity?: number }
    | { op: 'linearGradientRect'; x: number; y: number; width: number; height: number; radius?: number; x0?: number; y0?: number; x1?: number; y1?: number; stops: Array<{ color: string; offset: number }>; opacity?: number }
    | { op: 'radialGlow'; x: number; y: number; radius: number; color: string; opacity?: number }
    | { op: 'text'; x: number; y: number; text: string; color?: string; fontSize?: number; bold?: boolean; align?: 'left' | 'center' | 'right'; opacity?: number }
    | { op: 'arc'; x: number; y: number; radius: number; startAngle: number; sweepAngle: number; stroke?: string; strokeWidth?: number; fill?: string; opacity?: number };

  export type OverlayLayerSpec =
    | {
        kind: 'particles';
        shape?: 'circle' | 'snowflake' | 'petal' | 'rain' | 'spark' | 'star';
        count?: number;
        colors?: string[];
        minSize?: number;
        maxSize?: number;
        speed?: number;
        wind?: number;
        sway?: number;
        bandHeight?: number;
        opacity?: number;
        accelerateOnAgentWorking?: boolean;
      }
    | {
        kind: 'gradientBorder';
        colors: string[];
        thickness?: number;
        glow?: number;
        animated?: boolean;
        speed?: number;
        opacity?: number;
      }
    | {
        kind: 'canvas';
        coords?: 'pixels' | 'relative';
        ops: CanvasDrawOp[];
        opacity?: number;
      };

  export interface OverlaySpec {
    anchor?: OverlayAnchor;
    enabled?: boolean;
    opacity?: number;
    zIndex?: number;
    layers: OverlayLayerSpec[];
  }

  export interface OverlayHandle extends Disposable {
    update(spec: OverlaySpec): void;
  }

  export const overlays: Readonly<{
    register(id: string, spec: OverlaySpec): OverlayHandle;
  }>;

  export interface ComposerSlashContext {
    itemId: string;
    projectId: string;
    projectPath: string;
    inputText: string;
    command: string;
  }

  export interface ComposerSlashResult {
    insertText?: string;
    replaceText?: string;
    clearInput?: boolean;
  }

  export interface WillSendPromptEvent {
    itemId: string;
    agentId: string;
    projectId: string | null;
    projectPath: string | null;
    prompt: string;
  }

  export interface WillSendPromptResult {
    prompt?: string;
    appendContext?: string;
    cancel?: boolean;
    reason?: string;
  }

  export const composer: Readonly<{
    createAction(id: string): IndicatorHandle;
    registerSlashCommand(id: string, handler: (ctx: ComposerSlashContext) => string | ComposerSlashResult | void | Promise<string | ComposerSlashResult | void>): Disposable;
    onWillSendPrompt(listener: (ev: WillSendPromptEvent) => WillSendPromptResult | void | Promise<WillSendPromptResult | void>): Disposable;
  }>;

  export interface TimelineContext {
    role: 'assistant' | 'user';
    text: string;
    agentId?: string;
    agentName?: string;
  }

  export interface TimelineCardHandle extends Disposable {
    refresh(): void;
  }

  export const timeline: Readonly<{
    registerAction(
      id: string,
      handlerOrOptions:
        | ((ctx: TimelineContext) => void | { render(): UiNode } | Promise<void | { render(): UiNode }>)
        | { onClick?: (ctx: TimelineContext) => void | Promise<void>; popover?: { render(): UiNode } | ((ctx: TimelineContext) => { render(): UiNode } | Promise<{ render(): UiNode }>) },
    ): Disposable;
    registerCard(
      id: string,
      impl:
        | ((ctx: TimelineContext) => UiNode | { render(): UiNode; dispose?(): void } | null | undefined | Promise<UiNode | { render(): UiNode; dispose?(): void } | null | undefined>)
        | { render(ctx: TimelineContext): UiNode | { render(): UiNode; dispose?(): void } | null | undefined | Promise<UiNode | { render(): UiNode; dispose?(): void } | null | undefined> },
    ): TimelineCardHandle;
  }>;

  export const app: Readonly<{
    readonly state: { focused: boolean; visible: boolean; idleSeconds: number; appearance: 'light' | 'dark'; language: string; projectId?: string };
    onDidChangeState: EventListener<{ focused: boolean; visible: boolean; idleSeconds: number; appearance: 'light' | 'dark'; language: string; projectId?: string }>;
    onDidWake: EventListener<void>;
  }>;

  export interface WebviewHandle {
    readonly isSupported: boolean;
    postMessage(message: unknown): void;
    onDidReceiveMessage: EventListener<unknown>;
    asWebviewUri(relativePath: string): string;
  }

  export interface ViewContext {
    readonly instanceId: string;
    readonly project?: Record<string, unknown>;
    readonly state?: unknown;
    readonly webview?: WebviewHandle;
    invalidate(): void;
    saveState(): void;
    setTitle(title: string): void;
    setIcon(icon: string): void;
    setBadge(badge: string | number | null): void;
    setDirty(dirty: boolean): void;
    readonly visible: boolean;
    onDidChangeVisibility: EventListener<boolean>;
    readonly size: { class: 'compact' | 'regular' | 'wide'; width: number; height: number };
    onDidResize: EventListener<{ class: 'compact' | 'regular' | 'wide'; width: number; height: number }>;
    onDidFocus: EventListener<void>;
  }

  export interface FileDocument {
    readonly path: string;
    readonly name: string;
    readonly size: number;
    readonly isBinary: boolean;
    readText(options?: { encoding?: string }): Promise<string>;
    readBytes(offset?: number, length?: number): Promise<Uint8Array>;
    writeText(text: string): Promise<void>;
    writeBytes(bytes: Uint8Array): Promise<void>;
    onDidChangeOnDisk: EventListener<{ path: string; size: number }>;
    onDidRename: EventListener<{ oldPath: string; newPath: string }>;
  }

  export interface SlotContext {
    readonly instanceId: string;
    readonly slot: string;
    readonly projectId?: string | null;
    readonly projectPath?: string | null;
    readonly filePath?: string | null;
    readonly itemId?: string | null;
    invalidate(): void;
  }

  export interface SlotHandle extends Disposable {
    refresh(): void;
  }

  export const views: Readonly<{ register(id: string, provider: { open(ctx: ViewContext): unknown }): Disposable }>;
  export const editors: Readonly<{ register(id: string, provider: { open(doc: FileDocument, ctx: ViewContext): unknown }): Disposable }>;
  export const panels: Readonly<{ register(id: string, provider: { open(ctx: ViewContext): unknown }): Disposable; setBadge(id: string, text?: string | null, options?: { color?: string; tooltip?: string }): void; open(id: string): Promise<void> }>;
  export const slots: Readonly<{
    register(
      id: string,
      impl:
        | ((ctx: SlotContext) => UiNode | { render(): UiNode; dispose?(): void } | null | undefined | Promise<UiNode | { render(): UiNode; dispose?(): void } | null | undefined>)
        | { render(ctx: SlotContext): UiNode | { render(): UiNode; dispose?(): void } | null | undefined | Promise<UiNode | { render(): UiNode; dispose?(): void } | null | undefined>; dispose?(): void },
    ): SlotHandle;
  }>;
  export const sidebar: Readonly<{ registerSection(id: string, provider: Record<string, unknown>): Disposable; registerLayout(id: string, provider: Record<string, unknown>): Disposable }>;
  export const workspace: Readonly<{ openView(id: string, options?: { state?: unknown; title?: string }): Promise<void>; openFile(path: string, options?: { line?: number; column?: number; length?: number }): Promise<string | null> }>;
  export interface AuthorizedRootInfo {
    kind: 'picked' | 'external' | string;
    root: string;
    access: 'readwrite';
  }

  export interface CreateProjectInAuthorizedRootOptions {
    parentDir: string;
    relativeDir: string;
    name: string;
    idempotencyKey: string;
  }

  export interface CreateProjectInAuthorizedRootResult {
    projectId: string;
    path: string;
    name: string;
    created: boolean;
  }

  export interface BotTemplateInfo {
    id: string;
    name: string;
    englishName: string;
    description: string;
    color: string;
    icon: string;
  }

  export interface BindBotToProjectOptions {
    projectId: string;
    idempotencyKey: string;
    botId?: string;
    create?: {
      templateId: string;
      name?: string;
      agentId?: string;
      color?: string;
    };
    channel?: {
      bindingId?: string;
      providerId: string;
      displayName?: string;
      accountId?: string;
      permission?: 'read_only' | 'ask';
      dailyTurnLimit?: number;
    };
  }

  export interface BindBotToProjectResult {
    bindingId: string;
    botId: string;
    projectId: string;
    workingDirectory: string;
    channelBindingId?: string;
    created: boolean;
  }

  export const projects: Readonly<{
    readonly current: Record<string, unknown> | undefined;
    onDidChangeCurrent: EventListener<Record<string, unknown> | null>;
    onDidChangeProjects: EventListener<Record<string, unknown>[]>;
    all(): Promise<Record<string, unknown>[]>;
    groups(): Promise<Record<string, unknown>[]>;
    items(projectId: string): Promise<Record<string, unknown>[]>;
    select(projectId: string): Promise<void>;
    setHidden(projectId: string, hidden: boolean): Promise<void>;
    reveal(projectId: string): Promise<void>;
    rename(projectId: string, name: string): Promise<void>;
    moveToGroup(projectId: string, groupId: string | null): Promise<void>;
    move(projectId: string, anchorProjectId: string, after?: boolean): Promise<void>;
    addGroup(name: string, projectId?: string): Promise<Record<string, unknown>>;
    activateItem(itemOrProjectId: string, maybeItemId?: string): Promise<void>;
    /** Engine >= 2.9.0. Lists pre-authorized writable local parent directories (requires `projectAdmin`). */
    authorizedRoots(): Promise<AuthorizedRootInfo[]>;
    /** Engine >= 2.9.0. Creates/registers a local project under an authorized root in the background without switching focus. */
    createInAuthorizedRoot(options: CreateProjectInAuthorizedRootOptions): Promise<CreateProjectInAuthorizedRootResult>;
    [key: string]: unknown;
  }>;

  export const bots: Readonly<{
    readonly state: { mode: boolean; attention: number; working: boolean };
    list(): Promise<Array<{ id: string; name: string; color: string; icon: string | null; paused: boolean; unread: boolean; current: boolean }>>;
    setMode(enabled: boolean): Promise<void>;
    select(botId: string): Promise<void>;
    /** Engine >= 2.9.0. Lists approved built-in Bot starter templates (requires `bots`: `"read"` or `"write"`). */
    templates(): Promise<BotTemplateInfo[]>;
    /** Engine >= 2.9.0. Binds a dedicated Bot or creates one from an approved template for a project in the background (requires `bots: "write"` + `projectAdmin`). */
    bindProject(options: BindBotToProjectOptions): Promise<BindBotToProjectResult>;
  }>;
  export interface DeviceInfo {
    key: string;
    kind: 'local' | 'remote' | 'ssh' | string;
    name: string;
    target: string | null;
    status: string;
    capabilities: string[];
    /** True when local plugin-hosted MCP tools can be injected into agent sessions started on this device. */
    supportsPluginTools: boolean;
  }

  export const devices: Readonly<{
    readonly current: DeviceInfo;
    onDidChangeCurrent: EventListener<DeviceInfo>;
    list(): Promise<DeviceInfo[]>;
    onDidChangeList: EventListener<DeviceInfo[]>;
  }>;

  export interface AgentsListOptions {
    /** Target device key (`'local'`, `'remote:<hostId>'`, `'ssh:<alias>'`) or bare paired remote host id. */
    device?: string;
    /** Target project id; resolves to that project's device. Reading a non-current project requires the `projects` permission. */
    projectId?: string;
    /** When true on a connected remote host, asks the host to re-scan its installed agents before replying. */
    refresh?: boolean;
  }

  export interface AgentInfo {
    id: string;
    name: string;
    installed: boolean;
    version: string | null;
    /** Canonical device key (`'local'` or `'remote:<hostId>'`). */
    device: string;
    supportsAcp: boolean;
    /** Effective default surface reported by a remote host (`'gui'` or `'terminal'`), when available. */
    defaultSurface?: string | null;
    /** True when local plugin-hosted MCP tools can be injected into sessions on this target machine. */
    supportsPluginTools: boolean;
  }

  export interface AgentLaunchOptions {
    model?: string;
    effort?: string;
    prompt?: string;
    workingDirectory?: string;
  }

  export interface AgentLaunchOnSurfaceOptions extends AgentLaunchOptions {
    surface: 'gui' | 'terminal';
  }

  export const agents: Readonly<{
    list(options?: AgentsListOptions): Promise<AgentInfo[]>;
    launch(agentId: string, options?: AgentLaunchOptions): Promise<string>;
    launchOnSurface(agentId: string, options: AgentLaunchOnSurfaceOptions): Promise<string>;
    onSignal(agentId: string, channel: string, listener: (payload: unknown) => void): Disposable;
    lastSignal(agentId: string, channel: string, itemId?: string): unknown;
    runProbe(agentId: string, probe: string, options?: Record<string, unknown>): Promise<unknown>;
    accounts(agentId: string): unknown[];
    discoverAccounts(agentId: string): Promise<Array<{ key: string; label: string }>>;
    registerUsageProvider(agentId: string): { update(snapshot: unknown): void; clear(account?: string | null): void; dispose(): void };
    usage(agentId: string, account?: string): unknown;
    usageList(agentId: string): Array<{ account: string | null; updatedAt: number; snapshot: unknown }>;
    modelPrices(models: Iterable<string>, options?: { refresh?: boolean }): Promise<Record<string, unknown>>;
    reportSpend(snapshot: Record<string, unknown>): void;
    budget(): unknown;
    onDidChangeBudget: EventListener<unknown>;
    onDidChangeUsage: EventListener<unknown>;
    registerStatusProvider(agentId: string, impl: { onSignal(signal: unknown): void }): Disposable;
    registerLaunchContributor(id: string, impl: ((ctx: Record<string, unknown>) => unknown) | { contribute(ctx: Record<string, unknown>): unknown }): Disposable;
    registerContextProvider(id: string, impl: { query(text: string, ctx: Record<string, unknown>): unknown; resolve(itemId: string, ctx: Record<string, unknown>): unknown }): Disposable;
    registerApprovalHook(id: string, impl: ((req: Record<string, unknown>) => unknown) | { evaluate(req: Record<string, unknown>): unknown }): Disposable;
    registerToolMiddleware(
      id: string,
      impl: {
        before?: (req: ToolMiddlewareBeforeRequest) => ToolMiddlewareBeforeResult | void | Promise<ToolMiddlewareBeforeResult | void>;
        after?: (ev: ToolMiddlewareAfterEvent) => void | Promise<void>;
      },
    ): Disposable;
  }>;

  export interface SessionStartedEvent {
    itemId: string;
    agentId: string;
    agentName: string;
    title: string | null;
    workingDirectory: string | null;
    timestamp: string;
  }

  export interface SessionEndedEvent {
    itemId: string;
    agentId: string;
    reason: string | null;
    timestamp: string;
  }

  export interface SessionStateChangedEvent {
    itemId: string;
    agentId: string;
    state: string;
    phase: string | null;
    statusDetail: string | null;
    activeTool: string | null;
    isWaitingApproval: boolean;
    timestamp: string;
  }

  export interface TurnStartedEvent {
    itemId: string;
    agentId: string;
    modelId: string | null;
    timestamp: string;
  }

  export interface TurnFinishedEvent {
    itemId: string;
    agentId: string;
    stopReason: string | null;
    cancelled: boolean;
    durationSeconds: number;
    totalTokens: number;
    error: string | null;
    timestamp: string;
  }

  export interface ToolCalledEvent {
    itemId: string;
    agentId: string;
    toolName: string;
    toolKind: string | null;
    status: string | null;
    timestamp: string;
  }

  export type AgentLifecycleEventKind =
    | 'session_started'
    | 'session_ended'
    | 'turn_started'
    | 'turn_waiting'
    | 'turn_resumed'
    | 'turn_completed'
    | 'turn_failed'
    | 'turn_cancelled';

  export type AgentWaitReason =
    | 'tool_approval'
    | 'plan_approval'
    | 'user_input'
    | 'url_elicitation'
    | 'auth_required'
    | 'unspecified';

  export type AgentLifecycleFailureKind =
    | 'auth_required'
    | 'transport_lost'
    | 'agent_error'
    | 'unknown';

  export type AgentLifecycleSurface = 'gui' | 'terminal' | 'remote';

  export type AgentLifecycleSessionState = 'idle' | 'working' | 'waiting' | 'error' | 'ended';

  export interface AgentLifecycleEvent {
    schemaVersion: number;
    sequence: number;
    cursor: string;
    eventId: string;
    occurredAt: string;
    projectId: string;
    sessionId: string;
    agentId: string;
    surface: AgentLifecycleSurface;
    kind: AgentLifecycleEventKind;
    turnId?: string;
    waitReason?: AgentWaitReason;
    failureKind?: AgentLifecycleFailureKind;
  }

  export interface LifecycleSessionSnapshot {
    projectId: string;
    sessionId: string;
    agentId: string;
    surface: AgentLifecycleSurface;
    state: AgentLifecycleSessionState;
    turnId?: string;
    waitReason?: AgentWaitReason;
    updatedAt: string;
  }

  export interface ReadLifecycleEventsOptions {
    cursor?: string;
    projectId?: string;
    limit?: number;
    fromStart?: boolean;
  }

  export interface LifecycleEventsPage {
    events: AgentLifecycleEvent[];
    nextCursor: string;
    hasMore: boolean;
    cursorExpired: boolean;
    oldestCursor?: string;
    latestSequence: number;
    retentionDays: number;
    reconciliation?: LifecycleSessionSnapshot[];
  }

  export interface LifecycleSnapshotResult {
    cursor: string;
    sessions: LifecycleSessionSnapshot[];
  }

  export const sessions: Readonly<{
    list(): Promise<Array<Record<string, unknown>>>;
    readonly active: Record<string, unknown> | undefined;
    appendDraft(input: Record<string, unknown>): Promise<{ itemId: string; attachmentIds: string[]; preservedExistingDraft: boolean }>;
    sendPrompt(itemId: string, prompt: string, options?: Record<string, unknown>): Promise<boolean>;
    cancel(itemId: string): Promise<boolean>;
    onDidStartSession: EventListener<SessionStartedEvent>;
    onDidEndSession: EventListener<SessionEndedEvent>;
    onDidChangeState: EventListener<SessionStateChangedEvent>;
    onDidStartTurn: EventListener<TurnStartedEvent>;
    onDidFinishTurn: EventListener<TurnFinishedEvent>;
    onDidToolCall: EventListener<ToolCalledEvent>;
    readLifecycleEvents(options?: ReadLifecycleEventsOptions): Promise<LifecycleEventsPage>;
    lifecycleSnapshot(options?: { projectId?: string }): Promise<LifecycleSnapshotResult>;
    onDidEmitLifecycleEvent: EventListener<AgentLifecycleEvent>;
    readonly activeTelemetry: Record<string, unknown> | undefined;
    onDidChangeTelemetry: EventListener<Record<string, unknown> | null>;
  }>;
  export const mcp: Readonly<Record<string, unknown>>;
  export const channels: Readonly<Record<string, unknown>>;
  export const fs: Readonly<Record<string, unknown>>;
  export interface GitDiffHunk {
    kind: 'added' | 'modified' | 'deleted';
    startLine: number;
    endLine: number;
    oldStartLine: number;
    oldEndLine: number;
    removedLines?: string[];
  }

  export interface GitDiffHunksOptions {
    base?: 'HEAD' | 'INDEX';
    editorId?: string;
    includeRemovedLines?: boolean;
  }

  export interface GitDiffHunksResult {
    tracked: boolean;
    isBinary: boolean;
    version?: number;
    truncated?: boolean;
    hunks: GitDiffHunk[];
  }

  export interface GitChangedEvent {
    root: string;
    projectId: string | null;
    branch: string | null;
    reason: 'head' | 'index' | 'worktree' | 'manual' | string;
    paths: string[];
  }

  export const git: Readonly<{
    readonly root: string | undefined;
    readonly branch: string | undefined;
    status(): Promise<Array<{ path: string; status: string; staged: boolean }>>;
    branches(projectIds: string[]): Promise<Record<string, string>>;
    log(options?: { limit?: number }): Promise<Array<{ hash: string; subject: string; author: string; time: number }>>;
    diff(path: string, options?: { staged?: boolean }): Promise<string>;
    show(ref: string, path: string, options?: { maxBytes?: number }): Promise<string | null>;
    diffHunks(path: string, options?: GitDiffHunksOptions): Promise<GitDiffHunksResult>;
    onDidChange: EventListener<GitChangedEvent>;
  }>;

  export interface TextEditorPosition {
    line: number;
    column: number;
  }

  export interface TextEditorRange {
    startLine: number;
    startColumn: number;
    endLine: number;
    endColumn: number;
  }

  export interface TextEditorSelection extends TextEditorRange {
    reversed?: boolean;
  }

  export interface TextEditorInfo {
    readonly id: string;
    readonly projectId: string | null;
    readonly path: string;
    readonly languageId: string;
    readonly version: number;
    readonly lineCount: number;
    readonly isDirty: boolean;
    readonly isReadOnly: boolean;
    readonly isRemote: boolean;
    readonly selections: readonly TextEditorSelection[];
    readonly visibleRange: { startLine: number; endLine: number } | null;
  }

  export interface TextEditorContentChangedEvent {
    editorId: string;
    path: string;
    version: number;
    lineCount: number;
    isDirty: boolean;
    affectedLines?: { startLine: number; endLine: number };
  }

  export interface TextEditorSelectionChangedEvent {
    editorId: string;
    path: string;
    selections: TextEditorSelection[];
  }

  export interface TextEditorEdit {
    range: TextEditorRange;
    text: string;
  }

  export interface TextEditorGutterStyle {
    position?: 'beforeLineNumbers' | 'afterLineNumbers';
    order?: number;
    shape: 'bar' | 'pill' | 'triangle' | 'dot' | 'ring' | 'icon' | 'text' | 'arrow';
    placement?: 'line' | 'afterLine' | 'beforeLine';
    color?: string;
    width?: number;
    radius?: number;
    icon?: string;
    clickable?: boolean;
    reserveColumn?: boolean;
  }

  export interface TextEditorInlineTextStyle {
    position?: 'before' | 'after';
    color?: string;
    background?: string;
    fontStyle?: 'normal' | 'italic' | 'bold';
    opacity?: number;
    marginLeftEm?: number;
    cornerRadius?: number;
  }

  export interface TextEditorDecorationTypeOptions {
    gutter?: TextEditorGutterStyle;
    lineBackground?: string;
    background?: string;
    border?: string;
    borderThickness?: number;
    foreground?: string;
    fontStyle?: 'normal' | 'italic' | 'bold';
    opacity?: number;
    underline?: { kind: 'solid' | 'squiggly' | 'dotted' | 'dashed'; color?: string };
    inlineText?: TextEditorInlineTextStyle;
    overviewRuler?: { color: string; lane?: 'left' | 'center' | 'right' | 'full' };
  }

  export interface TextEditorDecorationEntry {
    id?: string;
    startLine: number;
    endLine?: number;
    startColumn?: number;
    endColumn?: number;
    hoverText?: string;
    gutterText?: string;
    inlineText?: string;
    data?: unknown;
  }

  export interface TextEditorDecorationTypeHandle extends Disposable {
    readonly id: string;
  }

  export interface TextEditorGutterClickEvent {
    editorId: string;
    path: string;
    typeId: string;
    entryId: string | null;
    line: number;
    button: 'left' | 'right';
    data?: unknown;
  }

  export interface TextEditorViewZoneSpec {
    id: string;
    afterLine: number;
    heightInLines?: number;
    render(): UiNode;
  }

  export interface TextEditorWillSaveEvent {
    editorId: string;
    path: string;
    languageId: string;
    version: number;
    reason: 'manual' | 'auto' | string;
  }

  export const textEditor: Readonly<{
    readonly active: TextEditorInfo | undefined;
    list(): Promise<TextEditorInfo[]>;
    getText(editorId: string): Promise<{ version: number; text: string }>;
    getLines(editorId: string, startLine: number, endLine: number): Promise<{ version: number; lines: string[] }>;
    revealLine(editorId: string, line: number, options?: { column?: number; center?: boolean }): Promise<void>;
    setSelections(editorId: string, selections: TextEditorSelection[]): Promise<void>;
    applyEdits(
      editorId: string,
      edits: TextEditorEdit[],
      options?: { expectedVersion?: number; undoStop?: boolean },
    ): Promise<{ applied: boolean; version: number; reason?: string }>;
    createDecorationType(options: TextEditorDecorationTypeOptions): TextEditorDecorationTypeHandle;
    setDecorations(editorId: string, type: TextEditorDecorationTypeHandle | string, entries: TextEditorDecorationEntry[]): void;
    clearDecorations(editorId?: string): void;
    setViewZone(editorId: string, spec: TextEditorViewZoneSpec): Disposable;
    removeViewZone(editorId: string, zoneId: string): void;
    onDidOpen: EventListener<TextEditorInfo>;
    onDidClose: EventListener<{ editorId: string; path: string }>;
    onDidChangeActive: EventListener<TextEditorInfo | undefined>;
    onDidChangeContent: EventListener<TextEditorContentChangedEvent>;
    onDidSave: EventListener<{ editorId: string; path: string; version: number }>;
    onDidChangeSelection: EventListener<TextEditorSelectionChangedEvent>;
    onDidClickGutter: EventListener<TextEditorGutterClickEvent>;
    onWillSave(listener: (ev: TextEditorWillSaveEvent) => TextEditorEdit[] | void | Promise<TextEditorEdit[] | void>): Disposable;
    runAction(editorId: string | null | undefined, actionId: string): Promise<boolean>;
  }>;

  export interface LspLocation {
    readonly path: string;
    readonly line: number;
    readonly column: number;
    readonly length?: number;
    readonly preview?: string;
  }

  export interface LspNavigationOptions {
    editorId?: string;
    line?: number;
    column?: number;
    includeDeclaration?: boolean;
  }

  export const lsp: Readonly<{
    definition(options?: LspNavigationOptions): Promise<LspLocation[]>;
    definition(editorId: string, options?: Omit<LspNavigationOptions, 'editorId'>): Promise<LspLocation[]>;
    typeDefinition(options?: LspNavigationOptions): Promise<LspLocation[]>;
    typeDefinition(editorId: string, options?: Omit<LspNavigationOptions, 'editorId'>): Promise<LspLocation[]>;
    declaration(options?: LspNavigationOptions): Promise<LspLocation[]>;
    declaration(editorId: string, options?: Omit<LspNavigationOptions, 'editorId'>): Promise<LspLocation[]>;
    implementation(options?: LspNavigationOptions): Promise<LspLocation[]>;
    implementation(editorId: string, options?: Omit<LspNavigationOptions, 'editorId'>): Promise<LspLocation[]>;
    findReferences(options?: LspNavigationOptions): Promise<LspLocation[]>;
    findReferences(editorId: string, options?: Omit<LspNavigationOptions, 'editorId'>): Promise<LspLocation[]>;
  }>;

  export const net: Readonly<Record<string, unknown>>;
  export const process: Readonly<Record<string, unknown>>;
  export const secrets: Readonly<Record<string, unknown>>;
  export const clipboard: Readonly<{ readText(): Promise<string>; writeText(text: string): Promise<void> }>;
  export type NotificationKind = 'info' | 'success' | 'warning' | 'danger' | 'error';

  export interface NotificationAction {
    label: string;
    onClick?: () => void;
  }

  export interface NotificationOptions {
    kind?: NotificationKind;
    id?: string;
    /** Milliseconds; 0 keeps it visible until dismissed, positive values clamp to 500 ms–24 h. */
    duration?: number;
    actions?: NotificationAction[];
    onClick?: () => void;
  }

  export const notifications: Readonly<{
    show(title: string, body?: string, options?: NotificationOptions): Promise<void>;
    dismiss(id: string): Promise<void>;
  }>;
  export const shell: Readonly<{ open(target: string): Promise<void>; revealInFileManager(path: string): Promise<void> }>;
  export const system: Readonly<Record<string, unknown>>;
  export interface TerminalInfo {
    readonly id: string;
    readonly projectId: string;
    readonly title: string;
    readonly cwd: string | null;
    readonly isActive: boolean;
    readonly isRunning: boolean;
  }

  export interface TerminalDataEvent {
    itemId: string;
    data: string;
    truncated?: boolean;
  }

  export interface TerminalLinkMatch {
    startIndex: number;
    length: number;
    tooltip?: string;
    url?: string;
    filePath?: string;
    line?: number;
    column?: number;
  }

  export const terminals: Readonly<{
    list(): Promise<TerminalInfo[]>;
    onDidOpen: EventListener<TerminalInfo>;
    onDidClose: EventListener<{ id: string; projectId: string }>;
    onDidChangeTitle: EventListener<{ id: string; title: string }>;
    onDidChangeCwd: EventListener<{ id: string; cwd: string }>;
    onDidRunCommand: EventListener<{ id: string; command: string; exitCode?: number }>;
    onDidBell: EventListener<{ id: string }>;
    onDidWriteData(listener: (ev: TerminalDataEvent) => void): Disposable;
    onDidWriteData(itemId: string, listener: (ev: TerminalDataEvent) => void): Disposable;
    getScreenText(itemId: string, options?: { lines?: number }): Promise<string>;
    sendText(itemId: string, text: string, options?: { enter?: boolean }): Promise<boolean>;
    create(options?: { title?: string; cwd?: string; command?: string; projectId?: string }): Promise<TerminalInfo>;
    registerLinkProvider(
      id: string,
      impl:
        | ((line: string, ctx: { itemId: string; cwd?: string | null }) => TerminalLinkMatch[] | Promise<TerminalLinkMatch[]>)
        | { provideLinks(line: string, ctx: { itemId: string; cwd?: string | null }): TerminalLinkMatch[] | Promise<TerminalLinkMatch[]> },
    ): Disposable;
  }>;
  export const layout: Readonly<Record<string, unknown>>;
  export const scheduler: Readonly<Record<string, unknown>>;

  export interface FileDecoration {
    badge?: string;
    color?: string;
    tooltip?: string;
    propagate?: boolean;
  }

  export interface ItemDecoration {
    badge?: string;
    color?: string;
    dot?: boolean;
    tooltip?: string;
  }

  export const decorations: Readonly<{
    registerFileDecorationProvider(provider: {
      provide(directory: string): Record<string, FileDecoration> | Promise<Record<string, FileDecoration>>;
    }): Disposable & { refresh(directory?: string): void };
    setItemDecoration(itemId: string, decoration: ItemDecoration | null): void;
    setProjectBadge(projectId: string, count: number | null): void;
  }>;

  export const context: Readonly<{
    get(key: string): unknown;
    set(key: string, value: unknown): void;
    onDidChange: EventListener<{ key: string; value: unknown }>;
  }>;

  export interface ToolMiddlewareBeforeRequest {
    itemId: string;
    agentId: string;
    projectPath: string | null;
    toolName: string;
    toolKind: string | null;
    input: string | null;
  }

  export interface ToolMiddlewareBeforeResult {
    decision?: 'allow' | 'deny' | 'ask';
    reason?: string;
  }

  export interface ToolMiddlewareAfterEvent {
    itemId: string;
    agentId: string;
    projectPath: string | null;
    toolName: string;
    toolKind: string | null;
    succeeded: boolean;
    durationMs?: number;
    outputSummary?: string | null;
  }

  export interface PluginExportSummary {
    readonly id: string;
    readonly name: string;
    readonly version: string;
    readonly active: boolean;
    readonly exportMethods: readonly string[];
  }

  export const plugins: Readonly<{
    list(): Promise<PluginExportSummary[]>;
    getExports<T extends Record<string, (...args: unknown[]) => Promise<unknown>> = Record<string, (...args: unknown[]) => Promise<unknown>>>(pluginId: string): Promise<Readonly<T> | undefined>;
  }>;
}

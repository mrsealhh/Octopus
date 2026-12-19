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
    grow?: number;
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

  export const ui: Readonly<{
    node(type: string, props?: Record<string, unknown>, children?: UiNode[]): UiNode;
    state<T>(initial: T): { get(): T; set(value: T): void };
    column(props?: FlexProps, children?: UiNode[]): UiNode;
    row(props?: FlexProps, children?: UiNode[]): UiNode;
    grid(props?: CommonUiProps & { columns?: number; gap?: number }, children?: UiNode[]): UiNode;
    stack(props?: CommonUiProps, children?: UiNode[]): UiNode;
    scroll(props?: CommonUiProps, child?: UiNode): UiNode;
    card(props?: CommonUiProps & { title?: string; subtitle?: string }, children?: UiNode[]): UiNode;
    section(props?: CommonUiProps & { title?: string; icon?: string; badge?: string; collapsed?: boolean }, children?: UiNode[]): UiNode;
    toolbar(props?: FlexProps, children?: UiNode[]): UiNode;
    tabs(props?: CommonUiProps & { items?: Array<{ id: string; label: string; icon?: string }>; value?: string; onChange?: (id: string) => void }, content?: UiNode): UiNode;
    split(props?: CommonUiProps & { orientation?: 'horizontal' | 'vertical'; ratio?: number }, children?: UiNode[]): UiNode;
    divider(): UiNode;
    spacer(): UiNode;
    text(value: string, props?: CommonUiProps & { variant?: 'title' | 'heading' | 'body' | 'caption' | 'mono'; color?: string; truncate?: boolean }): UiNode;
    markdown(source: string, props?: CommonUiProps): UiNode;
    code(source: string, props?: CommonUiProps & { language?: string }): UiNode;
    icon(ref: string, props?: CommonUiProps & { size?: 'xs' | 'sm' | 'md' | 'lg' | number; color?: string }): UiNode;
    avatar(props?: CommonUiProps & { text?: string; color?: string; icon?: string }): UiNode;
    image(src: string, props?: CommonUiProps): UiNode;
    qrCode(value: string, props?: CommonUiProps & { size?: number }): UiNode;
    badge(text: string, props?: CommonUiProps & { color?: 'default' | 'accent' | 'success' | 'warning' | 'danger' }): UiNode;
    kbd(keys: string | string[], props?: CommonUiProps): UiNode;
    progress(props?: CommonUiProps & { value?: number; max?: number; indeterminate?: boolean }): UiNode;
    spinner(props?: CommonUiProps & { size?: number }): UiNode;
    skeleton(props?: CommonUiProps): UiNode;
    alert(props?: CommonUiProps & { title?: string; message?: string; tone?: 'info' | 'success' | 'warning' | 'danger' }): UiNode;
    emptyState(props?: CommonUiProps & { title?: string; description?: string; icon?: string }): UiNode;
    link(props?: CommonUiProps & { label: string; href?: string; onClick?: () => void }): UiNode;
    tooltip(props: { text: string }, child: UiNode): UiNode;
    meter(props?: CommonUiProps & { value: number; max?: number; label?: string; level?: string }): UiNode;
    ring(props?: CommonUiProps & { value: number; label?: string; level?: string; size?: 'sm' | 'md' | 'lg' }): UiNode;
    countdown(props?: CommonUiProps & { target?: number }): UiNode;
    relativeTime(props?: CommonUiProps & { timestamp?: number | string }): UiNode;
    stat(props?: CommonUiProps & { label: string; value: string; delta?: string; level?: string }): UiNode;
    barChart(props?: CommonUiProps & Record<string, unknown>): UiNode;
    lineChart(props?: CommonUiProps & Record<string, unknown>): UiNode;
    sparkline(props?: CommonUiProps & { values: number[]; color?: string }): UiNode;
    /**
     * Interactive node-link canvas.
     * - `height`: viewport height in logical px (clamped 80–2000, default 360); content scrolls in both directions.
     * - `nodes`: first 500 valid entries (unique `id`); `x`/`y` clamp to 0–100000, `width` 80–600 (default 200),
     *   `height` 32–240 (default 56); missing/blank `title` falls back to `id`.
     * - `edges`: first 2000 valid entries whose `from`/`to` are distinct known node ids; unknown refs are ignored.
     * - `color` overrides the tone implied by `kind` (project=accent, trunk=neutral, wave=warning,
     *   worktree=success, session=accent, generic=neutral). `selected` draws a stronger accent border/halo.
     * - `onNodeClick(id)` fires with the clicked node's id; clicking empty canvas does nothing.
     */
    graph(props: CommonUiProps & {
      height?: number;
      nodes: Array<{
        id: string;
        title: string;
        subtitle?: string;
        x: number;
        y: number;
        width?: number;
        height?: number;
        kind?: 'project' | 'trunk' | 'wave' | 'worktree' | 'session' | 'generic';
        color?: 'neutral' | 'accent' | 'success' | 'warning' | 'danger';
        selected?: boolean;
        tooltip?: string;
      }>;
      edges: Array<{
        from: string;
        to: string;
        label?: string;
        dashed?: boolean;
        color?: 'neutral' | 'accent' | 'success' | 'warning' | 'danger';
      }>;
      onNodeClick?: (id: string) => void;
    }): UiNode;
    jsonView(props?: CommonUiProps & { value: unknown }): UiNode;
    button(props: ButtonProps): UiNode;
    iconButton(props: ButtonProps): UiNode;
    input(props?: CommonUiProps & { label?: string; value?: string; rev?: string; placeholder?: string; onChange?: (value: string) => void; onSubmit?: (value: string) => void }): UiNode;
    textarea(props?: CommonUiProps & { label?: string; value?: string; rev?: string; placeholder?: string; rows?: number; onChange?: (value: string) => void }): UiNode;
    password(props?: CommonUiProps & { label?: string; value?: string; rev?: string; onChange?: (value: string) => void }): UiNode;
    search(props?: CommonUiProps & { value?: string; rev?: string; placeholder?: string; onChange?: (value: string) => void }): UiNode;
    numberField(props?: CommonUiProps & { label?: string; value?: number; rev?: string; min?: number; max?: number; step?: number; onChange?: (value: number) => void }): UiNode;
    select(props?: CommonUiProps & { label?: string; value?: string; rev?: string; options?: Array<{ value: string; label: string }>; onChange?: (value: string) => void }): UiNode;
    combobox(props?: CommonUiProps & { label?: string; value?: string; rev?: string; options?: Array<{ value: string; label: string }>; onChange?: (value: string) => void }): UiNode;
    checkbox(props?: CommonUiProps & { label?: string; checked?: boolean; rev?: string; onChange?: (checked: boolean) => void }): UiNode;
    switch(props?: CommonUiProps & { label?: string; checked?: boolean; rev?: string; onChange?: (checked: boolean) => void }): UiNode;
    radioGroup(props?: CommonUiProps & { value?: string; rev?: string; options?: Array<{ value: string; label: string }>; onChange?: (value: string) => void }): UiNode;
    segmented(props?: CommonUiProps & { value?: string; rev?: string; options?: Array<{ value: string; label: string }>; onChange?: (value: string) => void }): UiNode;
    slider(props?: CommonUiProps & { value?: number; rev?: string; min?: number; max?: number; step?: number; onChange?: (value: number) => void }): UiNode;
    datePicker(props?: CommonUiProps & { value?: string; rev?: string; onChange?: (value: string) => void }): UiNode;
    tagInput(props?: CommonUiProps & { value?: string[]; rev?: string; onChange?: (value: string[]) => void }): UiNode;
    pathPicker(props?: CommonUiProps & { label?: string; value?: string; rev?: string; folder?: boolean; onChange?: (value: string) => void }): UiNode;
    form(props?: FlexProps, children?: UiNode[]): UiNode;
    field(props?: FlexProps, children?: UiNode[]): UiNode;
    list(props?: CommonUiProps & { items?: Array<Record<string, unknown>>; selected?: string; rev?: string; emptyText?: string; onSelect?: (id: string) => void; onActivate?: (id: string) => void }): UiNode;
    tree(props?: CommonUiProps & { items?: Array<Record<string, unknown>>; onSelect?: (id: string) => void; onActivate?: (id: string) => void }): UiNode;
    table(props?: CommonUiProps & { columns?: Array<Record<string, unknown>>; rows?: Array<Record<string, unknown>>; emptyText?: string; onSelect?: (id: unknown) => void; onActivate?: (id: unknown) => void; onSort?: (key: string, direction: string) => void }): UiNode;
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
    | { op: 'radialGlow'; x: number; y: number; radius: number; color: string; opacity?: number };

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

  export const composer: Readonly<{
    createAction(id: string): IndicatorHandle;
    registerSlashCommand(id: string, handler: (ctx: ComposerSlashContext) => string | ComposerSlashResult | void | Promise<string | ComposerSlashResult | void>): Disposable;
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

  export const views: Readonly<{ register(id: string, provider: Record<string, unknown>): Disposable }>;
  export const panels: Readonly<{ register(id: string, provider: Record<string, unknown>): Disposable; setBadge(id: string, text?: string | null, options?: { color?: string; tooltip?: string }): void; open(id: string): Promise<void> }>;
  export const sidebar: Readonly<{ registerSection(id: string, provider: Record<string, unknown>): Disposable; registerLayout(id: string, provider: Record<string, unknown>): Disposable }>;
  export const workspace: Readonly<{ openView(id: string, options?: { state?: unknown; title?: string }): Promise<void> }>;
  export const projects: Readonly<Record<string, unknown>>;
  export const devices: Readonly<Record<string, unknown>>;
  export const agents: Readonly<Record<string, unknown>>;
  export const sessions: Readonly<Record<string, unknown>>;
  export const mcp: Readonly<Record<string, unknown>>;
  export const channels: Readonly<Record<string, unknown>>;
  export const fs: Readonly<Record<string, unknown>>;
  export const git: Readonly<Record<string, unknown>>;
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
  export const terminals: Readonly<Record<string, unknown>>;
  export const layout: Readonly<Record<string, unknown>>;
  export const scheduler: Readonly<Record<string, unknown>>;
  export const decorations: Readonly<Record<string, unknown>>;
}

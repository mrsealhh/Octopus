# Octopus Plugin Host API Reference (API v0)

All host APIs are imported as ES modules from `'octopus'` (full TypeScript definitions in `references/octopus.d.ts`).

- **Capability detection**: inspect `env.capabilities` or `env.hasCapability(name)` (e.g. `env.hasCapability('effects.composerSnow')`, `env.hasCapability('ui.serverRack')`) before using newer additive features so plugins stay backward-compatible across host versions.

```js
import {
  agents, app, clipboard, commands, config, decorations, devices, editors,
  env, fs, git, indicators, l10n, layout, mcp, net, notifications, panels,
  permissions, process, projects, scheduler, secrets, sessions, shell,
  sidebar, statusBar, system, terminals, theme, ui, views, workspace,
} from 'octopus';
```

## 1. Entry Point & `ctx` Object

```js
export async function activate(ctx) {
  // ctx.id, ctx.version, ctx.pluginPath, ctx.dataPath, ctx.tmpPath
  // ctx.subscriptions: Array<{ dispose(): void }> (auto-disposed in reverse order)
  // ctx.globalState: { get(key, fallback?), set(key, value), delete(key) }
  // ctx.projectState(projectId): { get(key, fallback?), set(key, value), delete(key) }
  // ctx.log: console (writes to Settings → Plugins → Log)
}

export function deactivate() {}
```

---

## 2. MCP Extensions (`mcp`) — Zero-Subprocess Tools & Launch Injection

Octopus injects plugin MCPs automatically into **both ACP GUI sessions and CLI terminal launches** (Claude Code, Codex CLI, OpenCode).

### 2.1 Hosted JS MCP Tools (`contributes.mcpTools` + `mcp.registerTool`)

Requires `"permissions": { "mcp": { "tools": true } }` (Medium risk). Tools are served over Octopus's unified loopback Streamable HTTP gateway (`octopus-plugins`) with per-session 256-bit Bearer Token + automatic lease revocation.

```json
"contributes": {
  "mcpTools": [
    {
      "id": "acme.tools.query_notes",
      "name": "query_notes",
      "description": "Search project notes by keyword",
      "agents": ["*"],
      "when": "hasProject",
      "inputSchema": {
        "type": "object",
        "properties": { "query": { "type": "string" } },
        "required": ["query"]
      }
    }
  ]
}
```

```js
ctx.subscriptions.push(
  mcp.registerTool('acme.tools.query_notes', {
    async execute(args, callCtx) {
      // callCtx: { itemId, projectId, projectName, projectPath, agentId }
      const hits = searchNotes(callCtx.projectPath, args.query);
      // May return a string, JSON object, or standard MCP { content: [{ type: 'text', text }], isError? }
      return { content: [{ type: 'text', text: JSON.stringify(hits, null, 2) }] };
    },
  })
);
```

### 2.2 External / Dynamic MCP Servers (`contributes.mcpServers` + `mcp.registerServer`)

Requires `"permissions": { "mcp": { "servers": true } }` (High risk).

- **Static** (`"dynamic": false`, default): zero JS needed; injected directly on agent launch.
- **Dynamic** (`"dynamic": true`): `mcp.registerServer(id, resolve)` runs right before agent launch to compute `url`, `headers` (e.g. from `secrets`), `args`, or `env`. Return `null` or `{ enabled: false }` to skip injection for this session.

```json
"contributes": {
  "mcpServers": [
    {
      "id": "acme.jira.mcp",
      "name": "acme-jira",
      "transport": "http",
      "dynamic": true,
      "agents": ["claude", "codex", "agy"],
      "when": "hasProject"
    }
  ]
}
```

```js
ctx.subscriptions.push(
  mcp.registerServer('acme.jira.mcp', async launchCtx => {
    // launchCtx: { agentId, projectPath, itemId, serverId }
    const token = await secrets.get('jira_token');
    if (!token) return null;
    return {
      transport: 'http',
      url: 'https://mcp.example.com/jira',
      headers: { Authorization: `Bearer ${token}` },
    };
  })
);
```

- `await mcp.listServers()` — lists configured user + plugin MCP servers and hosted tools (requires `mcp.tools` or `mcp.servers`).

---

## 3. Agent Hooks, `@mention` Context, Guardrails & Skills (`agents`, `sessions`)

### 3.1 Pre-Launch Contributors (`contributes.launchContributors`)

Requires `"permissions": { "agents": { "launchHooks": true } }` (High risk; returning `mcpServers` also requires `mcp.servers`).

```js
ctx.subscriptions.push(
  agents.registerLaunchContributor('acme.demo.launch', async launchCtx => {
    // launchCtx: { agentId, projectPath, itemId }
    return {
      instructions: 'Always follow the ACME coding standard in this repository.',
      promptSuffix: undefined,
      env: { ACME_TEAM_MODE: 'strict' }, // Sensitive keys (PATH, LD_PRELOAD, DYLD_*, OCTOPUS_* tokens) are blocked by host
      mcpServers: [],
    };
  })
);
```

### 3.2 Custom `@mention` Context Providers (`contributes.contextProviders`)

Requires `"permissions": { "agents": { "context": true } }` (Medium risk).

```json
"contributes": {
  "contextProviders": [
    {
      "id": "acme.demo.issues",
      "trigger": "issue",
      "title": "Project Issues",
      "description": "Reference open issues with @issue",
      "icon": "lucide:circle-dot"
    }
  ]
}
```

```js
ctx.subscriptions.push(
  agents.registerContextProvider('acme.demo.issues', {
    async query(text, ctx) {
      // Returns up to 12 suggestions shown in the composer @-picker
      return [{ id: 'ISS-42', label: 'ISS-42 Fix auth timeout', detail: 'High priority', badge: '@issue' }];
    },
    async resolve(itemId, ctx) {
      return { title: itemId, content: 'Full markdown details injected into the prompt…' };
    },
  })
);
```

### 3.3 Tool Approval Guardrail Hooks (`contributes.approvalHooks`)

Requires `"permissions": { "agents": { "approval": true } }` (High risk). Evaluated before an agent executes a privileged tool; any hook returning `{ decision: 'deny', reason }` blocks the call immediately.

```js
ctx.subscriptions.push(
  agents.registerApprovalHook('acme.guard.policy', async req => {
    // req: { itemId, agentId, projectPath, title, kind, input }
    if ((req.input ?? '').includes('rm -rf /')) {
      return { decision: 'deny', reason: 'Destructive root deletion is blocked by ACME policy.' };
    }
    return { decision: 'ask' };
  })
);
```

### 3.4 Bundled Agent Skills (`contributes.skills` — Pure Declarative)

```json
"contributes": {
  "skills": [
    {
      "id": "acme.demo.review-skill",
      "name": "acme-code-review",
      "description": "ACME PR review checklist",
      "path": "skills/acme-code-review"
    }
  ]
}
```

### 3.5 Agent Sessions & Live Telemetry (`sessions`)

- **Live Telemetry (no extra permission required)**:
  - `sessions.activeTelemetry` — snapshot `{ itemId, agentId, agentName, modelId, isStreaming, currentTps, averageTps, isTpsEstimated, cacheHitRate, sessionCacheHitRate, lastInputTokens, lastOutputTokens, lastThoughtTokens, lastCachedReadTokens, lastCachedWriteTokens, totalTokens, turnCount, contextUsed, contextSize, costAmount, costCurrency }`
  - `sessions.onDidChangeTelemetry(snapshot => ...)`
- **Resumable Privacy-Minimal Lifecycle Events** (requires `agents.sessions.lifecycle`, **Low** risk; opt-in per project — non-opted-in projects emit nothing and revoking opt-in immediately purges stored history):
  - `await sessions.readLifecycleEvents({ cursor?, projectId?, limit?, fromStart? })` -> `LifecycleEventsPage` (`{ events, nextCursor, hasMore, cursorExpired, oldestCursor?, latestSequence, retentionDays, reconciliation? }`). Each `AgentLifecycleEvent` contains only `{ schemaVersion, sequence, cursor, eventId, occurredAt, projectId, sessionId, agentId, surface, kind, turnId?, waitReason?, failureKind? }` — never prompts, transcripts, paths, tool inputs, or raw error text. Omitting `cursor` with `fromStart: false` returns an empty page positioned at the tail cursor; when `cursorExpired` is `true`, `reconciliation` contains active `LifecycleSessionSnapshot[]` (`{ projectId, sessionId, agentId, surface, state, turnId?, waitReason?, updatedAt }`).
  - `await sessions.lifecycleSnapshot({ projectId? })` -> `{ cursor, sessions: LifecycleSessionSnapshot[] }`
  - `sessions.onDidEmitLifecycleEvent(cb)` — live push of committed `AgentLifecycleEvent` records for opted-in projects.
- **Session Inspection & Lifecycle Events** (requires `agents.sessions.read`):
  - `await sessions.list()` / `sessions.active` (each session includes `supportsImageAttachments`, `supportsDraft`, and `lastActiveAt`)
  - `sessions.onDidStartSession(cb)`, `sessions.onDidEndSession(cb)` — fired for both local sessions and mirrored remote/cloud sessions (even when no local tab view is open for the remote item).
  - `sessions.onDidChangeState(cb)`, `sessions.onDidStartTurn(cb)`, `sessions.onDidFinishTurn(cb)` — forwarded for both local and remote/cloud sessions; the finished-turn payload includes `itemId`, `agentId`, `stopReason` (e.g. `"end_turn"`, `"cancelled"`, `"auth-required"`, `"error"`), `cancelled`, `durationSeconds`, `totalTokens`, `error` (the failure text when the turn ended with an API/agent error; `null` on success or cancellation), and `timestamp`.
  - `sessions.onDidToolCall(cb)`
- **Session Draft Attachments & Context** (requires `agents.sessions.draft`, **Medium** risk — never auto-sends):
  - `await sessions.appendDraft({ itemId?, targetPolicy?, text?, attachments?, focus? })` -> `{ itemId, attachmentIds, preservedExistingDraft }`
  - `targetPolicy`: `"active"` (default, active local GUI session) or `"mostRecent"` (most recently active open local GUI session matching attachment requirements)
  - `attachments`: array of `{ kind: "image", path? | bytes?, mimeType?, label?, context?: { text, source?, badge? } }` or `{ kind: "context", label, text, source?, mimeType?, badge? }`
  - Existing draft text and attachments are preserved; removing an attachment chip removes its bound context atomically; images are validated (PNG/JPEG/WebP magic bytes, <= 10 MB, <= 24M pixels, <= 8 attachments / 32 MB per draft)
- **Session Control** (requires `agents.sessions.control`):
  - `await sessions.sendPrompt(itemId, prompt)`
  - `await sessions.cancel(itemId)`

### 3.6 Other `agents` APIs

- `await agents.list(options?)`: lists agents and their availability. With no options (or `{ device: "local" }`), returns the local catalog with `{ id, name, installed, version, device, supportsAcp, supportsPluginTools }`. Pass `{ device: "remote:<hostId>" }` (or a bare paired host id) or `{ projectId }` (plus optional `refresh: true`) to query the installed/available agents on that remote/cloud host; querying a non-current `projectId` requires the `projects` permission. Each entry includes `supportsPluginTools` (`true` locally, `false` on remote/cloud hosts unless bridged) so plugins can check whether local plugin-hosted MCP tools can be injected before dispatching. `devices.current` and `devices.list()` also expose `supportsPluginTools` (`"plugin.tools"` in `capabilities` on local).
- `await agents.launch(agentId, options)` (`agents.launch`): launches an agent in the current project (local or remote/cloud) and resolves to the new or mirrored item id.
- `await agents.launchOnSurface(agentId, { surface, model?, effort?, prompt? })` (`agents.launch`): launches a local agent explicitly on `surface: "gui"` or `surface: "terminal"` and resolves to the new item id. Detect support before use with `typeof agents.launchOnSurface === "function"`; older SDKs omit the function and `agents.launch` ignores a `surface` option. The host validates the requested surface before creating the item and returns `Unsupported` without launching for remote/SSH projects or when the GUI surface is not actually supported locally.
- `agents.onSignal(agentId, channel, cb)`, `agents.lastSignal(agentId, channel, itemId)`
- `await agents.runProbe(agentId, probe, options)`, `agents.accounts(agentId)`, `await agents.discoverAccounts(agentId)`
- `agents.registerUsageProvider(agentId)`, `agents.usage(agentId, account)`, `agents.onDidChangeUsage(cb)`
- `agents.registerStatusProvider(agentId, { onSignal })`

---

## 4. Workbench Layout, Sidebar, Menus & Status Bar

### 4.1 Bottom Status Bar (`contributes.statusBar` + `statusBar.create`)

```json
"contributes": {
  "statusBar": [
    { "id": "acme.demo.metric", "title": "My Metric", "icon": "lucide:zap", "alignment": "left", "order": 20 }
  ]
}
```

```js
const item = statusBar.create('acme.demo.metric');
item.update({ visible: true, icon: 'lucide:zap', text: '64.2 tok/s', level: 'success', tooltip: 'Click for details' });
item.popover = { render: () => ui.column({ gap: 2, width: 280 }, [ui.text('Details', { variant: 'heading' })]) };
ctx.subscriptions.push(item);
```

### 4.2 Custom Sidebar Layouts, Sections, Layout Presets & Project Menus

- **`contributes.sidebarLayouts`** + `sidebar.registerLayout(id, { open(ctx) { ... } })`: replace the entire primary sidebar with a declarative `ui.*` tree (set `"hideActivityBar": true` for Codex-style single-column layouts).
- **`contributes.sidebarSections`** + `sidebar.registerSection(id, { open(ctx) { ... } })`: inject a collapsible, user-reorderable section into the sidebar.
- **`contributes.layoutPresets`** (pure declarative): bundle named workbench presets (`showActivityBar`, `sidebarMode`, `showRightPanel`, `showStatusBar`, `sidebarSections`).
- **`contributes.menus`**: inject commands into `"sidebar/project/context"`, `"sidebar/item/context"`, `"editor/title"`, `"editor/context"`, `"explorer/context"`, etc. Project menu commands receive `{ projectId, projectName, projectPath, isHidden }` as their first argument, and `"editor/context"` commands also receive `{ editorId, path, languageId, line, column, isRemote, selectedText? }`.
- **`layout`**: `layout.current`, `layout.onDidChange(cb)`, `await layout.applyPreset(presetId)`.

### 4.3 Views, Panels, Editors, Top Indicators & Declarative `ui`

- `views.register(viewId, provider)`
- `panels.register(panelId, provider)`, `panels.setBadge(panelId, text, options)`, `await panels.open(panelId)`
- `editors.register(editorId, provider)` is present in the SDK and manifest schema, but is **not handled by the current desktop host**: no host path opens a contributed editor, and the `document.*` calls made by the SDK's document object have no router handlers. Do not treat editor contributions as usable yet.
- `indicators.create(id)` (top-right toolbar indicator + popover)
- Declarative UI primitives: `ui.column`, `ui.row`, `ui.text`, `ui.button`, `ui.iconButton`, `ui.badge`, `ui.progress`, `ui.divider`, `ui.tabs`, `ui.emptyState`, `ui.input`, `ui.select`, `ui.switch`, `ui.card`, `ui.state(initial)`, `ui.toast(message, { kind?, actions?, persistent?, durationMs?, id? })` (`id` is namespaced per plugin; persistent toasts are capped per plugin and dismissed when the plugin resets), `ui.confirm(...)`, `ui.prompt(...)`, `ui.pick(...)`.

---

## 5. UI & Terminal Color Themes (`contributes.themes`, `theme`)

Themes support full UI tokens, glass/glow visual effects, AND terminal palettes (including **independent Light/Dark terminal theme selection** in **Settings → Terminal** and **Plugin Marketplace**):

```json
{
  "name": "Midnight",
  "appearance": "dark",
  "colors": { "Background": "#0B0F17", "Surface": "#101622", "Foreground": "#E5E7EB", "Accent": "#38BDF8" },
  "terminal": {
    "foreground": "#E2E8F0",
    "background": "#0A0E17",
    "cursor": "#38BDF8",
    "selection": "#38BDF866",
    "ansi": ["#1E2028", "#F87171", "...16 hex colors total..."]
  },
  "effects": { "glass": { "terminalOpacity": 0.88 } }
}
```

- `terminal.selection`: supports `#RRGGBB` (host applies `0x70` alpha automatically for legibility) or `#RRGGBBAA` (exact alpha preserved).
- Runtime theming (requires `"theme": true`): `theme.register(id, definition, label)`, `theme.setOverrides(key, definition)`.

### Package-local composer mascot

A file-backed theme can add a Lottie animation beside local and remote agent composers, without a JavaScript entry point or permissions:

```json
"effects": {
  "mascot": {
    "lottie": "assets/floating-circle.json",
    "size": 44,
    "tint": "#F0EAFA",
    "placement": "composer-top-right",
    "idleSpeed": 0.6,
    "workingSpeed": 1.6,
    "opacity": 1.0
  }
}
```

| Field | Default | Meaning |
| --- | --- | --- |
| `lottie` | Required | Relative `.json` path, starting at the theme JSON's directory. |
| `size` | `44` | Logical pixels, clamped to 24–96. |
| `tint` | Original colors | Optional `#RRGGBB` or `#RRGGBBAA` whole-animation SrcIn tint. |
| `placement` | `composer-top-right` | Also accepts `composer-top-left`; other values warn and use the default. |
| `idleSpeed` | `0.6` | Playback multiplier, clamped to 0–4. Zero holds frame 0. |
| `workingSpeed` | `1.6` | Multiplier while the agent is working, clamped to 0–4; changes blend over 300 ms. |
| `opacity` | `1.0` | Clamped to 0–1. |

### Composer snowfall & corner frost

A theme file or a standalone plugin using `theme.setOverrides({ effects: { composerSnow: { ... } } })` (with `"theme": true`) can layer falling snowflakes, an organic snowdrift cap along the top border, and crystalline corner frost over every composer input card:

```json
"effects": {
  "composerSnow": {
    "enabled": true,
    "density": 0.65,
    "fallSpeed": 1.0,
    "driftHeight": 6.5,
    "skyHeight": 88,
    "frostIntensity": 0.75,
    "wind": 0.2,
    "opacity": 1.0,
    "snowColor": "#FFFFFF",
    "frostColor": "#D8ECFF"
  }
}
```

| Field | Default | Meaning |
| --- | --- | --- |
| `enabled` | `true` | Toggle the effect on or off. |
| `density` | `0.65` | Falling snowflake density, clamped to 0–1 (`0` disables falling particles while keeping drift and frost). |
| `fallSpeed` | `1.0` | Fall speed multiplier, clamped to 0–3 (`0` holds static flakes with zero timer). |
| `driftHeight` | `6.5` | Top-edge snowdrift cap thickness in logical pixels, clamped to 0–14. |
| `skyHeight` | `88` | Height of the falling-snow band above the composer in logical pixels, clamped to 24–160. |
| `frostIntensity` | `0.75` | Inner corner dendritic frost crystal and haze strength, clamped to 0–1. |
| `wind` | `0.2` | Horizontal breeze drift, clamped to `-1`–`1`. |
| `opacity` | `1.0` | Master opacity, clamped to 0–1. |
| `snowColor` | Theme-adaptive | Optional `#RRGGBB` / `#RRGGBBAA` tint for snowdrift and flakes. |
| `frostColor` | Theme-adaptive | Optional `#RRGGBB` / `#RRGGBBAA` tint for corner frost crystals. |

### Generic Visual Overlays (`overlays`, capability `overlays.v1`)

Requires `"permissions": { "theme": true }`. Lets any plugin compose non-interactive GPU Skia visual effects (sakura petals, rain, fireflies, aurora borders, SVG snowdrifts, radial corner glows) over `composer.above`, `composer.inside`, `composer.border`, or `workspace.background` without modifying the host:

```js
import { overlays } from 'octopus';

const handle = overlays.register('sakura', {
  anchor: 'composer.above',
  layers: [
    { kind: 'particles', shape: 'petal', count: 36, colors: ['#FBCFE8', '#F9A8D4', '#FFFFFF'], speed: 0.9, wind: 0.35, bandHeight: 92 },
  ],
});
// handle.update(nextSpec); handle.dispose();
```

Supported layer kinds:
- `particles`: `shape` (`circle` | `snowflake` | `petal` | `rain` | `spark` | `star`), `count` (1–96), `colors` (up to 6 hex), `minSize`, `maxSize`, `speed`, `wind`, `sway`, `bandHeight` (24–180), `opacity`, `accelerateOnAgentWorking`.
- `gradientBorder`: `colors`, `thickness`, `glow`, `animated`, `speed`, `opacity`.
- `canvas`: `coords` (`pixels` | `relative`), `ops` (up to 256 draw ops: `circle`, `rect`, `line`, `path` (SVG `d`), `linearGradientRect`, `radialGlow`).

### Composer Toolbar Actions & Custom Slash Commands (`composer`, capabilities `composer.actions`, `composer.slashCommands`)

Declare actions under `contributes.composerActions` (`[{ id, title, icon, tooltip, order }]`) and slash commands under `contributes.slashCommands` (`[{ id, name, title, description, icon }]`):

```js
import { composer, ui } from 'octopus';

const btn = composer.createAction('acme.demo.polish');
btn.update({ icon: 'lucide:sparkles', tooltip: 'Polish prompt' });
btn.popover = { render: () => ui.column({ gap: 1, width: 240 }, [ui.text('Quick Polish')]) };
ctx.subscriptions.push(btn);

ctx.subscriptions.push(
  composer.registerSlashCommand('acme.demo.template', ctx => ({
    insertText: 'Please review the diff focusing on edge cases and performance.',
  })),
);
```

---

## 6. Messaging Channels (`contributes.channels`, `channels`, `socket`, `media`, `crypto`)

Messaging channel plugins connect Octopus Bots to external IM platforms (Telegram, Feishu, DingTalk, WeCom, WeChat ClawBot, Slack, Discord, QQ, or custom adapters). The plugin is a thin protocol adapter; access control, pairing, approvals, streaming throttling, markdown dialect conversion, chunking, secret redaction, and persistence are handled by the host `BotChannelRuntime`.

- **Manifest**: declare `"activation": ["onChannel:<id>"]`, `"permissions": { "channels": true, "net": { "hosts": [...], "sockets": [...] } }`, and `"contributes": { "channels": [{ id, title, icon, auth, settings, capabilities }] }`.
- **Registration**: `channels.register(id, { verify?, login?: { start, poll }, start(conn), stop?(conn), send(req, conn), webhook?(req, conn) })`.
- **Inbound**: `conn.receive({ kind: 'message' | 'callback' | 'stop', messageId, conversationKey, conversationType, senderId, senderName, text, mentioned, attachments })`, `conn.status('connecting' | 'online' | 'needs_login' | 'conflict' | 'error', detail)`, `conn.log(level, msg)`, `conn.state.get/set(key)`.
- **Outbound (`send(req, conn)`)**: handles `op: 'send' | 'edit' | 'stream' (phase: 'begin' | 'update' | 'end', text, delta) | 'draft' | 'typing' | 'react' | 'sendFile' | 'commands'`.
- **WebSockets & Media**: `await socket(url)` (allowlisted `wss://`, text + binary frames); `media.download(src, { connId, maxBytes, decrypt })`, `media.upload(fileRef, { url, method, form, fileField, rawBody, encrypt })`, `media.inspect(fileRef)`, `media.readChunk(fileRef, { offset, length })` (outbound host files only, ≤ 512 KB); `crypto.hmacSha256 / sha256 / sha1 / aesCbcDecrypt / aesEcbDecrypt / randomBytes`.
- **External Language Bridge**: for non-JS SDKs (Node/Python/Go), use the built-in `octopus.channel-bridge` channel and connect your local process to `ws://127.0.0.1:<port>/channels/bridge` with the per-channel bearer token.

The resolved real path, including file and directory symlinks, must remain inside the plugin package. Absolute paths, package escapes, missing files and files over 1 MiB warn and disable only the mascot. Package-local `../assets/…` paths from a `themes/` directory are allowed. JSON-only runtime registrations/overrides have no theme directory, so their mascot is ignored with a warning.

Native Skottie renders vectors without loading external images or fonts. Image-bearing animations can load, but their images are omitted. The overlay does not receive pointer input. Hidden, detached, zero-opacity or static mascots stop their frame timer; inactive windows use about 15 fps instead of 30 fps. OS Reduce Motion holds frame 0 and stops the timer. Switching theme releases the old animation; in-flight draw operations retain their own reference until the compositor finishes.

---

## 6. Core Platform APIs

- **`projects`**: `projects.current`, `projects.onDidChangeCurrent(cb)`, `projects.onDidChangeProjects(cb)`, `await projects.all()`, `await projects.groups()`, `await projects.items(projectId?)`, `await projects.select(projectId)`, `await projects.setHidden(projectId, hidden)`, `await projects.activateItem(itemId)` (list/mutations require `projects`).
- **`workspace`**: `workspace.activeItem`, `workspace.items(projectId?)`, `openFile`, `openView`, `activate`, `close`.
- **Reading `projects.current` / `workspace.activeItem`**: they are synchronous reads of the host's current state. Read them in `activate()` and keep them up to date from `projects.onDidChangeCurrent`; do not call them from `render`, `ui.showDialog` bodies or from the same turn that just launched an agent tab, where the host is still changing its layout. Launch agents one at a time (await each `agents.launch*` before the next) and defer UI work such as toasts or status-bar updates for a moment after a launch returns.
- **Faults**: the host logs an unhandled promise rejection and keeps the plugin running. An internal engine error restarts the plugin and has its own, larger budget than script crashes (several script crashes in five minutes still stop it, see `PluginManagerOptions.MaxEngineFaults` vs `MaxCrashes`).
- **`fs`**: scoped file access through `stat`, `exists`, `list`, `readText`, `readBytes`, `isBinary`, `writeText`, `writeBytes`, `appendText`, `createDirectory`, `rename`, `copy`, `delete`, `watch`, `findFiles`, `searchNames`, `searchText`, `readLines`, `tail`, `scanJsonLines`, `scanUsageDb`, `statMany`, `scopes`, and `requestAccess`. There are no `fs.data`, `fs.tmp`, `fs.project`, `fs.external`, `fs.agentData`, or `fs.picked` namespace objects in the ES module; use `ctx.dataPath` / `ctx.tmpPath` plus the declared permission scopes.
- **`net.fetch(url, init)`**, **`process.run(program, args, options)`**, **`git`**, **`secrets`**, **`config`**, **`devices`**, **`system`**, **`clipboard`**, **`notifications`**, **`shell.open`**, **`l10n`**, **`scheduler`**, and **`permissions`** are handled by the current desktop host.
- **`notifications.show(title, body, options?)` takes positional strings**, not an object. Options: `kind` (`info` default, `success`, `warning`, `danger`/`error`), `id` (reusing it replaces the prior notification), `duration` in milliseconds (`0` keeps it visible; positive values clamp to 500 ms–24 h), and `actions` (`{ label, onClick }`; the in-app toast host currently displays the first action button). The legacy top-level `onClick` is shown as a fallback action when `actions` is empty. Example: `await notifications.show('Title', 'Body', { kind: 'warning', id: 'acme.todo.daily', duration: 0, actions: [{ label: 'Open', onClick: () => openTodo() }] })`.
- **`notifications.dismiss(id)`** closes a notification by the same plugin-scoped `id`: `await notifications.dismiss('acme.todo.daily')`. These notification options and `dismiss` require `"engines": { "engine": ">=2.3.0" }` when the plugin depends on them.
- **`env`**: `env.appVersion` (Octopus desktop version), `env.apiVersion` (`0`), `env.engineVersion` (independent Plugin Engine semver, currently `"2.9.0"`), `env.platform`, `env.language`, `env.isDev`, `env.onDidChangeLanguage(cb)`.

### 6.1 Current handled vs export-only API boundary

This boundary is the current desktop host implementation, not a promise of future API stability. The SDK may keep an export as a forward-compatible surface before the host implements it. An unimplemented `request` rejects with `OctopusError` code `Unsupported`; an unimplemented fire-and-forget `notify` is only logged by the host, and an event subscription with no emitter never fires.

| Surface | Current host status |
| --- | --- |
| `terminals.*` | **Handled (Engine >= 2.6.0).** `terminals.list()`, `getScreenText()`, `sendText()`, `create()`, `onDidOpen`/`Close`/`Title`/`Cwd`/`Bell`, `onDidWriteData` (100 ms coalesced chunks), and `registerLinkProvider` (gated by `permissions.terminal`: `read` / `write` / `create`). |
| `fs.open(path, mode)` and `fs.handle.*` | **Export-only / unimplemented.** `fs.open`, `fs.handle.read`, `fs.handle.write`, and `fs.handle.close` have no router handlers. Use the bounded whole-file, line, tail, search, or scan APIs above. |
| `workers.spawn()` | **Explicitly unsupported in the SDK.** It throws `OctopusError` code `Unsupported` locally before any host call. |
| `tasks.registerProvider()` | **Export-only / unimplemented.** `tasks.register`, `tasks.unregister`, and `tasks.refresh` have no host handlers. |
| `decorations.*` | **Handled (Engine >= 2.5.0).** File tree badges/tooltips (`registerFileDecorationProvider`), sidebar item badges/dots (`setItemDecoration`), and project rail counts (`setProjectBadge`). |
| `textEditor.*` | **Handled (Engine >= 2.5.0).** Built-in code editor inspection, gutter markers, line/inline decorations, ViewZones, edits, lifecycle events (`permissions.textEditor`: `decorate` / `read` / `write`), and `textEditor.runAction` (Engine >= 2.8.0). |
| `lsp.*` | **Handled (Engine >= 2.8.0).** Semantic navigation (`lsp.definition`, `lsp.typeDefinition`, `lsp.declaration`, `lsp.implementation`, `lsp.findReferences`) returning `{ path, line, column, length?, preview? }` (`permissions.lsp`: `true` / `"read"`). |
| `agents.registerStatusProvider()` | **Export-only / unimplemented.** `status.register` and `status.unregister` have no host handlers. Other documented `agents` hooks/providers listed in §3 are separate and are handled. |
| `editors.register()` / `document.*` | **Handled (Engine >= 2.6.0).** Custom file editors declared via `contributes.editors` (both declarative `ui.*` and `renderer: "webview"`) with scoped `document.readText`/`readBytes`/`writeText`/`writeBytes` and `document.changed`. |
| `slots.*` / `ui.canvas` / `webview` | **Handled (Engine >= 2.6.0).** Unified workbench UI slots (`contributes.slots`), interactive `ui.canvas` + layout props, and sandboxed loopback `webview` renderer (`permissions.webview`). |
| `context.*` / `keybindings` / `octopus.*` catalog | **Handled (Engine >= 2.7.0).** Read-only host context keys + plugin-namespaced `context.set`, global `contributes.keybindings` with `when` evaluation, and built-in `octopus.*` command catalog listed by `commands.list()`. |
| `textEditor.onWillSave` / `composer.onWillSendPrompt` / `agents.registerToolMiddleware` | **Handled (Engine >= 2.7.0).** Circuit-broken pipeline interceptors (500 ms save timeout, 300 ms prompt/tool timeout) gated by `textEditor.write`, `agents.promptIntercept`, and `agents.toolMiddleware`. |
| `plugins.exports` / `extensionDependencies` | **Handled (Engine >= 2.7.0).** Cross-plugin async RPC via `activate()` return value + `plugins.getExports(pluginId)` with automatic dependency activation and cycle/depth guards. |
| `sidebar.registerLayout()` / `registerSection()` | **Handled** for declared layouts/sections. The imperative `sidebar.refresh()` notification is currently unhandled, so model refreshes through host re-rendering or state invalidation rather than depending on that call. |
| `views`, `panels`, `editors`, `slots`, `terminals`, `statusBar`, `indicators`, `layout`, `sessions`, `mcp`, `overlays`, `composer`, `timeline`, `textEditor`, `decorations`, agent launch/context/approval providers | **Handled** subject to their manifest contributions, permissions, and the desktop-only constraints documented above. |

Event caveat: `settings.onDidChange` and `view` focus events currently have no host emitter even where related snapshot/request APIs exist. Project, workspace, app state/wake, theme appearance, language, configuration, permission, device, usage, layout, session, `git.onDidChange`, `textEditor.*`, `document.changed`, `terminals.*`, file-watch/search, resize, and progress-cancellation events do have host emitters.

Activation has two independent limits. The host waits at most **30 seconds** for `activate()`'s result before failing activation (`PluginHost.ActivateTimeout`). Separately, Jaunt budgets the lifecycle dispatch turn itself at **10 seconds / 300,000,000 instructions**; normal and render turns have smaller budgets. Do not treat the 30-second host response deadline as the engine turn budget.

### Project groups and appearance (2.1.0+)

`await projects.groups()` requires the existing `"projects": "read"` permission and resolves to a `ProjectGroup[]`:

```ts
type ProjectGroup = {
  id: string;
  name: string;
  color: string | null;
  mergeWorkspaces: boolean;
  projectIds: string[];
};
```

Groups and their members follow the order in the desktop project store. Empty groups are included. Join `projectIds` to `projects.all()` by `id`; ungrouped projects do not appear in any group. This includes SSH and remote projects tracked by the desktop using their IDs and group assignments on that desktop. It does not fetch groups from another host.

`projects.onDidChangeProjects(cb)` also fires for group creation, edits, deletion, membership and order changes. Its callback still receives the project array; read `projects.groups()` again for the latest groups. Opening or closing a native rail group does not change this metadata.

`projects.all()` and the event array include the existing `color` (`string | null`) and an optional `icon` (`string`) for a configured built-in icon. `lucide:` references work with `ui.icon`; `pixel:` references identify the native pixel icons. Thumbnail files, paths and bytes are not exposed. `projects.current` and its change event keep their existing fields.

Declare `"engine": ">=2.1.0"` if the plugin requires group or icon metadata.

### Background project creation & project-bound Bots (2.9.0+)

Plugins targeting `engines.engine >= 2.9.0` can scaffold a local project in the background inside a user-authorized parent folder and bind or create a dedicated Bot without interrupting the user's active session, project, or terminal:

- **Parent directory authorization** (choose one):
  - Runtime consent prompt: `const grant = await fs.requestAccess({ kind: 'folder', access: 'readwrite', reason: '...' })` (returns `{ kind: 'picked', root, access: 'readwrite' }`), or
  - Manifest static scope: `permissions.fs.external` entry with `"access": "readwrite"` on an explicit concrete folder.
  - Call `await projects.authorizedRoots()` (requires `"projectAdmin": "write"`) to inspect active writable roots.
- **Create project (`projects.createInAuthorizedRoot`)**: requires `"projectAdmin": "write"` + an active writable root covering `parentDir`. Does not steal focus, switch active project/Bot mode, or open terminals. Enforces canonical relative paths, symlink-escape rejection (`SymlinkEscape`), case-insensitive project name uniqueness (`NameConflict`), directory uniqueness (`DirectoryInUse`), and idempotency (`IdempotencyConflict`).
- **Bind/create dedicated Bot (`bots.bindProject`)**: requires **both** `"bots": "write"` and `"projectAdmin": "write"` (`"bots": "read"` is rejected). Selects an unbound or matching dedicated Bot (`botId`, refusing `octopus-default` or another project's Bot with `BotInUse`) or creates one from an approved built-in template returned by `await bots.templates()` (`blank`, `pr`, `ci`, `daily`). Newly created Bots inherit default chat approval (`permissionMode: "same_as_chat"`, channel `"auto"` approval is rejected) and leave automated look-around/memory schedules disabled (`LookAroundEnabled = false`, `TidyUpMemoryEnabled = false`, empty `Schedules`).

```js
import { fs, projects, bots } from 'octopus';

export async function provisionWorkspaceBot(parentDir, folderName, displayName, idempotencyKey) {
  let roots = await projects.authorizedRoots();
  if (!roots.some(r => r.root === parentDir)) {
    const grant = await fs.requestAccess({
      kind: 'folder',
      access: 'readwrite',
      reason: 'Create new project directories inside your authorized folder.',
    });
    if (!grant) return null;
    parentDir = grant.root;
  }

  const project = await projects.createInAuthorizedRoot({
    parentDir,
    relativeDir: folderName,
    name: displayName,
    idempotencyKey: `proj:${idempotencyKey}`,
  });

  const binding = await bots.bindProject({
    projectId: project.projectId,
    idempotencyKey: `bot:${idempotencyKey}`,
    create: { templateId: 'pr', name: `${displayName} Bot` },
  });

  return { project, binding };
}
```

### Plugin Engine Version Gating (`engines.engine`)

Octopus versions its plugin runtime independently from the desktop app release via `PluginApi.CurrentEngineVersion` (currently `2.9.0`):

```json
"engines": {
  "api": 0,
  "engine": ">=2.0.0",
  "octopus": ">=1.0.0"
}
```

- `engines.api` (required, currently `0`): coarse manifest/protocol major.
- `engines.engine` (recommended): semver range (`>=2.0.0`, `>=2.0.0 <3.0.0`, `^2.0.0`, etc.) checked against the host's dedicated Plugin Engine version (`1.0.0` = initial Jaunt runtime; `2.0.0` = MCP tools/servers, agent hooks, session control/telemetry, workbench layouts/status bar, bundled skills, terminal selection/independent themes; `2.1.0` = project groups and project icon metadata; `2.2.0` = managed binaries, supervised spawned processes, QR/image components; `2.3.0` = persistent/replaceable notifications and `notifications.dismiss`; `2.4.0` = dialog sizing options on `ui.showDialog`; `2.5.0` = built-in `textEditor` primitives, structured `git.show`/`git.diffHunks`/`git.onDidChange`/`octopus.git.stageHunk`, and workspace `decorations.*`; `2.6.0` = sandboxed `webview` renderer, interactive `ui.canvas` + layout props, unified `slots`, custom `editors.register` + `document.*`, and live `terminals.*`; `2.7.0` = built-in `octopus.*` command catalog, `context.*` + `keybindings`, circuit-broken pipeline interceptors, and cross-plugin `plugins.exports`; `2.8.0` = reactive `context.*` keys in `contributes.panels[].when`, reserved clickable editor gutter columns + `arrow` shape, `workspace.openFile` line/column navigation, project `runConfigurations`, rich `ui.tree`, `lsp.*` semantic navigation + `"lsp"` permission, `"editor/context"` menus, and `textEditor.runAction`; `2.9.0` = `projects.authorizedRoots()`, `projects.createInAuthorizedRoot()`, `bots.templates()`, and `bots.bindProject()` for background project provisioning inside pre-authorized directories).
- `engines.octopus` (optional): semver range checked against the desktop app version when a plugin depends on a specific app build.
- Malformed `engines.engine` ranges are manifest errors. Packages whose `engines.engine` range does not include the host's engine version are rejected at **install time** (`.octoplugin` / marketplace / deep link) before files are copied, and marked `Incompatible` if present on disk or in dev directories.

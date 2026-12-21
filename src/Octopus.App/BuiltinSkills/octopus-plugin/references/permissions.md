# Octopus Plugin Permissions & Marketplace Risk Grades

Every capability must be declared in `plugin.json` under `"permissions"` and granted by the user. Marketplace automated scanning grades every `.octoplugin` into **Low**, **Medium**, or **High** risk based on the highest declared permission.

## Permission Reference

| Manifest Declaration | Internal Key | Risk | Description |
|---|---|---|---|
| Pure declarative (`themes`, `prompts`, `skills`, `layoutPresets`, `agents`) | *(none)* | **Low** | No JS runtime started; fastest approval path. |
| `"projects": "read"` | `projects` | **Low** | Read projects, groups and tabs; drive project selection/hide/activation. |
| `"projectAdmin": "write"` | `projectAdmin` | **Medium** | Organize projects (rename, group, move) and create/register projects inside pre-authorized writable directories in the background. |
| `"bots": "read"` / `"write"` | `bots` | **Low** (`read`) / **Medium** (`write`) | Read/switch Bots (`read`), or create approved-template Bots and bind dedicated Bots/channels to projects (`write`, paired with `projectAdmin`). |
| `"devices": "read"` | `devices` | **Low** | List local, remote, and SSH devices. |
| `"settings": "read"` | `settings` | **Low** | Read appearance & language settings. |
| `"notifications": true` | `notifications` | **Low** | Show, replace, and dismiss desktop toast notifications. |
| `"theme": true` | `theme` | **Low** | Register runtime themes or theme overrides. |
| `"clipboard": ["write"]` | `clipboard.write` | **Low** | Write text to system clipboard. |
| `"agents": { "sessions": ["lifecycle"] }` | `agents.sessions.lifecycle` | **Low** | Read privacy-minimal, cursor-resumable agent lifecycle events and active session snapshots for explicitly opted-in projects (status transitions only; no prompts, transcripts, paths, or raw errors). |
| `"mcp": { "tools": true }` | `mcp.tools` | **Medium** | Host JS MCP tools in Octopus's `octopus-plugins` gateway (tools remain bound by the plugin's own permissions). |
| `"agents": { "sessions": ["read"] }` | `agents.sessions.read` | **Medium** | List open agent sessions and subscribe to session/turn/tool lifecycle events. |
| `"agents": { "sessions": ["draft"] }` | `agents.sessions.draft` | **Medium** | Append text, images, or context cards to an open local GUI agent session draft without auto-sending. |
| `"agents": { "context": true }` | `agents.context` | **Medium** | Provide custom `@mention` context items in the agent composer. |
| `"agents": { "signals": { ... }, "probes": { ... } }` | `agents.signals.*` / `agents.probes.*` | **Medium** (High for sensitive channels) | Structured agent telemetry (`prompt-submit`, `permission-request`, `pre-tool-use`, `post-tool-use` are **High** risk). |
| `"fs": { "project": { "access": "read" } }` | `fs.project` | **Medium** | Read files inside the active project (sensitive files like `.env`, `*.pem` blocked by default). |
| `"git": "read"` | `git` | **Medium** | Read-only Git status, branch, log, and diff. |
| `"lsp": true` / `"lsp": "read"` | `lsp` | **Medium** | Query semantic code navigation (`definition`, `typeDefinition`, `declaration`, `implementation`, `findReferences`) via attached language servers. |
| `"workspace": "write"` | `workspace` | **Medium** | Open, activate, and close workspace tabs. |
| `"net": { "hosts": ["api.example.com"] }` | `net` | **Medium** | HTTPS requests to explicit hostnames (wildcards like `*.example.com` escalate to **High**). |
| `"shell": { "open": ["example.com"] }` | `shell.open` | **Medium** | Open allowlisted URLs in the default browser. |
| `"system": ["metrics"]` | `system.metrics` | **Medium** | Read CPU, memory, disk, network, and process stats. |
| `"mcp": { "servers": true }` | `mcp.servers` | **High** | Inject external `stdio` / `http` / `sse` MCP servers when launching agents. |
| `"agents": { "launch": true }` | `agents.launch` | **High** | Launch coding agents programmatically. |
| `"agents": { "launchHooks": true }` | `agents.launchHooks` | **High** | Augment agent launches with dynamic env vars, instructions, or MCP servers (dangerous env vars like `PATH`, `LD_PRELOAD`, `DYLD_*`, `OCTOPUS_*` tokens are always blocked by the host). |
| `"agents": { "sessions": ["control"] }` | `agents.sessions.control` | **High** | Send prompts to or cancel running agent sessions. |
| `"agents": { "approval": true }` | `agents.approval` | **High** | Inspect or block agent tool approval requests via guardrail hooks. |
| `"channels": true` | `channels` | **High** | Connect a Bot to an external IM platform (`channels.register`, `media.download`/`upload`/`inspect`/`readChunk`, long-poll timeouts up to 90s). |
| `"net": { "sockets": ["wss.example.com"] }` | `net.sockets` | **Medium** | Open `wss://` WebSocket connections to allowlisted hosts (private/loopback IPs blocked by default, max 2 sockets per plugin). |
| `"fs": { "project": { "access": "readwrite" } }` / `external` / `agentData` | `fs.*` | **High** | Write project files or access paths outside the project. |
| `"secrets": true` | `secrets` | **High** | Store and read plugin-scoped secrets in the OS keychain. |
| `"process": { "run": [...] }` | `process.run` | **High** | Run allowlisted external executables. |
| `"terminal": ["read", "write", "create"]` | `terminal.*` | **High** | Read terminal screen text, send input, or spawn terminals. |
| `"clipboard": ["read"]` | `clipboard.read` | **High** | Read system clipboard contents. |
| `"unsafeEval": true` | `unsafeEval` | **High** | Dynamic JS evaluation; avoid unless strictly required. |

## Best Practices

1. **Prefer `mcp.tools` over `mcp.servers`**: Hosting JS tools in Octopus's built-in `octopus-plugins` gateway needs no external binaries, carries **Medium** instead of **High** risk, and automatically works across ACP GUI and CLI launches.
2. **Use `"optional": true`** for non-core capabilities and call `permissions.has(key)` / `await permissions.request(key, reason)` at point-of-use.
3. **Never ask for wildcard `net.hosts`** when you only talk to known API endpoints.
4. **Always provide localized `reason`** strings (`"localized": { "zh-CN": { "reason": "..." } }`) for external/agentData paths.

// The usage history tab (design/plugins/12 §10, issue #140): tokens per day, per agent and per model, from the local
// session records of Claude, Codex, Antigravity CLI, GitHub Copilot CLI, Grok CLI, Devin CLI and OpenCode. Only time,
// model, token counts and cost numbers are read (fs.scanJsonLines and fs.scanUsageDb project them in the host; Grok's
// usage.json holds only usage figures); conversation text never reaches the plugin.
//
// Files are scanned incrementally and historical scan/export snapshots preserve their price version (source, syncedAt,
// estimatedAt, and snapshot cost) alongside token breakdowns so models.dev price updates never silently overwrite
// historical amounts. Users can inspect the current-price delta and explicitly re-estimate at current prices.
//
// Cost of keeping it (every step is bounded by what changed, never by how much history there is):
// - One row per day, directory, agent and model. Besides the token totals a row keeps only the part of its
//   table-priced tokens that came from replies past the model's context tier, which is all re-estimating needs.
// - Rows live per day in memory; summaries and views walk only the days they show.
// - On disk each day is one segment file (`usage/<day>.<gen>.json`) holding that day's rows and the scan state of the
//   session files that last changed that day; `usage/manifest.json` names the live generation of each segment and is
//   written last, so a crash leaves either the old or the new state, never half of one. A save rewrites only the
//   segments that changed (normally today's); segments older than MAX_DAYS are dropped whole.
// - Scans list only files modified since the previous listing (a full listing every few hours notices deletions) and
//   read session records in small pages, so no reply is big enough for the host's large-object heap.

import { agents, env, fs, path as octopusPath, permissions, projects, ui } from 'octopus';
import { costAtPrice, costOf, ensurePrices, priceOf, priceSource, samePrice } from './pricing.js';
import { compact, formatPriceVersion, money } from './bill.js';
import { openBillExport } from './export.js';

const t = (zh, en) => ((env.language ?? '').startsWith('zh') ? zh : en);
const DAY = 24 * 60 * 60_000;
// The tab charts up to 30 days; the bill export reaches back as far as this (a quarter, or a month and a half more).
const MAX_DAYS = 92;
/** The single-file store of versions up to 2: read once to migrate, then left untouched for a rollback. */
const LEGACY_SNAPSHOT_FILE = 'usage-snapshot.json';
const STORE_DIR = 'usage';
const MANIFEST_FILE = 'manifest.json';
const STORE_VERSION = 3;
const BILL_SNAPSHOTS_FILE = 'bill-snapshots.json';
const MAX_EXPORT_SNAPSHOTS = 50;
/** Rows per scanJsonLines page: small enough that a reply (~170 bytes a row) stays out of the large-object heap. */
const SCAN_PAGE_ROWS = 200;
/**
 * Rows per scanUsageDb page. Kept large: past the first page the Devin query checks every row against the rows before
 * its cursor (to drop a reply seen in an earlier scan), so small pages turn one scan quadratic.
 */
const DB_PAGE_ROWS = 5000;
/** How often a scan lists every session file (to notice deleted ones); in between it lists only modified ones. */
const FULL_LISTING_EVERY = 6 * 60 * 60_000;
/** Listings ask for files modified since the previous listing minus this, for coarse or skewed file clocks. */
const LISTING_OVERLAP = 10 * 60_000;
/** Views are told about scan progress at most this often. */
const PROGRESS_NOTIFY_MS = 500;
/** Files modified this recently are read first and at full speed: today's spend (and the budget guard) needs them. */
const RECENT_WINDOW = 2 * DAY;
/** Older backlog (a first scan, or after the store was lost) is read at most this fast, so it never hogs a core or the disk. */
const BACKLOG_BYTES_PER_SECOND = 150 * 1024 * 1024;
/** A long scan saves what it has read this often, so quitting part way doesn't lose it. */
const SCAN_SAVE_EVERY = 30_000;
const num0 = v => (typeof v === 'number' && Number.isFinite(v) && v > 0 ? v : 0);
// The project key of records with no working directory at all (some agents log none): it groups "we don't know" rows
// without dropping them, and a budget can even be set on it. It is not a path, so it can never collide with one.
const UNKNOWN_PROJECT = '?';

/** path → per-file incremental cursor/state; `seg` is the day segment that stores it (the day it last changed). */
const files = new Map();
/** day → paths of the file states stored in that day's segment. */
const segFiles = new Map();
/**
 * day → (JSON [cwd, agent, model] → row). A row is { day, cwd, agent, model, requests, input, output, cache,
 * cacheRead, cacheWrite5m, cacheWrite1h, total, cost, unpriced, directCost, nonDirect, tierPart, snapshotPrice,
 * priceSource, priceSyncedAt, estimatedAt }: `nonDirect` holds the tokens priced from the table (not by the agent),
 * `tierPart` the share of them from replies whose prompt passed the model's context tier.
 */
const days = new Map();
/** Every model that has rows, kept up to date as rows are added. */
const knownModels = new Set();
/** Days whose segment changed since the last save. */
const dirtyDays = new Set();
/** Live segment generations as the manifest names them: day → gen; `gen` is the last generation used. */
let manifest = { gen: 0, segs: new Map() };
let manifestDirty = false;
/** False when the store on disk could not be read: nothing is written over it (or removed) this session. */
let storeWritable = false;
/** Price entries shared by every row estimated at the same price, so thousands of rows keep a handful of objects. */
const internedPrices = new Map();
/** { source, syncedAt?, count, estimatedAt, mixed } of the active historical snapshot. */
let snapshotMeta = null;
/** Locked bill export snapshots persisted without conversation text. */
let exportSnapshots = [];
let snapshotLoaded = false;
let loadPromise = null;
let saveChain = Promise.resolve();
/** When the last full and the last listing of session files started (ms). */
let lastFullListing = 0;
let lastListing = 0;
/** Rows made since start: a scan compares it to tell whether it added any. */
let rowsCreated = 0;

/**
 * Local projects as `projects.all` last answered them: [{ key, name, roots }], where `key` is the normalized project
 * root path and `roots` every directory belonging to the project (its root and its branch workspaces). Null when the
 * host did not answer (no grant or an older host): recorded directories then stay as they were read.
 */
let projectIndex = null;
/** cwd → project key, valid for the current `projectIndex`. */
const projectKeyCache = new Map();
let scanning;
let reestimating = false;
let pricePollTimer;
let pricePollAttempts = 0;
let progress = { done: 0, total: 0 };
let skipped = 0;
let lastScan;
let openHistoryViews = 0;
const listeners = new Set();

const SOURCES = [
  {
    agent: 'claude',
    glob: 'projects/**/*.jsonl',
    where: { type: 'assistant' },
    // Claude writes one line per content block of a reply, consecutively, each with the reply's whole usage: the host
    // drops the consecutive repeats and `add` catches any left at a page boundary.
    distinctBy: 'message.id',
    modelsOf: (file, rows) => rows.map(row => row[2]),
    select: ['timestamp', 'requestId', 'message.model', 'message.usage.input_tokens', 'message.usage.output_tokens',
      'message.usage.cache_creation_input_tokens', 'message.usage.cache_read_input_tokens',
      'message.usage.cache_creation.ephemeral_1h_input_tokens', 'cwd', 'message.id'],
    add(file, [timestamp, requestId, model, input, output, cacheWrite, cacheRead, write1h, cwd, messageId]) {
      // Claude Code 2.1.3x no longer writes requestId: the reply's message id identifies it then (without it, every
      // content block counted the reply's usage again). A reply's lines are consecutive, so only the last reply id of
      // the file is kept (the host already drops repeats inside a page); an older per-file window is read once.
      const replyId = requestId || messageId;
      if (replyId) {
        if (file.lastReply === replyId || file.seen?.has(replyId)) return;
        file.lastReply = replyId;
        delete file.seen;
      }
      // Cache writes cost more for the 1-hour cache than for the 5-minute one; without the split, all are 5-minute.
      const oneHour = Math.min(write1h ?? 0, cacheWrite ?? 0);
      record(timestamp, 'claude', model ?? 'unknown', {
        input: input ?? 0, output: output ?? 0, cacheRead: cacheRead ?? 0, cacheWrite5m: (cacheWrite ?? 0) - oneHour, cacheWrite1h: oneHour,
      }, { cwd });
    },
  },
  {
    agent: 'codex',
    glob: 'sessions/**/rollout-*.jsonl',
    where: { 'payload.type': 'token_count' },
    modelsOf: file => [file.model],
    select: ['timestamp', 'payload.info.total_token_usage.input_tokens', 'payload.info.total_token_usage.output_tokens',
      'payload.info.total_token_usage.cached_input_tokens', 'payload.info.total_token_usage.total_tokens'],
    async prepare(file, path) {
      if (file.model !== undefined) return;
      // The first turn_context line carries the model and the directory the session runs in.
      const first = await fs.scanJsonLines(path, { where: { type: 'turn_context' }, select: ['payload.model', 'payload.cwd'], limit: 1 });
      file.model = first.rows[0]?.[0] ?? 'unknown';
      file.cwd = first.rows[0]?.[1];
    },
    add(file, [timestamp, input, output, cached, total]) {
      // Codex reports running totals per session: the usage of a turn is the difference to the previous total.
      if (typeof total !== 'number') return;
      const last = file.lastTotal ?? { input: 0, output: 0, cached: 0, total: 0 };
      if (total < last.total) return;
      const delta = { input: (input ?? 0) - last.input, output: (output ?? 0) - last.output, cached: (cached ?? 0) - last.cached };
      file.lastTotal = { input: input ?? 0, output: output ?? 0, cached: cached ?? 0, total };
      if (delta.input + delta.output <= 0) return;
      record(timestamp, 'codex', file.model ?? 'unknown', { input: Math.max(0, delta.input - delta.cached), output: delta.output, cacheRead: Math.max(0, delta.cached) }, { cwd: file.cwd });
    },
  },
  {
    agent: 'agy',
    glob: 'brain/*/.system_generated/logs/transcript.jsonl',
    select: ['type', 'created_at', 'model', 'input_tokens', 'output_tokens', 'cache_read_tokens'],
    modelsOf: (file, rows) => [file.model, ...rows.map(row => row[2])],
    add(file, [type, timestamp, model, input, output, cacheRead]) {
      if (type === 'PLANNER_RESPONSE' && typeof model === 'string' && model.length > 0) file.model = model;
      if (type !== 'PLANNER_RESPONSE' && type !== 'CHECKPOINT') return;
      const inp = num0(input);
      const out = num0(output);
      const cr = num0(cacheRead);
      if (inp + out + cr <= 0) return;
      // Antigravity CLI records non-cached input_tokens separately from cache_read_tokens; its transcript has no
      // working directory, so these rows stay unattributed.
      record(timestamp, 'agy', model || file.model || 'unknown', { input: inp, output: out, cacheRead: cr });
    },
  },
  {
    agent: 'copilot',
    glob: 'session-state/**/events.jsonl',
    select: [
      'type', 'timestamp', 'id',
      'data.usage.model', 'data.usage.inputTokens', 'data.usage.outputTokens', 'data.usage.cacheReadTokens', 'data.usage.cacheWriteTokens', 'data.usage.serviceRequestId',
      'data.model', 'data.inputTokens', 'data.outputTokens', 'data.cacheReadTokens', 'data.cacheWriteTokens',
      'data.modelMetrics',
    ],
    async prepare(file, path) {
      if (file.cwdPrepared) return;
      file.cwdPrepared = true;
      // session.start carries the directory the session runs in (data.context.cwd).
      const first = await fs.scanJsonLines(path, { where: { type: 'session.start' }, select: ['data.context.cwd'], limit: 1 });
      file.cwd = first.rows[0]?.[0];
    },
    modelsOf(file, rows) {
      const models = [];
      for (const row of rows) {
        if (row[3]) models.push(row[3]);
        if (row[9]) models.push(row[9]);
        if (row[14] && typeof row[14] === 'object') models.push(...Object.keys(row[14]));
      }
      return models;
    },
    add(file, [type, timestamp, id, uModel, uIn, uOut, uCacheRead, uCacheWrite, uReqId, aModel, aIn, aOut, aCacheRead, aCacheWrite, metrics]) {
      if (type === 'session.usage_record' || type === 'assistant.usage') {
        const dedup = type === 'session.usage_record' ? (uReqId || id) : id;
        if (dedup) {
          file.seen ??= new Set();
          if (file.seen.has(dedup)) return;
          if (file.seen.size >= 64) file.seen.delete(file.seen.values().next().value);
          file.seen.add(dedup);
        }
        const model = type === 'session.usage_record' ? uModel : aModel;
        const rawIn = num0(type === 'session.usage_record' ? uIn : aIn);
        const out = num0(type === 'session.usage_record' ? uOut : aOut);
        const cacheRead = num0(type === 'session.usage_record' ? uCacheRead : aCacheRead);
        const cacheWrite = num0(type === 'session.usage_record' ? uCacheWrite : aCacheWrite);
        if (rawIn + out + cacheRead + cacheWrite <= 0) return;
        file.hasPerCallUsage = true;
        // Copilot's inputTokens includes cacheReadTokens and cacheWriteTokens (verified against shutdown tokenDetails).
        record(timestamp, 'copilot', model || 'unknown', {
          input: Math.max(0, rawIn - cacheRead - cacheWrite), output: out, cacheRead, cacheWrite5m: cacheWrite,
        }, { cwd: file.cwd });
        return;
      }
      if (type === 'session.shutdown' && !file.hasPerCallUsage && metrics && typeof metrics === 'object') {
        // Sessions without per-call usage events still summarize totals in session.shutdown.modelMetrics; take deltas across resumes.
        file.lastShutdown ??= new Map();
        for (const [model, m] of Object.entries(metrics)) {
          const u = m?.usage;
          if (!u || typeof u !== 'object') continue;
          const cur = {
            requests: num0(m?.requests?.count),
            input: num0(u.inputTokens),
            output: num0(u.outputTokens),
            cacheRead: num0(u.cacheReadTokens),
            cacheWrite: num0(u.cacheWriteTokens),
          };
          const prev = file.lastShutdown.get(model);
          const reset = !prev || cur.input < prev.input || cur.output < prev.output;
          const dIn = reset ? cur.input : cur.input - prev.input;
          const dOut = reset ? cur.output : cur.output - prev.output;
          const dCr = reset ? cur.cacheRead : Math.max(0, cur.cacheRead - prev.cacheRead);
          const dCw = reset ? cur.cacheWrite : Math.max(0, cur.cacheWrite - prev.cacheWrite);
          const dReq = reset ? cur.requests : Math.max(0, cur.requests - prev.requests);
          file.lastShutdown.set(model, cur);
          if (dIn + dOut + dCr + dCw <= 0) continue;
          record(timestamp, 'copilot', model || 'unknown', {
            input: Math.max(0, dIn - dCr - dCw), output: dOut, cacheRead: dCr, cacheWrite5m: dCw,
          }, { requests: Math.max(1, dReq), cwd: file.cwd });
        }
      }
    },
  },
  {
    agent: 'grok',
    kind: 'json',
    glob: 'sessions/**/usage.json',
    async scanFile(file, path) {
      // usage.json holds no cwd, but its address is sessions/<encoded cwd>/<session>/usage.json.
      if (file.cwd === undefined) file.cwd = grokCwdOf(path) ?? null;
      const text = await fs.readText(path);
      let data;
      try {
        data = JSON.parse(text);
      } catch {
        skipped += 1;
        return;
      }
      if (!data || typeof data !== 'object') return;
      const turns = Array.isArray(data.turns) && data.turns.length > 0 ? data.turns : null;
      const items = [];
      if (turns) {
        file.seenTurns ??= new Set();
        for (let i = 0; i < turns.length; i++) {
          const turn = turns[i];
          if (!turn || typeof turn !== 'object') continue;
          const key = turn.turnNumber ?? i;
          if (file.seenTurns.has(key)) continue;
          items.push({ key, timestamp: turn.endedAt ?? data.updatedAt, turn });
        }
      } else if (data.session && typeof data.session === 'object' && !file.recordedSession) {
        items.push({ key: 'session', timestamp: data.updatedAt, turn: data.session });
      }
      if (items.length === 0) return;
      const models = [];
      for (const { turn } of items) {
        if (turn.modelUsage && typeof turn.modelUsage === 'object') models.push(...Object.keys(turn.modelUsage));
        if (turn.primaryModelId) models.push(turn.primaryModelId);
      }
      await ensurePrices(models);
      for (const { key, timestamp, turn } of items) {
        const byModel = turn.modelUsage && typeof turn.modelUsage === 'object' && Object.keys(turn.modelUsage).length > 0
          ? Object.entries(turn.modelUsage)
          : [[turn.primaryModelId ?? 'unknown', turn]];
        for (const [model, u] of byModel) {
          if (!u || typeof u !== 'object') continue;
          const rawIn = num0(u.inputTokens);
          const out = num0(u.outputTokens);
          const cacheRead = num0(u.cachedReadTokens);
          const cacheWrite = num0(u.cacheCreationTokens);
          if (rawIn + out + cacheRead + cacheWrite <= 0) continue;
          // Grok's inputTokens includes cachedReadTokens and cacheCreationTokens; costUsdTicks is 10^10 ticks per USD.
          const directCost = typeof u.costUsdTicks === 'number' && Number.isFinite(u.costUsdTicks) && u.costUsdTicks > 0
            ? u.costUsdTicks / 1e10 : undefined;
          record(timestamp, 'grok', model || 'unknown', {
            input: Math.max(0, rawIn - cacheRead - cacheWrite), output: out, cacheRead, cacheWrite5m: cacheWrite,
          }, { requests: Math.max(1, num0(u.modelCalls)), directCost, cwd: file.cwd });
        }
        if (turns) file.seenTurns.add(key);
        else file.recordedSession = true;
      }
    },
  },
  {
    agent: 'devin',
    kind: 'sqlite',
    glob: 'sessions.db',
    async scanFile(file, path, cutoff) {
      file.cursor ??= 0;
      let changedAny = false;
      for (;;) {
        const page = await fs.scanUsageDb(path, { kind: 'devin', afterCursor: file.cursor, sinceMs: cutoff, limit: DB_PAGE_ROWS });
        const rows = Array.isArray(page?.rows) ? page.rows : [];
        if (rows.length > 0) {
          await ensurePrices(rows.map(r => r[2]));
          for (const [, tsMs, model, cwd, input, output, cacheRead, cacheWrite] of rows) {
            const inp = num0(input);
            const out = num0(output);
            const cr = num0(cacheRead);
            const cw = num0(cacheWrite);
            if (inp + out + cr + cw <= 0) continue;
            // Devin's metrics.input_tokens is non-cached input (input_tokens + cache_read_tokens == context_input_tokens).
            record(tsMs, 'devin', model || 'unknown', {
              input: inp, output: out, cacheRead: cr, cacheWrite5m: cw,
            }, { cwd });
            changedAny = true;
          }
        }
        if (typeof page?.nextCursor === 'number' && page.nextCursor > file.cursor) {
          file.cursor = page.nextCursor;
          changedAny = true;
        }
        if (!page || page.done || rows.length === 0) break;
      }
      return changedAny;
    },
  },
  {
    agent: 'opencode',
    kind: 'sqlite',
    glob: 'opencode.db',
    async scanFile(file, path, cutoff) {
      file.cursor ??= 0;
      file.seenDb ??= new Map();
      let afterId;
      let changedAny = false;
      for (;;) {
        const page = await fs.scanUsageDb(path, { kind: 'opencode', afterCursor: file.cursor, afterId, sinceMs: cutoff, limit: DB_PAGE_ROWS });
        const rows = Array.isArray(page?.rows) ? page.rows : [];
        if (rows.length > 0) {
          await ensurePrices(rows.map(r => r[2]));
          for (const [id, tsMs, model, cwd, input, output, cacheRead, cacheWrite, directCost] of rows) {
            const cur = {
              input: num0(input),
              output: num0(output),
              cacheRead: num0(cacheRead),
              cacheWrite: num0(cacheWrite),
              cost: typeof directCost === 'number' && Number.isFinite(directCost) && directCost > 0 ? directCost : 0,
              ts: tsMs,
            };
            const prev = file.seenDb.get(id);
            const dIn = prev ? Math.max(0, cur.input - prev.input) : cur.input;
            const dOut = prev ? Math.max(0, cur.output - prev.output) : cur.output;
            const dCr = prev ? Math.max(0, cur.cacheRead - prev.cacheRead) : cur.cacheRead;
            const dCw = prev ? Math.max(0, cur.cacheWrite - prev.cacheWrite) : cur.cacheWrite;
            const dCost = prev ? Math.max(0, cur.cost - prev.cost) : cur.cost;
            if (!prev || dIn + dOut + dCr + dCw > 0 || dCost > 0) {
              file.seenDb.set(id, cur);
              changedAny = true;
            }
            if (dIn + dOut + dCr + dCw <= 0) continue;
            // OpenCode reports non-cached input, output+reasoning, cache read/write, and direct cost when known (>0).
            record(tsMs, 'opencode', model || 'unknown', {
              input: dIn, output: dOut, cacheRead: dCr, cacheWrite5m: dCw,
            }, {
              requests: prev ? 0 : 1,
              directCost: dCost > 0 ? dCost : undefined,
              cwd,
            });
          }
        }
        if (typeof page?.nextCursor === 'number' && page.nextCursor > file.cursor) {
          file.cursor = page.nextCursor;
          changedAny = true;
        }
        afterId = page?.nextId || undefined;
        if (!page || page.done || rows.length === 0) break;
      }
      // Keep recent message snapshots for delta dedup across overlapping boundary scans without unbounded growth.
      if (file.seenDb.size > 64) {
        const pruneBefore = Date.now() - 7 * DAY;
        for (const [id, rec] of file.seenDb) {
          if ((rec?.ts ?? 0) < pruneBefore && file.seenDb.size > 64) {
            file.seenDb.delete(id);
            changedAny = true;
          }
        }
      }
      return changedAny;
    },
  },
];

const AGENT_META = {
  claude: { name: 'Claude', color: '#D97706' },
  agy: { name: 'Antigravity', color: '#3B82F6' },
  codex: { name: 'Codex', color: '#10B981' },
  devin: { name: 'Devin', color: '#8B5CF6' },
  opencode: { name: 'OpenCode', color: '#06B6D4' },
  copilot: { name: 'Copilot', color: '#6366F1' },
  grok: { name: 'Grok', color: '#EC4899' },
};

function agentDisplayName(agent) {
  return AGENT_META[agent]?.name ?? agent;
}

function agentColor(agent) {
  return AGENT_META[agent]?.color;
}

/** The directory Grok sessions keep in their path: sessions/<percent-encoded cwd>/<session>/usage.json. */
function grokCwdOf(path) {
  const parts = String(path).split(/[\\/]/);
  if (parts.length < 3 || parts[parts.length - 1] !== 'usage.json') return undefined;
  try {
    return decodeURIComponent(parts[parts.length - 3]);
  } catch {
    return undefined;
  }
}

/** A directory string in one comparable shape: forward slashes, no trailing separator ("/" keeps it). */
function normalizeDir(path) {
  if (typeof path !== 'string') return '';
  let s = path.trim().replace(/\\/g, '/');
  while (s.length > 1 && s.endsWith('/')) s = s.slice(0, -1);
  return s;
}

/** True when `dir` is `root` itself or a directory inside it. Case folds on macOS and Windows, whose file systems do; Linux paths differ by case. */
function insideDir(dir, root) {
  const fold = env.platform === 'linux' ? s => s : s => s.toLowerCase();
  const d = fold(dir);
  const r = fold(root);
  return d === r || (r === '/' ? d !== r : d.startsWith(r + '/'));
}

/** The projects as `projects.all` answers them, for attributing recorded directories; failures leave the index as it is. */
async function refreshProjects() {
  try {
    const all = await projects.all();
    const index = [];
    for (const p of Array.isArray(all) ? all : []) {
      if (p?.locationKind !== 'local' || typeof p.path !== 'string' || p.path.length === 0) continue;
      const roots = [p.path, ...(Array.isArray(p.workspaces) ? p.workspaces : [])].map(normalizeDir).filter(r => r.length > 0);
      if (roots.length > 0) index.push({ key: normalizeDir(p.path), name: typeof p.name === 'string' && p.name.length > 0 ? p.name : undefined, roots });
    }
    projectIndex = index;
    projectKeyCache.clear();
  } catch {
    // No projects permission or an older host: recorded directories stay as they were read.
  }
}

/**
 * The stable project key of a recorded working directory: the owning local project's root when the directory is a
 * project or a branch workspace of one (or inside them), the directory itself otherwise, and `UNKNOWN_PROJECT` when
 * the record names no directory at all.
 */
function projectKeyOf(cwd) {
  const cached = projectKeyCache.get(cwd);
  if (cached !== undefined) return cached;
  const key = resolveProjectKey(cwd);
  projectKeyCache.set(cwd, key);
  return key;
}

function resolveProjectKey(cwd) {
  const dir = normalizeDir(cwd);
  if (dir.length === 0) return UNKNOWN_PROJECT;
  if (projectIndex) {
    let best = null;
    for (const p of projectIndex) {
      for (const root of p.roots) {
        if (insideDir(dir, root) && (!best || root.length > best.length)) best = { key: p.key, length: root.length };
      }
    }
    if (best) return best.key;
  }
  return dir;
}

/** What the history table shows for a project key: the project's name, `(unattributed)` for the unknown bucket, else the path. */
function projectLabelOf(key) {
  if (key === UNKNOWN_PROJECT) return t('（未归属）', '(unattributed)');
  const project = projectIndex?.find(p => p.key === key);
  return project?.name ?? key;
}

function clonePrice(p) {
  if (p === undefined) return undefined;
  if (!p) return null;
  return {
    input: p.input,
    output: p.output,
    cacheRead: p.cacheRead,
    cacheWrite: p.cacheWrite,
    ...(p.tier ? { tier: { size: p.tier.size, input: p.tier.input, output: p.tier.output, cacheRead: p.tier.cacheRead, cacheWrite: p.tier.cacheWrite } } : {}),
  };
}


function dataFile(...parts) {
  try {
    const root = fs.scopes().find(s => s.kind === 'data')?.root;
    return root ? octopusPath.join(root, ...parts) : undefined;
  } catch {
    return undefined;
  }
}

function serializeFile(file) {
  const out = { ...file };
  delete out.seg;
  if (file.seen instanceof Set) out.seen = [...file.seen];
  if (file.seenTurns instanceof Set) out.seenTurns = [...file.seenTurns];
  // Serialize dynamic-key Maps as entry arrays instead of plain objects so Jaunt does not spawn a unique Shape per dynamic key.
  if (file.lastShutdown instanceof Map) out.lastShutdown = [...file.lastShutdown.entries()];
  if (file.seenDb instanceof Map) out.seenDb = [...file.seenDb.entries()];
  return out;
}

function deserializeFile(raw) {
  const file = { ...(raw ?? {}) };
  if (Array.isArray(file.seen)) file.seen = new Set(file.seen);
  if (Array.isArray(file.seenTurns)) file.seenTurns = new Set(file.seenTurns);
  if (Array.isArray(file.lastShutdown)) {
    file.lastShutdown = new Map(file.lastShutdown);
  } else if (file.lastShutdown && typeof file.lastShutdown === 'object' && !(file.lastShutdown instanceof Map)) {
    file.lastShutdown = new Map(Object.entries(file.lastShutdown));
  }
  if (Array.isArray(file.seenDb)) {
    file.seenDb = new Map(file.seenDb);
  } else if (file.seenDb && typeof file.seenDb === 'object' && !(file.seenDb instanceof Map)) {
    file.seenDb = new Map(Object.entries(file.seenDb));
  }
  return file;
}

const TOKEN_FIELDS = ['input', 'output', 'cacheRead', 'cacheWrite5m', 'cacheWrite1h'];
const zeroTokens = () => ({ input: 0, output: 0, cacheRead: 0, cacheWrite5m: 0, cacheWrite1h: 0 });
const tokensToArray = tok => (tok ? TOKEN_FIELDS.map(f => tok[f] ?? 0) : 0);
function tokensFromArray(a) {
  if (!Array.isArray(a)) return null;
  return { input: num0(a[0]), output: num0(a[1]), cacheRead: num0(a[2]), cacheWrite5m: num0(a[3]), cacheWrite1h: num0(a[4]) };
}
const tokenSum = tok => (tok ? tok.input + tok.output + tok.cacheRead + tok.cacheWrite5m + tok.cacheWrite1h : 0);

/** One shared object per distinct price, so rows estimated at the same price don't each carry a copy. */
function internPrice(p) {
  const price = clonePrice(p);
  if (!price) return price;
  const key = JSON.stringify(price);
  const known = internedPrices.get(key);
  if (known) return known;
  internedPrices.set(key, price);
  return price;
}

function newRow(day, cwd, agent, model) {
  const cur = priceSource();
  return {
    day, cwd, agent, model,
    requests: 0, input: 0, output: 0, cache: 0, cacheRead: 0, cacheWrite5m: 0, cacheWrite1h: 0, total: 0,
    cost: 0, unpriced: 0, directCost: 0,
    nonDirect: null, tierPart: null,
    snapshotPrice: internPrice(priceOf(model)),
    priceSource: cur.source, priceSyncedAt: cur.syncedAt, estimatedAt: Date.now(),
  };
}

/** The row of a day, directory, agent and model, made when missing. */
function rowOf(day, cwd, agent, model) {
  let byKey = days.get(day);
  if (!byKey) {
    byKey = new Map();
    days.set(day, byKey);
  }
  // Encoded, not pipe-joined: directories and model names may contain '|' (a joined key could merge two rows).
  const key = JSON.stringify([cwd, agent, model]);
  let row = byKey.get(key);
  if (!row) {
    row = newRow(day, cwd, agent, model);
    byKey.set(key, row);
    knownModels.add(model);
    rowsCreated += 1;
  }
  return row;
}

function setTokens(row, input, output, cacheRead, cacheWrite5m, cacheWrite1h) {
  row.input = num0(input);
  row.output = num0(output);
  row.cacheRead = num0(cacheRead);
  row.cacheWrite5m = num0(cacheWrite5m);
  row.cacheWrite1h = num0(cacheWrite1h);
  row.cache = row.cacheRead + row.cacheWrite5m + row.cacheWrite1h;
  row.total = row.input + row.output + row.cache;
}

/** Calls `fn(row)` for every row of the given days (all days when omitted), never touching the others. */
function forEachRow(dayList, fn) {
  if (!dayList) {
    for (const byKey of days.values()) for (const row of byKey.values()) fn(row);
    return;
  }
  for (const day of dayList) {
    const byKey = days.get(day);
    if (byKey) for (const row of byKey.values()) fn(row);
  }
}

/**
 * Records that a file's scan state changed. It is stored in the segment of `day` (the day the file was last modified,
 * so today's segment holds only files written today and old sessions are written once); a move dirties both segments.
 */
function touchFile(path, file, day) {
  if (file.seg !== day) {
    if (file.seg) {
      segFiles.get(file.seg)?.delete(path);
      dirtyDays.add(file.seg);
    }
    file.seg = day;
    let set = segFiles.get(day);
    if (!set) segFiles.set(day, set = new Set());
    set.add(path);
  }
  dirtyDays.add(day);
}

function placeFile(path, file, day) {
  file.seg = day;
  files.set(path, file);
  let set = segFiles.get(day);
  if (!set) segFiles.set(day, set = new Set());
  set.add(path);
}

function forgetFile(path) {
  const file = files.get(path);
  if (!file) return;
  files.delete(path);
  if (file.seg) {
    segFiles.get(file.seg)?.delete(path);
    dirtyDays.add(file.seg);
  }
}

// Segment row layout: [cwd, agent, model, requests, input, output, cacheRead, cacheWrite5m, cacheWrite1h, cost,
// unpriced, directCost, price index, estimatedAt, nonDirect tokens | 0, tierPart tokens | 0]; `prices` lists each
// distinct [snapshotPrice, priceSource, priceSyncedAt] once.
function serializeSegment(day) {
  const prices = [];
  const priceIndex = new Map();
  const rows = [];
  const byKey = days.get(day);
  if (byKey) {
    for (const row of byKey.values()) {
      // undefined (a mixed price version, no single price) is stored as 0, null (no price for the model) as null.
      const price = row.snapshotPrice === undefined ? 0 : row.snapshotPrice;
      const pk = JSON.stringify([price, row.priceSource ?? null, row.priceSyncedAt ?? null]);
      let pi = priceIndex.get(pk);
      if (pi === undefined) {
        pi = prices.length;
        priceIndex.set(pk, pi);
        prices.push([price, row.priceSource ?? null, row.priceSyncedAt ?? null]);
      }
      rows.push([row.cwd, row.agent, row.model, row.requests, row.input, row.output, row.cacheRead, row.cacheWrite5m,
        row.cacheWrite1h, row.cost, row.unpriced, row.directCost, pi, row.estimatedAt,
        tokensToArray(row.nonDirect), tokensToArray(row.tierPart)]);
    }
  }
  const fileEntries = [];
  for (const path of segFiles.get(day) ?? []) {
    const file = files.get(path);
    if (file) fileEntries.push([path, serializeFile(file)]);
  }
  if (rows.length === 0 && fileEntries.length === 0) return undefined;
  return JSON.stringify({ v: STORE_VERSION, day, prices, rows, files: fileEntries });
}

function loadSegment(day, text) {
  const seg = JSON.parse(text);
  if (!seg || typeof seg !== 'object') return;
  const prices = Array.isArray(seg.prices) ? seg.prices : [];
  for (const r of Array.isArray(seg.rows) ? seg.rows : []) {
    if (!Array.isArray(r) || r.length < 14) continue;
    const [cwd, agent, model] = r;
    if (typeof agent !== 'string' || typeof model !== 'string') continue;
    const row = rowOf(day, typeof cwd === 'string' ? cwd : '', agent, model);
    row.requests = num0(r[3]);
    setTokens(row, r[4], r[5], r[6], r[7], r[8]);
    row.cost = num0(r[9]);
    row.unpriced = num0(r[10]);
    row.directCost = num0(r[11]);
    const price = prices[r[12]];
    if (Array.isArray(price)) {
      row.snapshotPrice = price[0] === null ? null : price[0] && typeof price[0] === 'object' ? internPrice(price[0]) : undefined;
      row.priceSource = price[1] ?? undefined;
      row.priceSyncedAt = price[2] ?? undefined;
    }
    row.estimatedAt = typeof r[13] === 'number' ? r[13] : row.estimatedAt;
    row.nonDirect = tokensFromArray(r[14]);
    row.tierPart = tokensFromArray(r[15]);
  }
  for (const entry of Array.isArray(seg.files) ? seg.files : []) {
    if (Array.isArray(entry) && typeof entry[0] === 'string') placeFile(entry[0], deserializeFile(entry[1]), day);
  }
}

/**
 * Reads a version 1–2 snapshot (one file with every row and file state). Its per-prompt-size `buckets` fold into
 * `tierPart` at the model's current context tier (the same split re-estimating at that tier would make).
 */
async function migrateLegacySnapshot(parsed, cutoffDay) {
  const legacyRows = Array.isArray(parsed.totals) ? parsed.totals
    : parsed.totals && typeof parsed.totals === 'object' ? Object.entries(parsed.totals) : [];
  const models = new Set();
  for (const entry of legacyRows) {
    if (Array.isArray(entry) && typeof entry[0] === 'string') models.add(entry[0].split('|').pop());
  }
  try {
    await ensurePrices([...models]);
  } catch {
    // Without current prices the old snapshot price's tier splits the buckets.
  }
  for (const entry of legacyRows) {
    if (!Array.isArray(entry) || entry.length < 2 || typeof entry[0] !== 'string') continue;
    const [key, raw] = entry;
    if (!raw || typeof raw !== 'object') continue;
    let { day, cwd, agent, model } = raw;
    if (typeof day !== 'string' || typeof cwd !== 'string' || typeof agent !== 'string' || typeof model !== 'string') {
      // v1 objects and v2 entry arrays used day|cwd|agent|model. If more than one agent fits, take the rightmost one:
      // an old key that already combined two records cannot be told apart.
      const parts = key.split('|');
      if (parts.length < 4) continue;
      let i = parts.length - 2;
      while (i > 2 && !SOURCES.some(source => source.agent === parts[i])) i--;
      day = parts[0];
      cwd = parts.slice(1, i).join('|');
      agent = parts[i];
      model = parts.slice(i + 1).join('|');
    }
    if (!day || day < cutoffDay) continue;
    const row = rowOf(day, cwd, agent, model);
    row.requests = num0(raw.requests);
    setTokens(row, raw.input, raw.output, raw.cacheRead, raw.cacheWrite5m, raw.cacheWrite1h);
    row.cost = num0(raw.cost);
    row.unpriced = num0(raw.unpriced);
    row.directCost = num0(raw.directCost);
    row.snapshotPrice = raw.snapshotPrice ? internPrice(raw.snapshotPrice) : raw.snapshotPrice;
    row.priceSource = raw.priceSource;
    row.priceSyncedAt = raw.priceSyncedAt;
    if (typeof raw.estimatedAt === 'number') row.estimatedAt = raw.estimatedAt;
    if (raw.nonDirect && typeof raw.nonDirect === 'object') {
      row.nonDirect = { ...zeroTokens() };
      for (const f of TOKEN_FIELDS) row.nonDirect[f] = num0(raw.nonDirect[f]);
      const tierSize = priceOf(model)?.tier?.size ?? raw.snapshotPrice?.tier?.size;
      const buckets = Array.isArray(raw.buckets) ? raw.buckets
        : raw.buckets && typeof raw.buckets === 'object' ? Object.entries(raw.buckets) : [];
      if (tierSize) {
        for (const [bucketKey, tok] of buckets) {
          if (!(Number(bucketKey) > tierSize) || !tok || typeof tok !== 'object') continue;
          row.tierPart ??= zeroTokens();
          for (const f of TOKEN_FIELDS) row.tierPart[f] += num0(tok[f]);
        }
      }
    }
    dirtyDays.add(day);
  }
  const fileEntries = Array.isArray(parsed.files) ? parsed.files
    : parsed.files && typeof parsed.files === 'object' ? Object.entries(parsed.files) : [];
  const today = localDay(Date.now());
  for (const entry of fileEntries) {
    if (!Array.isArray(entry) || typeof entry[0] !== 'string') continue;
    const file = deserializeFile(entry[1]);
    // The day the file last changed stands in for the day its state did.
    const day = typeof file.mtime === 'number' && Number.isFinite(file.mtime) ? localDay(Math.min(file.mtime, Date.now())) : today;
    placeFile(entry[0], file, day < cutoffDay ? today : day);
    dirtyDays.add(file.seg);
  }
  if (parsed.snapshotMeta && typeof parsed.snapshotMeta === 'object') snapshotMeta = parsed.snapshotMeta;
  if (typeof parsed.skipped === 'number' && Number.isFinite(parsed.skipped)) skipped = parsed.skipped;
  manifestDirty = true;
}

async function ensureLoaded() {
  if (snapshotLoaded) return;
  if (!loadPromise) {
    loadPromise = (async () => {
      const cutoffDay = localDay(Date.now() - MAX_DAYS * DAY);
      let migrated = false;
      // Set once the store on disk is understood (its manifest read, or rebuilt from its segments, or there is none):
      // only then may stray files be removed and saves write over it. A store that can't be read is left alone.
      let storeKnown = false;
      try {
        const manifestPath = dataFile(STORE_DIR, MANIFEST_FILE);
        let parsed;
        if (manifestPath && await fs.exists(manifestPath)) {
          try {
            parsed = JSON.parse(await fs.readText(manifestPath));
          } catch {
            parsed = undefined; // unreadable: rebuilt from the segments below
          }
        }
        if (parsed && typeof parsed === 'object' && Array.isArray(parsed.segs)) {
          manifest = { gen: num0(parsed.gen), segs: new Map() };
          if (parsed.meta && typeof parsed.meta === 'object') snapshotMeta = parsed.meta;
          if (typeof parsed.skipped === 'number' && Number.isFinite(parsed.skipped)) skipped = parsed.skipped;
          if (typeof parsed.lastFullListing === 'number') lastFullListing = parsed.lastFullListing;
          const toLoad = [];
          for (const entry of parsed.segs) {
            if (!Array.isArray(entry) || typeof entry[0] !== 'string' || typeof entry[1] !== 'number') continue;
            const [day, gen] = entry;
            manifest.segs.set(day, gen);
            // Segments past retention are dropped (their file goes at the next save); the rest load.
            if (day < cutoffDay) {
              manifestDirty = true;
              continue;
            }
            toLoad.push([day, gen]);
          }
          const loadBatchSize = 8;
          for (let i = 0; i < toLoad.length; i += loadBatchSize) {
            const batch = toLoad.slice(i, i + loadBatchSize);
            const texts = await Promise.all(batch.map(async ([day, gen]) => {
              try {
                return await fs.readText(dataFile(STORE_DIR, `${day}.${gen}.json`));
              } catch {
                // A segment that can't be read loses only its own day.
                return undefined;
              }
            }));
            for (let j = 0; j < batch.length; j++) {
              if (texts[j] === undefined) continue;
              try {
                loadSegment(batch[j][0], texts[j]);
              } catch {
                // A segment that can't be read loses only its own day.
              }
            }
          }
          storeKnown = true;
        } else {
          const found = await listSegments();
          if (found.size > 0) {
            await recoverSegments(found, cutoffDay);
          } else {
            const legacyPath = dataFile(LEGACY_SNAPSHOT_FILE);
            if (legacyPath && await fs.exists(legacyPath)) {
              const legacy = JSON.parse(await fs.readText(legacyPath));
              if (legacy && typeof legacy === 'object') await migrateLegacySnapshot(legacy, cutoffDay);
              migrated = true;
            }
          }
          storeKnown = true;
        }
      } catch {
        // The store could not be read: count in memory this session and leave the files for the next start.
      }
      storeWritable = storeKnown;
      try {
        const billsPath = dataFile(BILL_SNAPSHOTS_FILE);
        if (billsPath && await fs.exists(billsPath)) {
          const parsed = JSON.parse(await fs.readText(billsPath));
          if (Array.isArray(parsed)) exportSnapshots = parsed;
        }
      } catch {
        exportSnapshots = [];
      }
      snapshotLoaded = true;
      // The old single file stays as it was (never read again while the manifest exists): a rollback to a version
      // that only knows it resumes from a consistent state instead of counting everything again.
      if (migrated || manifestDirty) await saveSnapshot();
      if (storeKnown) await removeStraySegments();
    })();
  }
  await loadPromise;
}

/** The segment files on disk: day → their generations, newest first. */
async function listSegments() {
  const found = new Map();
  const dir = dataFile(STORE_DIR);
  if (!dir || !await fs.exists(dir)) return found;
  const listing = await fs.list(dir);
  for (const entry of listing?.entries ?? []) {
    const m = /^(\d{4}-\d{2}-\d{2})\.(\d+)\.json$/.exec(entry.name ?? '');
    if (!m) continue;
    const gens = found.get(m[1]) ?? [];
    gens.push(Number(m[2]));
    found.set(m[1], gens);
  }
  for (const gens of found.values()) gens.sort((a, b) => b - a);
  return found;
}

/**
 * The manifest is missing or unreadable but segments are there: each day's newest generation that reads is taken
 * (a save writes every changed segment before the manifest, so these belong to the last save), and a new manifest is
 * written. Generations only grow from the highest one seen, so no later save reuses a file name.
 */
async function recoverSegments(found, cutoffDay) {
  let maxGen = 0;
  for (const [day, gens] of found) {
    maxGen = Math.max(maxGen, gens[0]);
    if (day < cutoffDay) continue;
    for (const gen of gens) {
      try {
        loadSegment(day, await fs.readText(dataFile(STORE_DIR, `${day}.${gen}.json`)));
        manifest.segs.set(day, gen);
        break;
      } catch {
        // Try the day's next older generation.
      }
    }
  }
  manifest.gen = maxGen;
  manifestDirty = true;
}

/** Deletes segment files the manifest no longer names (an interrupted save, or a superseded generation). */
async function removeStraySegments() {
  const dir = dataFile(STORE_DIR);
  if (!dir) return;
  try {
    if (!await fs.exists(dir)) return;
    const listing = await fs.list(dir);
    for (const entry of listing?.entries ?? []) {
      const m = /^(\d{4}-\d{2}-\d{2})\.(\d+)\.json$/.exec(entry.name ?? '');
      if (!m || manifest.segs.get(m[1]) === Number(m[2])) continue;
      try {
        await fs.delete(entry.path, { permanent: true });
      } catch {
        // Tried again next start.
      }
    }
  } catch {
    // Listing failed: stray files only cost disk space.
  }
}

function enqueueWrite(fn) {
  saveChain = saveChain.then(fn, fn);
  return saveChain;
}

/** Drops every day before the retention window: its rows and the file states its segment stored. */
function pruneExpiredDays() {
  const cutoffDay = localDay(Date.now() - MAX_DAYS * DAY);
  for (const day of [...days.keys()]) {
    if (day < cutoffDay) {
      days.delete(day);
      dirtyDays.add(day);
    }
  }
  for (const [day, paths] of [...segFiles]) {
    if (day >= cutoffDay) continue;
    for (const path of paths) files.delete(path);
    segFiles.delete(day);
    dirtyDays.add(day);
  }
  for (const day of manifest.segs.keys()) {
    if (day < cutoffDay) dirtyDays.add(day);
  }
}

/**
 * Writes the segments that changed since the last save, then the manifest naming them. Cost follows the changed days
 * (normally only today), not the whole history.
 */
async function saveSnapshot() {
  if (!dataFile(STORE_DIR) || !storeWritable) return;
  return enqueueWrite(async () => {
    pruneExpiredDays();
    if (dirtyDays.size === 0 && !manifestDirty) return;
    const changedDays = [...dirtyDays];
    dirtyDays.clear();
    manifestDirty = false;
    const gen = manifest.gen + 1;
    const superseded = [];
    const nextSegs = new Map(manifest.segs);
    try {
      await fs.createDirectory(dataFile(STORE_DIR), { recursive: true });
      for (const day of changedDays) {
        const oldGen = manifest.segs.get(day);
        const text = serializeSegment(day);
        if (text === undefined) {
          nextSegs.delete(day);
        } else {
          await fs.writeText(dataFile(STORE_DIR, `${day}.${gen}.json`), text);
          nextSegs.set(day, gen);
        }
        if (oldGen !== undefined) superseded.push(`${day}.${oldGen}.json`);
      }
      await fs.writeText(dataFile(STORE_DIR, MANIFEST_FILE), JSON.stringify({
        version: STORE_VERSION,
        gen,
        meta: snapshotMeta,
        skipped,
        lastFullListing,
        segs: [...nextSegs].sort((a, b) => (a[0] < b[0] ? -1 : 1)),
      }));
      manifest = { gen, segs: nextSegs };
    } catch {
      // Not saved: keep the days dirty for the next attempt (files written so far are strays the next start removes).
      for (const day of changedDays) dirtyDays.add(day);
      manifestDirty = true;
      return;
    }
    for (const name of superseded) {
      try {
        await fs.delete(dataFile(STORE_DIR, name), { permanent: true });
      } catch {
        // Removed as a stray on the next start.
      }
    }
  });
}

async function saveExportSnapshots() {
  const path = dataFile(BILL_SNAPSHOTS_FILE);
  if (!path) return;
  const payload = JSON.stringify(exportSnapshots);
  await enqueueWrite(async () => {
    try {
      await fs.writeText(path, payload);
    } catch {
      // Ignore persistence failures when data directory is unavailable.
    }
  });
}

async function listExportSnapshots() {
  await ensureLoaded();
  return [...exportSnapshots];
}

async function addExportSnapshot(record) {
  await ensureLoaded();
  exportSnapshots = [record, ...exportSnapshots.filter(s => s.id !== record.id)].slice(0, MAX_EXPORT_SNAPSHOTS);
  await saveExportSnapshots();
  return [...exportSnapshots];
}

function record(timestamp, agent, model, tokens, { requests = 1, directCost, cwd } = {}) {
  const ms = typeof timestamp === 'number' ? timestamp : Date.parse(timestamp);
  if (!Number.isFinite(ms) || ms < Date.now() - MAX_DAYS * DAY) return;
  const day = localDay(ms);
  const row = rowOf(day, normalizeDir(cwd), agent, String(model));
  const { input = 0, output = 0, cacheRead = 0, cacheWrite5m = 0, cacheWrite1h = 0 } = tokens;
  const cache = cacheRead + cacheWrite5m + cacheWrite1h;
  row.requests += Math.max(0, requests);
  row.input += input;
  row.output += output;
  row.cache += cache;
  row.cacheRead += cacheRead;
  row.cacheWrite5m += cacheWrite5m;
  row.cacheWrite1h += cacheWrite1h;
  row.total += input + output + cache;

  const hasDirect = typeof directCost === 'number' && Number.isFinite(directCost);
  if (hasDirect) {
    row.directCost += directCost;
    row.cost += directCost;
  } else {
    if (input + output + cache > 0) {
      const cur = priceSource();
      if (hasNonDirectTokens(row)) {
        mergePriceVersion(row, cur.source, cur.syncedAt);
        if (row.priceSource === 'mixed') row.snapshotPrice = undefined;
      } else {
        row.priceSource = cur.source;
        row.priceSyncedAt = cur.syncedAt;
        row.snapshotPrice = internPrice(priceOf(model));
      }
      if (!snapshotMeta) {
        snapshotMeta = { source: cur.source, syncedAt: cur.syncedAt, count: cur.count, estimatedAt: row.estimatedAt, mixed: false };
        manifestDirty = true;
      } else if (!snapshotMeta.mixed && (cur.source !== snapshotMeta.source || cur.syncedAt !== snapshotMeta.syncedAt)) {
        snapshotMeta.mixed = true;
        manifestDirty = true;
      }
    }
    const nd = row.nonDirect ??= zeroTokens();
    nd.input += input;
    nd.output += output;
    nd.cacheRead += cacheRead;
    nd.cacheWrite5m += cacheWrite5m;
    nd.cacheWrite1h += cacheWrite1h;
    // Only the share past the model's context tier is kept apart: re-estimating needs nothing finer.
    const tierSize = priceOf(model)?.tier?.size;
    if (tierSize && input + cache > tierSize) {
      const tp = row.tierPart ??= zeroTokens();
      tp.input += input;
      tp.output += output;
      tp.cacheRead += cacheRead;
      tp.cacheWrite5m += cacheWrite5m;
      tp.cacheWrite1h += cacheWrite1h;
    }

    const cost = costOf(model, tokens);
    if (cost === undefined) row.unpriced += input + output + cache;
    else row.cost += cost;
  }
  dirtyDays.add(day);
}

/** A mixed row has no single catalog timestamp, even if both prices came from models.dev. */
function mergePriceVersion(row, source, syncedAt) {
  if (row.priceSource !== source || row.priceSyncedAt !== syncedAt) {
    row.priceSource = 'mixed';
    row.priceSyncedAt = undefined;
  }
}

function hasNonDirectTokens(row) {
  return tokenSum(row.nonDirect) > 0;
}

/** Prices one token group at `price`, as if every reply in it had a prompt of `promptSize`; adds to `acc`. */
function addCostAt(price, tok, promptSize, acc) {
  const c = costAtPrice(price, { input: tok.input, output: tok.output, cacheRead: tok.cacheRead, cacheWrite5m: tok.cacheWrite5m, cacheWrite1h: tok.cacheWrite1h, promptSize });
  if (c === undefined) acc.unpriced += tokenSum(tok);
  else acc.cost += c;
}

/**
 * Computes what `row` would cost at current cached prices, preserving exact `directCost` turns. Replies past the
 * context tier were kept apart when recorded (at the tier size the model had then), so they price at the tier rate.
 */
function currentCostOfRow(row) {
  if (!hasNonDirectTokens(row)) return { cost: row.cost, unpriced: row.unpriced };
  const price = priceOf(row.model);
  // Before the host has answered for this model in the current session, keep the snapshot cost rather than flashing $0.
  if (price === undefined) return { cost: row.cost, unpriced: row.unpriced };
  const acc = { cost: row.directCost ?? 0, unpriced: 0 };
  const nd = row.nonDirect;
  const tp = row.tierPart;
  if (tp && tokenSum(tp) > 0) {
    const base = {
      input: Math.max(0, nd.input - tp.input), output: Math.max(0, nd.output - tp.output),
      cacheRead: Math.max(0, nd.cacheRead - tp.cacheRead), cacheWrite5m: Math.max(0, nd.cacheWrite5m - tp.cacheWrite5m),
      cacheWrite1h: Math.max(0, nd.cacheWrite1h - tp.cacheWrite1h),
    };
    addCostAt(price, base, 0, acc);
    addCostAt(price, tp, Number.MAX_SAFE_INTEGER, acc);
  } else {
    addCostAt(price, nd, 0, acc);
  }
  return acc;
}

/** The day of a moment on this machine's calendar ("2026-11-15"): a reply at 08:00 in Sydney belongs to that day, not to UTC's day before. */
function localDay(ms) {
  const d = new Date(ms);
  return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`;
}

/** The last `count` days, oldest first, ending `offsetDays` before today. */
function lastDays(count, offsetDays = 0) {
  const days = [];
  const today = new Date();
  for (let d = count - 1; d >= 0; d--) days.push(localDay(new Date(today.getFullYear(), today.getMonth(), today.getDate() - d - offsetDays, 12).getTime()));
  return days;
}

/** Every day, agent and model counted so far, as the bill export reads them (see bill.js). Project paths stay out: the per-directory rows are merged back into one row per day, agent and model. */
export function usageRows() {
  const merged = new Map();
  forEachRow(undefined, row => {
    const { day, agent, model } = row;
    const id = `${day}|${agent}|${model}`;
    const m = merged.get(id) ?? {
      day, agent, model, requests: 0, input: 0, output: 0, cache: 0, cost: 0, unpriced: 0,
      priceSource: row.priceSource, priceSyncedAt: row.priceSyncedAt, estimatedAt: row.estimatedAt,
    };
    m.requests += row.requests;
    m.input += row.input;
    m.output += row.output;
    m.cache += row.cache;
    m.cost += row.cost;
    m.unpriced += row.unpriced;
    mergePriceVersion(m, row.priceSource, row.priceSyncedAt);
    if (typeof row.estimatedAt === 'number') {
      m.estimatedAt = typeof m.estimatedAt === 'number' ? Math.max(m.estimatedAt, row.estimatedAt) : row.estimatedAt;
    }
    merged.set(id, m);
  });
  return [...merged.values()];
}

/** Current history rows paired with the preserved snapshot price metadata, for bill export. */
export function usageSnapshot() {
  const cur = priceSource();
  const meta = snapshotMeta
    ? { ...snapshotMeta }
    : { source: cur.source, syncedAt: cur.syncedAt, count: cur.count, estimatedAt: Date.now(), mixed: false };
  return { rows: usageRows(), meta };
}

/**
 * Estimated cost per agent today and over the last 7 days, for the popover. Empty until a scan has run; `ensureScanned`
 * starts one when the last is older than five minutes.
 */
export function costSummary() {
  const week = lastDays(7);
  const today = week[week.length - 1];
  const result = new Map();
  forEachRow(week, row => {
    const entry = result.get(row.agent) ?? { today: 0, week: 0 };
    entry.week += row.cost;
    if (row.day === today) entry.today += row.cost;
    result.set(row.agent, entry);
  });
  return result;
}

/**
 * Aggregated estimated USD spend totals ({ today, week, month, perAgentToday, perProjectToday }) for the host
 * hard-budget guard. `perProjectToday` keys are project root paths where the recorded directory belongs to a project,
 * the directory itself otherwise, and `?` for rows with no directory at all.
 */
export function budgetSpendSummary() {
  const monthDays = lastDays(30);
  const weekSet = new Set(monthDays.slice(-7));
  const todayDay = monthDays[monthDays.length - 1];
  let today = 0;
  let week = 0;
  let month = 0;
  const perAgentToday = {};
  const perProjectToday = {};
  forEachRow(monthDays, row => {
    const { day } = row;
    const c = Number.isFinite(row.cost) ? row.cost : 0;
    month += c;
    if (weekSet.has(day)) week += c;
    if (day === todayDay) {
      today += c;
      perAgentToday[row.agent] = (perAgentToday[row.agent] ?? 0) + c;
      const project = projectKeyOf(row.cwd);
      perProjectToday[project] = (perProjectToday[project] ?? 0) + c;
    }
  });
  return { today, week, month, perAgentToday, perProjectToday };
}

/**
 * Estimated spend & token totals for one project path (or every known project when omitted) over today / 7d / 30d.
 */
export function projectSpendSummary(projectPath) {
  const monthDays = lastDays(30);
  const weekSet = new Set(monthDays.slice(-7));
  const todayDay = monthDays[monthDays.length - 1];
  const targetKey = typeof projectPath === 'string' && projectPath.trim().length > 0 ? projectKeyOf(projectPath) : null;
  const byProject = new Map();
  forEachRow(monthDays, row => {
    const key = projectKeyOf(row.cwd);
    if (targetKey && key !== targetKey) return;
    let entry = byProject.get(key);
    if (!entry) {
      entry = { project: key, label: projectLabelOf(key), today: 0, week: 0, month: 0, tokensToday: 0, tokensWeek: 0, tokensMonth: 0 };
      byProject.set(key, entry);
    }
    const c = Number.isFinite(row.cost) ? row.cost : 0;
    const tok = Number.isFinite(row.total) ? row.total : 0;
    entry.month += c;
    entry.tokensMonth += tok;
    if (weekSet.has(row.day)) {
      entry.week += c;
      entry.tokensWeek += tok;
    }
    if (row.day === todayDay) {
      entry.today += c;
      entry.tokensToday += tok;
    }
  });
  if (targetKey) {
    return byProject.get(targetKey) ?? {
      project: targetKey,
      label: projectLabelOf(targetKey),
      today: 0,
      week: 0,
      month: 0,
      tokensToday: 0,
      tokensWeek: 0,
      tokensMonth: 0,
    };
  }
  return [...byProject.values()].sort((a, b) => b.month - a.month || b.tokensMonth - a.tokensMonth);
}

/** Explicitly re-estimates all historical rows at current cached/host prices and locks a new snapshot version. */
export async function reestimateAtCurrentPrices() {
  if (scanning || reestimating) return;
  reestimating = true;
  changed();
  try {
    await ensureLoaded();
    await ensurePrices([...knownModels], { check: true });
    const cur = priceSource();
    const now = Date.now();
    forEachRow(undefined, row => {
      const { cost, unpriced } = currentCostOfRow(row);
      row.cost = cost;
      row.unpriced = unpriced;
      row.snapshotPrice = internPrice(priceOf(row.model));
      row.priceSource = cur.source;
      row.priceSyncedAt = cur.syncedAt;
      row.estimatedAt = now;
      dirtyDays.add(row.day);
    });
    snapshotMeta = { source: cur.source, syncedAt: cur.syncedAt, count: cur.count, estimatedAt: now, mixed: false };
    manifestDirty = true;
    await saveSnapshot();
  } finally {
    reestimating = false;
    changed();
  }
}

export function hasOpenHistoryView() {
  return openHistoryViews > 0;
}

export function hasActiveBudget() {
  let budget;
  try {
    budget = agents.budget?.();
  } catch {
    return false;
  }
  if (!budget || !budget.enabled) return false;
  if ((typeof budget.dailyLimitUsd === 'number' && budget.dailyLimitUsd > 0)
    || (typeof budget.weeklyLimitUsd === 'number' && budget.weeklyLimitUsd > 0)
    || (typeof budget.monthlyLimitUsd === 'number' && budget.monthlyLimitUsd > 0)) {
    return true;
  }
  if (budget.perAgentDailyLimits && typeof budget.perAgentDailyLimits === 'object'
    && Object.values(budget.perAgentDailyLimits).some(v => typeof v === 'number' && v > 0)) {
    return true;
  }
  if (budget.perProjectDailyLimits && typeof budget.perProjectDailyLimits === 'object'
    && Object.values(budget.perProjectDailyLimits).some(v => typeof v === 'number' && v > 0)) {
    return true;
  }
  return false;
}

export function ensureScanned() {
  if (SOURCES.some(s => permissions.has(`fs.agentData.${s.agent}`)) && !scanning && (!lastScan || Date.now() - lastScan > 5 * 60_000)) scan();
}

export function onChange(listener) {
  listeners.add(listener);
  return { dispose: () => listeners.delete(listener) };
}

/** The agent data roots granted to this plugin, from its file scopes. */
function roots(agent) {
  return fs.scopes().filter(s => s.kind === 'agentdata' && s.agent === agent).map(s => s.root);
}

const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));

function changed() {
  lastNotify = Date.now();
  for (const listener of listeners) listener();
}

let lastNotify = 0;
/** `changed()` for scan progress: at most every PROGRESS_NOTIFY_MS, since each one re-renders views and reports spend. */
function progressChanged() {
  if (Date.now() - lastNotify >= PROGRESS_NOTIFY_MS) changed();
}

function schedulePriceSyncCheck() {
  if (pricePollTimer || !priceSource().syncing || pricePollAttempts >= 40) return;
  pricePollTimer = setTimeout(async () => {
    pricePollTimer = undefined;
    pricePollAttempts += 1;
    const updated = await ensurePrices([...knownModels], { check: true });
    if (updated) changed();
    if (priceSource().syncing) schedulePriceSyncCheck();
    else pricePollAttempts = 0;
  }, 150);
}

/**
 * Reads what is new in the session records; `refreshPrices` also asks the host to sync current prices without
 * overwriting preserved snapshots. Between full listings (the first scan, every FULL_LISTING_EVERY and each manual
 * rescan) only files modified since the previous listing are listed, so a scan costs what changed.
 */
export function scan({ refreshPrices = false } = {}) {
  scanning ??= (async () => {
    try {
      await ensureLoaded();
      if (days.size > 0) changed();
      await ensurePrices([...knownModels], { check: true, refresh: refreshPrices });
      if (priceSource().syncing) {
        pricePollAttempts = 0;
        schedulePriceSyncCheck();
      }
      await refreshProjects();
      const work = [];
      const listingStarted = Date.now();
      const cutoff = listingStarted - MAX_DAYS * DAY;
      const full = refreshPrices || lastListing === 0 || listingStarted - lastFullListing > FULL_LISTING_EVERY;
      const modifiedAfter = full ? cutoff : Math.max(cutoff, lastListing - LISTING_OVERLAP);
      const scannedRoots = [];
      const livePaths = new Set();
      for (const source of SOURCES) {
        if (!permissions.has(`fs.agentData.${source.agent}`)) continue;
        for (const root of roots(source.agent)) {
          let listing;
          try {
            // SQLite databases in WAL mode write new rows to the sidecar -wal file before checkpointing, so the main
            // .db file's mtime/size can lag behind live sessions: they are always listed and always queried (fast,
            // indexed and incremental).
            listing = await fs.statMany(source.kind === 'sqlite' ? { root, glob: source.glob } : { root, glob: source.glob, modifiedAfter });
          } catch {
            continue;
          }
          if (listing.truncated) {
            // A partial listing can't tell deleted files from unlisted ones.
          } else {
            scannedRoots.push(root);
          }
          for (const entry of listing.entries) {
            if (entry.type !== 'file') continue;
            if (source.kind !== 'sqlite' && entry.mtime < modifiedAfter) continue;
            livePaths.add(entry.path);
            const known = files.get(entry.path);
            if (source.kind !== 'sqlite' && known && known.size === entry.size && known.mtime === entry.mtime) continue;
            work.push({ source, entry });
          }
        }
      }
      lastListing = listingStarted;
      if (full) {
        lastFullListing = listingStarted;
        manifestDirty = true;
        // Forget files deleted under roots that were listed whole, or untouched since before retention. Release the
        // per-file streaming dedup windows (`seen`) of files untouched for more than a day so thousands of old
        // transcripts don't hold Sets in RAM.
        const seenCutoff = listingStarted - DAY;
        for (const [path, meta] of [...files]) {
          const live = livePaths.has(path);
          if ((!live && scannedRoots.some(r => path.startsWith(r)))
            || (!live && typeof meta?.mtime === 'number' && meta.mtime < cutoff)) {
            forgetFile(path);
          } else if (meta?.seen && typeof meta.mtime === 'number' && meta.mtime < seenCutoff) {
            delete meta.seen;
            if (meta.seg) dirtyDays.add(meta.seg);
          }
        }
      }
      // Recent files first: they carry today's spend. The rest is backlog, read at a capped rate.
      const recentSince = listingStarted - RECENT_WINDOW;
      work.sort((a, b) => b.entry.mtime - a.entry.mtime);
      progress = { done: 0, total: work.length };
      changed();
      let paceStarted = 0;
      let paceBytes = 0;
      let lastSave = Date.now();
      let reportedRecent = false;
      for (const { source, entry } of work) {
        const backlog = entry.mtime < recentSince;
        if (backlog && !reportedRecent) {
          // Recent files are in: show them (and report today's spend) before the long tail.
          reportedRecent = true;
          changed();
        }
        if (backlog && paceStarted === 0) paceStarted = Date.now();
        let file = files.get(entry.path);
        if (source.kind === 'json' || source.kind === 'sqlite') {
          if (!file) {
            file = {};
            files.set(entry.path, file);
          }
        } else if (!file || entry.size < file.size) {
          // A file that shrank was replaced: start over (its earlier rows stay counted; good enough for a chart).
          if (file) forgetFile(entry.path);
          file = { offset: 0 };
          files.set(entry.path, file);
        }
        // Only files that changed are listed in `work`, so their state is saved with the rows read from them (a
        // database only when its query moved on). A failure part way saves what was read so far, which is consistent.
        let touched = source.kind !== 'sqlite';
        try {
          if (source.kind === 'sqlite') {
            const dbChanged = await source.scanFile(file, entry.path, cutoff);
            if (dbChanged || file.size !== entry.size || file.mtime !== entry.mtime) {
              file.size = entry.size;
              file.mtime = entry.mtime;
              touched = true;
            }
          } else if (source.kind === 'json') {
            await source.scanFile(file, entry.path);
            file.size = entry.size;
            file.mtime = entry.mtime;
          } else {
            await source.prepare?.(file, entry.path);
            for (;;) {
              const from = file.offset;
              const page = await fs.scanJsonLines(entry.path, { fromOffset: from, where: source.where, select: source.select, distinctBy: source.distinctBy, limit: SCAN_PAGE_ROWS });
              // Ensure current prices are loaded for the models on this page before recording new rows.
              await ensurePrices(source.modelsOf(file, page.rows));
              for (const row of page.rows) source.add(file, row);
              skipped += page.skipped;
              if (page.skipped > 0) manifestDirty = true;
              file.offset = page.nextOffset;
              if (backlog) {
                paceBytes += Math.max(0, page.nextOffset - from);
                const wait = paceStarted + (paceBytes / BACKLOG_BYTES_PER_SECOND) * 1000 - Date.now();
                if (wait > 20) await sleep(wait);
              }
              if (page.done || page.rows.length === 0) break;
            }
            file.size = entry.size;
            file.mtime = entry.mtime;
          }
        } catch {
          // A file being written or removed while we read it: try again on the next scan.
          touched = true;
        }
        // A database's file time can lag its WAL, so its state goes with the day it changed instead.
        if (touched) touchFile(entry.path, file, localDay(source.kind === 'sqlite' ? listingStarted : Math.min(entry.mtime, listingStarted)));
        progress = { done: progress.done + 1, total: progress.total };
        progressChanged();
        if (Date.now() - lastSave > SCAN_SAVE_EVERY) {
          await saveSnapshot();
          lastSave = Date.now();
        }
      }
      if (!snapshotMeta && days.size > 0) {
        const cur = priceSource();
        snapshotMeta = { source: cur.source, syncedAt: cur.syncedAt, count: cur.count, estimatedAt: Date.now(), mixed: false };
        manifestDirty = true;
      }
      await saveSnapshot();
      lastScan = Date.now();
    } finally {
      scanning = undefined;
      changed();
    }
  })();
  return scanning;
}

export class HistoryView {
  constructor(ctx) {
    openHistoryViews += 1;
    this.ctx = ctx;
    this.groupBy = ctx.state?.groupBy ?? 'model';
    this.days = ctx.state?.days ?? 14;
    this.metric = ctx.state?.metric ?? 'cost';
    this.chartMode = ctx.state?.chartMode ?? 'stacked';
    this.listener = () => ctx.invalidate();
    listeners.add(this.listener);
    try {
      this.budgetSub = agents.onDidChangeBudget?.(() => ctx.invalidate());
    } catch {
      this.budgetSub = undefined;
    }
    try {
      this.langSub = env.onDidChangeLanguage?.(() => ctx.invalidate());
    } catch {
      this.langSub = undefined;
    }
    if (!lastScan || Date.now() - lastScan > 5 * 60_000) scan();
    else if (!snapshotLoaded) ensureLoaded().then(() => changed());
  }

  getState() {
    return { groupBy: this.groupBy, days: this.days, metric: this.metric, chartMode: this.chartMode };
  }

  dispose() {
    openHistoryViews = Math.max(0, openHistoryViews - 1);
    listeners.delete(this.listener);
    this.budgetSub?.dispose?.();
    this.langSub?.dispose?.();
  }

  set(field, value) {
    this[field] = value;
    this.ctx.saveState();
    this.ctx.invalidate();
  }

  render() {
    const granted = SOURCES.filter(s => permissions.has(`fs.agentData.${s.agent}`));
    const header = ui.column({ gap: 2 }, [
      ui.row({ justify: 'between', align: 'center', gap: 2, wrap: true }, [
        ui.column({ gap: 0 }, [
          ui.text(t('用量历史', 'Usage history'), { variant: 'title' }),
          ui.text(t('仅本机记录：Claude、Codex、Antigravity、Copilot、Grok、Devin 与 OpenCode 会话记录里的 token 数；按 API 公开价格估算（非供应商实付金额）', 'This machine only: token counts from Claude, Codex, Antigravity, Copilot, Grok, Devin and OpenCode session records; API-equivalent estimates (not actual vendor billing)'), { variant: 'caption', color: 'muted' }),
        ]),
        ui.row({ gap: 2, align: 'center', wrap: true }, [
          ui.segmented({
            value: String(this.days), options: [
              { value: '7', label: t('7 天', '7 days') },
              { value: '14', label: t('14 天', '14 days') },
              { value: '30', label: t('30 天', '30 days') },
              { value: '90', label: t('90 天', '90 days') },
            ],
            onChange: v => this.set('days', Number(v)),
          }),
          ui.segmented({
            value: this.groupBy, options: [{ value: 'model', label: t('按模型', 'By model') }, { value: 'agent', label: t('按智能体', 'By agent') }, { value: 'project', label: t('按项目', 'By project') }],
            onChange: v => this.set('groupBy', v),
          }),
          ui.button({
            label: t('导出账单', 'Export bill'),
            icon: 'lucide:receipt-text',
            onClick: () => openBillExport(usageSnapshot, {
              listSnapshots: listExportSnapshots,
              saveSnapshot: addExportSnapshot,
            }),
          }),
          ui.button({ label: t('重新扫描', 'Rescan'), icon: 'lucide:refresh-cw', loading: !!scanning, onClick: () => scan({ refreshPrices: true }) }),
        ]),
      ]),
    ]);

    if (granted.length === 0) {
      return ui.column({ gap: 4, padding: 6 }, [header, ui.alert({
        kind: 'info',
        title: t('没有读取会话记录的权限', 'No access to session records'),
        description: t('在 设置 → 插件 → 智能体用量 里打开对应智能体的“本地记录”读取权限。', 'Turn on “Local records” for the agents you use in Settings → Plugins → Agent Usage.'),
      })]);
    }

    const body = [header];
    if (scanning) {
      body.push(ui.progress({ value: progress.total ? progress.done / progress.total : 0, label: t(`扫描中 ${progress.done}/${progress.total} 个文件`, `Scanning ${progress.done}/${progress.total} files`) }));
    }
    const days = lastDays(this.days);
    const dayIndex = new Map(days.map((d, i) => [d, i]));
    const today = days[days.length - 1];
    const hasPrevPeriod = this.days * 2 <= MAX_DAYS;
    const prevDays = hasPrevPeriod ? lastDays(this.days, this.days) : [];
    const prevIndex = new Map(prevDays.map((d, i) => [d, i]));
    const tokensPerDay = new Array(days.length).fill(0);
    const costPerDay = new Array(days.length).fill(0);
    const prevCostPerDay = new Array(prevDays.length).fill(0);
    const seriesBuckets = new Map();
    const groups = new Map();
    const unpricedModels = new Set();
    let sum = 0;
    let cost = 0;
    let unpriced = 0;
    let currentCost = 0;
    let currentUnpriced = 0;
    let anyPriceDiff = false;
    let prevSum = 0;
    let prevCost = 0;
    const byProjectSeries = this.groupBy === 'project';
    // Only the shown period and the one before it are walked, however much history is kept.
    forEachRow(hasPrevPeriod ? [...prevDays, ...days] : days, row => {
      const { day, cwd, agent, model } = row;
      const pIdx = hasPrevPeriod ? prevIndex.get(day) : undefined;
      if (pIdx !== undefined) {
        prevSum += row.total;
        prevCost += row.cost;
        prevCostPerDay[pIdx] += row.cost;
      }
      const index = dayIndex.get(day);
      if (index === undefined) return;
      tokensPerDay[index] += row.total;
      costPerDay[index] += row.cost;
      const seriesKey = byProjectSeries ? projectKeyOf(cwd) : agent;
      let sb = seriesBuckets.get(seriesKey);
      if (!sb) {
        sb = {
          key: seriesKey,
          label: byProjectSeries ? projectLabelOf(seriesKey) : agentDisplayName(seriesKey),
          color: byProjectSeries ? undefined : agentColor(seriesKey),
          cost: new Array(days.length).fill(0),
          tokens: new Array(days.length).fill(0),
          totalCost: 0,
          totalTokens: 0,
        };
        seriesBuckets.set(seriesKey, sb);
      }
      sb.cost[index] += row.cost;
      sb.tokens[index] += row.total;
      sb.totalCost += row.cost;
      sb.totalTokens += row.total;

      const curRow = currentCostOfRow(row);
      const curModelPrice = priceOf(model);
      if (curModelPrice !== undefined && hasNonDirectTokens(row) && !samePrice(row.snapshotPrice, curModelPrice)) {
        anyPriceDiff = true;
      }
      const group = this.groupBy === 'agent' ? agent
        : this.groupBy === 'project' ? projectKeyOf(cwd)
        : `${agent}|${model}`;
      const g = groups.get(group) ?? {
        key: group, agent, model: this.groupBy === 'model' ? model : undefined,
        requests: 0, input: 0, output: 0, cache: 0, total: 0, cost: 0, unpriced: 0, currentCost: 0, currentUnpriced: 0,
        dailyCost: new Array(days.length).fill(0),
        dailyTokens: new Array(days.length).fill(0),
      };
      g.requests += row.requests;
      g.input += row.input; g.output += row.output; g.cache += row.cache; g.total += row.total;
      g.cost += row.cost; g.unpriced += row.unpriced;
      g.currentCost += curRow.cost; g.currentUnpriced += curRow.unpriced;
      g.dailyCost[index] += row.cost;
      g.dailyTokens[index] += row.total;
      groups.set(group, g);
      sum += row.total;
      cost += row.cost;
      unpriced += row.unpriced;
      currentCost += curRow.cost;
      currentUnpriced += curRow.unpriced;
      if (row.unpriced > 0) unpricedModels.add(model);
    });

    const delta = currentCost - cost;
    const hasPriceChange = sum > 0 && (anyPriceDiff || Math.abs(delta) > 1e-7 || currentUnpriced !== unpriced);

    const budgetSection = renderBudgetUtilization();
    if (budgetSection) body.push(budgetSection);

    if (sum === 0 && !scanning) {
      body.push(ui.emptyState({ icon: 'lucide:chart-column', title: t('这段时间没有记录', 'No records in this period'), description: t('用 Claude、Codex、Antigravity、Copilot、Grok、Devin 或 OpenCode 工作后，这里会按天显示 token 用量和费用。', 'After working with Claude, Codex, Antigravity, Copilot, Grok, Devin or OpenCode, daily tokens and cost show here.') }));
    } else {
      if (hasPriceChange) {
        const snapText = formatPriceVersion(snapshotMeta ?? {}, env.language);
        const curText = formatPriceVersion(priceSource(), env.language);
        body.push(ui.card({}, [
          ui.row({ justify: 'between', align: 'center', gap: 3 }, [
            ui.column({ gap: 1, grow: 1 }, [
              ui.text(t('模型价格已更新，当前保留历史快照估算', 'Model prices updated; showing preserved snapshot estimate'), { variant: 'heading' }),
              ui.text(
                t(
                  `历史快照为 ${usd(cost)}（${snapText}），按当前价格（${curText}）估算为 ${usd(currentCost)}，差额 ${signedMoney(delta)}。`,
                  `Snapshot estimate is ${usd(cost)} (${snapText}); at current prices (${curText}) it is ${usd(currentCost)} (delta ${signedMoney(delta)}).`,
                ),
                { variant: 'caption', color: 'muted' },
              ),
            ]),
            ui.button({
              label: t('按当前价格重新估算', 'Re-estimate at current prices'),
              icon: 'lucide:calculator',
              variant: 'primary',
              loading: reestimating,
              onClick: () => reestimateAtCurrentPrices(),
            }),
          ]),
        ]));
      }
      const activeDays = costPerDay.filter(c => c > 0).length;
      const todayIndex = days.indexOf(today);
      const periodCostDetails = [];
      if (hasPriceChange) {
        periodCostDetails.push(t(`现价 ${usd(currentCost)}（${signedMoney(delta)}）`, `Current ${usd(currentCost)} (${signedMoney(delta)})`));
      }
      if (unpriced > 0) {
        periodCostDetails.push(t(`另有 ${compact(unpriced)} tokens 无价格`, `plus ${compact(unpriced)} tokens without a price`));
      }
      // Four figures in one row: what the period cost, what a working day costs, today, and the tokens behind it.
      const costSeries = costPerDay.map(round2);
      const recentCostSeries = costSeries.slice(-7);
      const avgPerActiveDay = activeDays ? cost / activeDays : 0;
      const hasTrend = days.length >= 2;
      body.push(ui.grid({ columns: 4, gap: 3 }, [
        ui.card({}, [
          ui.stat({ label: t(`${this.days} 天费用（API 估算）`, `${this.days}-day cost (API est.)`), value: usd(cost), detail: periodCostDetails.length > 0 ? periodCostDetails.join(' · ') : undefined }),
          hasTrend && cost > 0 ? ui.sparkline({ values: costSeries, unit: 'USD', area: true, height: 28, interactive: false, level: 'accent' }) : null,
        ]),
        ui.card({}, [
          ui.stat({ label: t('活跃日均费用', 'Per active day'), value: usd(avgPerActiveDay), detail: t(`${activeDays} 天有用量`, `${activeDays} active days`) }),
          hasTrend && activeDays > 0 ? ui.sparkline({ values: costSeries, threshold: round2(avgPerActiveDay), unit: 'USD', area: false, height: 28, interactive: false, level: 'default' }) : null,
        ]),
        ui.card({}, [
          ui.stat({ label: t('今天', 'Today'), value: usd(costPerDay[todayIndex] ?? 0), detail: `${compact(tokensPerDay[todayIndex] ?? 0)} tokens` }),
          recentCostSeries.length >= 2 && recentCostSeries.some(v => v > 0) ? ui.sparkline({ values: recentCostSeries, unit: 'USD', area: true, height: 28, interactive: false, level: 'warning' }) : null,
        ]),
        ui.card({}, [
          ui.stat({ label: t(`${this.days} 天 token`, `${this.days}-day tokens`), value: compact(sum), detail: t(`缓存占 ${percent(sumOf(groups, 'cache'), sum)}`, `${percent(sumOf(groups, 'cache'), sum)} from cache`) }),
          hasTrend && sum > 0 ? ui.sparkline({ values: tokensPerDay, unit: 'tok', area: true, height: 28, interactive: false, level: 'success' }) : null,
        ]),
      ]));

      // Period-over-period (环比) comparison summary vs previous N-day period.
      if (hasPrevPeriod) {
        const prevActiveDays = prevCostPerDay.filter(c => c > 0).length;
        const curDailyAvg = activeDays ? cost / activeDays : 0;
        const prevDailyAvg = prevActiveDays ? prevCost / prevActiveDays : 0;
        body.push(ui.card({ title: t(`环比对比（对比前 ${this.days} 天）`, `Period-over-period (vs previous ${this.days} days)`) }, [
          ui.grid({ columns: 4, gap: 3 }, [
            ui.stat({
              label: t('费用环比', 'Cost vs prior'),
              value: formatChangePercent(cost, prevCost),
              color: changeColor(cost, prevCost),
              detail: t(`上周期 ${usd(prevCost)} · ${signedMoney(cost - prevCost)}`, `Prior ${usd(prevCost)} · ${signedMoney(cost - prevCost)}`),
            }),
            ui.stat({
              label: t('Token 环比', 'Tokens vs prior'),
              value: formatChangePercent(sum, prevSum),
              color: changeColor(sum, prevSum),
              detail: t(`本周期 ${compact(sum)} · 上周期 ${compact(prevSum)}`, `${compact(sum)} vs ${compact(prevSum)}`),
            }),
            ui.stat({
              label: t('日均费用环比', 'Daily avg vs prior'),
              value: formatChangePercent(curDailyAvg, prevDailyAvg),
              color: changeColor(curDailyAvg, prevDailyAvg),
              detail: t(`本周期 ${usd(curDailyAvg)} · 上周期 ${usd(prevDailyAvg)}`, `${usd(curDailyAvg)} vs ${usd(prevDailyAvg)}`),
            }),
            ui.stat({
              label: t('活跃天数', 'Active days'),
              value: `${activeDays} / ${this.days}`,
              detail: t(`上周期 ${prevActiveDays} / ${this.days} 天`, `Prior ${prevActiveDays} / ${this.days} days`),
            }),
          ]),
        ]));
      } else {
        body.push(ui.card({ title: t(`环比对比（${this.days} 天）`, `Period-over-period (${this.days} days)`) }, [
          ui.text(t(`仅保留最近 ${MAX_DAYS} 天记录，90 天周期暂无完整上一周期可供环比。`, `Only the last ${MAX_DAYS} days are retained, so a full prior 90-day period is unavailable.`), { variant: 'caption', color: 'muted' }),
        ]));
      }

      const byCost = this.metric === 'cost';
      const chartSeries = buildChartSeries(seriesBuckets, byCost, days.length);
      const chartProps = {
        key: `${this.metric}:${this.chartMode}:${byProjectSeries ? 'project' : 'agent'}`,
        categories: days.map(d => d.slice(5)),
        series: chartSeries.length > 0 ? chartSeries : [{ name: byCost ? 'USD' : 'tokens', values: byCost ? costPerDay.map(round2) : tokensPerDay }],
        mode: this.chartMode === 'grouped' ? 'grouped' : 'stacked',
        plotHeight: 224,
        label: byCost ? 'USD' : 'tokens',
        unit: byCost ? 'USD' : '',
        averageLabel: t('日均', 'Daily average'),
        valueLabel: t('当天', 'That day'),
        totalLabel: t('合计', 'Total'),
        showAverage: true,
        area: true,
        compact: true,
        showLegend: chartSeries.length > 0,
        period: `${days[0]} – ${days[days.length - 1]}`,
      };
      body.push(ui.card({}, [
        ui.row({ justify: 'between', align: 'center', gap: 2, wrap: true }, [
          ui.text(byCost ? t('每天的费用（美元，API 估算）', 'Cost per day (USD, API est.)') : t('每天的 token', 'Tokens per day'), { variant: 'heading', grow: 1 }),
          ui.row({ gap: 2, align: 'center' }, [
            ui.segmented({
              value: this.chartMode, options: [
                { value: 'stacked', label: t('堆叠', 'Stacked') },
                { value: 'grouped', label: t('分组', 'Grouped') },
                { value: 'line', label: t('折线', 'Line') },
              ],
              onChange: v => this.set('chartMode', v),
            }),
            ui.segmented({
              value: this.metric, options: [{ value: 'cost', label: t('费用', 'Cost') }, { value: 'tokens', label: 'Token' }],
              onChange: v => this.set('metric', v),
            }),
          ]),
        ]),
        this.chartMode === 'line'
          ? ui.lineChart(chartProps)
          : ui.barChart(chartProps),
      ]));
      const byAgent = this.groupBy === 'agent';
      const byProject = this.groupBy === 'project';
      const groupByRowId = new Map();
      // Keep columns 0..7 in their exact positions; append current-price columns only after `total` when prices changed.
      const rows = [...groups.values()].filter(g => g.total > 0).sort((a, b) => b.cost - a.cost || b.total - a.total).map(g => {
        const baseCells = [
          ...(byProject ? [projectLabelOf(g.key)] : byAgent ? [g.agent] : [g.model, g.agent]),
          g.unpriced > 0 && g.cost === 0 ? '—' : round2(g.cost), percent(g.cost, cost), g.input, g.output, g.cache, g.total,
        ];
        if (hasPriceChange) {
          baseCells.push(
            g.currentUnpriced > 0 && g.currentCost === 0 ? '—' : round2(g.currentCost),
            signedMoney(g.currentCost - g.cost),
          );
        }
        const rowId = byProject ? `project|${g.key}` : `${g.agent}|${g.model ?? ''}`;
        groupByRowId.set(rowId, g);
        return {
          id: rowId,
          cells: baseCells,
        };
      });
      const columns = [
        ...(byProject ? [{ id: 'project', title: t('项目', 'Project'), width: '*' }] : byAgent ? [] : [{ id: 'model', title: t('模型', 'Model'), width: '*' }]),
        ...(byProject ? [] : [{ id: 'agent', title: t('智能体', 'Agent'), width: byAgent ? '*' : 84 }]),
        { id: 'cost', title: t('费用', 'Cost'), type: 'number', sortable: true, format: 'usd', width: 92 },
        { id: 'share', title: t('占比', 'Share'), align: 'end', width: 58 },
        { id: 'input', title: t('输入', 'Input'), type: 'number', sortable: true, format: 'compact', width: 76 },
        { id: 'output', title: t('输出', 'Output'), type: 'number', sortable: true, format: 'compact', width: 76 },
        { id: 'cache', title: t('缓存', 'Cache'), type: 'number', sortable: true, format: 'compact', width: 76 },
        { id: 'total', title: t('合计', 'Total'), type: 'number', sortable: true, format: 'compact', width: 76 },
      ];
      if (hasPriceChange) {
        columns.push(
          { id: 'currentCost', title: t('按现价', 'At current'), type: 'number', sortable: true, format: 'usd', width: 92 },
          { id: 'delta', title: t('差额', 'Delta'), align: 'end', width: 86 },
        );
      }
      const openGroupDetail = rowId => {
        const g = groupByRowId.get(String(rowId ?? ''));
        if (!g) return;
        openBreakdownDialog(g, {
          groupBy: this.groupBy,
          days,
          periodCost: cost,
          hasPriceChange,
        });
      };
      body.push(ui.card({ title: byProject ? t('按项目', 'By project') : byAgent ? t('按智能体', 'By agent') : t('按模型', 'By model') }, [
        ui.table({
          key: `${this.groupBy}:${hasPriceChange ? 'delta' : 'snap'}`,
          columns,
          rows,
          minWidth: hasPriceChange ? 820 : (byAgent || byProject ? 580 : 660),
          cellPadding: 8,
          activateOnClick: true,
          onActivate: openGroupDetail,
        }),
      ]));
    }
    const notes = [];
    if (unpricedModels.size > 0) notes.push(t(`没有价格、未计入费用的模型：${[...unpricedModels].join('、')}。`, `Models without a price, left out of the cost: ${[...unpricedModels].join(', ')}.`));
    notes.push(t('API 价格估算，非供应商实付金额；订阅套餐不按 token 计费，以上金额为同样的用量按 API 公开价格推算的等效估算。', 'API price estimate, not actual vendor billing; subscription plans are not billed per token, so amounts shown are API-equivalent estimates for the same usage.'));
    if (snapshotMeta && rowsCreated > 0) notes.push(snapshotNote(snapshotMeta));
    notes.push(priceNote());
    if (skipped > 0) notes.push(t(`有 ${skipped} 行格式无法识别，已跳过。`, `${skipped} lines in an unknown format were skipped.`));
    for (const note of notes) body.push(ui.text(note, { variant: 'caption', color: 'muted' }));
    return ui.scroll({}, ui.column({ gap: 4, padding: 6 }, body));
  }
}

function openBreakdownDialog(g, { groupBy, days, periodCost, hasPriceChange }) {
  const title = groupBy === 'project'
    ? projectLabelOf(g.key)
    : groupBy === 'agent'
      ? agentDisplayName(g.agent)
      : (g.model ?? g.key);
  const subtitle = groupBy === 'project'
    ? (g.key === UNKNOWN_PROJECT ? t('未归属目录', 'Unattributed directory') : g.key)
    : groupBy === 'agent'
      ? `${days[0]} – ${days[days.length - 1]}`
      : `${agentDisplayName(g.agent)} · ${days[0]} – ${days[days.length - 1]}`;
  const promptTokens = g.input + g.cache;
  const cacheHitPct = promptTokens > 0 ? Math.round((g.cache / promptTokens) * 100) : 0;
  const cacheLevel = cacheHitPct >= 70 ? 'success' : cacheHitPct >= 30 ? 'accent' : 'warning';
  const dayLabels = days.map(d => d.slice(5));
  const dailyCost = (g.dailyCost ?? []).map(round2);
  const dailyTokens = g.dailyTokens ?? [];

  ui.showDialog({
    title,
    width: 520,
    maxHeight: 520,
    render: ({ close }) => {
      const children = [
        ui.text(subtitle, { variant: 'caption', color: 'muted', truncate: true }),
        ui.row({ gap: 3, align: 'center', padding: [1, 0] }, [
          ui.column({ gap: 0.5, align: 'center' }, [
            ui.ring({
              value: cacheHitPct,
              max: 100,
              label: `${cacheHitPct}%`,
              detail: t('缓存', 'Cache'),
              level: cacheLevel,
              size: 72,
            }),
            ui.text(t('提示词缓存命中', 'Prompt cache hit'), { variant: 'caption', color: 'muted' }),
          ]),
          ui.grid({ columns: 2, gap: 2, grow: 1 }, [
            ui.stat({
              label: t('周期费用', 'Period cost'),
              value: g.unpriced > 0 && g.cost === 0 ? '—' : usd(g.cost),
              detail: t(`占总费用 ${percent(g.cost, periodCost)}`, `${percent(g.cost, periodCost)} of total`),
            }),
            ui.stat({
              label: t('总 Token', 'Total tokens'),
              value: compact(g.total),
              detail: t(`${g.requests} 次请求`, `${g.requests} requests`),
            }),
          ]),
        ]),
      ];

      if (dailyCost.length >= 2 && dailyCost.some(v => v > 0)) {
        children.push(
          ui.column({ gap: 1 }, [
            ui.text(t('每日费用趋势 (USD)', 'Daily cost trend (USD)'), { variant: 'caption', color: 'muted' }),
            ui.sparkline({ values: dailyCost, labels: dayLabels, unit: 'USD', area: true, height: 52, level: 'accent' }),
          ]),
        );
      }

      if (dailyTokens.length >= 2 && dailyTokens.some(v => v > 0)) {
        children.push(
          ui.column({ gap: 1 }, [
            ui.text(t('每日 Token 趋势', 'Daily token trend'), { variant: 'caption', color: 'muted' }),
            ui.sparkline({ values: dailyTokens, labels: dayLabels, unit: 'tok', area: true, height: 44, level: 'success' }),
          ]),
        );
      }

      const detailRow = (label, value, color) => ui.row({ gap: 2, align: 'center' }, [
        ui.text(label, { variant: 'caption', color: 'muted', grow: 1 }),
        ui.text(value, { variant: 'caption', color: color ?? 'default' }),
      ]);

      children.push(
        ui.divider(),
        detailRow(t('输入 Input', 'Input'), compact(g.input)),
        detailRow(t('输出 Output', 'Output'), compact(g.output)),
        detailRow(t('缓存 Cache', 'Cache'), `${compact(g.cache)} (${percent(g.cache, g.total)})`, g.cache > 0 ? 'success' : 'muted'),
      );
      if (hasPriceChange) {
        children.push(
          detailRow(
            t('按当前价格估算', 'At current prices'),
            `${g.currentUnpriced > 0 && g.currentCost === 0 ? '—' : usd(g.currentCost)} (${signedMoney(g.currentCost - g.cost)})`,
          ),
        );
      }
      children.push(
        ui.row({ justify: 'end', padding: [1, 0] }, [
          ui.button({ label: t('关闭', 'Close'), onClick: () => close() }),
        ]),
      );

      return ui.scroll({}, ui.column({ gap: 2, padding: 2 }, children));
    },
  }).catch(() => {});
}

let cachedSnapshotNoteKey;
let cachedSnapshotNoteValue;
function snapshotNote(meta) {
  const key = `${meta.source}|${meta.syncedAt}|${meta.count}|${meta.estimatedAt}|${meta.mixed}|${env.language}`;
  if (cachedSnapshotNoteKey === key) return cachedSnapshotNoteValue;
  const version = formatPriceVersion(meta, env.language);
  const est = meta.estimatedAt
    ? new Date(meta.estimatedAt).toLocaleString(env.language, { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit', hour12: false })
    : '—';
  cachedSnapshotNoteKey = key;
  return cachedSnapshotNoteValue = t(`快照价格版本：${version} · 估算时间：${est}。`, `Snapshot price version: ${version} · estimated ${est}.`);
}

let cachedPriceNoteKey;
let cachedPriceNoteValue;
/** Where the current prices come from: models.dev and when, or why the built-in table is used. */
function priceNote() {
  const source = priceSource();
  const key = `${source.source}|${source.syncedAt}|${source.count}|${source.syncing}|${source.error}|${env.language}`;
  if (cachedPriceNoteKey === key) return cachedPriceNoteValue;
  let value;
  if (source.syncedAt) {
    const when = new Date(source.syncedAt).toLocaleString(env.language, { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit', hour12: false });
    const failed = source.error ? t(`（最近一次更新失败：${source.error}）`, ` (the last update failed: ${source.error})`) : '';
    value = t(`当前价格来自 models.dev，${source.count} 个模型，${when} 同步${failed}。`, `Current prices from models.dev, ${source.count} models, synced ${when}${failed}.`);
  } else if (source.syncing) {
    value = t('正在从 models.dev 同步价格，暂用内置价格表（只含 Claude 和 GPT-6.1 Sol）。', 'Syncing prices from models.dev; the built-in table (Claude and GPT-6.1 Sol only) is used meanwhile.');
  } else {
    value = t(`无法从 models.dev 同步价格${source.error ? `（${source.error}）` : ''}，暂用内置价格表（只含 Claude 和 GPT-6.1 Sol）。`, `Prices could not be synced from models.dev${source.error ? ` (${source.error})` : ''}; the built-in table (Claude and GPT-6.1 Sol only) is used.`);
  }
  cachedPriceNoteKey = key;
  return cachedPriceNoteValue = value;
}

function sumOf(groups, field) {
  let total = 0;
  for (const g of groups.values()) total += g[field];
  return total;
}

function buildChartSeries(seriesBuckets, byCost, dayCount) {
  const ranked = [...seriesBuckets.values()]
    .filter(s => (byCost ? s.totalCost > 0 : s.totalTokens > 0))
    .sort((a, b) => (byCost ? b.totalCost - a.totalCost : b.totalTokens - a.totalTokens) || b.totalTokens - a.totalTokens);
  if (ranked.length === 0) return [];
  const maxSeries = 7;
  const head = ranked.slice(0, maxSeries);
  const rest = ranked.slice(maxSeries);
  const out = head.map(s => ({
    name: s.label,
    ...(s.color ? { color: s.color } : {}),
    values: (byCost ? s.cost.map(round2) : s.tokens),
  }));
  if (rest.length > 0) {
    const otherValues = new Array(dayCount).fill(0);
    for (const r of rest) {
      const src = byCost ? r.cost : r.tokens;
      for (let i = 0; i < dayCount; i++) otherValues[i] += src[i];
    }
    out.push({
      name: t('其他', 'Other'),
      color: '#94A3B8',
      values: byCost ? otherValues.map(round2) : otherValues,
    });
  }
  return out;
}

function changeColor(current, previous) {
  if (previous <= 0) return current > 0 ? 'accent' : 'muted';
  const pct = ((current - previous) / previous) * 100;
  if (pct <= -0.05) return 'success';
  if (pct >= 20) return 'warning';
  return 'default';
}

function formatChangePercent(current, previous) {
  if (previous <= 0) {
    return current > 0 ? t('新增', 'New') : '—';
  }
  const pct = ((current - previous) / previous) * 100;
  const rounded = Math.round(pct * 10) / 10;
  if (Math.abs(rounded) < 0.05) return '0%';
  return `${rounded > 0 ? '+' : ''}${rounded}%`;
}

function renderBudgetUtilization() {
  let budget;
  try {
    budget = agents.budget?.();
  } catch {
    return null;
  }
  if (!budget || !budget.enabled) return null;

  const spend = budgetSpendSummary();
  const items = [];
  if (typeof budget.dailyLimitUsd === 'number' && budget.dailyLimitUsd > 0) {
    items.push({ key: 'daily', label: t('今日预算', 'Daily budget'), used: spend.today, limit: budget.dailyLimitUsd });
  }
  if (typeof budget.weeklyLimitUsd === 'number' && budget.weeklyLimitUsd > 0) {
    items.push({ key: 'weekly', label: t('7 天预算', 'Weekly budget'), used: spend.week, limit: budget.weeklyLimitUsd });
  }
  if (typeof budget.monthlyLimitUsd === 'number' && budget.monthlyLimitUsd > 0) {
    items.push({ key: 'monthly', label: t('30 天预算', 'Monthly budget'), used: spend.month, limit: budget.monthlyLimitUsd });
  }
  if (budget.perAgentDailyLimits && typeof budget.perAgentDailyLimits === 'object') {
    for (const [agent, limit] of Object.entries(budget.perAgentDailyLimits)) {
      if (typeof limit === 'number' && limit > 0) {
        items.push({
          key: `agent:${agent}`,
          label: t(`智能体日预算 · ${agent}`, `Daily · ${agent}`),
          used: spend.perAgentToday[agent] ?? 0,
          limit,
        });
      }
    }
  }
  if (budget.perProjectDailyLimits && typeof budget.perProjectDailyLimits === 'object') {
    for (const [proj, limit] of Object.entries(budget.perProjectDailyLimits)) {
      if (typeof limit === 'number' && limit > 0) {
        const used = spend.perProjectToday[proj] ?? spend.perProjectToday[projectKeyOf(proj)] ?? 0;
        items.push({
          key: `project:${proj}`,
          label: t(`项目日预算 · ${projectLabelOf(proj)}`, `Project · ${projectLabelOf(proj)}`),
          used,
          limit,
        });
      }
    }
  }
  if (items.length === 0) return null;

  const rows = items.map(item => {
    const ratio = item.limit > 0 ? item.used / item.limit : 0;
    const pct = Math.round(ratio * 100);
    const level = ratio >= 1 ? 'danger' : ratio >= 0.8 ? 'warning' : 'success';
    return ui.column({ gap: 1, key: item.key }, [
      ui.row({ justify: 'between', align: 'center' }, [
        ui.text(item.label, { variant: 'body' }),
        ui.text(`${usd(item.used)} / ${usd(item.limit)} (${pct}%)`, { variant: 'caption', color: level }),
      ]),
      ui.progress({ value: Math.min(1, ratio), height: 6, level }),
    ]);
  });

  if (budget.status?.isTripped) {
    rows.unshift(ui.alert({
      kind: 'warning',
      title: t('已触发预算上限', 'Budget limit reached'),
      description: t(`当前限制动作：${budget.action ?? 'pause_all'}`, `Active action: ${budget.action ?? 'pause_all'}`),
    }));
  }

  return ui.card({ title: t('预算使用率', 'Budget utilization') }, rows);
}

function percent(part, whole) {
  return whole > 0 ? `${Math.round((part / whole) * 100)}%` : '—';
}

function signedMoney(n) {
  if (!Number.isFinite(n) || Math.abs(n) < 1e-6) return '$0.00';
  const sign = n > 0 ? '+' : '-';
  return `${sign}${money(Math.abs(n))}`;
}

const round2 = n => Math.round(n * 100) / 100;

/** $1,234.56; under a dollar keeps two decimals too ($0.42). */
export function usd(n) {
  return `$${(Number.isFinite(n) ? n : 0).toLocaleString('en-US', { minimumFractionDigits: 2, maximumFractionDigits: 2 })}`;
}

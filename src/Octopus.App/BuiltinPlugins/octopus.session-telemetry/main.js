// Built-in plugin: Session Telemetry (live TPS, prompt cache hit rate, token breakdown & context window).
// Renders a compact item on the left side of the bottom status bar and opens a live telemetry HUD popover on click.

import { clipboard, commands, config, decorations, env, notifications, permissions, sessions, statusBar, ui } from 'octopus';

const ITEM_ID = 'octopus.session-telemetry.metrics';
const COPY_CMD = 'octopus.session-telemetry.copyDiagnostics';
const MAX_SESSIONS = 32;
const MAX_TPS_SAMPLES = 30;
const MAX_CACHE_SAMPLES = 15;

const t = (zh, en) => ((env.language ?? '').startsWith('zh') ? zh : en);

let barItem;
let latest = null;
let lastBarKey = 'hidden';
let invalidatePopover = () => {};

/** itemId → { tps: number[], cacheHits: number[], lastTurnCount: number } (LRU, max 32 sessions). */
const sessionSeries = new Map();
/** itemIds that currently have a host tab decoration applied. */
const decoratedItems = new Set();
/** itemIds that have an active >=90% context-pressure warning notification. */
const warnedContextItems = new Set();

function fmtCount(n) {
  if (n == null || !Number.isFinite(n)) return '0';
  if (n >= 1_000_000) return `${(n / 1_000_000).toFixed(2)}M`;
  if (n >= 10_000) return `${(n / 1_000).toFixed(1)}k`;
  if (n >= 1_000) return `${(n / 1_000).toFixed(2)}k`;
  return String(Math.round(n));
}

function fmtTps(tps, estimated) {
  if (!Number.isFinite(tps) || tps <= 0) return null;
  const num = tps >= 100 ? tps.toFixed(0) : tps.toFixed(1);
  return `${estimated ? '~' : ''}${num} tok/s`;
}

function fmtPercent(pct) {
  if (pct == null || !Number.isFinite(pct)) return null;
  return `${Math.round(pct)}%`;
}

function contextPercent(s) {
  if (!s || !(s.contextSize > 0)) return null;
  return Math.max(0, Math.min(100, (s.contextUsed / s.contextSize) * 100));
}

function cacheLevelOf(pct) {
  if (pct == null || !Number.isFinite(pct)) return 'accent';
  if (pct >= 70) return 'success';
  if (pct < 25) return 'warning';
  return 'accent';
}

function contextLevelOf(pct) {
  if (pct == null || !Number.isFinite(pct)) return 'accent';
  if (pct >= 95) return 'danger';
  if (pct >= 85) return 'warning';
  return 'accent';
}

function readOptions() {
  return {
    showTps: config.get('octopus.session-telemetry.showTps') ?? true,
    showCache: config.get('octopus.session-telemetry.showCacheHitRate') ?? true,
    showTokens: config.get('octopus.session-telemetry.showTokens') ?? false,
    showContext: config.get('octopus.session-telemetry.showContext') ?? false,
  };
}

function recordSeries(s) {
  if (!s?.itemId) return;
  const id = String(s.itemId);
  let entry = sessionSeries.get(id);
  if (entry) {
    // Refresh LRU order.
    sessionSeries.delete(id);
  } else {
    entry = { tps: [], cacheHits: [], lastTurnCount: -1 };
  }
  sessionSeries.set(id, entry);
  while (sessionSeries.size > MAX_SESSIONS) {
    const oldest = sessionSeries.keys().next().value;
    if (oldest === undefined) break;
    sessionSeries.delete(oldest);
  }

  const turns = typeof s.turnCount === 'number' && Number.isFinite(s.turnCount) ? s.turnCount : entry.lastTurnCount;
  const turnAdvanced = turns > entry.lastTurnCount;

  if (Number.isFinite(s.currentTps) && s.currentTps > 0) {
    const rounded = Math.round(s.currentTps * 10) / 10;
    const prev = entry.tps[entry.tps.length - 1];
    if (s.isStreaming || turnAdvanced || entry.tps.length === 0 || (prev !== undefined && Math.abs(prev - rounded) >= 0.5)) {
      entry.tps.push(rounded);
      if (entry.tps.length > MAX_TPS_SAMPLES) entry.tps.shift();
    }
  }

  if (s.cacheHitRate != null && Number.isFinite(s.cacheHitRate)) {
    const roundedPct = Math.round(s.cacheHitRate * 10) / 10;
    if (turnAdvanced || entry.cacheHits.length === 0) {
      entry.cacheHits.push(roundedPct);
      if (entry.cacheHits.length > MAX_CACHE_SAMPLES) entry.cacheHits.shift();
    }
  }

  entry.lastTurnCount = turns;
}

function syncContextSignals(s) {
  if (!s?.itemId) return;
  const id = String(s.itemId);
  const pct = contextPercent(s);

  // Tab item decoration (v2.5): badge when context occupancy >= 85%, clear below 85%.
  try {
    if (pct != null && pct >= 85) {
      const rounded = Math.round(pct);
      decorations.setItemDecoration(id, {
        badge: `${rounded}%`,
        color: rounded >= 95 ? 'danger' : 'warning',
        tooltip: t(
          `上下文窗口占用 ${rounded}%（${fmtCount(s.contextUsed)} / ${fmtCount(s.contextSize)}）`,
          `Context window ${rounded}% full (${fmtCount(s.contextUsed)} / ${fmtCount(s.contextSize)})`
        ),
      });
      decoratedItems.add(id);
    } else if (decoratedItems.has(id)) {
      decorations.setItemDecoration(id, null);
      decoratedItems.delete(id);
    }
  } catch {
    // Ignore if decorations API is unavailable.
  }

  // Replaceable context-pressure warning notification when crossing 90%, dismissed below 80%.
  const notifId = `telemetry:ctx:${id}`;
  if (pct != null && pct >= 90 && !warnedContextItems.has(id)) {
    warnedContextItems.add(id);
    if (permissions.has('notifications')) {
      const rounded = Math.round(pct);
      const header = s.modelId ? `${s.agentName} · ${s.modelId}` : (s.agentName ?? id);
      notifications.show(
        t(`上下文窗口占用 ${rounded}%`, `Context window at ${rounded}%`),
        t(
          `${header} 已使用 ${fmtCount(s.contextUsed)} / ${fmtCount(s.contextSize)} tokens，建议压缩或开启新会话。`,
          `${header} is using ${fmtCount(s.contextUsed)} / ${fmtCount(s.contextSize)} tokens; consider compacting or starting a new session.`
        ),
        { id: notifId, kind: 'warning', duration: 10000 }
      ).catch(() => {});
    }
  } else if ((pct == null || pct < 80) && warnedContextItems.has(id)) {
    warnedContextItems.delete(id);
    if (permissions.has('notifications')) {
      notifications.dismiss(notifId).catch(() => {});
    }
  }
}

function buildDiagnosticsText(s) {
  if (!s) return null;
  const series = s.itemId ? sessionSeries.get(String(s.itemId)) : undefined;
  const ctxPct = contextPercent(s);
  return JSON.stringify({
    itemId: s.itemId ?? null,
    agentName: s.agentName ?? null,
    modelId: s.modelId ?? null,
    isStreaming: !!s.isStreaming,
    turnCount: s.turnCount ?? 0,
    currentTps: s.currentTps ?? null,
    isTpsEstimated: !!s.isTpsEstimated,
    averageTps: s.averageTps ?? null,
    cacheHitRate: s.cacheHitRate ?? null,
    sessionCacheHitRate: s.sessionCacheHitRate ?? null,
    lastTurnDurationSeconds: s.lastTurnDurationSeconds ?? null,
    tokens: {
      total: s.totalTokens ?? 0,
      input: s.totalInputTokens ?? 0,
      cachedRead: s.totalCachedReadTokens ?? 0,
      cachedWrite: s.totalCachedWriteTokens ?? 0,
      output: s.totalOutputTokens ?? 0,
      thought: s.totalThoughtTokens ?? 0,
      lastTurn: {
        input: s.lastInputTokens ?? 0,
        cachedRead: s.lastCachedReadTokens ?? 0,
        cachedWrite: s.lastCachedWriteTokens ?? 0,
        output: s.lastOutputTokens ?? 0,
        thought: s.lastThoughtTokens ?? 0,
      },
    },
    context: s.contextSize > 0
      ? { used: s.contextUsed ?? 0, size: s.contextSize, percent: ctxPct != null ? Math.round(ctxPct * 10) / 10 : null }
      : null,
    cost: s.costAmount != null && s.costAmount > 0
      ? { amount: s.costAmount, currency: s.costCurrency ?? 'USD' }
      : null,
    series: {
      tps: series ? [...series.tps] : [],
      cacheHits: series ? [...series.cacheHits] : [],
    },
  }, null, 2);
}

async function copyDiagnostics() {
  if (!latest) {
    ui.toast(t('当前没有可复制的会话遥测数据。', 'No active session telemetry to copy.'), { kind: 'info' });
    return false;
  }
  if (!permissions.has('clipboard.write')) {
    ui.toast(t('缺少剪贴板写入权限。', 'Clipboard write permission is not granted.'), { kind: 'warning' });
    return false;
  }
  const text = buildDiagnosticsText(latest);
  try {
    await clipboard.writeText(text);
    ui.toast(t('已复制会话性能遥测诊断 JSON。', 'Session telemetry diagnostics copied to clipboard.'), { kind: 'success' });
    return true;
  } catch (e) {
    ui.toast(t(`复制失败：${e?.message ?? e}`, `Copy failed: ${e?.message ?? e}`), { kind: 'warning' });
    return false;
  }
}

function buildTooltip(s) {
  if (!s) {
    return t('当前没有活跃的智能体会话遥测数据。', 'No active agent session telemetry yet.');
  }
  const lines = [];
  const header = s.modelId ? `${s.agentName} · ${s.modelId}` : s.agentName;
  lines.push(header);

  const curTps = fmtTps(s.currentTps, s.isTpsEstimated);
  const avgTps = fmtTps(s.averageTps, false);
  if (curTps) {
    lines.push(
      t(
        `生成速度：${curTps}${avgTps && s.turnCount > 1 ? `（均值 ${avgTps}）` : ''}`,
        `Speed: ${curTps}${avgTps && s.turnCount > 1 ? ` (avg ${avgTps})` : ''}`
      )
    );
  }

  const cachePct = fmtPercent(s.cacheHitRate);
  const sessCachePct = fmtPercent(s.sessionCacheHitRate);
  if (cachePct) {
    lines.push(
      t(
        `缓存命中率：${cachePct}${sessCachePct && s.turnCount > 1 ? `（会话均值 ${sessCachePct}）` : ''}`,
        `Cache hit: ${cachePct}${sessCachePct && s.turnCount > 1 ? ` (session avg ${sessCachePct})` : ''}`
      )
    );
  }

  if (s.totalTokens > 0) {
    lines.push(
      t(
        `累计 Token：${fmtCount(s.totalTokens)}（输入 ${fmtCount(s.totalInputTokens)} / 缓存读 ${fmtCount(s.totalCachedReadTokens)} / 输出 ${fmtCount(s.totalOutputTokens)}）`,
        `Total tokens: ${fmtCount(s.totalTokens)} (in ${fmtCount(s.totalInputTokens)} / cache read ${fmtCount(s.totalCachedReadTokens)} / out ${fmtCount(s.totalOutputTokens)})`
      )
    );
  }

  if (s.contextSize > 0) {
    const ctxPct = Math.round((s.contextUsed / s.contextSize) * 100);
    lines.push(t(`上下文窗口：${fmtCount(s.contextUsed)} / ${fmtCount(s.contextSize)} (${ctxPct}%)`, `Context: ${fmtCount(s.contextUsed)} / ${fmtCount(s.contextSize)} (${ctxPct}%)`));
  }

  lines.push(t('点击查看完整会话性能明细', 'Click to view full session telemetry'));
  return lines.join('\n');
}

function refreshStatusBar() {
  if (!barItem) return;
  const s = latest;
  if (!s) {
    if (lastBarKey !== 'hidden') {
      lastBarKey = 'hidden';
      barItem.update({ visible: false, text: '' });
    }
    return;
  }

  const opts = readOptions();
  const parts = [];
  const ctxPct = contextPercent(s);

  if (opts.showTps) {
    const tpsText = fmtTps(s.currentTps, s.isTpsEstimated);
    if (tpsText) {
      parts.push(tpsText);
    } else if (s.isStreaming) {
      parts.push(t('生成中…', 'Streaming…'));
    }
  }

  if (opts.showCache) {
    const cacheText = fmtPercent(s.cacheHitRate);
    if (cacheText) {
      parts.push(t(`缓存 ${cacheText}`, `Cache ${cacheText}`));
    }
  }

  if (opts.showContext && ctxPct != null) {
    parts.push(t(`上下文 ${Math.round(ctxPct)}%`, `Ctx ${Math.round(ctxPct)}%`));
  }

  if (opts.showTokens && s.totalTokens > 0) {
    parts.push(`${fmtCount(s.totalTokens)} tok`);
  }

  if (parts.length === 0) {
    if (lastBarKey !== 'hidden') {
      lastBarKey = 'hidden';
      barItem.update({ visible: false, text: '' });
    }
    return;
  }

  let level = 'default';
  if (s.isStreaming) {
    level = 'accent';
  } else if (s.cacheHitRate != null) {
    if (s.cacheHitRate >= 70) level = 'success';
    else if (s.cacheHitRate < 25 && s.lastInputTokens > 1000) level = 'warning';
  }

  // Auto-escalate status bar level under context pressure.
  if (ctxPct != null) {
    if (ctxPct >= 95) level = 'danger';
    else if (ctxPct >= 85) level = 'warning';
  }

  const icon = s.isStreaming ? 'lucide:activity' : 'lucide:zap';
  const text = parts.join(' · ');
  const tooltip = buildTooltip(s);
  const key = `${icon}|${text}|${level}|${tooltip}`;
  if (key === lastBarKey) return;
  lastBarKey = key;

  barItem.update({
    visible: true,
    icon,
    text,
    level,
    tooltip,
  });
}

function metricRow(label, value, color) {
  return ui.row({ gap: 2, align: 'center' }, [
    ui.text(label, { variant: 'caption', color: 'muted', grow: 1 }),
    ui.text(value, { variant: 'caption', color: color ?? 'default' }),
  ]);
}

function tokenCompositionBar(s) {
  const segments = [
    { key: 'input', label: t('输入', 'In'), value: s.totalInputTokens ?? 0, color: '#3B82F6' },
    { key: 'cacheRead', label: t('缓存读', 'Cache R'), value: s.totalCachedReadTokens ?? 0, color: '#22C55E' },
    { key: 'cacheWrite', label: t('缓存写', 'Cache W'), value: s.totalCachedWriteTokens ?? 0, color: '#F59E0B' },
    { key: 'output', label: t('输出', 'Out'), value: s.totalOutputTokens ?? 0, color: '#8B5CF6' },
    { key: 'thought', label: t('思考', 'Think'), value: s.totalThoughtTokens ?? 0, color: '#06B6D4' },
  ].filter(seg => seg.value > 0);

  const total = segments.reduce((acc, seg) => acc + seg.value, 0);
  if (total <= 0) return null;

  const ops = [{ op: 'rect', x: 0, y: 0, width: 1, height: 1, radius: 0.4, fill: '#334155', opacity: 0.35 }];
  let cursor = 0;
  for (const seg of segments) {
    const w = seg.value / total;
    ops.push({ op: 'rect', x: cursor, y: 0, width: Math.max(0.008, w), height: 1, fill: seg.color, opacity: 0.92 });
    cursor += w;
  }

  const legend = segments.map(seg => {
    const share = Math.round((seg.value / total) * 100);
    return ui.row({ gap: 1, align: 'center', key: seg.key }, [
      ui.canvas({ width: 8, height: 8, coords: 'relative', ops: [{ op: 'circle', x: 0.5, y: 0.5, radius: 0.45, fill: seg.color }] }),
      ui.text(`${seg.label} ${fmtCount(seg.value)} (${share}%)`, { variant: 'caption', color: 'muted' }),
    ]);
  });

  return ui.column({ gap: 1 }, [
    ui.row({ justify: 'between', align: 'center' }, [
      ui.text(t('Token 构成', 'Token composition'), { variant: 'caption', color: 'muted' }),
      ui.text(`${fmtCount(total)} tok`, { variant: 'caption', color: 'default' }),
    ]),
    ui.canvas({
      width: 312,
      height: 10,
      coords: 'relative',
      ops,
      tooltip: segments.map(seg => `${seg.label}: ${fmtCount(seg.value)} (${Math.round((seg.value / total) * 100)}%)`).join(' · '),
    }),
    ui.row({ gap: 1.5, wrap: true }, legend),
  ]);
}

function renderTelemetryPopover() {
  const tick = ui.state(0);
  invalidatePopover = () => tick.set(tick.get() + 1);
  const s = latest;

  if (!s) {
    return ui.column({ gap: 2, width: 320 }, [
      ui.emptyState({
        icon: 'lucide:zap',
        title: t('暂无会话遥测数据', 'No session telemetry'),
        description: t('在智能体对话中发送一条消息后，这里会实时显示生成速度 (TPS) 与提示词缓存命中率。', 'Send a message in an agent session to see live TPS and prompt cache hit rate.'),
      }),
    ]);
  }

  const curTps = fmtTps(s.currentTps, s.isTpsEstimated) ?? '--';
  const showAvgTps = s.turnCount > 1 || (s.isStreaming && s.turnCount >= 1 && s.totalOutputTokens > 0);
  const avgTps = showAvgTps ? (fmtTps(s.averageTps, false) ?? '--') : '--';
  const cachePct = fmtPercent(s.cacheHitRate) ?? '--';
  const sessCachePct = fmtPercent(s.sessionCacheHitRate) ?? '--';
  const ctxPct = contextPercent(s);
  const series = s.itemId ? sessionSeries.get(String(s.itemId)) : undefined;
  const canCopy = permissions.has('clipboard.write');

  const headerControls = [
    ui.text(t('会话性能遥测', 'Session Telemetry'), { variant: 'heading', grow: 1 }),
  ];
  if (canCopy) {
    headerControls.push(
      ui.iconButton({
        icon: 'lucide:copy',
        tooltip: t('复制诊断 JSON', 'Copy diagnostics JSON'),
        onClick: () => copyDiagnostics(),
      })
    );
  }
  headerControls.push(
    ui.badge(
      s.isStreaming ? t('生成中', 'Streaming') : t(`${s.turnCount} 轮`, `${s.turnCount} turns`),
      { color: s.isStreaming ? 'accent' : 'default' }
    )
  );

  const rows = [
    ui.row({ gap: 1.5, align: 'center' }, headerControls),
    ui.text(s.modelId ? `${s.agentName} · ${s.modelId}` : s.agentName, { variant: 'caption', color: 'muted', truncate: true }),
    ui.divider(),
  ];

  // Side-by-side ring gauges for Cache Hit % and Context Window % (when available).
  const gauges = [];
  if (s.cacheHitRate != null && Number.isFinite(s.cacheHitRate)) {
    const pct = Math.max(0, Math.min(100, Math.round(s.cacheHitRate)));
    gauges.push(
      ui.column({ gap: 0.5, align: 'center', grow: 1 }, [
        ui.ring({ value: pct, max: 100, label: `${pct}%`, detail: t('缓存', 'Cache'), level: cacheLevelOf(s.cacheHitRate), size: 68 }),
        ui.text(t('缓存命中率', 'Cache Hit'), { variant: 'caption', color: 'muted' }),
      ])
    );
  }
  if (ctxPct != null) {
    const pct = Math.round(ctxPct);
    gauges.push(
      ui.column({ gap: 0.5, align: 'center', grow: 1 }, [
        ui.ring({ value: pct, max: 100, label: `${pct}%`, detail: t('上下文', 'Context'), level: contextLevelOf(ctxPct), size: 68 }),
        ui.text(`${fmtCount(s.contextUsed)} / ${fmtCount(s.contextSize)}`, { variant: 'caption', color: 'muted' }),
      ])
    );
  }
  if (gauges.length > 0) {
    rows.push(ui.row({ gap: 2, align: 'center', justify: 'center', padding: [1, 0] }, gauges));
  }

  // Live TPS summary & sparkline.
  rows.push(
    ui.row({ gap: 2, align: 'center' }, [
      ui.text(t('生成速度 (TPS)', 'Generation Speed (TPS)'), { variant: 'caption', color: 'muted', grow: 1 }),
      ui.text(
        showAvgTps ? `${curTps} · ${t('均值', 'avg')} ${avgTps}` : curTps,
        { variant: 'caption', color: s.isStreaming ? 'accent' : 'default' }
      ),
    ])
  );
  if (series && series.tps.length >= 2) {
    rows.push(
      ui.sparkline({
        values: series.tps,
        unit: 'tok/s',
        area: true,
        height: 42,
        level: s.isStreaming ? 'accent' : 'default',
      })
    );
  }

  // Proportional stacked token composition bar.
  const composition = tokenCompositionBar(s);
  if (composition) {
    rows.push(ui.divider());
    rows.push(composition);
  }

  // Collapsible raw token counts & last turn metadata.
  const detailRows = [];
  if (s.cacheHitRate != null) {
    detailRows.push(
      metricRow(
        t('本轮缓存命中率', 'Last Turn Cache Hit'),
        cachePct,
        s.cacheHitRate >= 70 ? 'success' : s.cacheHitRate < 25 ? 'warning' : 'default'
      ),
      ui.progress({
        value: Math.max(0, Math.min(1, s.cacheHitRate / 100)),
        level: cacheLevelOf(s.cacheHitRate),
        height: 5,
      })
    );
  }
  if (s.turnCount > 1 && s.sessionCacheHitRate != null) {
    detailRows.push(metricRow(t('会话累计缓存命中率', 'Session Avg Cache Hit'), sessCachePct));
  }
  detailRows.push(
    ui.text(t('Token 明细（累计 / 上轮）', 'Tokens (Total / Last Turn)'), { variant: 'caption', color: 'muted' }),
    metricRow(t('输入 Input', 'Input'), `${fmtCount(s.totalInputTokens)} / ${fmtCount(s.lastInputTokens)}`),
    metricRow(t('缓存读取 Cache Read', 'Cache Read'), `${fmtCount(s.totalCachedReadTokens)} / ${fmtCount(s.lastCachedReadTokens)}`, s.totalCachedReadTokens > 0 ? 'success' : 'muted')
  );
  if (s.totalCachedWriteTokens > 0 || s.lastCachedWriteTokens > 0) {
    detailRows.push(metricRow(t('缓存写入 Cache Write', 'Cache Write'), `${fmtCount(s.totalCachedWriteTokens)} / ${fmtCount(s.lastCachedWriteTokens)}`));
  }
  detailRows.push(metricRow(t('输出 Output', 'Output'), `${fmtCount(s.totalOutputTokens)} / ${fmtCount(s.lastOutputTokens)}`));
  if (s.totalThoughtTokens > 0 || s.lastThoughtTokens > 0) {
    detailRows.push(metricRow(t('思考 Thought', 'Thought'), `${fmtCount(s.totalThoughtTokens)} / ${fmtCount(s.lastThoughtTokens)}`));
  }
  if (s.lastTurnDurationSeconds > 0) {
    detailRows.push(metricRow(t('上轮耗时', 'Last Turn Duration'), `${s.lastTurnDurationSeconds.toFixed(2)}s`));
  }
  if (s.contextSize > 0) {
    const ratio = Math.max(0, Math.min(1, s.contextUsed / s.contextSize));
    detailRows.push(
      metricRow(t('上下文窗口', 'Context Window'), `${fmtCount(s.contextUsed)} / ${fmtCount(s.contextSize)} (${Math.round(ratio * 100)}%)`),
      ui.progress({ value: ratio, level: contextLevelOf(ratio * 100), height: 5 })
    );
  }
  if (s.costAmount != null && s.costAmount > 0) {
    const currency = s.costCurrency ?? 'USD';
    detailRows.push(metricRow(t('会话费用', 'Session Cost'), `${currency === 'USD' ? '$' : `${currency} `}${s.costAmount.toFixed(4)}`));
  }

  rows.push(ui.divider());
  rows.push(
    ui.section({
      title: t('原始明细与轮次信息', 'Raw tokens & turn metadata'),
      expanded: false,
      badge: s.lastTurnDurationSeconds > 0 ? `${s.lastTurnDurationSeconds.toFixed(1)}s` : undefined,
    }, detailRows)
  );

  return ui.column({ gap: 1.5, width: 340, padding: 1 }, rows);
}

function getActiveTelemetry() {
  return latest ? { ...latest } : null;
}

function getSessionSeries(itemId) {
  const id = itemId ?? latest?.itemId;
  if (!id) return { tps: [], cacheHits: [] };
  const entry = sessionSeries.get(String(id));
  return entry ? { tps: [...entry.tps], cacheHits: [...entry.cacheHits] } : { tps: [], cacheHits: [] };
}

export function activate(ctx) {
  latest = sessions.activeTelemetry ?? null;
  if (latest) {
    recordSeries(latest);
    syncContextSignals(latest);
  }

  barItem = statusBar.create(ITEM_ID);
  barItem.popover = {
    render: () => renderTelemetryPopover(),
  };
  ctx.subscriptions.push(barItem);

  ctx.subscriptions.push(
    commands.register(COPY_CMD, () => copyDiagnostics())
  );

  ctx.subscriptions.push(
    sessions.onDidChangeTelemetry(snapshot => {
      latest = snapshot ?? null;
      if (latest) {
        recordSeries(latest);
        syncContextSignals(latest);
      }
      refreshStatusBar();
      invalidatePopover();
    })
  );

  ctx.subscriptions.push(
    config.onDidChange(() => {
      if (!latest && lastBarKey === 'hidden') return;
      refreshStatusBar();
      invalidatePopover();
    })
  );

  ctx.subscriptions.push(
    env.onDidChangeLanguage(() => {
      if (latest) syncContextSignals(latest);
      if (!latest && lastBarKey === 'hidden') return;
      refreshStatusBar();
      invalidatePopover();
    })
  );

  ctx.subscriptions.push({
    dispose() {
      invalidatePopover = () => {};
      for (const id of decoratedItems) {
        try { decorations.setItemDecoration(id, null); } catch { /* ignore */ }
      }
      decoratedItems.clear();
      warnedContextItems.clear();
    },
  });

  if (latest) {
    refreshStatusBar();
  }

  return {
    getActiveTelemetry,
    getSessionSeries,
  };
}

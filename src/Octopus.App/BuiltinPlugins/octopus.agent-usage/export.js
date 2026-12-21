// Exporting the usage bill (issue #5, #140): a dialog to pick the snapshot or period, the models and the format,
// then the system's save box. What the person picks in the box is the only place the plugin may write.

import { env, fs, ui } from 'octopus';
import { buildBill, formatPriceVersion, isDay, money, renderCsv, renderHtml, summarizePricing } from './bill.js';

const t = (zh, en) => ((env.language ?? '').startsWith('zh') ? zh : en);
const DAY = 24 * 60 * 60_000;

const pad = n => String(n).padStart(2, '0');
const dayOf = d => `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}`;
const daysAgo = n => dayOf(new Date(Date.now() - n * DAY));
const stampOf = ms => {
  if (!Number.isFinite(ms)) return '—';
  const d = new Date(ms);
  return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())} ${pad(d.getHours())}:${pad(d.getMinutes())}`;
};

const PRESETS = [
  { id: '7', label: () => t('近 7 天', 'Last 7 days'), range: () => [daysAgo(6), daysAgo(0)] },
  { id: '30', label: () => t('近 30 天', 'Last 30 days'), range: () => [daysAgo(29), daysAgo(0)] },
  { id: 'month', label: () => t('本月', 'This month'), range: () => { const n = new Date(); return [dayOf(new Date(n.getFullYear(), n.getMonth(), 1)), dayOf(n)]; } },
  { id: 'last', label: () => t('上月', 'Last month'), range: () => { const n = new Date(); return [dayOf(new Date(n.getFullYear(), n.getMonth() - 1, 1)), dayOf(new Date(n.getFullYear(), n.getMonth(), 0))]; } },
];

/**
 * Opens the export dialog. `getSnapshot` returns `{ rows, meta }` (or an array of rows for callers without metadata).
 * Exported bills lock a snapshot record so re-exporting reproduces the exact same amounts even after price updates.
 */
export async function openBillExport(getSnapshot, { listSnapshots, saveSnapshot } = {}) {
  const [from0, to0] = PRESETS[1].range();
  let snapshots = [];
  try {
    snapshots = (await listSnapshots?.()) ?? [];
  } catch {
    snapshots = [];
  }
  // `rev` goes up when the script sets a value itself (a preset, All, None, snapshot switch): the host keeps what a field holds until then.
  const form = { snapshotId: '__current__', from: from0, to: to0, format: 'html', picked: undefined, query: '', expandedAgents: new Map(), saving: false, rev: 0 };

  await ui.showDialog({
    title: t('导出账单', 'Export bill'),
    size: 'md',
    width: 580,
    maxHeight: 720,
    render: ({ close, invalidate }) => {
      const currentRaw = getSnapshot();
      const currentRows = Array.isArray(currentRaw) ? currentRaw : (currentRaw?.rows ?? []);
      const currentMeta = Array.isArray(currentRaw) ? undefined : currentRaw?.meta;

      const savedSnap = form.snapshotId !== '__current__' ? snapshots.find(s => s.id === form.snapshotId) : undefined;
      const rows = savedSnap ? savedSnap.rows : currentRows;
      const meta = savedSnap ? savedSnap.meta : currentMeta;

      // Every model seen, in the order of their cost, so the ones that matter come first.
      const known = new Map();
      for (const r of rows) {
        const key = `${r.agent}|${r.model}`;
        const k = known.get(key) ?? { key, agent: r.agent, model: r.model, tokens: 0, cost: 0 };
        k.tokens += r.input + r.output + r.cache;
        k.cost += r.cost;
        known.set(key, k);
      }
      const options = [...known.values()].filter(k => k.tokens > 0).sort((a, b) => b.cost - a.cost || b.tokens - a.tokens);

      let activeFrom = form.from;
      let activeTo = form.to;
      let picked;
      let chosen;
      let allModels;
      if (savedSnap) {
        activeFrom = savedSnap.from;
        activeTo = savedSnap.to;
        picked = new Set(savedSnap.models);
        chosen = options.filter(o => picked.has(o.key));
        allModels = !!savedSnap.allModels;
      } else {
        // Until the person chooses, every model is in; models that appear later (a scan going on) are in too.
        picked = form.picked ?? new Set(options.map(o => o.key));
        chosen = options.filter(o => picked.has(o.key));
        allModels = chosen.length === options.length;
      }

      const rangeError = !isDay(activeFrom) || !isDay(activeTo)
        ? t('日期格式是 YYYY-MM-DD', 'Dates look like YYYY-MM-DD')
        : activeFrom > activeTo ? t('开始日期晚于结束日期', 'The start is after the end') : undefined;
      const selection = new Set(chosen.map(o => o.key));
      const bill = rangeError ? undefined : buildBill(rows, { from: activeFrom, to: activeTo, models: selection, pricing: meta });
      const effectivePricing = bill?.pricing ?? summarizePricing(rows, meta);
      const nothing = !bill || bill.total.requests === 0;

      const setPicked = next => { form.picked = next; form.rev++; invalidate(); };
      const toggle = (key, on) => {
        const next = new Set(picked);
        if (on) next.add(key); else next.delete(key);
        form.picked = next;
        invalidate();
      };

      const save = async () => {
        form.saving = true;
        invalidate();
        try {
          const range = activeFrom === activeTo ? activeFrom : `${activeFrom}_${activeTo}`;
          const target = await ui.pickSaveLocation({
            title: t('保存账单', 'Save bill'),
            defaultName: `octopus-usage-${range}.${form.format}`,
          });
          if (!target) return;
          const exportedAt = savedSnap ? savedSnap.exportedAt : Date.now();
          const exportMeta = {
            ...effectivePricing,
            estimatedAt: effectivePricing.estimatedAt ?? exportedAt,
          };
          const text = form.format === 'csv'
            ? renderCsv(rows, { from: activeFrom, to: activeTo, models: selection, pricing: exportMeta, estimatedAt: exportMeta.estimatedAt, language: env.language })
            : renderHtml(bill, { language: env.language, modelCount: chosen.length, allModels, issuedAt: new Date(exportedAt), pricing: exportMeta });
          await fs.writeText(target, text);

          if (!savedSnap && saveSnapshot) {
            const matchedRows = rows
              .filter(r => (!activeFrom || r.day >= activeFrom) && (!activeTo || r.day <= activeTo) && selection.has(`${r.agent}|${r.model}`) && r.input + r.output + r.cache > 0)
              .map(r => ({
                day: r.day,
                agent: r.agent,
                model: r.model,
                requests: r.requests,
                input: r.input,
                output: r.output,
                cache: r.cache,
                cost: r.cost,
                unpriced: r.unpriced,
                priceSource: r.priceSource,
                priceSyncedAt: r.priceSyncedAt,
                estimatedAt: r.estimatedAt,
              }));
            const record = {
              id: `${exportedAt}-${Math.random().toString(36).slice(2, 7)}`,
              exportedAt,
              from: activeFrom,
              to: activeTo,
              models: [...selection],
              allModels,
              meta: exportMeta,
              totalCost: bill.total.cost,
              requests: bill.total.requests,
              rows: matchedRows,
            };
            snapshots = (await saveSnapshot(record)) ?? [record, ...snapshots];
          }

          ui.toast(t(`账单已保存到 ${target}`, `Bill saved to ${target}`), { kind: 'success' });
          close(true);
        } catch (e) {
          ui.toast(t(`保存失败：${e?.message ?? e}`, `Could not save: ${e?.message ?? e}`), { kind: 'error' });
        } finally {
          form.saving = false;
          invalidate();
        }
      };

      const children = [];
      if (snapshots.length > 0) {
        children.push(ui.column({ gap: 1 }, [
          ui.text(t('账单快照', 'Bill snapshot'), { variant: 'heading' }),
          ui.select({
            key: 'snapshot',
            value: form.snapshotId,
            rev: form.rev,
            options: [
              {
                value: '__current__',
                label: t('当前历史快照', 'Current history snapshot'),
                description: formatPriceVersion(currentMeta, env.language),
              },
              ...snapshots.map(s => ({
                value: s.id,
                label: `${s.from === s.to ? s.from : `${s.from} – ${s.to}`} · ${money(s.totalCost)} (${stampOf(s.exportedAt)})`,
                description: formatPriceVersion(s.meta, env.language),
              })),
            ],
            onChange: v => {
              form.snapshotId = v || '__current__';
              form.rev++;
              invalidate();
            },
          }),
        ]));
      }

      if (savedSnap) {
        children.push(ui.column({ gap: 1 }, [
          ui.text(t('已锁定快照详情', 'Locked snapshot details'), { variant: 'heading' }),
          ui.text(t(`区间：${savedSnap.from === savedSnap.to ? savedSnap.from : `${savedSnap.from} – ${savedSnap.to}`} · 模型：${savedSnap.allModels ? '全部' : `${savedSnap.models.length} 个`}`, `Period: ${savedSnap.from === savedSnap.to ? savedSnap.from : `${savedSnap.from} – ${savedSnap.to}`} · Models: ${savedSnap.allModels ? 'All' : savedSnap.models.length}`), { variant: 'caption', color: 'muted' }),
        ]));
      } else {
        const needle = (form.query ?? '').trim().toLowerCase();
        const filtered = needle
          ? options.filter(o => o.model.toLowerCase().includes(needle) || o.agent.toLowerCase().includes(needle))
          : options;
        const byAgent = new Map();
        for (const o of filtered) {
          let list = byAgent.get(o.agent);
          if (!list) {
            list = [];
            byAgent.set(o.agent, list);
          }
          list.push(o);
        }
        const agentGroups = [...byAgent.entries()];
        const selectVisible = () => {
          if (!needle) {
            setPicked(new Set(options.map(o => o.key)));
            return;
          }
          const next = new Set(picked);
          for (const o of filtered) next.add(o.key);
          setPicked(next);
        };
        const clearVisible = () => {
          if (!needle) {
            setPicked(new Set());
            return;
          }
          const next = new Set(picked);
          for (const o of filtered) next.delete(o.key);
          setPicked(next);
        };

        const modelContent = options.length === 0
          ? ui.text(t('还没有扫描到用量记录。', 'No usage records have been scanned yet.'), { variant: 'caption', color: 'muted' })
          : filtered.length === 0
            ? ui.text(t('没有匹配的模型。', 'No matching models.'), { variant: 'caption', color: 'muted' })
            : ui.column({ gap: 1 }, agentGroups.map(([agent, list], idx) => {
              const selectedInGroup = list.filter(o => picked.has(o.key)).length;
              const expanded = needle ? true : (form.expandedAgents.get(agent) ?? idx < 2);
              return ui.section({
                key: `agent:${agent}`,
                title: agent,
                badge: `${selectedInGroup}/${list.length}`,
                expanded,
                onToggle: open => { form.expandedAgents.set(agent, !!open); },
              }, list.map(o => ui.checkbox({
                key: o.key,
                label: o.model,
                value: picked.has(o.key),
                rev: form.rev,
                onChange: on => toggle(o.key, on),
              })));
            }));

        children.push(
          ui.column({ gap: 1 }, [
            ui.text(t('时间段', 'Period'), { variant: 'heading' }),
            ui.row({ gap: 2, wrap: true }, PRESETS.map(p => ui.button({
              label: p.label(), size: 'sm',
              onClick: () => { [form.from, form.to] = p.range(); form.rev++; invalidate(); },
            }))),
            ui.row({ gap: 2, align: 'start' }, [
              ui.column({ gap: 1, grow: 1 }, [
                ui.text(t('开始', 'From'), { variant: 'caption', color: 'muted' }),
                ui.datePicker({ key: 'from', value: form.from, rev: form.rev, onChange: v => { form.from = v; invalidate(); } }),
              ]),
              ui.column({ gap: 1, grow: 1 }, [
                ui.text(t('结束', 'To'), { variant: 'caption', color: 'muted' }),
                ui.datePicker({ key: 'to', value: form.to, rev: form.rev, onChange: v => { form.to = v; invalidate(); } }),
              ]),
            ]),
          ]),
          ui.column({ gap: 1.5 }, [
            ui.row({ justify: 'between', align: 'center' }, [
              ui.text(t(`模型（已选 ${chosen.length}/${options.length}）`, `Models (${chosen.length}/${options.length} selected)`), { variant: 'heading' }),
              ui.row({ gap: 1 }, [
                ui.button({ label: needle ? t('全选匹配', 'All shown') : t('全选', 'All'), size: 'sm', variant: 'ghost', onClick: selectVisible }),
                ui.button({ label: needle ? t('清空匹配', 'Clear shown') : t('清空', 'None'), size: 'sm', variant: 'ghost', onClick: clearVisible }),
              ]),
            ]),
            options.length > 0
              ? ui.search({
                key: 'model-search',
                value: form.query,
                placeholder: t('搜索模型或智能体…', 'Filter models or agents…'),
                onChange: v => { form.query = v ?? ''; invalidate(); },
              })
              : null,
            modelContent,
          ]),
        );
      }

      children.push(
        ui.column({ gap: 1 }, [
          ui.text(t('格式', 'Format'), { variant: 'heading' }),
          ui.segmented({
            value: form.format,
            options: [{ value: 'html', label: t('账单 HTML', 'Bill (HTML)') }, { value: 'csv', label: t('明细 CSV', 'Details (CSV)') }],
            onChange: v => { form.format = v; invalidate(); },
          }),
        ]),
        ui.text(
          rangeError ?? (nothing
            ? t('所选时间段和模型里没有用量。', 'No usage in the chosen period and models.')
            : t(`${bill.total.requests} 次请求 · 合计 ${money(bill.total.cost)}（API 价格估算）`, `${bill.total.requests} requests · total ${money(bill.total.cost)} (API est.)`)),
          { variant: 'caption', color: rangeError || nothing ? 'danger' : 'muted' },
        ),
        ui.text(
          t(
            `价格版本：${formatPriceVersion(effectivePricing, env.language)} · 估算时间：${stampOf(effectivePricing.estimatedAt ?? Date.now())}`,
            `Price source: ${formatPriceVersion(effectivePricing, env.language)} · Estimated: ${stampOf(effectivePricing.estimatedAt ?? Date.now())}`,
          ),
          { variant: 'caption', color: 'muted' },
        ),
        ui.text(
          t('API 价格估算，非供应商实付金额；订阅套餐不按 token 计费，按 API 公开价格等效估算。', 'API price estimate, not actual vendor billing; subscription plans are not billed per token and show API-equivalent estimates.'),
          { variant: 'caption', color: 'muted' },
        ),
        ui.row({ justify: 'end', gap: 2 }, [
          ui.button({ label: t('取消', 'Cancel'), onClick: () => close(false) }),
          ui.button({ label: t('导出…', 'Export…'), variant: 'primary', icon: 'lucide:download', loading: form.saving, onClick: () => { if (!rangeError && !nothing && !form.saving) save(); } }),
        ]),
      );

      return ui.scroll({}, ui.column({ gap: 3, padding: 2 }, children));
    },
  });
}

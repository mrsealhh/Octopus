import {
  clipboard,
  commands,
  config,
  context,
  env,
  git,
  path as hostPath,
  permissions,
  sessions,
  slots,
  textEditor,
  ui,
} from 'octopus';

const KEY_ENABLED = 'octopus.git-gutter.enabled';
const KEY_BASE = 'octopus.git-gutter.base';
const KEY_UNTRACKED = 'octopus.git-gutter.showUntracked';
const CTX_HAS_HUNKS = 'octopus.git-gutter.hasHunks';
const CTX_BASE = 'octopus.git-gutter.base';
const SLOT_FILE_HEADER = 'octopus.git-gutter.fileHeader';
const CONTENT_DEBOUNCE_MS = 180;
const END_OF_LINE_COL = 1_000_000;

function isChinese() {
  return String(env.language ?? '').toLowerCase().startsWith('zh');
}

function t(zh, en) {
  return isChinese() ? zh : en;
}

function readSettings() {
  const enabled = config.get(KEY_ENABLED);
  const rawBase = String(config.get(KEY_BASE) ?? 'HEAD').toUpperCase();
  const base = rawBase === 'INDEX' ? 'INDEX' : 'HEAD';
  const showUntracked = !!config.get(KEY_UNTRACKED);
  return { enabled: enabled !== false, base, showUntracked };
}

function normalizePath(p) {
  if (!p) return '';
  let s = String(p).replace(/\\/g, '/');
  while (s.length > 1 && s.endsWith('/')) s = s.slice(0, -1);
  return env.platform === 'windows' ? s.toLowerCase() : s;
}

function makeEntryId(hunk) {
  return `${hunk.kind}:${hunk.startLine}-${hunk.endLine}:${hunk.oldStartLine}-${hunk.oldEndLine}`;
}

function describeHunk(hunk) {
  if (hunk.kind === 'added') {
    const count = Math.max(1, hunk.endLine - hunk.startLine + 1);
    return t(
      `Git: 新增 ${count} 行（左键预览 · 右键暂存）`,
      `Git: ${count} line(s) added (click to preview · right-click to stage)`,
    );
  }
  if (hunk.kind === 'modified') {
    const count = Math.max(1, hunk.endLine - hunk.startLine + 1);
    const oldCount = Math.max(1, hunk.oldEndLine - hunk.oldStartLine + 1);
    return t(
      `Git: 修改 ${count} 行（原 ${oldCount} 行 · 左键预览 · 右键暂存）`,
      `Git: ${count} line(s) modified (was ${oldCount} · click to preview · right-click to stage)`,
    );
  }
  const delCount = Math.max(1, hunk.oldEndLine - hunk.oldStartLine + 1);
  return t(
    `Git: 此处删除了 ${delCount} 行（左键预览 · 右键暂存）`,
    `Git: ${delCount} line(s) deleted here (click to preview · right-click to stage)`,
  );
}

function summarizeHunks(hunks) {
  let addedLines = 0;
  let removedLines = 0;
  for (const hunk of hunks) {
    if (hunk.kind === 'added') {
      addedLines += Math.max(1, hunk.endLine - hunk.startLine + 1);
    } else if (hunk.kind === 'modified') {
      addedLines += Math.max(1, hunk.endLine - hunk.startLine + 1);
      removedLines += Math.max(1, hunk.oldEndLine - hunk.oldStartLine + 1);
    } else if (hunk.kind === 'deleted') {
      removedLines += Math.max(1, hunk.oldEndLine - hunk.oldStartLine + 1);
    }
  }
  return { addedLines, removedLines };
}

function buildRevertEdit(hunk, lineCount) {
  const removed = Array.isArray(hunk.removedLines) ? hunk.removedLines : [];
  if (hunk.kind === 'added') {
    if (hunk.endLine < lineCount) {
      return {
        range: { startLine: hunk.startLine, startColumn: 1, endLine: hunk.endLine + 1, endColumn: 1 },
        text: '',
      };
    }
    if (hunk.startLine > 1) {
      return {
        range: { startLine: hunk.startLine - 1, startColumn: END_OF_LINE_COL, endLine: hunk.endLine, endColumn: END_OF_LINE_COL },
        text: '',
      };
    }
    return {
      range: { startLine: 1, startColumn: 1, endLine: hunk.endLine, endColumn: END_OF_LINE_COL },
      text: '',
    };
  }

  const expectedOldCount = Math.max(0, hunk.oldEndLine - hunk.oldStartLine + 1);
  if (removed.length !== expectedOldCount) return null;

  if (hunk.kind === 'modified') {
    return {
      range: { startLine: hunk.startLine, startColumn: 1, endLine: hunk.endLine, endColumn: END_OF_LINE_COL },
      text: removed.join('\n'),
    };
  }

  if (hunk.kind === 'deleted') {
    if (hunk.startLine <= 0) {
      return {
        range: { startLine: 1, startColumn: 1, endLine: 1, endColumn: 1 },
        text: `${removed.join('\n')}\n`,
      };
    }
    return {
      range: { startLine: hunk.startLine, startColumn: END_OF_LINE_COL, endLine: hunk.startLine, endColumn: END_OF_LINE_COL },
      text: `\n${removed.join('\n')}`,
    };
  }
  return null;
}

function buildHunkContextMarkdown(meta, hunk, baseLabel) {
  const lineRange = hunk.kind === 'deleted'
    ? `after line ${Math.max(0, hunk.startLine)}`
    : hunk.startLine === hunk.endLine
      ? `line ${hunk.startLine}`
      : `lines ${hunk.startLine}-${hunk.endLine}`;
  const removed = Array.isArray(hunk.removedLines) ? hunk.removedLines : [];
  const lines = [
    `File: ${meta.path}`,
    `Language: ${meta.languageId || 'unknown'}`,
    `Base: ${baseLabel}`,
    `Change: ${hunk.kind} (${lineRange})`,
  ];
  if (removed.length > 0) {
    lines.push('', `Original lines in ${baseLabel} (${hunk.oldStartLine}-${hunk.oldEndLine}):`, ...removed.map(l => `- ${l}`));
  } else {
    lines.push('', `No previous lines in ${baseLabel} (pure addition).`);
  }
  return lines.join('\n');
}

function editorMatchesGitChange(editorPath, ev) {
  if (!ev || ev.reason === 'head' || !Array.isArray(ev.paths) || ev.paths.length === 0) {
    return true;
  }
  const normEditor = normalizePath(editorPath);
  if (!normEditor) return false;
  const normRoot = normalizePath(ev.root);

  for (const raw of ev.paths) {
    if (!raw) continue;
    const normRaw = normalizePath(raw);
    if (!normRaw) continue;
    if (normEditor === normRaw) return true;
    if (normRoot) {
      const joined = normalizePath(`${normRoot}/${normRaw.replace(/^\/+/, '')}`);
      if (normEditor === joined) return true;
    } else if (normEditor.endsWith(`/${normRaw.replace(/^\/+/, '')}`)) {
      return true;
    }
  }
  return false;
}

let activeTimers = new Map();

export async function activate(ctx) {
  if (!env.hasCapability('textEditor.gutter') || !env.hasCapability('git.diffHunks')) {
    return;
  }

  const addedType = textEditor.createDecorationType({
    gutter: {
      position: 'afterLineNumbers',
      order: 10,
      shape: 'bar',
      color: 'success',
      width: 3,
      radius: 1.5,
      clickable: true,
      reserveColumn: true,
    },
    overviewRuler: { color: 'success', lane: 'left' },
  });
  const modifiedType = textEditor.createDecorationType({
    gutter: {
      position: 'afterLineNumbers',
      order: 10,
      shape: 'bar',
      color: 'accent',
      width: 3,
      radius: 1.5,
      clickable: true,
      reserveColumn: true,
    },
    overviewRuler: { color: 'accent', lane: 'left' },
  });
  const deletedAfterType = textEditor.createDecorationType({
    gutter: {
      position: 'afterLineNumbers',
      order: 10,
      shape: 'arrow',
      placement: 'afterLine',
      color: 'danger',
      width: 8,
      clickable: true,
      reserveColumn: true,
    },
    overviewRuler: { color: 'danger', lane: 'left' },
  });
  const deletedTopType = textEditor.createDecorationType({
    gutter: {
      position: 'afterLineNumbers',
      order: 10,
      shape: 'arrow',
      placement: 'beforeLine',
      color: 'danger',
      width: 8,
      clickable: true,
      reserveColumn: true,
    },
    overviewRuler: { color: 'danger', lane: 'left' },
  });
  ctx.subscriptions.push(addedType, modifiedType, deletedAfterType, deletedTopType);

  /** @type {Map<string, { id: string, path: string, languageId: string, version: number, lineCount: number, isRemote: boolean, hasRemoteGit?: boolean, isReadOnly: boolean, selections?: Array<{ startLine: number, endLine: number }> }>} */
  const editors = new Map();
  /** @type {Map<string, { path: string, base: string, version: number, hunks: Array<{ entryId: string, hunk: any, targetLine: number }>, addedLines: number, removedLines: number }>} */
  const hunksByEditor = new Map();
  /** @type {Map<string, number>} */
  const refreshSeq = new Map();
  /** @type {Map<string, { entryId: string, hunkIndex: number, handle: { dispose(): void } }>} */
  const openZones = new Map();
  /** @type {Map<string, number>} */
  const lastHunkIndex = new Map();
  const debounceTimers = new Map();
  activeTimers = debounceTimers;

  let activeEditorId = textEditor.active?.id ?? null;
  let headerSlot = null;

  function clearDebounce(editorId) {
    const timer = debounceTimers.get(editorId);
    if (timer !== undefined) {
      clearTimeout(timer);
      debounceTimers.delete(editorId);
    }
  }

  function closeZone(editorId) {
    const existing = openZones.get(editorId);
    if (!existing) return;
    openZones.delete(editorId);
    try { existing.handle.dispose(); } catch {}
  }

  function refreshHeaderSlot() {
    try { headerSlot?.refresh(); } catch {}
  }

  function syncContext() {
    const settings = readSettings();
    context.set(CTX_BASE, settings.base);
    const currentId = activeEditorId ?? textEditor.active?.id ?? null;
    const state = currentId ? hunksByEditor.get(currentId) : null;
    const hasHunks = Boolean(settings.enabled && state && state.hunks.length > 0);
    context.set(CTX_HAS_HUNKS, hasHunks);
  }

  function resolveActiveEditorId() {
    const fromHost = textEditor.active?.id ?? null;
    if (fromHost && editors.has(fromHost)) {
      activeEditorId = fromHost;
      return fromHost;
    }
    if (activeEditorId && editors.has(activeEditorId)) {
      return activeEditorId;
    }
    return null;
  }

  function findEditorIdByPath(filePath) {
    const norm = normalizePath(filePath);
    if (!norm) return resolveActiveEditorId();
    // Prefer active editor when multiple tabs show the same file.
    const activeId = resolveActiveEditorId();
    if (activeId) {
      const activeMeta = editors.get(activeId);
      if (activeMeta && normalizePath(activeMeta.path) === norm) return activeId;
    }
    for (const [id, meta] of editors.entries()) {
      if (normalizePath(meta.path) === norm) return id;
    }
    return null;
  }

  function getCurrentHunkIndex(editorId) {
    const state = hunksByEditor.get(editorId);
    if (!state || state.hunks.length === 0) return -1;

    const zone = openZones.get(editorId);
    if (zone) {
      const idx = state.hunks.findIndex(item => item.entryId === zone.entryId);
      if (idx >= 0) return idx;
    }

    const active = textEditor.active;
    const meta = (active && active.id === editorId ? active : editors.get(editorId));
    const cursorLine = meta?.selections?.[0]?.startLine;
    if (typeof cursorLine === 'number' && cursorLine >= 1) {
      const containing = state.hunks.findIndex(item => {
        const s = Math.max(1, item.hunk.startLine);
        const e = Math.max(s, item.hunk.endLine);
        return cursorLine >= s && cursorLine <= e;
      });
      if (containing >= 0) return containing;
    }

    const saved = lastHunkIndex.get(editorId);
    if (typeof saved === 'number' && saved >= 0 && saved < state.hunks.length) {
      return saved;
    }
    return 0;
  }

  async function stageSingleHunk(editorId, meta, hunk) {
    if (!env.hasCapability('git.stageHunkCommand')) {
      ui.toast(t('当前宿主版本不支持单块暂存。', 'Single-hunk staging is not available in this host version.'), { kind: 'warning' });
      return false;
    }
    const res = await commands.execute('octopus.git.stageHunk', {
      path: meta.path,
      startLine: hunk.startLine,
      endLine: hunk.endLine,
      editorId,
    });
    closeZone(editorId);
    if (res?.staged) {
      ui.toast(t('已暂存该变更块', 'Staged hunk'), { kind: 'success', durationMs: 2000 });
      refreshEditor(editors.get(editorId) ?? meta).catch(() => {});
      return true;
    }
    if (res?.reason === 'unsavedChanges') {
      ui.toast(t('请先保存文件后再暂存变更块。', 'Save the file before staging a hunk.'), { kind: 'warning' });
    } else {
      ui.toast(t('暂存变更块失败。', `Failed to stage hunk (${res?.reason ?? 'error'}).`), { kind: 'danger' });
    }
    return false;
  }

  async function revertSingleHunk(editorId, meta, hunk, version) {
    if (meta.isReadOnly) {
      ui.toast(t('当前文件为只读，无法撤销变更块。', 'Cannot revert hunk in a read-only editor.'), { kind: 'warning' });
      return false;
    }
    const revertEdit = buildRevertEdit(hunk, meta.lineCount);
    if (!revertEdit) {
      ui.toast(t('该变更块缺少基准行信息，无法自动撤销。', 'Unable to compute revert edit for this hunk.'), { kind: 'warning' });
      return false;
    }
    const res = await textEditor.applyEdits(editorId, [revertEdit], {
      expectedVersion: version,
      undoStop: true,
    });
    closeZone(editorId);
    if (!res?.applied) {
      ui.toast(t('编辑器内容已变化，请重试撤销。', 'Editor changed; please retry revert.'), { kind: 'warning' });
      return false;
    }
    return true;
  }

  async function askAiAboutHunk(meta, hunk, baseLabel) {
    if (!permissions.has('agents.sessions.draft')) {
      const granted = await permissions.request(
        'agents.sessions.draft',
        t('允许将选中的 Git 变更块发送到当前活跃的智能体输入框。', 'Allow sending the selected Git hunk to the active agent composer.'),
      );
      if (!granted) {
        ui.toast(t('未授予发送草稿到智能体的权限。', 'Permission to send drafts to agent sessions was not granted.'), { kind: 'warning' });
        return;
      }
    }
    const fileName = hostPath.basename(meta.path) || meta.path;
    const lineLabel = hunk.kind === 'deleted'
      ? `L${Math.max(0, hunk.startLine)}`
      : hunk.startLine === hunk.endLine
        ? `L${hunk.startLine}`
        : `L${hunk.startLine}-${hunk.endLine}`;
    const hunkContext = buildHunkContextMarkdown(meta, hunk, baseLabel);
    try {
      await sessions.appendDraft({
        targetPolicy: 'mostRecent',
        focus: true,
        text: t(
          `请帮我审查或解释这个 Git 变更块（${fileName}:${lineLabel}）：`,
          `Please review or explain this Git hunk (${fileName}:${lineLabel}):`,
        ),
        attachments: [
          {
            kind: 'context',
            label: `${fileName}:${lineLabel} (${baseLabel})`,
            text: hunkContext,
            source: meta.path,
            mimeType: 'text/plain',
            badge: 'git-hunk',
          },
        ],
      });
      ui.toast(t('已将变更块发送到智能体输入框', 'Sent hunk to active agent composer'), { kind: 'success', durationMs: 2000 });
    } catch (err) {
      ui.toast(
        t('未找到可用的智能体会话，请先打开一个智能体对话。', `No active agent session available (${err?.message ?? 'unavailable'}).`),
        { kind: 'warning' },
      );
    }
  }

  function openHunkZone(editorId, hunkIndex) {
    const meta = editors.get(editorId);
    const state = hunksByEditor.get(editorId);
    if (!meta || !state || state.hunks.length === 0) return;

    const totalHunks = state.hunks.length;
    const clampedIndex = ((hunkIndex % totalHunks) + totalHunks) % totalHunks;
    const item = state.hunks[clampedIndex];
    const hunk = item.hunk;
    const entryId = item.entryId;
    const baseLabel = state.base;
    const version = state.version ?? meta.version;

    closeZone(editorId);
    lastHunkIndex.set(editorId, clampedIndex);

    const removed = Array.isArray(hunk.removedLines) ? hunk.removedLines : [];
    const revertEdit = !meta.isReadOnly ? buildRevertEdit(hunk, meta.lineCount) : null;
    const anchorLine = hunk.kind === 'deleted' ? Math.max(0, hunk.startLine) : Math.max(1, hunk.endLine);
    const previewLines = Math.min(10, removed.length);
    const heightInLines = Math.max(4, Math.min(14, previewLines + 4));

    const handle = textEditor.setViewZone(editorId, {
      id: 'git-hunk-preview',
      afterLine: anchorLine,
      heightInLines,
      render() {
        const actions = [];

        if (totalHunks > 1) {
          actions.push(
            ui.iconButton({
              icon: 'lucide:chevron-up',
              size: 'sm',
              tooltip: t('上一个变更块 (Shift+Alt+F5)', 'Previous Hunk (Shift+Alt+F5)'),
              onClick: () => navigateHunk(editorId, -1, { openPreview: true }),
            }),
            ui.iconButton({
              icon: 'lucide:chevron-down',
              size: 'sm',
              tooltip: t('下一个变更块 (Alt+F5)', 'Next Hunk (Alt+F5)'),
              onClick: () => navigateHunk(editorId, 1, { openPreview: true }),
            }),
          );
        }

        if (removed.length > 0 && permissions.has('clipboard.write')) {
          actions.push(ui.iconButton({
            icon: 'lucide:copy',
            size: 'sm',
            tooltip: t('复制旧代码', 'Copy Old Code'),
            onClick: async () => {
              try {
                await clipboard.writeText(removed.join('\n'));
                ui.toast(t('已复制基准代码到剪贴板', 'Copied original lines to clipboard'), { kind: 'success', durationMs: 1800 });
              } catch {
                ui.toast(t('复制失败', 'Failed to copy to clipboard'), { kind: 'warning' });
              }
            },
          }));
        }

        actions.push(ui.button({
          label: t('问 AI', 'Ask AI'),
          icon: 'lucide:sparkles',
          size: 'sm',
          variant: 'ghost',
          tooltip: t('将此变更块发送到智能体输入框', 'Send this hunk to the active agent composer'),
          onClick: () => askAiAboutHunk(meta, hunk, baseLabel),
        }));

        if (revertEdit) {
          actions.push(ui.button({
            label: t('撤销此块', 'Revert Hunk'),
            size: 'sm',
            variant: 'secondary',
            onClick: () => revertSingleHunk(editorId, meta, hunk, version),
          }));
        }

        if (env.hasCapability('git.stageHunkCommand')) {
          actions.push(ui.button({
            label: t('暂存此块', 'Stage Hunk'),
            size: 'sm',
            variant: 'primary',
            onClick: () => stageSingleHunk(editorId, meta, hunk),
          }));
        }

        actions.push(ui.iconButton({
          icon: 'lucide:x',
          size: 'sm',
          tooltip: t('关闭', 'Close'),
          onClick: () => closeZone(editorId),
        }));

        const body = [
          ui.row({ justify: 'between', align: 'center', gap: 2 }, [
            ui.row({ gap: 1.5, align: 'center' }, [
              ui.text(
                t(`原内容 (${baseLabel}) · ${clampedIndex + 1}/${totalHunks}`, `Original (${baseLabel}) · ${clampedIndex + 1}/${totalHunks}`),
                { variant: 'caption' },
              ),
            ]),
            ui.row({ gap: 1, align: 'center' }, actions),
          ]),
        ];

        if (removed.length > 0) {
          body.push(
            ui.scroll(
              { maxHeight: 220 },
              ui.code(removed.join('\n'), { language: meta.languageId || undefined }),
            ),
          );
        } else {
          body.push(
            ui.text(
              t('纯新增代码块（基准版本中无对应行）。', 'Newly added lines (not present in base revision).'),
              { variant: 'caption', color: 'muted' },
            ),
          );
        }

        return ui.card({}, body);
      },
    });

    openZones.set(editorId, { entryId, hunkIndex: clampedIndex, handle });
  }

  async function navigateHunk(editorId, delta, options = {}) {
    const state = hunksByEditor.get(editorId);
    if (!state || state.hunks.length === 0) return;

    const total = state.hunks.length;
    const zone = openZones.get(editorId);
    const active = textEditor.active;
    const meta = active && active.id === editorId ? active : editors.get(editorId);
    const cursorLine = meta?.selections?.[0]?.startLine;

    let nextIndex;
    if (zone) {
      nextIndex = (zone.hunkIndex + delta + total) % total;
    } else if (typeof cursorLine === 'number' && cursorLine >= 1 && !lastHunkIndex.has(editorId)) {
      if (delta > 0) {
        nextIndex = state.hunks.findIndex(item => item.targetLine > cursorLine);
        if (nextIndex < 0) nextIndex = 0;
      } else {
        nextIndex = -1;
        for (let i = state.hunks.length - 1; i >= 0; i--) {
          if (state.hunks[i].targetLine < cursorLine) {
            nextIndex = i;
            break;
          }
        }
        if (nextIndex < 0) nextIndex = total - 1;
      }
    } else {
      const current = lastHunkIndex.has(editorId) ? lastHunkIndex.get(editorId) : (delta > 0 ? -1 : 0);
      nextIndex = (current + delta + total) % total;
    }

    lastHunkIndex.set(editorId, nextIndex);
    const target = state.hunks[nextIndex];
    try {
      await textEditor.revealLine(editorId, Math.max(1, target.targetLine), { center: true });
    } catch {}

    if (options.openPreview || zone) {
      openHunkZone(editorId, nextIndex);
    }
  }

  async function toggleBase() {
    const settings = readSettings();
    const nextBase = settings.base === 'HEAD' ? 'INDEX' : 'HEAD';
    await config.set(KEY_BASE, nextBase);
    ui.toast(
      t(`Git 对比基准已切换为 ${nextBase}`, `Git comparison base switched to ${nextBase}`),
      { kind: 'info', durationMs: 1800 },
    );
  }

  async function refreshEditor(info) {
    if (!info || !info.id || !info.path) return;
    if (info.isRemote && !info.hasRemoteGit) {
      textEditor.clearDecorations(info.id);
      hunksByEditor.delete(info.id);
      syncContext();
      refreshHeaderSlot();
      return;
    }

    const settings = readSettings();
    if (!settings.enabled) {
      textEditor.clearDecorations(info.id);
      hunksByEditor.delete(info.id);
      closeZone(info.id);
      syncContext();
      refreshHeaderSlot();
      return;
    }

    const seq = (refreshSeq.get(info.id) ?? 0) + 1;
    refreshSeq.set(info.id, seq);

    let result;
    try {
      result = await git.diffHunks(info.path, {
        base: settings.base,
        editorId: info.id,
        includeRemovedLines: true,
      });
    } catch {
      if (refreshSeq.get(info.id) === seq) {
        textEditor.clearDecorations(info.id);
        hunksByEditor.delete(info.id);
        syncContext();
        refreshHeaderSlot();
      }
      return;
    }

    // Drop stale async diff results when a newer edit has already arrived.
    if (refreshSeq.get(info.id) !== seq || !editors.has(info.id)) return;

    if (!result || result.isBinary || (!result.tracked && !settings.showUntracked)) {
      textEditor.clearDecorations(info.id);
      hunksByEditor.delete(info.id);
      syncContext();
      refreshHeaderSlot();
      return;
    }

    const added = [];
    const modified = [];
    const deletedAfter = [];
    const deletedTop = [];
    const orderedHunks = [];

    const rawHunks = Array.isArray(result.hunks) ? result.hunks : [];
    const version = result.version ?? info.version;

    for (const hunk of rawHunks) {
      const entryId = makeEntryId(hunk);
      const targetLine = Math.max(1, hunk.startLine);
      orderedHunks.push({ entryId, hunk, targetLine });

      const entry = {
        id: entryId,
        startLine: targetLine,
        endLine: Math.max(1, hunk.endLine),
        hoverText: describeHunk(hunk),
        data: { hunk, base: settings.base, version },
      };

      if (hunk.kind === 'added') {
        added.push(entry);
      } else if (hunk.kind === 'modified') {
        modified.push(entry);
      } else if (hunk.startLine <= 0) {
        deletedTop.push(entry);
      } else {
        deletedAfter.push(entry);
      }
    }

    const { addedLines, removedLines } = summarizeHunks(rawHunks);
    hunksByEditor.set(info.id, {
      path: info.path,
      base: settings.base,
      version,
      hunks: orderedHunks,
      addedLines,
      removedLines,
    });

    textEditor.setDecorations(info.id, addedType, added);
    textEditor.setDecorations(info.id, modifiedType, modified);
    textEditor.setDecorations(info.id, deletedAfterType, deletedAfter);
    textEditor.setDecorations(info.id, deletedTopType, deletedTop);

    syncContext();
    refreshHeaderSlot();
  }

  async function refreshAllEditors() {
    for (const info of editors.values()) {
      await refreshEditor(info);
    }
    syncContext();
    refreshHeaderSlot();
  }

  function scheduleRefresh(editorId) {
    clearDebounce(editorId);
    const timer = setTimeout(() => {
      debounceTimers.delete(editorId);
      const current = editors.get(editorId);
      if (current) refreshEditor(current);
    }, CONTENT_DEBOUNCE_MS);
    debounceTimers.set(editorId, timer);
  }

  headerSlot = slots.register(SLOT_FILE_HEADER, slotCtx => {
    const settings = readSettings();
    if (!settings.enabled) return null;

    const editorId = findEditorIdByPath(slotCtx?.filePath);
    if (!editorId) return null;

    const state = hunksByEditor.get(editorId);
    if (!state || state.hunks.length === 0) return null;

    const summaryNodes = [];
    if (state.addedLines > 0) {
      summaryNodes.push(ui.text(`+${state.addedLines}`, { variant: 'mono', color: 'success', selectable: false }));
    }
    if (state.removedLines > 0) {
      summaryNodes.push(ui.text(`-${state.removedLines}`, { variant: 'mono', color: 'danger', selectable: false }));
    }
    summaryNodes.push(
      ui.text(`· ${state.hunks.length}`, { variant: 'caption', color: 'muted', selectable: false }),
    );

    return ui.row(
      {
        gap: 1,
        align: 'center',
        background: 'surfaceMuted',
        border: 'subtle',
        radius: 6,
        padding: [0.5, 1.5],
        tooltip: t(
          `${state.hunks.length} 个 Git 变更块（+${state.addedLines} -${state.removedLines}，对比 ${state.base}）`,
          `${state.hunks.length} Git hunk(s) (+${state.addedLines} -${state.removedLines} vs ${state.base})`,
        ),
      },
      [
        ui.row({ gap: 1, align: 'center' }, summaryNodes),
        ui.iconButton({
          icon: 'lucide:chevron-up',
          size: 'sm',
          tooltip: t('上一个变更块 (Shift+Alt+F5)', 'Previous Hunk (Shift+Alt+F5)'),
          onClick: () => navigateHunk(editorId, -1),
        }),
        ui.iconButton({
          icon: 'lucide:chevron-down',
          size: 'sm',
          tooltip: t('下一个变更块 (Alt+F5)', 'Next Hunk (Alt+F5)'),
          onClick: () => navigateHunk(editorId, 1),
        }),
        ui.button({
          label: state.base,
          size: 'sm',
          variant: 'ghost',
          tooltip: t('切换对比基准 (HEAD / INDEX)', 'Toggle comparison base (HEAD / INDEX)'),
          onClick: () => toggleBase(),
        }),
      ],
    );
  });

  for (const info of await textEditor.list()) {
    editors.set(info.id, info);
    await refreshEditor(info);
  }
  syncContext();

  ctx.subscriptions.push(
    headerSlot,
    commands.register('octopus.git-gutter.nextHunk', () => {
      const editorId = resolveActiveEditorId();
      if (editorId) return navigateHunk(editorId, 1);
    }),
    commands.register('octopus.git-gutter.prevHunk', () => {
      const editorId = resolveActiveEditorId();
      if (editorId) return navigateHunk(editorId, -1);
    }),
    commands.register('octopus.git-gutter.previewHunk', () => {
      const editorId = resolveActiveEditorId();
      if (!editorId) return;
      const idx = getCurrentHunkIndex(editorId);
      if (idx < 0) return;
      const zone = openZones.get(editorId);
      if (zone && zone.hunkIndex === idx) {
        closeZone(editorId);
      } else {
        openHunkZone(editorId, idx);
      }
    }),
    commands.register('octopus.git-gutter.revertHunk', async () => {
      const editorId = resolveActiveEditorId();
      if (!editorId) return;
      const meta = editors.get(editorId);
      const state = hunksByEditor.get(editorId);
      const idx = getCurrentHunkIndex(editorId);
      if (!meta || !state || idx < 0) return;
      await revertSingleHunk(editorId, meta, state.hunks[idx].hunk, state.version ?? meta.version);
    }),
    commands.register('octopus.git-gutter.stageHunk', async () => {
      const editorId = resolveActiveEditorId();
      if (!editorId) return;
      const meta = editors.get(editorId);
      const state = hunksByEditor.get(editorId);
      const idx = getCurrentHunkIndex(editorId);
      if (!meta || !state || idx < 0) return;
      await stageSingleHunk(editorId, meta, state.hunks[idx].hunk);
    }),
    commands.register('octopus.git-gutter.toggleBase', () => toggleBase()),

    textEditor.onDidOpen(info => {
      editors.set(info.id, info);
      if (!activeEditorId) activeEditorId = info.id;
      refreshEditor(info);
    }),
    textEditor.onDidClose(e => {
      clearDebounce(e.editorId);
      editors.delete(e.editorId);
      refreshSeq.delete(e.editorId);
      hunksByEditor.delete(e.editorId);
      lastHunkIndex.delete(e.editorId);
      closeZone(e.editorId);
      if (activeEditorId === e.editorId) {
        activeEditorId = textEditor.active?.id ?? null;
      }
      syncContext();
      refreshHeaderSlot();
    }),
    textEditor.onDidChangeActive(info => {
      activeEditorId = info?.id ?? null;
      if (info && !editors.has(info.id)) {
        editors.set(info.id, info);
        refreshEditor(info);
      } else {
        syncContext();
        refreshHeaderSlot();
      }
    }),
    textEditor.onDidChangeContent(e => {
      const prev = editors.get(e.editorId);
      const updated = {
        id: e.editorId,
        path: e.path,
        languageId: prev?.languageId ?? '',
        version: e.version,
        lineCount: e.lineCount,
        isRemote: prev?.isRemote ?? false,
        hasRemoteGit: prev?.hasRemoteGit ?? false,
        isReadOnly: prev?.isReadOnly ?? false,
        selections: prev?.selections,
      };
      editors.set(e.editorId, updated);
      closeZone(e.editorId);
      scheduleRefresh(e.editorId);
    }),
    textEditor.onDidSave(e => {
      clearDebounce(e.editorId);
      const prev = editors.get(e.editorId);
      if (!prev) return;
      prev.version = e.version;
      refreshEditor(prev);
    }),
    git.onDidChange(ev => {
      if (!ev || ev.reason === 'head' || !Array.isArray(ev.paths) || ev.paths.length === 0) {
        refreshAllEditors();
        return;
      }
      for (const info of editors.values()) {
        if (editorMatchesGitChange(info.path, ev)) {
          refreshEditor(info);
        }
      }
    }),
    config.onDidChange(() => {
      refreshAllEditors();
    }),
    env.onDidChangeLanguage(() => {
      refreshAllEditors();
    }),
    textEditor.onDidClickGutter(e => {
      // Ignore empty gutter clicks emitted for reserved columns.
      if (!e || !e.entryId || !e.data?.hunk) return;

      const meta = editors.get(e.editorId);
      const hunk = e.data.hunk;
      if (!meta || !hunk) return;

      if (e.button === 'right') {
        stageSingleHunk(e.editorId, meta, hunk).catch(() => {});
        return;
      }

      const currentZone = openZones.get(e.editorId);
      if (currentZone && currentZone.entryId === e.entryId) {
        closeZone(e.editorId);
        return;
      }

      const state = hunksByEditor.get(e.editorId);
      const idx = state ? state.hunks.findIndex(item => item.entryId === e.entryId) : -1;
      if (idx >= 0) {
        openHunkZone(e.editorId, idx);
      }
    }),
  );
}

export function deactivate() {
  for (const timer of activeTimers.values()) {
    clearTimeout(timer);
  }
  activeTimers.clear();
}

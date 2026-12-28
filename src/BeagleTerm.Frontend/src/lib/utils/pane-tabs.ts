/**
 * A pane is a tab group (model `pane-tabs`, docs/states/pane-tabs.md): the pane's own view — its CLI: a
 * terminal, the console a command's block runs in, an agent chat — and every panel its program opened that is
 * not a process of its own (a surface posted with placement `panel`, a widget panel it spawned). The rules
 * here are pure; pane-tabs.svelte.ts holds the record per desktop and PaneTabs.svelte draws it.
 *
 * A process of its own — a browser page, a file viewer, an agent chat — can be a tab too: FOLDED into a pane's
 * group, it is drawn there instead of as a pane, and the group's record lists it (`procs`), so a reload folds it
 * again. Peeled out, it is a pane again; nothing about the process changes either way.
 *
 * A tab is named by a key that survives a reload: a surface by the daemon process that posted it and its id
 * (the session-manager id it arrived on is minted per connect), a widget panel by its attachment id, a folded
 * process by its process id. A
 * peeled-out panel is a `panel` view process whose row's command is the same key, so the group leaves out
 * any key a panel process already shows, on any desktop.
 *
 * The rule that answers the user's report: a panel the pane has not seen before takes the pane — the CLI
 * becomes the tab beside it — and the tab in front is the user's from then on: a re-post of the same panel
 * never takes the front back.
 */

/** The pane's own view: its terminal, console or chat. */
export const CLI_TAB = 'cli';

/** At most this many keys are remembered as seen per pane; the oldest go first. */
export const MAX_KNOWN = 64;
/** At most this many panes keep a record per desktop; the oldest record goes first. */
export const MAX_GROUPS = 64;
/** At most this many processes are folded into one pane; the oldest is let go first. */
export const MAX_FOLDED = 16;

export type PaneTabRef =
  | { kind: 'cli' }
  | { kind: 'surface'; owner: string; id: string }
  | { kind: 'widget'; id: string }
  | { kind: 'process'; id: string }
  | { kind: 'post'; hostKey: string; id: string }
  | { kind: 'side'; owner: string; id: string };

/** A surface's tab key: the daemon process that posted it, and its id. */
export function surfaceTabKey(ownerProcessId: string, id: string): string {
  return `surface:${encodeURIComponent(ownerProcessId)}:${encodeURIComponent(id)}`;
}

/** A widget panel's tab key: its id (its attachment id, stable across a reload). */
export function widgetTabKey(id: string): string {
  return `widget:${encodeURIComponent(id)}`;
}

/** The key of a post shown as a panel of its own. It is no pane's tab: it was in the window's side panel, and goes back there. */
export function postTabKey(hostKey: string, id: string): string {
  return `post:${encodeURIComponent(hostKey)}:${encodeURIComponent(id)}`;
}

/** The key of a surface that is no post, taken out of the window's side panel. As `postTabKey`: no pane's tab, and it goes back there. */
export function sideTabKey(ownerProcessId: string, id: string): string {
  return `side:${encodeURIComponent(ownerProcessId)}:${encodeURIComponent(id)}`;
}

/** A folded process's tab key: its process id. */
export function processTabKey(processId: string): string {
  return `process:${encodeURIComponent(processId)}`;
}

/**
 * The process id of the tile a tab is peeled into: the tab's, never the window's. Two windows that peel one panel
 * at the same moment then write the same row, and the desktop's owner keeps one. A 53-bit hash (cyrb53): a key
 * can be longer than a process id may be.
 */
export function panelTileId(key: string): string {
  let a = 0xdeadbeef, b = 0x41c6ce57;
  for (let i = 0; i < key.length; i++) {
    const c = key.charCodeAt(i);
    a = Math.imul(a ^ c, 2654435761);
    b = Math.imul(b ^ c, 1597334677);
  }
  a = Math.imul(a ^ (a >>> 16), 2246822507) ^ Math.imul(b ^ (b >>> 13), 3266489909);
  b = Math.imul(b ^ (b >>> 16), 2246822507) ^ Math.imul(a ^ (a >>> 13), 3266489909);
  return `panel-${(4294967296 * (2097151 & b) + (a >>> 0)).toString(16)}`;
}

/** What a key names, or null when it is not a tab key. */
export function parseTabKey(key: string): PaneTabRef | null {
  if (key === CLI_TAB) return { kind: 'cli' };
  const parts = key.split(':');
  try {
    if (parts[0] === 'surface' && parts.length === 3 && parts[1] && parts[2])
      return { kind: 'surface', owner: decodeURIComponent(parts[1]), id: decodeURIComponent(parts[2]) };
    if (parts[0] === 'widget' && parts.length === 2 && parts[1]) return { kind: 'widget', id: decodeURIComponent(parts[1]) };
    if (parts[0] === 'post' && parts.length === 3 && parts[1] && parts[2])
      return { kind: 'post', hostKey: decodeURIComponent(parts[1]), id: decodeURIComponent(parts[2]) };
    if (parts[0] === 'side' && parts.length === 3 && parts[1] && parts[2])
      return { kind: 'side', owner: decodeURIComponent(parts[1]), id: decodeURIComponent(parts[2]) };
    if (parts[0] === 'process' && parts.length === 2 && parts[1]) return { kind: 'process', id: decodeURIComponent(parts[1]) };
  } catch {
    return null;
  }
  return null;
}

/** A pane's recorded choices: the tab in front, the panel tabs it has already seen, the processes folded in. */
export interface PaneTabsRecord {
  active: string;
  known: string[];
  /** Processes of their own drawn as this pane's tabs, oldest first. Absent: none. */
  procs?: string[];
}

export const EMPTY_RECORD: PaneTabsRecord = { active: CLI_TAB, known: [] };

/** A recorded payload as a record, or null when it is not one. */
export function parseRecord(raw: unknown): PaneTabsRecord | null {
  if (!raw || typeof raw !== 'object') return null;
  const r = raw as Record<string, unknown>;
  const known = Array.isArray(r.known)
    ? r.known.filter((k): k is string => typeof k === 'string' && parseTabKey(k) !== null && k !== CLI_TAB).slice(-MAX_KNOWN)
    : [];
  const active = typeof r.active === 'string' && parseTabKey(r.active) ? r.active : CLI_TAB;
  const procs = Array.isArray(r.procs)
    ? [...new Set(r.procs.filter((p): p is string => typeof p === 'string' && p.length > 0))].slice(-MAX_FOLDED)
    : [];
  return procs.length > 0 ? { active, known, procs } : { active, known };
}

function withProcs(record: PaneTabsRecord, procs: string[]): PaneTabsRecord {
  const { procs: _old, ...rest } = record;
  return procs.length > 0 ? { ...rest, procs } : rest;
}

/**
 * The record with `processId` folded in as a tab (in front when `select`). A process folded past the bound lets
 * the oldest go: it is a pane again, never lost. Returns the same record when it is already folded here.
 */
export function foldProcess(record: PaneTabsRecord, processId: string, select: boolean): PaneTabsRecord {
  const key = processTabKey(processId);
  const has = record.procs?.includes(processId) ?? false;
  if (has && (!select || record.active === key)) return record;
  const procs = has ? record.procs! : [...(record.procs ?? []), processId].slice(-MAX_FOLDED);
  const known = record.known.includes(key) ? record.known : [...record.known, key].slice(-MAX_KNOWN);
  return withProcs({ ...record, known, active: select ? key : record.active }, procs);
}

/** The record once `processId` is no longer folded here: forgotten, and not in front. */
export function unfoldProcess(record: PaneTabsRecord, processId: string): PaneTabsRecord {
  if (!record.procs?.includes(processId)) return record;
  return withProcs(forgetTab(record, processTabKey(processId)), record.procs.filter((p) => p !== processId));
}

/**
 * The record after the pane was seen holding `present` (the CLI first, then its panels, oldest first). A panel
 * not seen before takes the front (the newest, when several arrive at once); every panel present is remembered.
 * Keys that are not present are kept: a panel still loading after a reload is not a new one when it arrives.
 * Returns the same record when nothing changed.
 */
export function seeTabs(record: PaneTabsRecord, present: readonly string[]): PaneTabsRecord {
  const fresh = present.filter((k) => k !== CLI_TAB && !record.known.includes(k));
  if (fresh.length === 0) return record;
  const known = [...record.known, ...fresh].slice(-MAX_KNOWN);
  return { ...record, active: fresh[fresh.length - 1], known };
}

/** The tab the pane shows: the recorded one while it is there, else the CLI. */
export function activeTab(record: PaneTabsRecord, present: readonly string[]): string {
  return present.includes(record.active) ? record.active : CLI_TAB;
}

/** The record with `key` in front. */
export function selectTab(record: PaneTabsRecord, key: string): PaneTabsRecord {
  if (record.active === key) return record;
  return { ...record, active: key, known: key === CLI_TAB || record.known.includes(key) ? record.known : [...record.known, key].slice(-MAX_KNOWN) };
}

/**
 * The record once `key` has left the group for good (its tab was closed, its panel removed): not remembered,
 * so the same key posted again is a new panel, and not in front.
 */
export function forgetTab(record: PaneTabsRecord, key: string): PaneTabsRecord {
  if (!record.known.includes(key) && record.active !== key) return record;
  return { ...record, active: record.active === key ? CLI_TAB : record.active, known: record.known.filter((k) => k !== key) };
}

/** The next tab after the one in front, wrapping (the pane's tab key). */
export function nextTab(present: readonly string[], active: string, step: 1 | -1 = 1): string {
  if (present.length === 0) return CLI_TAB;
  const i = present.indexOf(active);
  return present[(Math.max(0, i) + step + present.length) % present.length];
}

/** Whether a record says nothing a fresh pane would not: it need not be kept. */
export function isEmptyRecord(record: PaneTabsRecord): boolean {
  return record.active === CLI_TAB && record.known.length === 0 && !record.procs?.length;
}

/** A desktop's records, by pane (the host process), oldest written first. */
export type PaneTabGroups = Record<string, PaneTabsRecord>;

/**
 * One change to a desktop's tab groups. The window applies it to what it shows at once and sends the same to the
 * desktop's owner, which applies it to what it holds (PaneTabsRules.cs): no window ever writes its whole copy, so
 * two windows never overwrite each other. Both are held to tests/fixtures/pane-tabs-vectors.json.
 */
export type PaneTabsChange =
  | { type: 'see'; host: string; keys: string[] }
  | { type: 'select' | 'forget'; host: string; key: string }
  | { type: 'forgetKey'; key: string }
  | { type: 'fold'; host: string; processId: string; select: boolean }
  | { type: 'unfold' | 'drop'; processId: string };

const sameRecord = (a: PaneTabsRecord, b: PaneTabsRecord) =>
  a.active === b.active && a.known.join('\n') === b.known.join('\n') && (a.procs ?? []).join('\n') === (b.procs ?? []).join('\n');

/** The groups with one change applied; the same object when it changes nothing. */
export function applyPaneTabsChange(groups: PaneTabGroups, change: PaneTabsChange): PaneTabGroups {
  let out = groups;
  const update = (host: string, f: (r: PaneTabsRecord) => PaneTabsRecord) => {
    const prior = out[host] ?? EMPTY_RECORD;
    const next = f(prior);
    if (sameRecord(prior, next)) return;
    const copy = { ...out };
    delete copy[host];
    if (!isEmptyRecord(next)) copy[host] = next;
    for (const old of Object.keys(copy).slice(0, -MAX_GROUPS)) delete copy[old];
    out = copy;
  };
  const everywhere = (f: (r: PaneTabsRecord) => PaneTabsRecord) => Object.keys(out).forEach((h) => update(h, f));
  switch (change.type) {
    case 'see':
      update(change.host, (r) => seeTabs(r, change.keys.filter((k) => parseTabKey(k) !== null)));
      break;
    case 'select':
      if (parseTabKey(change.key)) update(change.host, (r) => selectTab(r, change.key));
      break;
    case 'forget':
      update(change.host, (r) => forgetTab(r, change.key));
      break;
    case 'forgetKey':
      everywhere((r) => forgetTab(r, change.key));
      break;
    case 'fold':
      if (change.host === change.processId) break;
      for (const h of Object.keys(out)) if (h !== change.host) update(h, (r) => unfoldProcess(r, change.processId));
      update(change.host, (r) => foldProcess(r, change.processId, change.select));
      break;
    case 'unfold':
    case 'drop':
      everywhere((r) => unfoldProcess(r, change.processId));
      if (change.type === 'drop') update(change.processId, () => EMPTY_RECORD);
      break;
  }
  return out;
}

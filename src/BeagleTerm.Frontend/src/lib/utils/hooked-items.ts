/**
 * Everything hooked up to BeagleTerm on a host, as its daemon lists it (`addon:hooked`, docs/features/addons.md "One
 * page"). The daemon decides what each is, how it is doing, why, and what may be done with it; this holds the words and the
 * order the window and the phone show it in, so the two never say it differently. No store, no DOM: the phone loads it too.
 */

/** `mcp` and `plugin` are the window's own (its settings, its plugin folder); every other kind comes from a host's daemon. */
export type HookedKind = 'program' | 'status' | 'live' | 'action' | 'agent' | 'mcp' | 'plugin' | 'prompt';

export interface HookedCommand {
  command: string;
  args: string[];
  secrets?: string[];
  host?: string | null;
  service?: boolean;
  cores?: number | null;
  mem?: number | null;
}

export interface HookedItem {
  id: string;
  kind: HookedKind;
  name: string;
  about?: string | null;
  shows: string[];
  /** The command line as it may be shown: credentials in it are already replaced. */
  command?: string | null;
  /** Null: it is not something to turn on or off. */
  on: boolean | null;
  state: string;
  /** Not doing what it is for; listed first, marked on the status bar. */
  trouble: boolean;
  reason?: string | null;
  output?: string | null;
  outputAt?: string | null;
  processId?: string | null;
  startedAt?: string | null;
  retryAt?: string | null;
  addedBy?: string | null;
  secrets?: string[];
  can: { switch: boolean; restart: boolean; remove: boolean; edit: boolean; keep: boolean };
  /** The command as written, for the form; only ever sent to the window on the user's computer. */
  edit?: HookedCommand | null;
}

/** A program the Add form offers (`addon:offers`). */
export interface AddonOffer {
  name: string;
  command: string;
  args: string[];
  about?: string | null;
  get?: string | null;
  path?: string | null;
  installed: boolean;
  source: 'bundled' | 'offer' | 'program';
}

export const NOTHING_TO_DO: HookedItem['can'] = { switch: false, restart: false, remove: false, edit: false, keep: false };

const STATE_WORDS: Record<string, string> = {
  pending: 'Starting',
  running: 'Running',
  backoff: 'Crashed, restarting',
  'crash-loop': 'Stopped: keeps crashing',
  missing: 'Not installed',
  unsure: 'May be running',
  waiting: 'Waiting',
  stopping: 'Stopping',
  disabled: 'Off',
  'other-host': 'Runs elsewhere',
  failing: 'Failing',
  idle: 'Runs when clicked',
  'set-up': 'On',
  ready: 'On',
  away: 'Host not connected',
};

/** How an item is doing, in a word or two. */
export const stateWords = (item: Pick<HookedItem, 'state'>): string => STATE_WORDS[item.state] ?? item.state.replace(/-/g, ' ');

export type HookedTone = 'ok' | 'warn' | 'bad' | 'none';

/** The dot beside it: `bad` needs the user, `warn` is being dealt with, `ok` is working, `none` is off or not here. */
export function toneOf(item: Pick<HookedItem, 'state' | 'trouble'>): HookedTone {
  if (item.state === 'crash-loop' || item.state === 'missing' || item.state === 'unsure') return 'bad';
  if (item.trouble || item.state === 'stopping') return 'warn';
  if (item.state === 'running' || item.state === 'set-up' || item.state === 'ready') return 'ok';
  return 'none';
}

const GROUPS: Record<HookedKind, string> = {
  program: 'Programs kept running',
  status: 'Status bar',
  live: 'Status bar',
  action: 'Menus and palette',
  agent: 'Agents',
  mcp: 'Agents',
  plugin: 'Window plugins',
  prompt: 'PowerShell terminals',
};
export const TROUBLE_GROUP = 'Needs attention';
const GROUP_ORDER = [TROUBLE_GROUP, 'Programs kept running', 'Status bar', 'Menus and palette', 'Agents', 'PowerShell terminals', 'Window plugins'];

/** A section's heading with how many it holds. */
export const groupCount = (group: string, items: readonly Pick<HookedItem, 'kind' | 'trouble'>[]): string =>
  `${group} (${items.filter((i) => groupOf(i) === group).length})`;

export const groupOf = (item: Pick<HookedItem, 'kind' | 'trouble'>): string => (item.trouble ? TROUBLE_GROUP : GROUPS[item.kind]);

const KIND_WORDS: Record<HookedKind, string> = {
  program: 'program',
  status: 'status-bar command',
  live: 'started by hand',
  action: 'menu action',
  agent: "agent's tools",
  mcp: 'MCP server',
  plugin: 'plugin',
  prompt: 'PowerShell command',
};
export const kindWords = (kind: HookedKind): string => KIND_WORDS[kind];

/** What an item is, where the heading above it does not already say so. */
export const kindBesideHeading = (item: Pick<HookedItem, 'kind' | 'trouble'>): string | null =>
  item.trouble || item.kind === 'live' || item.kind === 'mcp' ? KIND_WORDS[item.kind] : null;

/**
 * What to do about one that needs the user, where the reader is: `canEdit` false is the phone, which can restart one but
 * not change it.
 */
export function nextStep(item: Pick<HookedItem, 'state' | 'kind' | 'trouble'>, canEdit: boolean): string | null {
  const where = canEdit ? '' : ' on your computer';
  if (item.state === 'missing') return `Install it, or edit the command${where}. Turn it off to stop trying and clear the mark.`;
  if (item.state === 'crash-loop') return `Restarting runs the same command again. If it is wrong, edit it first${where}. Turn it off to stop trying and clear the mark.`;
  if (item.state === 'unsure') return 'Check that it is not running already, then restart it. Turn it off to stop trying and clear the mark.';
  return null;
}

/** The button that starts one again, in the words of what it does for this one. */
export const restartWords = (item: Pick<HookedItem, 'kind' | 'state'>): string =>
  item.state === 'missing' ? 'Check again' : item.kind === 'status' ? 'Run again' : 'Restart';

/** By group, then as the daemon ordered them (a status bar's order is the user's); trouble first. */
export function sortHooked<T extends Pick<HookedItem, 'kind' | 'trouble'>>(items: readonly T[]): T[] {
  return items
    .map((item, at) => ({ item, at, group: GROUP_ORDER.indexOf(groupOf(item)) }))
    .sort((a, b) => a.group - b.group || a.at - b.at)
    .map((x) => x.item);
}

/** Reads a reply's list, dropping what is not an item: an older or newer host never breaks the page. */
export function parseHooked(raw: unknown): HookedItem[] {
  if (!Array.isArray(raw)) return [];
  return raw.flatMap((r): HookedItem[] => {
    if (!r || typeof r !== 'object') return [];
    const o = r as Partial<HookedItem>;
    if (typeof o.id !== 'string' || typeof o.name !== 'string' || typeof o.state !== 'string' || !(o.kind && o.kind in GROUPS)) return [];
    return [{ ...(o as HookedItem), shows: Array.isArray(o.shows) ? o.shows : [], on: typeof o.on === 'boolean' ? o.on : null,
      trouble: o.trouble === true,
      can: Object.fromEntries(Object.keys(NOTHING_TO_DO).map((k) => [k, (o.can as Record<string, unknown> | undefined)?.[k] === true])) as unknown as HookedItem['can'] }];
  });
}

/** The time a crashed one is tried again, or when it last said something, in the user's own clock. */
export function whenWords(iso: string | null | undefined, now = Date.now()): string | null {
  const at = iso ? Date.parse(iso) : NaN;
  if (!Number.isFinite(at)) return null;
  const s = Math.round((now - at) / 1000);
  if (s < -1) return `in ${span(-s)}`;
  return s < 5 ? 'just now' : `${span(s)} ago`;
}

function span(s: number): string {
  if (s < 60) return `${s} s`;
  if (s < 3600) return `${Math.round(s / 60)} min`;
  if (s < 86_400) return `${Math.round(s / 3600)} h`;
  return `${Math.round(s / 86_400)} d`;
}

/** A command line's words: spaces separate, quotes keep a word whole, `\` escapes inside double quotes. Null when a quote is open. */
export function wordsOf(line: string): string[] | null {
  const out: string[] = [];
  let word = '';
  let has = false;
  let quote: string | null = null;
  for (let i = 0; i < line.length; i++) {
    const c = line[i];
    if (quote) {
      if (c === quote) quote = null;
      else if (c === '\\' && quote === '"' && (line[i + 1] === '"' || line[i + 1] === '\\')) word += line[++i];
      else word += c;
    } else if (c === '"' || c === "'") {
      quote = c;
      has = true;
    } else if (/\s/.test(c)) {
      if (has || word) out.push(word);
      word = '';
      has = false;
    } else word += c;
  }
  if (quote) return null;
  if (has || word) out.push(word);
  return out;
}

/** The words back as one line {@link wordsOf} reads the same. */
export const lineOf = (words: readonly string[]): string =>
  words.map((w) => (w !== '' && !/[\s"']/.test(w) ? w : `"${w.replace(/(["\\])/g, '\\$1')}"`)).join(' ');

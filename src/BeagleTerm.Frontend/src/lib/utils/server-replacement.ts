/**
 * Replacing older session servers, as progress the app-wide header can show.
 *
 * After an upgrade every connected host is found on an older server (`connection:olderServerAttached`)
 * and the user answers it once: Replace all. Each replace is a `connection:replaceServer` whose
 * outcome arrives as ordinary connection state — the host drops, reconnects and comes back
 * `connected` on the new build, or `failed`, or comes back on the older server again (the upgrade
 * failed on the host and the previous server was kept). This module is the pure half: one item
 * per host being replaced and the transitions those reports make, plus the header's model. The
 * connection store owns the items and the only function that starts a replace.
 */
import { nameList } from './notification-coalesce';
import { busyPhrase, parseTerminals, terminalLine, type ShutdownTerminal } from './shutdown-alert';

/**
 * `waiting`: "Replace when idle" — the host's daemon holds the replace until no terminal on it is working or waiting
 * for input, with no deadline. Not in flight (no answer cap): it can wait for hours. `connection:replaceStarted` turns
 * it into `sent`; a cancel (the host reported on its older server again) takes it away.
 */
export type ReplacePhase = 'waiting' | 'sent' | 'running' | 'done' | 'failed';

/** When a replace runs: once the host's terminals are idle (the default), or now after the daemon's warning. */
export type ReplaceWhen = 'idle' | 'now';

export interface ReplaceItem {
  key: string;
  phase: ReplacePhase;
  /**
   * The host has been seen down since the replace was sent. Only then does `connected` mean the
   * NEW server: the old connection is still up, and connected, until the replacement drops it.
   */
  seenDown: boolean;
  /** Why it failed, in words for the header's list. */
  error?: string;
  startedAt: number;
}

/**
 * A replace still unanswered after this long is reported as failed (with Retry) rather than
 * spinning forever. Generous: a cold deploy of the payload to a slow host takes minutes, and the
 * backend reports a reconnect loop's end as `failed` itself well inside it.
 */
export const REPLACE_ANSWER_CAP_MS = 5 * 60_000;

export function startReplace(key: string, now: number, when: ReplaceWhen = 'now'): ReplaceItem {
  return { key, phase: when === 'idle' ? 'waiting' : 'sent', seenDown: false, startedAt: now };
}

/** The daemon gave a waiting replace the go-ahead (`connection:replaceStarted`): it is now in flight. */
export function onReplaceStarted(item: ReplaceItem, now: number): ReplaceItem {
  return item.phase === 'waiting' ? { ...item, phase: 'sent', seenDown: false, startedAt: now } : item;
}

export function isInFlight(item: ReplaceItem): boolean {
  return item.phase === 'sent' || item.phase === 'running';
}

/** The host's connection state changed while it was being replaced. */
export function onReplaceState(item: ReplaceItem, state: string, error?: string): ReplaceItem {
  if (!isInFlight(item)) return item;
  if (state === 'failed') {
    return { ...item, phase: 'failed', error: error || 'The host could not be reconnected.' };
  }
  if (state === 'connected') {
    return item.seenDown ? { ...item, phase: 'done' } : item;
  }
  // connecting / reconnecting / disconnected: the replacement is under way.
  return { ...item, phase: 'running', seenDown: true };
}

/** The backend's answer to `connection:replaceServer`. Null: there was nothing to replace. */
export function onReplaceReply(
  item: ReplaceItem,
  reply: { ok: true; started: boolean } | { ok: false; error: string }
): ReplaceItem | null {
  if (!isInFlight(item) && item.phase !== 'waiting') return item;
  if (!reply.ok) return { ...item, phase: 'failed', error: reply.error };
  // Not started: the host is no longer connected, or no longer on an older server — either way
  // there is nothing left for this item to report.
  return reply.started ? item : null;
}

/** The host came back on the older server: the upgrade failed there and the old one was kept. */
export function onOlderServerAgain(item: ReplaceItem, detail?: string | null): ReplaceItem | null {
  if (item.phase === 'failed') return item;
  // A waiting replace reported older again was cancelled (Keep older server): the host is simply offered again.
  if (item.phase === 'waiting') return null;
  return { ...item, phase: 'failed', error: detail || 'It kept its older server.' };
}

/** Past the cap with no verdict. */
export function onReplaceTimeout(item: ReplaceItem): ReplaceItem {
  if (!isInFlight(item)) return item;
  return { ...item, phase: 'failed', error: 'No answer from the host.' };
}

// --- The header -------------------------------------------------------------------------------

export interface HostRef {
  key: string;
  label: string;
}

export interface HeaderReplaceModel {
  /** The one button: offer, progress (disabled), retry, or — when all that is left waits for idle — keep. */
  primary: {
    kind: 'offer' | 'progress' | 'retry' | 'keep';
    label: string;
    /** What the button does, said plainly (title / aria-description). */
    title: string;
    /** Hosts it acts on; empty while in progress. */
    keys: string[];
  };
  /** Hosts still on an older server and not being replaced. */
  offer: HostRef[];
  /** Replaces that failed, each retryable on its own. */
  failed: (HostRef & { error: string })[];
  /** Hosts whose daemon replaces the server once its terminals are idle. */
  waiting: HostRef[];
  progress: { settled: number; total: number } | null;
}

function consequence(hosts: readonly string[]): string {
  const where = hosts.length === 1 ? hosts[0] : nameList(hosts);
  // Not "stops every terminal": a server that can upgrade live keeps them running, and only its daemon can say which.
  return `Brings the session server on ${where} to this app's build. ` +
    `First it shows what keeps running and what would stop, and you choose when.`;
}

/**
 * What the header shows, or null when nothing is older and nothing is being or failed to be
 * replaced (it disappears). `older` is every host on an older server; `items` the replaces this
 * page started, labelled.
 */
export function headerReplaceModel(
  older: readonly HostRef[],
  items: readonly (ReplaceItem & { label: string })[]
): HeaderReplaceModel | null {
  const tracked = new Set(items.filter((i) => i.phase !== 'done').map((i) => i.key));
  const waiting = items.filter((i) => i.phase === 'waiting').map((i) => ({ key: i.key, label: i.label }));
  const offer = older.filter((h) => !tracked.has(h.key));
  const failed = items
    .filter((i) => i.phase === 'failed')
    .map((i) => ({ key: i.key, label: i.label, error: i.error ?? 'Failed.' }));
  const flying = items.filter(isInFlight);
  if (offer.length === 0 && failed.length === 0 && flying.length === 0 && waiting.length === 0) return null;

  const progress = flying.length > 0
    ? { settled: items.length - flying.length, total: items.length }
    : null;

  let primary: HeaderReplaceModel['primary'];
  if (progress) {
    primary = {
      kind: 'progress',
      label: progress.total === 1 ? 'Replacing server…' : `Replacing ${progress.settled}/${progress.total}…`,
      title: `Replacing the session server on ${nameList(flying.map((i) => i.label))}.`,
      keys: []
    };
  } else if (offer.length > 0) {
    primary = {
      kind: 'offer',
      label: offer.length === 1 ? 'Replace server' : `Replace all (${offer.length})`,
      title: `${offer.length === 1 ? `${offer[0].label} is` : `${nameList(offer.map((h) => h.label))} are`} ` +
        `running an older session server than this app. ${consequence(offer.map((h) => h.label))}`,
      keys: offer.map((h) => h.key)
    };
  } else if (failed.length === 0) {
    primary = {
      kind: 'keep',
      label: 'Keep older server',
      title: `${nameList(waiting.map((w) => w.label))} ${waiting.length === 1 ? 'is' : 'are'} replaced once ` +
        `${waiting.length === 1 ? 'its' : 'their'} terminals are idle. Keep the older server instead, and leave everything running.`,
      keys: waiting.map((w) => w.key)
    };
  } else {
    primary = {
      kind: 'retry',
      label: failed.length === 1 ? 'Retry replace' : `Retry all (${failed.length})`,
      title: `Replacing failed on ${nameList(failed.map((f) => f.label))}. Try again: ${consequence(failed.map((f) => f.label))}`,
      keys: failed.map((f) => f.key)
    };
  }
  return { primary, offer, failed, waiting, progress };
}

// --- What a replace would stop (the daemon's preview) -------------------------------------------

/** `server.shutdownPreview` as the window holds it: the daemon's terminals and counts, never recomputed here. */
export interface ReplacePreview {
  /**
   * What the replace STOPS. For a live upgrade (`live`) that is only what cannot move — every other terminal keeps
   * running (`moving`); otherwise it is every terminal. The daemon decides which; nothing here re-derives it.
   */
  total: number;
  working: number;
  needsInput: number;
  idle: number;
  terminals: ShutdownTerminal[];
  /** Built from an older daemon's activity list, which predates the preview (and cannot wait for idle itself). */
  legacy: boolean;
  /** The daemon will be upgraded live: its terminals are handed to the new server, still running. */
  live: boolean;
  /** Why it cannot be upgraded live, when it was asked and cannot (a person reads it). */
  liveUnavailable?: string;
  /** Terminals that keep running through a live upgrade. */
  moving: number;
  /** PowerShell commands running now, which a live upgrade cuts off. */
  commands: number;
  /** Agent chats, which a live upgrade restarts (resuming the conversation). */
  chats: number;
  /** PowerShell sessions whose state a live upgrade restarts (the tab stays). */
  shells: number;
}

function count(v: unknown): number {
  return typeof v === 'number' && Number.isFinite(v) && v >= 0 ? Math.floor(v) : 0;
}

/** The backend's `connection:replacePreview` answer, or null when it is not one. */
export function parseReplacePreview(raw: unknown): ReplacePreview | null {
  if (!raw || typeof raw !== 'object') return null;
  const r = raw as Record<string, unknown>;
  if (typeof r.total !== 'number') return null;
  return {
    total: count(r.total),
    working: count(r.working),
    needsInput: count(r.needsInput),
    idle: count(r.idle),
    terminals: parseTerminals(r.terminals),
    legacy: r.legacy === true,
    live: r.liveUpgrade === true,
    ...(typeof r.liveUpgradeUnavailable === 'string' && r.liveUpgradeUnavailable
      ? { liveUnavailable: r.liveUpgradeUnavailable } : {}),
    moving: count(r.moving),
    commands: count(r.commands),
    chats: count(r.chats),
    shells: count(r.shells)
  };
}

/** One host in the choice: its preview, or why there is none. */
export interface ReplaceChoiceHost extends HostRef {
  preview: ReplacePreview | null;
  /** Set when the host could not be asked what runs on it. */
  error?: string;
}

/** What a choice dialog needs to say about one host. */
export interface ReplaceHostWords {
  /** "4 terminals — 2 working, 1 waiting for you" / "Nothing running" / "Could not ask what is running". */
  summary: string;
  /** One line per terminal, busy first (the daemon's order), at most `max`. */
  lines: string[];
  /** Terminals not listed. */
  more: number;
}

const plural = (n: number, one: string, many = `${one}s`) => `${n} ${n === 1 ? one : many}`;

/** What a live upgrade cuts off besides terminals, as the daemon counted it: "1 running PowerShell command stops". */
function liveCuts(p: ReplacePreview): string[] {
  const cuts: string[] = [];
  if (p.total > 0) cuts.push(`${plural(p.total, 'terminal')} that cannot move ${p.total === 1 ? 'stops' : 'stop'}`);
  if (p.commands > 0) cuts.push(`${plural(p.commands, 'running PowerShell command')} ${p.commands === 1 ? 'stops' : 'stop'}`);
  if (p.chats > 0) cuts.push(`${plural(p.chats, 'agent chat')} ${p.chats === 1 ? 'restarts' : 'restart'}`);
  if (p.shells > 0) cuts.push(`${plural(p.shells, 'PowerShell tab')} ${p.shells === 1 ? 'restarts its' : 'restart their'} session`);
  return cuts;
}

export function hostWords(h: ReplaceChoiceHost, max = 6): ReplaceHostWords {
  const p = h.preview;
  if (!p) return { summary: h.error ?? 'Could not ask what is running there', lines: [], more: 0 };
  if (p.live) {
    // The daemon hands its terminals over: say what keeps running, then only what is actually cut.
    const keeps = p.moving > 0 ? `${plural(p.moving, 'terminal')} ${p.moving === 1 ? 'keeps' : 'keep'} running` : 'Upgraded live';
    const cuts = liveCuts(p);
    const busy = busyPhrase(p.working, p.needsInput);
    const summary = cuts.length === 0 ? `${keeps}; nothing stops` : `${keeps}; ${cuts.join(', ')}${busy ? ` (${busy})` : ''}`;
    const lines = p.terminals.slice(0, max).map(terminalLine);
    return { summary, lines, more: Math.max(0, p.total - lines.length) };
  }
  if (p.total === 0) return { summary: 'Nothing running — replaced right away', lines: [], more: 0 };
  const busy = busyPhrase(p.working, p.needsInput);
  const summary = `${plural(p.total, 'terminal')}${busy ? ` — ${busy}` : ', all idle'}`;
  const lines = p.terminals.slice(0, max).map(terminalLine);
  return { summary, lines, more: Math.max(0, p.total - lines.length) };
}

/**
 * Whether the user must be asked before replacing. A host with no live terminal can be replaced at once (nothing to
 * warn); a host that could not be asked is never assumed empty.
 */
/** Nothing on the host would be cut off: no terminal stops, and (live) no running command. */
function nothingCut(p: ReplacePreview): boolean {
  return p.total === 0 && !(p.live && p.commands > 0);
}

export function needsChoice(hosts: readonly ReplaceChoiceHost[]): boolean {
  // A live upgrade that cuts nothing needs no choice either: everything that runs keeps running.
  return hosts.some((h) => !h.preview || !nothingCut(h.preview));
}

/** Every host will be upgraded live (each daemon said so): the choice is about the little a live upgrade cuts. */
export function allLive(hosts: readonly ReplaceChoiceHost[]): boolean {
  return hosts.length > 0 && hosts.every((h) => h.preview?.live === true);
}

/** How many terminals Replace now stops across the hosts (known ones; a host that could not be asked adds none). */
export function terminalsStopped(hosts: readonly ReplaceChoiceHost[]): number {
  return hosts.reduce((n, h) => n + (h.preview?.total ?? 0), 0);
}

/** The explicit button: "Replace now — stops 4 terminals" (or every terminal, when a host could not be asked). */
export function replaceNowLabel(hosts: readonly ReplaceChoiceHost[]): string {
  if (allLive(hosts)) return 'Upgrade now — terminals keep running';
  const n = terminalsStopped(hosts);
  if (hosts.some((h) => !h.preview)) return n > 0 ? `Replace now — stops ${plural(n, 'terminal')} or more` : 'Replace now — stops every terminal';
  return n > 0 ? `Replace now — stops ${plural(n, 'terminal')}` : 'Replace now';
}

/**
 * The same choice applied per host. "When idle" on a host with nothing running is a replace now — there is nothing
 * to wait for, and the daemon would proceed at once anyway.
 */
export function plannedReplaces(hosts: readonly ReplaceChoiceHost[], when: ReplaceWhen): { key: string; when: ReplaceWhen }[] {
  return hosts.map((h) => ({ key: h.key, when: when === 'idle' && h.preview && nothingCut(h.preview) ? 'now' : when }));
}

/** The choice dialog's words, from the daemons' answers: a live upgrade is never worded as a stop. */
export interface ReplaceChoiceWords {
  title: string;
  lead: string;
  /** The default (focused) choice's label. */
  waitLabel: string;
  /** What the default choice does. */
  note: string;
}

export function replaceChoiceWords(hosts: readonly ReplaceChoiceHost[]): ReplaceChoiceWords {
  const many = hosts.length > 1;
  const where = many ? `on ${hosts.length} hosts` : `on ${hosts[0]?.label ?? 'this host'}`;
  if (allLive(hosts)) {
    return {
      title: `Upgrade the session server${many ? 's' : ''} ${where}?`,
      lead: 'This app has a newer build. The session server is upgraded live: its terminals keep running on the new ' +
        'server, agents included. Only what cannot move is stopped — listed below. A command that is stopped is not run again by itself.',
      waitLabel: 'Upgrade when idle',
      note: 'Upgrade when idle waits — with no deadline — until nothing that would stop is working or waiting for ' +
        'you; terminals that keep running are not waited for. Upgrade now stops what is listed at once.'
    };
  }
  const unavailable = hosts.map((h) => h.preview?.liveUnavailable).find((w) => !!w);
  return {
    title: many ? `Replace the session servers ${where}?` : `Replace the session server ${where}?`,
    lead: 'This app has a newer build. Replacing a session server stops every terminal running on it, agents included.' +
      (unavailable ? ` It cannot be upgraded live: ${unavailable}.` : ''),
    waitLabel: 'Drain, then replace',
    note: 'Drain, then replace: new terminals wait for the update while running ones continue — with no deadline — ' +
      'until no terminal is working or waiting for you. Then the server is replaced and work continues on the new one: ' +
      'the terminals that waited start there. The Inbox and the host show each phase (Drain, Replace, Continue), and you ' +
      'can cancel it there.'
  };
}

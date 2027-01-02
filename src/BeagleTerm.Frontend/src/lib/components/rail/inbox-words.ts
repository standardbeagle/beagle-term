import type { InboxEntry } from '$lib/utils/inbox-items';
import { askText } from '$lib/utils/ask-text';
import { processActivity } from '$lib/stores/process-activity.svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { isStalled, LEAF_TONE, shortAge, stalledWord, type LeafStatus, type Quiet } from '$lib/utils/rail-nodes';
import { quietOf } from '$lib/stores/rail.svelte';
import type { OrbState } from './StateOrb.svelte';
import { consoleMachine } from '$lib/stores/console-identity';
import type { DesktopProcess } from '$lib/types/desktop';
import { processMessages } from '$lib/stores/process-messages.svelte';
import { unreadWords } from '$lib/utils/unread-messages';
import type { MetaPhrase } from './MetaLine.svelte';
import type { RailIconName } from './rail-icons.svelte';

// What an item of the Inbox says about itself: its words, its age, its state and its glyph. `now` is the rail's clock.

/**
 * A thread drawn stalled, by the rail row's rule (§2.4): working, and silent past the shared
 * threshold. Computed here rather than in `buildInbox` so output does not rebuild the lists; the
 * entry stays in Working, as the leaf stays working.
 *
 * The daemon's quiet for a working thread row (ActivityQuiet), or null: never decided here from a timestamp.
 */
function stalledOf(entry: InboxEntry, now: number): Quiet | null {
  if (entry.item.kind !== 'thread') return null;
  const quiet = quietOf(entry.item.node, now);
  return isStalled(entry.item.node.status, quiet) ? quiet : null;
}

/** "no output for 12m", with what the daemon checked before it said so ("no tool or subagent is running"). */
function stalledPhrase(quiet: Quiet, now: number): MetaPhrase {
  const text = stalledWord(quiet, now);
  return { key: 'p0', text, ...(quiet.why ? { title: `${text}, and ${quiet.why}` } : {}) };
}

export function orbOf(entry: InboxEntry, now: number): OrbState {
  return stalledOf(entry, now) ? 'stalled' : entry.orb;
}

/** The arc turns for every working row the user is not being told is stalled. */
export function flowOf(entry: InboxEntry, now: number): boolean {
  return orbOf(entry, now) === 'working';
}

/** The desktop's console, when the row is about one: it says the machine its next command runs on. */
export function consoleOf(entry: InboxEntry): DesktopProcess | undefined {
  const n = entry.item.kind === 'thread' || entry.item.kind === 'outcome' ? entry.item.node : null;
  return n?.kind === 'process' && n.console ? desktopStore.desktops.find((d) => d.id === n.desktopId)?.processes.find((p) => p.id === n.processId) : undefined;
}

/** What the row IS, beside what state it is in: the glyph the rail and tabs already use. */
export function kindIconOf(entry: InboxEntry): RailIconName {
  const it = entry.item;
  switch (it.kind) {
    case 'thread':
    case 'outcome': {
      const n = it.node;
      if (n.kind === 'agent') return 'agent';
      if (n.kind === 'task') return 'task';
      if (n.kind === 'terminal') return n.pty ? 'tty' : 'shell';
      if (n.kind === 'process') return n.tile ? 'tty' : 'shell';
      return 'folder';
    }
    case 'unplaced':
      return 'agent';
    case 'request':
      return it.request === 'credential' || it.request === 'secret' ? 'key' : 'server';
    case 'host':
    case 'notice':
      return 'server';
    case 'return':
      return 'retry';
    case 'surface':
      return 'check';
    case 'project-notice':
      return 'inbox';
    case 'listed':
      return it.wait.itemId !== null ? 'task' : it.wait.owner ? 'agent' : it.wait.kind === 'outage' ? 'server' : 'inbox';
  }
}

/**
 * A terminal card's context line: where it works and what it is (project · agent), then its host by its one label
 * (the other names in the tooltip), then its desktop when that says something more.
 */
export function contextOf(entry: InboxEntry): MetaPhrase[] {
  const card = entry.card;
  if (!card) return [];
  const out: MetaPhrase[] = [];
  // Not the card's own title a second time: a program named after its terminal is its own "agent"
  // ("shop-api · claude-auth-tokens" under "claude-auth-tokens").
  const suffix = ` · ${entry.title}`;
  const context = card.context === entry.title ? '' : card.context?.endsWith(suffix) ? card.context.slice(0, -suffix.length) : card.context;
  if (context) out.push({ key: 'ctx', text: context, title: card.context ?? context, elide: true });
  entry.where.forEach((text, i) => out.push({ key: `w${i}`, text, title: entry.whereTitle ?? text }));
  return out;
}

/**
 * A terminal card's activity line: the state word, the agent's own words for what it is doing, how long it has been
 * on its task, and the work it holds behind it. The row's other phrases follow unless the card already said them.
 */
function activityOf(entry: InboxEntry, now: number): MetaPhrase[] {
  const card = entry.card!;
  const out: MetaPhrase[] = [];
  const stalled = stalledOf(entry, now);
  const [state, ...rest] = entry.phrases;
  if (state) out.push(stalled ? stalledPhrase(stalled, now) : { key: 'p0', text: state, tone: toneOf(entry) });
  // The question has its own line below: a title that only repeats it is not said twice.
  const asked = card.said ? askOf(entry)?.toLowerCase().includes(card.said.toLowerCase()) : false;
  if (card.said && card.said !== state && !asked) out.push({ key: 'said', text: card.said, title: card.said, elide: true });
  if (card.onTask) out.push({ key: 'task', text: card.onTask });
  rest.forEach((text, i) => {
    if (text !== card.said) out.push({ key: `p${i + 1}`, text });
  });
  // The work it holds, unless a phrase already said it ("waiting on 1 subagent").
  if (card.work && !rest.some((t) => t.includes(card.work!))) out.push({ key: 'work', text: card.work });
  return out;
}

/**
 * What a terminal waiting on you is asking, in its own words: the daemon's evidence for the wait (an agent's hook,
 * `bctl activity report --evidence`). "terminal waits for input" said that something waited, not what.
 */
export function askOf(entry: InboxEntry): string | null {
  if (entry.item.kind === 'unplaced') return askText(entry.item.ask);
  if (entry.section !== 'needs' || entry.item.kind !== 'thread') return null;
  const id = (entry.item.node as { activityId?: string | null }).activityId;
  const a = id ? processActivity.get(id) : undefined;
  return a?.state === 'needs-input' ? askText(a.evidence) : null;
}

export function machineOf(entry: InboxEntry): MetaPhrase[] {
  const cli = consoleOf(entry);
  const label = cli && consoleMachine(cli)?.label;
  return label ? [{ key: 'machine', text: label }] : [];
}

export function metaOf(entry: InboxEntry, now: number): MetaPhrase[] {
  if (entry.card) return activityOf(entry, now);
  const out: MetaPhrase[] = [];
  const stalled = stalledOf(entry, now);
  entry.phrases.forEach((text, i) => {
    if (i === 0 && stalled) out.push(stalledPhrase(stalled, now));
    else out.push({ key: `p${i}`, text, tone: i === 0 ? toneOf(entry) : undefined });
  });
  entry.where.forEach((text, i) => out.push({ key: `w${i}`, text, title: text, elide: i === 0 }));
  return out;
}

/** A thread's state word takes its leaf's tone (`LEAF_TONE`), so the row and the rail agree. */
const ORB_TONE: Partial<Record<InboxEntry['orb'], LeafStatus>> = {
  needs: 'needs', fail: 'failed', off: 'disconnected', unv: 'unverified', done: 'done'
};

function toneOf(entry: InboxEntry): MetaPhrase['tone'] {
  if (entry.item.kind === 'thread') return LEAF_TONE[entry.item.node.status];
  const status = ORB_TONE[entry.orb];
  return status ? LEAF_TONE[status] : undefined;
}

export function ageOf(entry: InboxEntry, now: number): string | null {
  return entry.since !== undefined ? shortAge(entry.since, now) : null;
}

/** The terminal a row is about, when it is about one. */
export function terminalOf(entry: InboxEntry): string | null {
  const it = entry.item;
  if (it.kind === 'unplaced') return it.daemonProcessId;
  if (it.kind === 'listed') return it.wait.owner?.processId ?? null;
  return (it.kind === 'thread' || it.kind === 'outcome') && 'activityId' in it.node ? it.node.activityId : null;
}

/** Messages that terminal's agent has not read (the daemon's count). */
export const unreadOf = (entry: InboxEntry): number => processMessages.unread(terminalOf(entry));

export function secondsLeft(entry: InboxEntry, now: number): number | null {
  return entry.deadline !== undefined ? Math.max(0, Math.ceil((entry.deadline - now) / 1000)) : null;
}

/** The headline's tooltip: the name, and the command line it runs when the name is not that. */
export function titleOf(entry: InboxEntry): string {
  return entry.card?.detail ? `${entry.title}\n${entry.card.detail}` : entry.title;
}

export function nameOf(entry: InboxEntry, now: number): string {
  const age = ageOf(entry, now);
  const card = entry.card;
  const lead = card ? [entry.title, card.context, card.host, ...entry.where].filter(Boolean) as string[] : [entry.title];
  const meta = card ? activityOf(entry, now).map((p) => p.text) : [...entry.phrases, ...entry.where];
  const unread = unreadOf(entry);
  return [...lead, ...machineOf(entry).map((m) => m.text), ...meta, entry.status, unread ? unreadWords(unread) : null, age ? `${age} ago` : null]
    .filter(Boolean)
    .join(', ');
}

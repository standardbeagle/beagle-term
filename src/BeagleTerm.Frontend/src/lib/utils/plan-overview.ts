/**
 * The words and the grouping of the page "All projects" and of the sidebar's line per project, pure. What waits for whom,
 * what runs and when it is likely done are the daemon's; this puts them into sentences and lists.
 */
import { ASKS_UNKNOWN, askText } from './ask-text';
import { hostInText, hostLabelOf } from './host-name';
import { capitalized, joined, least, plural } from './plan-words';
import { compareNames, count, upTo } from './formats.svelte';
import {
  ageText, emptyRefillsAt, isLate, likelyText, OLD_AFTER_MS, rangeText, refillOf, spanText, whenText, type PlanAccount, type PlanAttentionItem, type PlanMachine, type PlanOverview, type PlanPiece,
  type PlanProject, type PlanSource, type PlanTone
} from './project-plan';
import { waitingTerminals } from './project-summary';
import type { OverviewCounts } from '$lib/types/project-plan';
import type { ProjectView } from '$lib/types/project-summary';

// ---- counts that are only the least there is --------------------------------------------------------------------------------

/** Whether the project may have more of these than were counted. */
export const isLeast = (p: PlanProject, name: Exclude<keyof OverviewCounts, 'atLeast'> | 'piecesTotal'): boolean => p.counts.atLeast.includes(name);
/** The same of its pieces, listed or not. */
export const morePieces = (p: PlanProject): boolean => isLeast(p, 'piecesTotal');

// ---- which project is where on the page ---------------------------------------------------------------------------------

/** `busy`: something is under way, in line or waited for. `resting`: it has open work and nobody is on it. `idle`: nothing is open. */
export interface ProjectGroups { busy: PlanProject[]; resting: PlanProject[]; idle: PlanProject[] }

export function projectGroups(projects: PlanProject[]): ProjectGroups {
  const rank = (p: PlanProject) => (p.counts.needsYou > 0 ? 0 : p.counts.running > 0 ? 1 : p.counts.queued > 0 || p.counts.forAgents > 0 ? 2 : 3);
  const busy = projects.filter((p) => rank(p) < 3);
  const rest = projects.filter((p) => rank(p) === 3);
  return {
    // A stable sort: within a rank the daemon's order stays.
    busy: [...busy].sort((a, b) => rank(a) - rank(b)),
    resting: rest.filter((p) => p.piecesTotal > 0),
    idle: rest.filter((p) => p.piecesTotal === 0)
  };
}

/** Rows of a project on the page before "3 more": never a button that hides a single row. */
export const PIECES_SHOWN = 4;
export function shownOf<T>(list: T[], all: boolean, most = PIECES_SHOWN): { shown: T[]; hidden: T[] } {
  if (all || list.length <= most) return { shown: list, hidden: [] };
  return { shown: list.slice(0, most - 1), hidden: list.slice(most - 1) };
}

/** "3 more in tidepool, 1 of them a draft". */
export function moreWords(hidden: PlanPiece[], name: string): string {
  const drafts = hidden.filter((p) => p.stage?.state === 'draft').length;
  const late = hidden.filter(isLate).length;
  return `${count(hidden.length)} more in ${name}${drafts > 0 ? `, ${count(drafts)} of them ${drafts === 1 ? 'a draft' : 'drafts'}` : ''}${late > 0 ? `, ${count(late)} late` : ''}`;
}

// ---- the sentence at the top ---------------------------------------------------------------------------------------------

/** A run of the sentence; `strong` ones carry it. */
export interface SayPart { text: string; strong?: boolean; tone?: PlanTone }

/** What the page comes to, in a line or two: what needs the user, what needs an agent, what runs, who is silent, what is done next. */
export function leadSentence(o: PlanOverview, silent: Array<{ hostLabel: string; older: boolean }>, now: number): SayPart[] {
  const sum = (n: (p: PlanProject) => number) => o.projects.reduce((s, p) => s + n(p), 0);
  const out: SayPart[] = [];
  if (now - o.at > OLD_AFTER_MS) out.push({ text: `As of ${whenText(o.at, now)}: `, strong: true });
  out.push(o.needsYouTotal > 0
    ? { text: `${plural(o.needsYouTotal, 'thing needs', 'things need')} you`, strong: true, tone: 'need' }
    : { text: 'Nothing needs you', strong: true });
  if (o.forAgentsTotal > 0) out.push({ text: ', ' }, { text: plural(o.forAgentsTotal, 'needs an agent', 'need an agent', o.forAgentsAtLeast), strong: true, tone: 'trouble' });
  const some = (name: 'running' | 'queued' | 'late') => o.projects.some((p) => isLeast(p, name));
  out.push({ text: `, ${least(sum((p) => p.counts.running), some('running'))} running and ${least(sum((p) => p.counts.queued), some('queued'))} in the backlog.` });
  const late = sum((p) => p.counts.late ?? 0);
  if (late > 0) out.push({ text: ' ' }, { text: `${capitalized(plural(late, 'piece is', 'pieces are', some('late')))} late.`, strong: true, tone: 'trouble' });
  const away = silent.filter((h) => !h.older).map((h) => h.hostLabel);
  if (away.length > 0) out.push({ text: ' ' }, { text: joined(away), strong: true }, { text: ` ${away.length === 1 ? 'does' : 'do'} not answer.` });
  if (o.projects.some((p) => p.parts.some((x) => x.old))) out.push({ text: ` What ${away.length === 1 ? 'it' : 'they'} said last is counted in.` });
  const next = o.projects
    .flatMap((p) => (p.next?.finish.state === 'estimated' && p.next.finish.halfBy !== null && p.next.finish.halfBy > now ? [{ p, n: p.next, at: p.next.finish.halfBy }] : []))
    .sort((a, b) => a.at - b.at)[0];
  if (next) out.push({ text: ` Next to finish: ${next.n.title} in ` }, { text: next.p.name, strong: true }, { text: `, ${likelyText(next.n.finish, now)}.` });
  else {
    // The merge queue says what is next where nothing measured says when.
    const p = o.projects.find((x) => x.next?.finish.state === 'no-basis');
    if (p) out.push({ text: ` Next to finish: ${p.next!.title} in ` }, { text: p.name, strong: true }, { text: ', with no basis for a time yet.' });
  }
  return out;
}

/** Said under the sentence while it matters to it: what is being read, and that old news of pull requests may be over. */
export function cautions(o: PlanOverview, sources: PlanSource[]): string[] {
  const out: string[] = [];
  if (o.reading > 0) out.push(`${plural(o.reading, 'project is', 'projects are')} still being read, so there may be more.`);
  if (o.terminalsNotPlaced > 0) {
    out.push(`The ${o.terminalsNotPlaced === 1 ? 'folder' : 'folders'} of ${plural(o.terminalsNotPlaced, 'terminal', 'terminals')} did not answer, so it is not known which project ${o.terminalsNotPlaced === 1 ? 'it is' : 'they are'} in.`);
  }
  const github = sources.find((s) => s.id === 'github' && (s.state === 'old' || s.state === 'error'));
  if (github) out.push(`${github.text.startsWith('read') ? `GitHub was last ${github.text}` : github.text}. Pull requests and checks may be further than this page says.`);
  return out;
}

/** Every project that can be opened, by name: the overview's, and those that only a host's summary tells of. */
export function projectsKnown(...lists: ReadonlyArray<ReadonlyArray<{ key: string; name: string }>>): Array<{ key: string; name: string }> {
  const byKey = new Map<string, { key: string; name: string }>();
  for (const { key, name } of lists.flat()) if (!byKey.has(key)) byKey.set(key, { key, name });
  return [...byKey.values()].sort((a, b) => compareNames(a.name, b.name));
}

// ---- one thing that waits ------------------------------------------------------------------------------------------------

/** What the button on it does. `null`: this window has nowhere to go with it. */
export type AttentionAct = 'answer' | 'held' | 'item' | 'read' | 'page' | 'terminal' | null;

const KIND_WORDS: Record<string, string> = {
  question: 'Question', decision: 'Decision', permission: 'Permission', waiting: 'Waits for you', outage: 'Something is down',
  notice: 'Notice', 'checks-failed': 'Checks failed', 'changes-requested': 'Changes requested', conflicts: 'Has conflicts',
  'not-merged': 'Checks passed, not merged', quiet: 'Gone quiet'
};
const ASKS = new Set(['question', 'decision', 'permission', 'waiting']);

/** "on this PC", "on cellar". */
export const onHost = (labels: string[]): string => `on ${joined(labels.map(hostInText))}`;

/** Of what a host said that is silent now: nobody knows whether it is still so. */
export const lastKnown = (hostLabel: string): string => `as last known, ${hostInText(hostLabel)} does not answer`;

/** None of the project's hosts answers now, so nothing of it is known to be so still. */
export const isAway = (p: PlanProject): boolean => p.parts.length > 0 && p.parts.every((x) => x.old);

/** What only the user can do at a place outside BeagleTerm (`PostErrand`): of all messages only these come with their place. There is nothing to answer in it. */
const isErrand = (i: PlanAttentionItem): boolean => i.noticeId !== null && i.url !== null;

/** What it is and from whom: "Permission from auth", "Question in a plan". */
export function attentionKind(i: PlanAttentionItem): string {
  const kind = KIND_WORDS[isErrand(i) ? 'waiting' : i.kind] ?? capitalized(i.kind.replace(/-/g, ' '));
  return i.owner ? `${kind} from ${i.owner.name}` : i.itemId !== null ? `${kind} in a plan` : kind;
}

/** What is said of a wait that a model read off a screen. */
export const GUESSED = 'a guess from what its screen shows';

/** `title`: its own words, after the project's name; `why`: what it is, from whom, for how long. */
export function attentionWords(i: PlanAttentionItem, now: number, manyHosts = false): { who: string; title: string; why: string } {
  const long = now - i.since >= 60_000 ? spanText(now - i.since) : null;
  const why = [
    attentionKind(i),
    ...(i.number !== null ? [`pull request #${i.number}`] : []),
    // Whether it still waits is not known of a silent host, so no time is counted on.
    i.old ? `since ${whenText(i.since, now)}` : long ? (ASKS.has(i.kind) ? `waiting ${long}` : `for ${long}`) : 'just now',
    ...(i.old ? [lastKnown(i.hostLabel)] : manyHosts && i.number === null ? [onHost([i.hostLabel])] : []),
    ...(i.guess ? [GUESSED] : []),
    ...(i.readAt !== null && now - i.readAt > OLD_AFTER_MS ? [`as read ${ageText(i.readAt, now)}`] : [])
  ].join(', ');
  return { who: i.project ?? i.owner?.name ?? 'No project', title: i.title, why };
}

/** The terminals that wait for the user, as the summary of a project tells them. */
export function waitingTerminalsAsItems(view: ProjectView, now: number): PlanAttentionItem[] {
  return waitingTerminals(view).map((t) => ({
    kind: 'waiting', title: t.prompt?.question ?? askText(t.why?.detail) ?? ASKS_UNKNOWN, since: t.stateSinceMs ?? now, key: null, project: view.name, projectKey: view.key,
    guess: false, noticeId: null, surfaceId: null, itemId: null, number: null, url: null, readAt: null, owner: { processId: t.processId, name: t.name, agent: t.agent },
    hostKey: t.hostKey, hostLabel: hostLabelOf(t.hostKey, t.hostLabel)
  }));
}

export function attentionAct(i: PlanAttentionItem): { act: AttentionAct; label: string } {
  // Only a daemon from before a plan's questions were a round.
  if (i.itemId !== null && i.noticeId === null) return { act: 'item', label: 'See the question' };
  if (isErrand(i)) return { act: 'answer', label: 'Show it' };
  if (i.surfaceId !== null || i.noticeId !== null) return ASKS.has(i.kind) ? { act: 'answer', label: 'Answer' } : { act: 'read', label: 'Read it' };
  if (i.url !== null) return { act: 'page', label: i.number !== null ? 'Open the pull request' : 'Open the page' };
  if (i.owner !== null) return { act: 'terminal', label: 'Open the terminal' };
  if (i.heldKey) return { act: 'held', label: 'Answer' };
  return { act: null, label: '' };
}

/**
 * One of a list, for `{#each}` and for what is said about a press. What a terminal itself waits for is that terminal's one
 * entry: its next question keeps the row, and with it what came of the last press. What only this window sees may have no time of its own.
 */
export function attentionId(i: PlanAttentionItem): string {
  const ofTerminal = i.owner !== null && i.surfaceId === null && i.noticeId === null && i.number === null;
  return [i.hostKey, i.kind, i.projectKey, i.surfaceId, i.noticeId, i.itemId, i.number, i.owner?.processId, i.heldKey, ofTerminal || i.heldKey ? null : i.since].join(' ');
}

/** What waits on this piece of work: its own pull requests, backlog items and terminals. */
export function waitsOn(piece: PlanPiece, project: PlanProject, o: PlanOverview): PlanAttentionItem[] {
  const here = (i: PlanAttentionItem) => i.projectKey === project.key
    && (i.number !== null ? piece.pullRequests.some((p) => p.number === i.number) : i.itemId !== null ? piece.backlog.some((b) => b.id === i.itemId) : i.owner !== null && piece.terminals.some((t) => t.processId === i.owner!.processId));
  return [...o.needsYou, ...o.forAgents].filter(here);
}

// ---- a piece's second line -------------------------------------------------------------------------------------------------

/** Who is on it and where: "auth and 1 more, #41, on cellar". */
export function pieceWho(p: PlanPiece, manyHosts = false): string {
  // Whether one on a silent host still runs is not known: only named where there is no other.
  const now = p.terminals.filter((t) => !t.old);
  const on = now.length > 0 ? now : p.terminals;
  const [first] = on;
  const who = first ? (on.length > 1 ? `${first.name} and ${count(on.length - 1)} more` : first.name)
    : p.stage?.state === 'queued' ? 'in the backlog' : p.pullRequests.length === 0 ? p.branch : null;
  // An agent's title is often the piece's own: said once.
  return [who === p.title ? null : who, first?.old && !p.old ? lastKnown(first.hostLabel) : null, ...p.pullRequests.map((r) => `#${r.number}`),
    p.old ? lastKnown(p.hostLabel) : manyHosts ? onHost(p.onHosts.filter((h) => !h.old).map((h) => h.hostLabel)) : null].filter(Boolean).join(', ');
}

// ---- the room there is -------------------------------------------------------------------------------------------------------

export interface RoomWords { name: string; /** 0 to 100, or null: not known. */ pct: number | null; text: string; old: boolean; warn: string | null }

const gb = (mb: number) => count(Math.max(0, Math.round(mb / 1024)));

export function machineRoom(m: PlanMachine, now: number): RoomWords {
  const as = m.asOf !== null && now - m.asOf > OLD_AFTER_MS ? ageText(m.asOf, now) : null;
  if (m.state !== 'ok' || m.freeCores === null || !m.cores) {
    const why = m.text ?? (m.state === 'away' ? 'Out of reach' : 'Not known');
    return { name: m.name, pct: null, text: as ? `${why}, last seen ${as}` : why, old: as !== null, warn: null };
  }
  const cores = Math.max(0, Math.min(m.cores, Math.round(m.freeCores)));
  const memory = m.freeMemMb !== null && m.memMb ? `, ${gb(m.freeMemMb)} of ${gb(m.memMb)} GB` : '';
  return { name: m.name, pct: (cores / m.cores) * 100, text: `${upTo(cores, 1)} of ${upTo(m.cores, 1)} cores${memory} free${as ? `, as of ${as}` : ''}`, old: as !== null, warn: null };
}

/** A computer once: its Linux and the Windows beside it are two machines to the scheduler and one thing to the user. */
export function computerRooms(machines: PlanMachine[], now: number): RoomWords[] {
  const sides = new Map<string, PlanMachine[]>();
  for (const m of machines) sides.set((m.host ?? m.name).toLowerCase(), [...(sides.get((m.host ?? m.name).toLowerCase()) ?? []), m]);
  return [...sides.values()].map((all) => {
    if (all.length === 1) return machineRoom(all[0], now);
    // The side that can take work speaks for the computer, the larger one first.
    const [first, ...others] = [...all].sort((a, b) => Number(b.state === 'ok') - Number(a.state === 'ok') || (b.cores ?? 0) - (a.cores ?? 0) || compareNames(a.name, b.name));
    const room = { ...machineRoom(first, now), name: first.host ?? first.name };
    if (others.every((m) => m.state !== 'ok' && first.state !== 'ok' && m.text === first.text)) return room;
    const said = others.map((m) => {
      const r = machineRoom(m, now);
      return `${SIDE[m.os ?? ''] ?? m.name}: ${r.text.charAt(0).toLowerCase()}${r.text.slice(1)}`;
    });
    return { ...room, text: [`${room.text}`, ...said].join('. ') };
  });
}
const SIDE: Record<string, string> = { linux: 'Linux', windows: 'Windows' };

/** The accounts of the agents most used first, each with its name; those whose limit nobody can read are only named. */
const PROVIDERS = ['claude', 'codex', 'agy'];
const placeOf = (provider: string) => (PROVIDERS.indexOf(provider) + PROVIDERS.length + 1) % (PROVIDERS.length + 1);
export function accountRooms(accounts: PlanAccount[], now: number): { rows: Array<RoomWords & { provider: string }>; unread: string[] } {
  const sorted = [...accounts].sort((a, b) => placeOf(a.provider) - placeOf(b.provider) || compareNames(a.provider, b.provider) || compareNames(a.name, b.name));
  const withHost = namesRepeat(accounts);
  return {
    rows: sorted.filter((a) => a.leftPct !== null).map((a) => ({ ...accountRoom(a, now, withHost), provider: a.provider })),
    unread: sorted.filter((a) => a.leftPct === null).map((a) => (a.name.toLowerCase().startsWith(a.provider) ? a.name : `${a.provider} ${a.name}`))
  };
}

/** Whether two accounts have one name, so each is to be told with its host: nothing shows that they are the same (`mergeAccounts`). */
export const namesRepeat = (accounts: PlanAccount[]) => accounts.some((a, i) => accounts.findIndex((b) => b.provider === a.provider && b.name === a.name) !== i);

/** The accounts that can stop a piece's agents. Which one an agent uses is not known; where its host has only one of its kind, it is that one. */
export function accountRisks(piece: PlanPiece, accounts: PlanAccount[], now: number): string[] {
  const told = new Set<string>();
  for (const t of piece.terminals) {
    const own = accounts.filter((a) => a.provider === t.agent && a.onHosts.some((h) => h.hostKey === t.hostKey));
    const words = own.length === 1 ? spentWords(own[0], now) ?? emptyWords(own[0], now) : null;
    if (words) told.add(`${own[0].name}: ${words.charAt(0).toLowerCase()}${words.slice(1)}`);
  }
  return [...told].sort(compareNames);
}

/** The daemon says when an account runs out before it refills; that is all that is warned of. `withHost`: `namesRepeat`. */
export function accountRoom(a: PlanAccount, now: number, withHost = false): RoomWords {
  const on = withHost ? `${a.hostLabel}: ` : '';
  const as = a.asOf !== null && now - a.asOf > OLD_AFTER_MS ? ageText(a.asOf, now) : null;
  if (a.leftPct === null) return { name: a.name, pct: null, text: on ? `${on}limit not known` : 'Limit not known', old: false, warn: null };
  const refillsAt = refillOf(a, now);
  // What was left before it filled up again says nothing of now.
  if (refillsAt !== null && refillsAt <= now && (a.asOf ?? 0) < refillsAt) {
    return { name: a.name, pct: null, text: `${on}${on ? 'refilled' : 'Refilled'} ${whenText(refillsAt, now)}, not read since`, old: true, warn: null };
  }
  const refills = refillsAt !== null && refillsAt > now ? `, refills ${whenText(refillsAt, now)}` : '';
  return {
    name: a.name, pct: Math.max(0, Math.min(100, a.leftPct)), text: `${on}${count(Math.round(a.leftPct))}% left${refills}${as ? `, as of ${as}` : ''}`, old: as !== null,
    warn: emptyWords(a, now)
  };
}

/** Of an account with nothing left: when it has room again. Null once that time is past: what was read then no longer holds. */
function spentWords(a: PlanAccount, now: number): string | null {
  if (a.leftPct === null || a.leftPct > 0) return null;
  const at = refillOf(a, now);
  if (at !== null && at <= now) return null;
  return `Nothing left${at !== null ? `, refills ${whenText(at, now)}` : ''}`;
}

export function emptyWords(a: PlanAccount, now: number): string | null {
  // One with nothing left is empty now, also when its week has room and is said to run out later.
  if (a.emptyFrom === null || (a.leftPct !== null && a.leftPct <= 0)) return null;
  const until = a.emptyUntil ?? a.emptyFrom;
  if (until <= now) return 'May be empty by now';
  const refills = emptyRefillsAt(a);
  const from = a.emptyFrom <= now ? `by ${whenText(until, now)}` : rangeText(a.emptyFrom, until, now);
  // Where another limit runs out than the one whose refill the line gives already, its own refill is said too.
  return `Empty ${from} at this pace${refills !== null && refills !== a.refillsAt ? `, until it refills ${whenText(refills, now)}` : ''}`;
}

// ---- the sidebar's line ----------------------------------------------------------------------------------------------------------

export interface RailStatus { text: string; tone: PlanTone; /** When the next piece here is likely done. */ next: string | null }

/** `silent`: the hosts that give no answer now. */
export function railStatus(p: PlanProject, o: PlanOverview, silent: ReadonlySet<string>, now: number): RailStatus {
  if (p.parts.every((x) => silent.has(x.hostKey))) return { text: 'Out of reach', tone: 'quiet', next: null };
  const { needsYou, running, queued, issues } = p.counts;
  const said: string[] = [];
  if (needsYou > 0) {
    const since = o.needsYou.filter((i) => i.projectKey === p.key).reduce<number | null>((a, i) => (a === null ? i.since : Math.min(a, i.since)), null);
    said.push(since === null ? 'needs you' : `needs you, ${spanText(now - since)}`);
  }
  if (p.counts.late) said.push(`${least(p.counts.late, isLeast(p, 'late'))} late`);
  if (running > 0) said.push(`${least(running, isLeast(p, 'running'))} running`);
  if (queued > 0) said.push(`${least(queued, isLeast(p, 'queued'))} in the backlog`);
  const waiting = p.pieces.filter((x) => x.stage?.state === 'waits-for-user').length;
  const open = Math.max(0, p.piecesTotal - running - queued - waiting);
  if (open > 0) said.push(`${least(open, morePieces(p))} open`);
  if (issues !== null && issues > 0) said.push(plural(issues, 'issue', 'issues', isLeast(p, 'issues')));
  const halfBy = p.next?.finish.state === 'estimated' ? p.next.finish.halfBy : null;
  return {
    text: capitalized(said.join(', ') || (p.github.state === null && o.reading > 0 ? 'being read' : 'nothing open')),
    tone: needsYou > 0 ? 'need' : 'quiet',
    next: halfBy !== null && halfBy > now ? likelyText(p.next!.finish, now) : null
  };
}

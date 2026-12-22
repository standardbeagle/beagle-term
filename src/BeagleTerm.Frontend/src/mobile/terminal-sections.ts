/**
 * The phone's Terminals tab by state: every terminal card (`terminals-model.ts`) in sections drawn from the shared
 * activity vocabulary (`activity-state.ts`), so the one that needs the user is at the top whatever project it is in.
 *
 * - Needs you: `needs-input`.
 * - Working: `working` and `stalled` (a stalled card keeps its own pill, so the badge says which).
 * - No status: an agent the daemon has no state for (`TerminalCard.noStatus`). The desktop Inbox has the same section.
 * - Idle: `ready`.
 * - Ended: `disconnected` (its host is gone or it ended), collapsed unless the user opened it.
 *
 * The desktop Inbox says "To review / Working / History". "Working" means the same here and keeps the word. "To review"
 * also holds finished turns and notices, which here are Idle, so the section that holds only what waits on the user is
 * "Needs you". "History" is past items; "Ended" is terminals that stopped, so the word differs where the meaning does.
 *
 * Inside a section the most recently active card comes first, with the process id as the stable tie-break. The order
 * does not follow every output chunk: {@link nextOrder} keeps the previous order until a card changes section, a card
 * comes or goes, or {@link RESORT_INTERVAL_MS} has passed, and keeps it entirely while a finger is on the list.
 */
import type { ActivityState } from '$lib/utils/activity-state';
import { NO_STATUS_WORD } from '$lib/utils/activity-why';
import type { TerminalCard } from './terminals-model';

export type SectionId = 'needs-you' | 'working' | 'no-status' | 'idle' | 'ended';

export const SECTION_ORDER: readonly SectionId[] = ['needs-you', 'working', 'no-status', 'idle', 'ended'];

export const SECTION_TITLE: Record<SectionId, string> = {
  'needs-you': 'Needs you',
  working: 'Working',
  'no-status': NO_STATUS_WORD,
  idle: 'Idle',
  ended: 'Ended'
};

/** The least time between two re-sorts that no section change asked for. */
export const RESORT_INTERVAL_MS = 5_000;

export function sectionOfCard(card: Pick<TerminalCard, 'state' | 'noStatus'>): SectionId {
  return card.noStatus ? 'no-status' : sectionOf(card.state);
}

export function sectionOf(state: ActivityState): SectionId {
  switch (state) {
    case 'needs-input':
      return 'needs-you';
    case 'working':
    case 'stalled':
      return 'working';
    case 'disconnected':
      return 'ended';
    default:
      return 'idle';
  }
}

/**
 * When it last did anything: its last output or its turn's end, as the daemon says; only when it says neither, when
 * this page saw its state begin (a listing's terminals all "began" when the page loaded, so that is a last resort).
 */
export function lastActivityOf(card: TerminalCard): number {
  const a = card.activity;
  const said = Math.max(a.lastOutputAt ?? 0, a.outcome?.at ?? 0);
  return said || card.since;
}

/** Most recently active first; the process id breaks a tie the same way every time. */
export function byRecent(x: TerminalCard, y: TerminalCard): number {
  return lastActivityOf(y) - lastActivityOf(x) || (x.processId < y.processId ? -1 : x.processId > y.processId ? 1 : 0);
}

/** The order last drawn: each card's section and its place, and when it was sorted. */
export interface SectionOrder {
  at: number;
  sectionOf: ReadonlyMap<string, SectionId>;
  /** Process ids in drawn order, sections in {@link SECTION_ORDER}. */
  order: readonly string[];
}

export interface OrderOptions {
  /** A finger is on the list: nothing moves until it lifts (new cards go to the end of their section). */
  hold?: boolean;
  intervalMs?: number;
}

function sorted(cards: readonly TerminalCard[], now: number): SectionOrder {
  const sections = new Map<string, SectionId>();
  for (const c of cards) sections.set(c.processId, sectionOfCard(c));
  const rank = (c: TerminalCard) => SECTION_ORDER.indexOf(sections.get(c.processId)!);
  const order = [...cards].sort((x, y) => rank(x) - rank(y) || byRecent(x, y)).map((c) => c.processId);
  return { at: now, sectionOf: sections, order };
}

/**
 * The order to draw now. A full re-sort when there is no previous order, when a card changed section or came or went,
 * or when the interval has passed; otherwise the previous order. While held, the previous order and sections stand and
 * a new card is put at the end of its section.
 */
export function nextOrder(prev: SectionOrder | null, cards: readonly TerminalCard[], now: number, options: OrderOptions = {}): SectionOrder {
  if (!prev) return sorted(cards, now);
  const ids = new Set(cards.map((c) => c.processId));
  if (options.hold) {
    const sections = new Map<string, SectionId>();
    const kept = prev.order.filter((id) => ids.has(id));
    for (const id of kept) sections.set(id, prev.sectionOf.get(id)!);
    const order = [...kept];
    for (const c of [...cards].filter((c) => !prev.sectionOf.has(c.processId)).sort(byRecent)) {
      const s = sectionOfCard(c);
      sections.set(c.processId, s);
      const rank = SECTION_ORDER.indexOf(s);
      let at = order.length;
      while (at > 0 && SECTION_ORDER.indexOf(sections.get(order[at - 1])!) > rank) at--;
      order.splice(at, 0, c.processId);
    }
    return { at: prev.at, sectionOf: sections, order };
  }
  const changed =
    cards.length !== prev.order.length ||
    cards.some((c) => prev.sectionOf.get(c.processId) !== sectionOfCard(c));
  if (changed || now - prev.at >= (options.intervalMs ?? RESORT_INTERVAL_MS)) return sorted(cards, now);
  return prev;
}

export interface TerminalSection {
  id: SectionId;
  title: string;
  cards: TerminalCard[];
}

/** The non-empty sections, in order, holding the cards in the given order. */
export function sectionsOf(order: SectionOrder, cards: readonly TerminalCard[]): TerminalSection[] {
  const byId = new Map(cards.map((c) => [c.processId, c]));
  const out = new Map<SectionId, TerminalSection>();
  for (const id of order.order) {
    const card = byId.get(id);
    const s = order.sectionOf.get(id);
    if (!card || !s) continue;
    let section = out.get(s);
    if (!section) out.set(s, (section = { id: s, title: SECTION_TITLE[s], cards: [] }));
    section.cards.push(card);
  }
  return SECTION_ORDER.flatMap((s) => (out.has(s) ? [out.get(s)!] : []));
}

// ---- This device's choices: which sections are collapsed, and which view (by state or by project). ----

export const COLLAPSED_STORAGE_KEY = 'beagle.mobile.terminalSections.collapsed';
export const VIEW_STORAGE_KEY = 'beagle.mobile.terminalsView';

export type TerminalsViewMode = 'state' | 'project';

type KV = Pick<Storage, 'getItem' | 'setItem'>;

function storage(): KV | null {
  try {
    return typeof localStorage === 'undefined' ? null : localStorage;
  } catch {
    return null;
  }
}

/** Collapsed unless this device opened it: Ended starts collapsed, the others open. */
export const DEFAULT_COLLAPSED: Readonly<Record<SectionId, boolean>> = { 'needs-you': false, working: false, 'no-status': false, idle: false, ended: true };

export function loadCollapsed(store: KV | null = storage()): Record<SectionId, boolean> {
  const out = { ...DEFAULT_COLLAPSED };
  try {
    const raw = store?.getItem(COLLAPSED_STORAGE_KEY);
    const parsed = raw ? (JSON.parse(raw) as unknown) : null;
    if (parsed && typeof parsed === 'object') {
      for (const s of SECTION_ORDER) {
        const v = (parsed as Record<string, unknown>)[s];
        if (typeof v === 'boolean') out[s] = v;
      }
    }
  } catch {
    // An unreadable choice: the defaults.
  }
  return out;
}

export function saveCollapsed(collapsed: Record<SectionId, boolean>, store: KV | null = storage()): void {
  try {
    store?.setItem(COLLAPSED_STORAGE_KEY, JSON.stringify(collapsed));
  } catch {
    // A locked store: the choice applies now and is not remembered.
  }
}

export function loadViewMode(store: KV | null = storage()): TerminalsViewMode {
  try {
    return store?.getItem(VIEW_STORAGE_KEY) === 'project' ? 'project' : 'state';
  } catch {
    return 'state';
  }
}

export function saveViewMode(mode: TerminalsViewMode, store: KV | null = storage()): void {
  try {
    store?.setItem(VIEW_STORAGE_KEY, mode);
  } catch {
    // As above.
  }
}

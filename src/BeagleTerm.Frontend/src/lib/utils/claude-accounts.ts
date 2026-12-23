/**
 * What the Claude account card and its settings page say (docs/features/claude-accounts.md). The window's backend decides
 * everything (`ClaudeAccountSwitcher`); these are its shapes and the words for them.
 */
export interface ClaudeAccountSetting {
  email: string;
  browser: string | null;
  profile: string | null;
  threshold: number;
  early: number | null;
}
export interface ClaudeAccountSettings {
  accounts: ClaudeAccountSetting[];
  openAt: number | null;
  /** The host whose figures open a page by themselves; the backend's to set. */
  openOnWordOf?: string | null;
}
export interface ClaudeSwitchTarget {
  hostKey: string;
  host: string;
  dir: string;
  folder: string;
  replaces: string;
  sessions: number;
  required: boolean;
  stopped: { processId: string | null; name: string | null }[];
  newSessionsReady: boolean;
  status: string;
  detail: string | null;
}
export interface ClaudeAccountCard {
  email: string;
  level: 'early' | 'low' | 'out';
  usedPct: number;
  window: string | null;
  resetsAt: number | null;
  next: { email: string; usedPct: number | null; roomPct: number | null; resetsAt: number | null; suggested: boolean } | null;
  targets: ClaudeSwitchTarget[];
}
export interface ClaudeAccountRow {
  email: string;
  usedPct: number | null;
  window: string | null;
  resetsAt: number | null;
  places: { hostKey: string; host: string; folder: string; sessions: number }[];
}
export interface ClaudeAccountsState {
  settings: ClaudeAccountSettings;
  usageAvailable: boolean;
  usageHost?: string | null;
  accounts: ClaudeAccountRow[];
  browsers: { id: string; label: string; profiles: { dir: string; name: string }[] }[];
  errors: Record<string, string>;
  canOpenByItself: boolean;
  card: ClaudeAccountCard | null;
}

export const DEFAULT_THRESHOLD = 99;

/**
 * The backend's state as this page reads it. It leaves out what is empty, so a missing value is null here and never "set": an
 * account with no earlier offer had one "at undefined%", and "open by itself" looked on when it was off.
 */
export function readState(raw: unknown, hostName: (key: string, label: string) => string): ClaudeAccountsState | null {
  const r = raw as Partial<ClaudeAccountsState> | null | undefined;
  if (!r || !r.settings || !Array.isArray(r.accounts)) return null;
  const card = r.card;
  return {
    settings: {
      accounts: (r.settings.accounts ?? []).map((a) => ({
        email: a.email, browser: a.browser ?? null, profile: a.profile ?? null, threshold: a.threshold ?? DEFAULT_THRESHOLD, early: a.early ?? null
      })),
      openAt: r.settings.openAt ?? null,
      openOnWordOf: r.settings.openOnWordOf ?? null
    },
    usageAvailable: r.usageAvailable === true,
    usageHost: r.usageHost ?? null,
    accounts: r.accounts.map((a) => ({
      email: a.email, usedPct: a.usedPct ?? null, window: a.window ?? null, resetsAt: a.resetsAt ?? null,
      places: (a.places ?? []).map((p) => ({ ...p, host: hostName(p.hostKey, p.host) }))
    })),
    browsers: r.browsers ?? [],
    errors: r.errors ?? {},
    canOpenByItself: r.canOpenByItself === true,
    card: card
      ? {
          ...card,
          window: card.window ?? null,
          resetsAt: card.resetsAt ?? null,
          next: card.next
            ? { ...card.next, usedPct: card.next.usedPct ?? null, roomPct: card.next.roomPct ?? null, resetsAt: card.next.resetsAt ?? null }
            : null,
          targets: (card.targets ?? []).map((t) => ({
            ...t, host: hostName(t.hostKey, t.host), detail: t.detail ?? null,
            stopped: (t.stopped ?? []).map((s) => ({ processId: s.processId ?? null, name: s.name ?? null }))
          }))
        }
      : null
  };
}

export const settingOf = (s: ClaudeAccountSettings, email: string): ClaudeAccountSetting =>
  s.accounts.find((a) => a.email.toLowerCase() === email.toLowerCase())
  ?? { email, browser: null, profile: null, threshold: DEFAULT_THRESHOLD, early: null };

/** The settings with one account's changed; one left at the defaults is not kept. */
export function withSetting(s: ClaudeAccountSettings, next: ClaudeAccountSetting): ClaudeAccountSettings {
  const others = s.accounts.filter((a) => a.email.toLowerCase() !== next.email.toLowerCase());
  const plain = !next.browser && next.threshold === DEFAULT_THRESHOLD && next.early === null;
  return { ...s, accounts: plain ? others : [...others, next] };
}

const plural = (n: number, one: string) => `${n} ${one}${n === 1 ? '' : 's'}`;

/** "week" → "weekly limit", "5h" → "5-hour limit", "week opus" → "weekly opus limit". */
export function limitName(window: string | null): string {
  if (!window) return 'limit';
  return `${window.replace(/^week\b/, 'weekly').replace(/^(\d+)h\b/, '$1-hour')} limit`;
}

export function when(at: number | null, now: number): string {
  if (at === null) return '';
  const d = new Date(at);
  const time = d.toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' });
  return at - now < 20 * 3_600_000 && at > now ? time : `${d.toLocaleDateString([], { weekday: 'short' })} ${time}`;
}

/** The profile an account's page opens in, as its browser names it; null when none is chosen. */
export function profileOf(s: ClaudeAccountsState, email: string): { browser: string; name: string } | null {
  const set = settingOf(s.settings, email);
  const browser = s.browsers.find((b) => b.id === set.browser);
  if (!browser || !set.profile) return null;
  return { browser: browser.label, name: browser.profiles.find((p) => p.dir === set.profile)?.name ?? set.profile };
}

const BUSY = ['starting', 'next', 'ready', 'waiting'];
export const isBusy = (t: ClaudeSwitchTarget): boolean => BUSY.includes(t.status);

/** The places the card is about: where Claude runs on the account, and any other the user chose to switch. */
export const inPlay = (c: ClaudeAccountCard): ClaudeSwitchTarget[] => c.targets.filter((t) => t.required || t.status !== 'offered');
const place = (t: ClaudeSwitchTarget): string => `${t.folder} on ${t.host}`;

/** What the card is for right now. One thing at a time: the offer is not repeated under an instruction or a result. */
export type Phase = 'offer' | 'starting' | 'ready' | 'waiting' | 'wrong' | 'failed' | 'done';
export function phaseOf(c: ClaudeAccountCard): Phase {
  const p = inPlay(c);
  const has = (s: string) => p.some((t) => t.status === s);
  if (has('ready')) return 'ready';
  if (has('waiting')) return 'waiting';
  if (p.some(isBusy)) return 'starting';
  if (has('wrong-account')) return 'wrong';
  if (p.length > 0 && p.every((t) => t.status === 'verified')) return 'done';
  return p.some((t) => t.status !== 'offered') ? 'failed' : 'offer';
}

const stoppedIn = (ts: ClaudeSwitchTarget[]) => ts.flatMap((t) => t.stopped.map((s) => s.name ?? 'an agent'));
const quoted = (names: string[]): string => names.map((n) => `“${n}”`).join(', ');

/** How the agents on the account are doing: one count, and which of them have stopped. */
export function agentsWords(ts: ClaudeSwitchTarget[]): string {
  const all = ts.reduce((n, t) => n + t.sessions, 0);
  const stopped = stoppedIn(ts);
  if (stopped.length === 0) return `${plural(all, 'agent')} ${all === 1 ? 'is' : 'are'} using it, still working.`;
  if (stopped.length >= all) return `${quoted(stopped)} ${stopped.length === 1 ? 'has' : 'have'} stopped.`;
  return `${quoted(stopped)} ${stopped.length === 1 ? 'has' : 'have'} stopped. ${all - stopped.length === 1 ? '1 other agent is' : `${all - stopped.length} other agents are`} still working.`;
}

export interface CardWords {
  title: string;
  lines: string[];
}

export function cardWords(c: ClaudeAccountCard, s: ClaudeAccountsState, now: number): CardWords {
  const p = inPlay(c);
  const to = c.next?.email ?? '';
  const profile = profileOf(s, to);
  const named = profile ? `${profile.browser} profile “${profile.name}”` : 'its browser profile';
  switch (phaseOf(c)) {
    case 'starting':
      return { title: 'Getting Claude’s sign-in page', lines: [`It opens in ${named}.`] };
    case 'ready':
      return { title: 'Claude’s sign-in page is ready', lines: [`It opens in ${named}, for ${to}. BeagleTerm waited because you were busy.`] };
    case 'waiting': {
      const at = p.findIndex((t) => t.status === 'waiting');
      return {
        title: `Press Authorize in ${profile?.browser ?? 'your browser'}${p.length > 1 ? `, page ${at + 1} of ${p.length}` : ''}`,
        lines: [
          `First check that the page in profile “${profile?.name}” shows ${to}.`,
          `${place(p[at])} stays on ${p[at].replaces} until you do.`
        ]
      };
    }
    case 'wrong': {
      const t = p.find((x) => x.status === 'wrong-account')!;
      const use = s.accounts.find((a) => a.email.toLowerCase() === t.detail?.toLowerCase())?.usedPct;
      return {
        title: `Now on ${t.detail}, not ${to}`,
        lines: [
          `${named[0].toUpperCase()}${named.slice(1)} is signed in to claude.ai as ${t.detail}.`,
          `${place(t)} uses that account now${typeof use === 'number' ? `, ${Math.floor(use)}% used` : ''}. Agents that are working carry on with it.`
        ]
      };
    }
    case 'failed':
      return { title: 'Not switched yet', lines: p.length > 1 ? [] : [rowWords(p[0], to).text] };
    case 'done': {
      const stopped = stoppedIn(p);
      return {
        title: `Switched to ${to}`,
        lines: [
          'Agents use it from their next request.',
          ...(stopped.length > 0 ? [`${quoted(stopped)} stopped on the old limit. Resuming types “continue” in ${stopped.length === 1 ? 'its terminal' : 'their terminals'}.`] : [])
        ]
      };
    }
    default: {
      const reached = c.level === 'out' || stoppedIn(p).length > 0;
      const reset = c.resetsAt ? `, resets ${when(c.resetsAt, now)}` : '';
      return {
        title: reached ? `${c.email} has reached a limit` : `${c.email} is almost used up`,
        lines: [`${c.level === 'out' ? '100' : Math.floor(c.usedPct)}% of its ${limitName(c.window)} used${reset}.`, agentsWords(p)]
      };
    }
  }
}

/** How much of the next account is used, as the card says of the current one, and why it is suggested. */
export function nextWords(c: ClaudeAccountCard, now: number): { used: string; why: string } {
  const n = c.next;
  if (!n || n.usedPct === null) return { used: 'BeagleTerm does not know how much of it is used.', why: '' };
  const used = `${Math.floor(n.usedPct)}% used`;
  return { used: n.resetsAt ? `${used}, resets ${when(n.resetsAt, now)}` : used, why: n.suggested ? 'Suggested: of your other accounts, it resets first and has room.' : '' };
}

/** What pressing the offer's button leads to, said before it: the page, the user's part, what is replaced and what goes on. */
export function offerTerms(c: ClaudeAccountCard, s: ClaudeAccountsState): string[] {
  const p = inPlay(c).filter((t) => t.required && !isBusy(t) && t.status !== 'verified');
  const profile = profileOf(s, c.next?.email ?? '');
  const where = p.length === 1 ? place(p[0]) : `${p.length} places`;
  const stopped = stoppedIn(p).length;
  return [
    p.length === 1
      ? `Claude’s sign-in page opens in ${profile?.browser} profile “${profile?.name}”. You press Authorize there.`
      : `${p.length} sign-in pages of Claude’s open in ${profile?.browser} profile “${profile?.name}”, one after the other. You press Authorize in each.`,
    `${c.next?.email} then replaces ${c.email} in ${where}. Agents keep running${stopped === 0 ? '' : ', and you can resume what stopped'}.`
  ];
}

/** The one stopped agent by name, or how many. */
export function resumeLabel(ts: ClaudeSwitchTarget[]): string {
  const stopped = stoppedIn(ts.filter((t) => t.status === 'verified'));
  return stopped.length === 1 ? `Resume ${quoted(stopped)}` : `Resume ${stopped.length} agents`;
}

export type RowTone = 'idle' | 'busy' | 'you' | 'good' | 'bad';

/** One place's line, where there are several. */
export function rowWords(t: ClaudeSwitchTarget, next: string | null): { tone: RowTone; text: string } {
  switch (t.status) {
    case 'starting': return { tone: 'busy', text: 'Getting its page' };
    case 'next': return { tone: 'busy', text: 'Its page opens after this one' };
    case 'ready': return { tone: 'you', text: 'Its page is ready' };
    case 'waiting': return { tone: 'you', text: 'Its page is open' };
    case 'verified': return { tone: 'good', text: `On ${t.detail ?? next}` };
    case 'wrong-account': return { tone: 'bad', text: `On ${t.detail}, not ${next}` };
    case 'timed-out': return { tone: 'bad', text: `Nobody pressed Authorize in ten minutes. Still on ${t.replaces}.` };
    case 'abandoned': return { tone: 'idle', text: t.detail?.startsWith('Not opened') ? `Its page was not opened. Still on ${t.replaces}.` : `Skipped. Still on ${t.replaces}.` };
    case 'failed': return { tone: 'bad', text: `${(t.detail ?? 'The sign-in did not finish').replace(/\.$/, '')}. Still on ${t.replaces}.` };
    default: {
      const n = t.sessions > 0 ? `${plural(t.sessions, 'agent')}${t.stopped.length ? `, ${t.stopped.length} stopped` : ''}` : 'Nothing running';
      return { tone: 'idle', text: t.newSessionsReady && !t.required ? `${n}. New agents here can use ${next} already.` : n };
    }
  }
}

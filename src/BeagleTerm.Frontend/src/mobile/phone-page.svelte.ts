/**
 * A dev server's page (`http://localhost:5173/`) on this phone (docs/design/web-client/W3-contract.md §2.6). The web host opens the
 * port on the computer the link is from and answers with a link that works once, on an address of its own; that opens in a new tab.
 * Several pages can be open, as many as the host has addresses, and it closes one by itself when it is not used, so what is shown
 * here is asked for again whenever the app is looked at. A page that would take another server's address is not opened until the user
 * was told which one that is: a tab of it would be the same site as this page.
 *
 * A phone changes its network all the time, and the tab's first request can be lost with it. That tab cannot help itself: its link
 * works once, and nothing of ours is in it. So a page that has not loaded after a moment is offered again here, with a new link.
 */
import { ensureDeviceSession, type SessionState } from '$lib/web/device-auth';
import type { ComputerLink } from './computer-link';

const API = '/api/pages';
const ANSWER_MS = 15_000;
const LOOK_AGAIN_MS = 60_000;
/** The link works for 60 s; it is offered a little shorter. */
export const LINK_FOR_MS = 50_000;
/** A page that has not loaded this long after it was opened is offered again. Its server may be slow: only reaching the host counts. */
export const LOAD_MS = 5_000;

export interface PhonePageInfo {
  id: string;
  computer: string;
  port: number;
  /** Whether the browser has the page. */
  loaded?: boolean;
}

/** The page whose address the asked one would take; `id` says so in the next `open`. */
export type PageInTheWay = Omit<PhonePageInfo, 'loaded'>;

export interface PhonePageEnv {
  fetch(path: string, init: RequestInit): Promise<Response>;
  signIn(): Promise<SessionState>;
  /** A new tab that cannot reach this one. Whether the browser allowed it cannot be known. */
  openTab(link: string): void;
}

const browserEnv: PhonePageEnv = {
  fetch: (path, init) => fetch(path, init),
  signIn: ensureDeviceSession,
  openTab: (link) => void window.open(link, '_blank', 'noopener,noreferrer')
};

const WHY: Record<string, string> = {
  scope: 'This phone needs “Full terminal” for that. Turn it on in BeagleTerm › Settings › Remote access on the computer.',
  'not-found': 'The computer does not open pages for phones.',
  port: 'This port cannot be opened from a phone.',
  unreachable: 'The computer this page is on cannot be reached from here.',
  closed: 'It was closed while it opened. Try again.',
  full: 'Too many pages are open on phones. Close one first.',
  'bad-request': 'This address cannot be opened from a phone.'
};

export function createPhonePage(env: PhonePageEnv = browserEnv) {
  let available = $state(false);
  let open = $state<PhonePageInfo[]>([]);
  /** The link of the page just opened, for a browser that did not allow the tab. */
  let link = $state<{ id: string; url: string } | null>(null);
  /** Why a page did not close. */
  let problem = $state<{ id: string; text: string } | null>(null);
  /** The pages that did not load. */
  let lost = $state<string[]>([]);
  /** What each page was opened from, to open it again. Of this visit of the app only. */
  const sent = new Map<string, { from: ComputerLink; over?: string; at: number }>();
  let watching = false;
  let linkTimer: ReturnType<typeof setTimeout> | undefined;
  /** Counts what changes the page here: an answer to a question asked before the last change is old. */
  let changes = 0;

  const ask = async (verb: '' | '/open' | '/close', body?: unknown): Promise<Response> => {
    const send = () => env.fetch(API + verb, {
      credentials: 'same-origin',
      cache: 'no-store',
      signal: AbortSignal.timeout(ANSWER_MS),
      ...(body === undefined ? {} : { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) })
    });
    const answer = await send();
    return answer.status === 401 && (await env.signIn()) === 'ok' ? send() : answer;
  };

  function show(next: PhonePageInfo[]): void {
    changes++;
    open = next;
    if (link && !next.some((p) => p.id === link?.id)) link = null;
    if (problem && !next.some((p) => p.id === problem?.id)) problem = null;
    lost = lost.filter((id) => next.some((p) => p.id === id));
    for (const id of sent.keys()) if (!next.some((p) => p.id === id)) sent.delete(id);
  }

  async function refresh(): Promise<void> {
    if (!watching) return;
    const asked = changes;
    const at = Date.now();
    try {
      const answer = await ask('');
      if (!answer.ok) return;
      const now = (await answer.json()) as { available: boolean; pages: PhonePageInfo[] };
      if (!watching || asked !== changes) return;
      available = now.available;
      show(now.pages);
      lost = now.pages.filter((p) => p.loaded === false && at - (sent.get(p.id)?.at ?? at) >= LOAD_MS).map((p) => p.id);
    } catch {
      // Out of reach: what was known stays, and it is asked again.
    }
  }

  /** Opens the page of a link in a new tab. Null when the browser has it, else the page in its way, or why not. */
  async function openLink(from: ComputerLink, over?: string): Promise<string | PageInTheWay | null> {
    const url = new URL(from.url);
    const port = Number(url.port) || 80;
    changes++;
    try {
      const answer = await ask('/open', { sessionManagerId: from.sessionManagerId, port, path: url.pathname + url.search, over });
      const said = (await answer.json().catch(() => null)) as { id?: string; link?: string; computer?: string; error?: string; over?: PageInTheWay } | null;
      if (said?.error === 'closes' && said.over) return said.over;
      if (!answer.ok || !said?.id || !said.link) {
        // A page that was open before may have closed for it.
        void refresh();
        return WHY[said?.error ?? ''] ?? 'The computer did not open the page. Try again.';
      }
      // The browser keeps the part after # through the redirect to the page.
      const once = said.link + url.hash;
      const id = said.id;
      // The one before it, of the same server or in its way, is closed; the host's own list follows.
      show([...open.filter((p) => p.id !== over && !(p.port === port && p.computer === said.computer)), { id, computer: said.computer ?? 'the computer', port }]);
      sent.set(id, { from, over, at: Date.now() });
      link = { id, url: once };
      clearTimeout(linkTimer);
      linkTimer = setTimeout(() => (link = null), LINK_FOR_MS);
      env.openTab(once);
      void refresh();
      setTimeout(() => void refresh(), LOAD_MS);
      return null;
    } catch {
      // It may be open all the same: the host knows.
      void refresh();
      return 'The computer did not answer. Try again.';
    }
  }

  return {
    get available() { return available; },
    get open() { return open; },
    get link() { return link; },
    get problem() { return problem; },
    get lost() { return lost; },
    refresh,

    /** From now on what is shown is kept up to date; the result ends that. */
    watch(): () => void {
      watching = true;
      const look = () => { if (document.visibilityState === 'visible') void refresh(); };
      const timer = setInterval(() => { if (open.length) look(); }, LOOK_AGAIN_MS);
      document.addEventListener('visibilitychange', look);
      void refresh();
      return () => {
        watching = false;
        available = false;
        clearInterval(timer);
        document.removeEventListener('visibilitychange', look);
        show([]);
      };
    },

    openLink,

    /** Opens a page that did not load once more, with a new link at the same address. The one before it closes. */
    async openAgain(id: string): Promise<void> {
      const before = sent.get(id);
      if (!before) return;
      const why = await openLink(before.from, before.over);
      if (why && open.some((p) => p.id === id)) problem = { id, text: typeof why === 'string' ? why : 'Not opened: open it from its link in the terminal.' };
    },

    async close(id: string): Promise<void> {
      try {
        const answer = await ask('/close', { id });
        // 401: signed out, which ended the pages too.
        if (!answer.ok && answer.status !== 401) throw new Error(String(answer.status));
        show(open.filter((p) => p.id !== id));
      } catch {
        if (open.some((p) => p.id === id)) problem = { id, text: 'Not closed: the computer did not answer.' };
      }
    }
  };
}

export type PhonePage = ReturnType<typeof createPhonePage>;

/** The pages this phone has open. */
export const phonePage = createPhonePage();

/** What the link sheet gets for links from `from`: opening one on this phone, where the host does that. */
export function phoneOffer(pages: Pick<PhonePage, 'available' | 'openLink'>, from: Omit<ComputerLink, 'url'>): { onphone?: (url: string, over?: string) => Promise<string | PageInTheWay | null> } {
  // Without its terminal it is not known which computer the page is on.
  if (!pages.available || !from.processId) return {};
  return { onphone: (url, over) => pages.openLink({ ...from, url }, over) };
}

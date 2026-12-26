/**
 * A dev server's page (`http://localhost:5173/`) on this phone (docs/design/web-client/W3-contract.md §2.6). The web host opens the
 * port on the computer the link is from and answers with a link that works once, on an address of its own; that opens in a new tab.
 * One page is open at a time, and the host closes it by itself when it is not used, so what is shown here is asked for again whenever
 * the app is looked at.
 */
import { ensureDeviceSession, type SessionState } from '$lib/web/device-auth';
import type { ComputerLink } from './computer-link';

const API = '/api/pages';
const ANSWER_MS = 15_000;
const LOOK_AGAIN_MS = 60_000;
/** The link works for 60 s; it is offered a little shorter. */
export const LINK_FOR_MS = 50_000;

export interface PhonePageInfo {
  id: string;
  computer: string;
  port: number;
}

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
  'bad-request': 'This address cannot be opened from a phone.'
};

export function createPhonePage(env: PhonePageEnv = browserEnv) {
  let available = $state(false);
  let page = $state<PhonePageInfo | null>(null);
  /** The link of the page just opened, for a browser that did not allow the tab. */
  let link = $state<string | null>(null);
  let problem = $state<string | null>(null);
  /** The page of another server that closed for this one, while this one is open: its tab may still be there. */
  let earlier = $state<Omit<PhonePageInfo, 'id'> | null>(null);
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

  function show(next: PhonePageInfo | null, once: string | null = null, before: Omit<PhonePageInfo, 'id'> | null = null): void {
    changes++;
    clearTimeout(linkTimer);
    page = next;
    link = once;
    earlier = before;
    problem = null;
    if (once) linkTimer = setTimeout(() => (link = null), LINK_FOR_MS);
  }

  async function refresh(): Promise<void> {
    if (!watching) return;
    const asked = changes;
    try {
      const answer = await ask('');
      if (!answer.ok) return;
      const now = (await answer.json()) as { available: boolean; page: PhonePageInfo | null };
      if (!watching || asked !== changes) return;
      available = now.available;
      if (now.page?.id !== page?.id) show(now.page);
    } catch {
      // Out of reach: what was known stays, and it is asked again.
    }
  }

  return {
    get available() { return available; },
    get page() { return page; },
    get link() { return link; },
    get problem() { return problem; },
    get earlier() { return earlier; },
    refresh,

    /** From now on what is shown is kept up to date; the result ends that. */
    watch(): () => void {
      watching = true;
      const look = () => { if (document.visibilityState === 'visible') void refresh(); };
      const timer = setInterval(() => { if (page) look(); }, LOOK_AGAIN_MS);
      document.addEventListener('visibilitychange', look);
      void refresh();
      return () => {
        watching = false;
        available = false;
        clearInterval(timer);
        document.removeEventListener('visibilitychange', look);
        show(null);
      };
    },

    /** Opens the page of a link in a new tab. Null when the browser has it, else why not. */
    async open(from: ComputerLink): Promise<string | null> {
      const url = new URL(from.url);
      const port = Number(url.port) || 80;
      changes++;
      try {
        const answer = await ask('/open', { sessionManagerId: from.sessionManagerId, port, path: url.pathname + url.search });
        const said = (await answer.json().catch(() => null)) as { id?: string; link?: string; computer?: string; error?: string; closed?: Omit<PhonePageInfo, 'id'> | null } | null;
        if (!answer.ok || !said?.id || !said.link) {
          // The page that was open before may have closed for it.
          void refresh();
          return WHY[said?.error ?? ''] ?? 'The computer did not open the page. Try again.';
        }
        // The browser keeps the part after # through the redirect to the page.
        const once = said.link + url.hash;
        show({ id: said.id, computer: said.computer ?? 'the computer', port }, once, said.closed ?? null);
        env.openTab(once);
        return null;
      } catch {
        // It may be open all the same: the host knows.
        void refresh();
        return 'The computer did not answer. Try again.';
      }
    },

    async close(): Promise<void> {
      const closing = page;
      if (!closing) return;
      try {
        const answer = await ask('/close', { id: closing.id });
        // 401: signed out, which ended the page too.
        if (!answer.ok && answer.status !== 401) throw new Error(String(answer.status));
        if (page?.id === closing.id) show(null);
      } catch {
        if (page?.id === closing.id) problem = 'Not closed: the computer did not answer.';
      }
    }
  };
}

export type PhonePage = ReturnType<typeof createPhonePage>;

/** The page this phone has open. */
export const phonePage = createPhonePage();

/** What the link sheet gets for links from `from`: opening one on this phone, where the host does that. */
export function phoneOffer(pages: Pick<PhonePage, 'available' | 'open'>, from: Omit<ComputerLink, 'url'>): { onphone?: (url: string) => Promise<string | null> } {
  // Without its terminal it is not known which computer the page is on.
  if (!pages.available || !from.processId) return {};
  return { onphone: (url) => pages.open({ ...from, url }) };
}

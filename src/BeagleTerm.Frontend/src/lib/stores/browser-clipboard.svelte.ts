/**
 * Which sites shown in a browser panel may read the clipboard. None may until the user allows it, and a yes is for one
 * site: the page's real address (scheme, host and port), never its address on the panel's proxy.
 *
 * The web view itself is never told. Its permission would belong to the proxy's port, which another site can have later.
 * Instead the page's `navigator.clipboard.readText` and `read` ask the window (bridge.js), and the window answers the frame
 * of its own panel, on the origin that panel shows now, while the user is in that page (BrowserPanel.svelte).
 *
 * The answer is looked up where it is stored for every read: a site that was taken back, in this window or another, gets
 * nothing from then on. Each site has a row of its own, so two windows never write over each other's sites. When the lookup
 * fails the answer is no. What the clipboard holds is given to the page and to nothing else: never log it, nor an error that
 * could carry it.
 *
 * No command reaches `allow`: `browser-panels` and `window-calls` do not import this module, and the daemon has no message
 * for it. Model: `panel-clipboard-permission`.
 */
import { flushSync } from 'svelte';
import { SvelteMap } from 'svelte/reactivity';
import { send } from '$lib/stores/messages';
import { tryRequest } from '$lib/stores/rpc';

const KEY = 'browser.clipboard.';
const ALLOWED = 'allowed';

/** What the panel's bar says about a site: it tried to read, it may now, or the yes was not stored. */
export interface ClipboardAsk {
  site: string;
  state: 'asked' | 'allowed' | 'not-saved';
}

/** The page a panel shows, as `BrowserPanel` has it. */
export interface PanelPage {
  readonly id: string;
  readonly proxyBase: string;
  readonly targetOrigin: string;
}

/** A page's attempt to read, as its message says it. */
export interface ClipboardRead {
  ask: number;
  /** The user had just pressed something in the page. */
  pressed: boolean;
}

export function clipboardRead(data: unknown): ClipboardRead | null {
  if (!data || typeof data !== 'object') return null;
  const m = data as Record<string, unknown>;
  if (m.__bt !== 1 || m.event !== 'clipboard' || typeof m.ask !== 'number') return null;
  return { ask: m.ask, pressed: m.pressed === true };
}

/** The address as a site. A user name or password in it is not part of one. */
export function siteOf(origin: string): string {
  return new URL(origin).origin;
}

function createBrowserClipboard() {
  const asks = new SvelteMap<string, ClipboardAsk>();
  let sites = $state.raw<readonly string[]>([]);
  /** The site the user said "not now" to, by panel. */
  const waved = new Map<string, string>();
  /** One read at a time per page; a page that asks again meanwhile gets the same answer. */
  const running = new Map<string, Promise<string | null>>();

  async function isAllowed(site: string): Promise<boolean> {
    const out = await tryRequest<{ value: string | null }>(
      'ui:pref:get', { key: KEY + site },
      { resultTypes: ['ui:pref:value'], errorTypes: ['ui:pref:error'] }
    );
    return out.ok && out.value.value === ALLOWED;
  }

  function say(panelId: string, ask: ClipboardAsk | null): void {
    if (ask) asks.set(panelId, ask);
    else asks.delete(panelId);
    flushSync();
  }

  async function answer(page: PanelPage, origin: string, pressed: boolean, clipboard: () => Promise<string>): Promise<string | null> {
    const site = siteOf(page.targetOrigin);
    const moved = () => page.proxyBase !== origin || siteOf(page.targetOrigin) !== site;
    if (!(await isAllowed(site))) {
      // After "not now" only a press in the page brings the question back, so a page that keeps trying is quiet.
      if (!moved() && (pressed || waved.get(page.id) !== site)) say(page.id, { site, state: 'asked' });
      return null;
    }
    let text: string;
    try {
      text = await clipboard();
    } catch {
      return null;
    }
    // Reading can take a while: the yes may be gone by now, and the panel on another site.
    if (moved() || !(await isAllowed(site)) || moved()) return null;
    if (asks.get(page.id)?.site === site) say(page.id, null);
    return text;
  }

  return {
    /** What the panel's bar says, if anything. Reactive. */
    ask(panelId: string): ClipboardAsk | null { return asks.get(panelId) ?? null; },
    /** The allowed sites, as of the last `refresh`. Reactive. */
    get sites(): readonly string[] { return sites; },

    /**
     * A page tried to read. The text, or null: not allowed, or nothing to give.
     * @param origin where the browser says the message came from
     * @param clipboard reads the clipboard; called only for an allowed site
     */
    read(page: PanelPage, origin: string, pressed: boolean, clipboard: () => Promise<string>): Promise<string | null> {
      if (origin !== page.proxyBase) return Promise.resolve(null);
      const key = `${page.id} ${origin}`;
      const under = running.get(key);
      if (under) return under;
      const now = answer(page, origin, pressed, clipboard).finally(() => running.delete(key));
      running.set(key, now);
      return now;
    },

    /** The user's yes, for the site the bar names, wherever the panel is by now. */
    async allow(panelId: string, site: string): Promise<void> {
      send('ui:pref:set', { key: KEY + site, value: ALLOWED });
      const state = (await isAllowed(site)) ? 'allowed' : 'not-saved';
      if (asks.get(panelId)?.site === site) say(panelId, { site, state });
    },

    /** "Not now", or the bar closed. */
    closeBar(panelId: string): void {
      const ask = asks.get(panelId);
      if (ask) waved.set(panelId, ask.site);
      say(panelId, null);
    },

    /** The panel's page is gone. */
    forget(panelId: string): void {
      waved.delete(panelId);
      if (asks.has(panelId)) say(panelId, null);
    },

    /** Reads the allowed sites; false when they could not be read. */
    async refresh(): Promise<boolean> {
      const out = await tryRequest<{ prefs: { key: string; value: string; deleted: boolean }[] }>('ui:pref:list', { prefix: KEY });
      if (!out.ok) return false;
      sites = out.value.prefs.filter((p) => !p.deleted && p.value === ALLOWED).map((p) => p.key.slice(KEY.length));
      flushSync();
      return true;
    },

    /** Takes a site's permission back; false when that was not stored. */
    async remove(site: string): Promise<boolean> {
      const out = await tryRequest('ui:pref:delete', { key: KEY + site });
      if (!out.ok) return false;
      sites = sites.filter((s) => s !== site);
      flushSync();
      return true;
    }
  };
}

export const browserClipboard = createBrowserClipboard();

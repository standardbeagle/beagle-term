/**
 * A program on a host asked to open a web page: `bctl` is every Linux terminal's `$BROWSER`, so
 * `xdg-open`, a dev server's `--open` and a CLI's sign-in flow on a WSL or SSH host all arrive here
 * as `process:urlRequested` (the daemon's `process.openUrl`, routed to the window holding the
 * terminal). The page opens on the machine the user is sitting at — in their own browser (logins,
 * passkeys) or in a BeagleTerm browser panel.
 *
 * WHERE is decided here and only here (`resolveOpenTarget`): a request that names a target —
 * `bctl open --panel|--system`, `bctl browser open` (always a panel), a panel's own "Open
 * in system browser" — keeps it; one that does not (`$BROWSER`, bare `bctl open`, every in-app
 * link) goes to the system browser if it is a sign-in page (`isSignInUrl`), else where the user's
 * "Open web pages in" setting says (`defaultTarget`, the system browser unless changed). The daemon carries a target through and never chooses one; call sites never
 * choose one either. Forwarding and rewriting below apply to both targets alike.
 *
 * An address on the host's loopback means nothing here until it is reachable here, so each loopback
 * port is first asked of the backend (`forward:ensure`): an SSH host gets a forward, a host that
 * shares this machine's localhost (WSL, local) answers with the same port. Whether a host needs a
 * tunnel is the backend's decision, never this module's.
 *
 * The page's own address is rewritten onto the local port. A loopback address inside its query — an
 * OAuth `redirect_uri` — is forwarded but NEVER rewritten: the program on the host exchanges the code
 * with its own redirect_uri, and a rewritten one would fail that exchange. A redirect port that could
 * only be forwarded to a different local port is reported, since that sign-in cannot complete.
 */

/** Where a page can open: the user's own browser, or a BeagleTerm browser panel. */
export type OpenTarget = 'system' | 'panel';

export interface UrlRequestedPayload {
  url?: string;
  /**
   * An explicit place to open the page (`'system'` / `'panel'`). Anything else — absent, or the
   * daemon's `'default'` for a request that named none — leaves it to `defaultTarget`.
   */
  target?: string;
  processId?: string | null;
  sessionManagerId?: string | null;
  /** Injected by the bridge router when one manager is served; the same id under its wire name. */
  sessionId?: string | null;
  /**
   * The daemon's decision for a panel (BrowserPanelReuse, `process.openUrl`): the panel this page goes
   * to, and the terminal — proven by its token — it goes beside. Absent from in-app links.
   */
  reusePanelId?: string | null;
  besideProcessId?: string | null;
  /**
   * An in-app link's origin when it does not know its session manager: a notification's
   * `sourceId`, a PTY session id or a daemon process id. Resolved through `sessionManagerOf`.
   */
  sourceId?: string | null;
  /** The user followed the link on another device (`process.followUrl`); no program asked for the page. */
  followed?: boolean;
}

export interface EnsuredPort {
  localPort: number;
  forwarded: boolean;
}

export interface BrowserOpenDeps {
  subscribe(handler: (payload: UrlRequestedPayload) => void): () => void;
  /** Where the host's port is reachable here (`forward:ensure`). Rejects when it cannot be. */
  ensurePort(sessionManagerId: string, remotePort: number): Promise<EnsuredPort>;
  /** The user's own browser (`browser:openExternal`). */
  openExternal(url: string): Promise<void>;
  /**
   * Shows the page in a panel as the daemon decided (`reusePanelId`, `besideProcessId`), falling back to
   * `desktopId` (the requesting terminal's desktop, else the active one) when it named no terminal.
   */
  openPanel(url: string, where: { desktopId: string; reusePanelId?: string | null; besideProcessId?: string | null }): Promise<void>;
  /**
   * Where a request that names no target opens: the user's setting (`browser.openPagesIn`).
   * Absent means the system browser, the behaviour before the setting existed.
   */
  defaultTarget?(): OpenTarget;
  /** The desktop showing a daemon process, else the active one. */
  desktopFor(processId: string | null | undefined): string | undefined;
  /** The session manager behind a source id (PTY session, desktop or daemon process), if on screen. */
  sessionManagerOf?(sourceId: string): string | undefined;
  notify(title: string, body: string, severity: 'info' | 'warning' | 'error'): void;
}

const LOOPBACK_HOSTS = new Set(['localhost', '127.0.0.1', '[::1]', '::1', '0.0.0.0']);

function parse(url: string): URL | null {
  try {
    return new URL(url);
  } catch {
    return null;
  }
}

function isWebUrl(u: URL | null): u is URL {
  return u !== null && (u.protocol === 'http:' || u.protocol === 'https:');
}

/** The port a loopback http(s) address points at, or null when it is not one. */
export function loopbackPort(url: string): number | null {
  const u = parse(url);
  if (!isWebUrl(u) || !(LOOPBACK_HOSTS.has(u.hostname) || u.hostname.endsWith('.localhost'))) return null;
  if (u.port) return Number(u.port);
  return u.protocol === 'https:' ? 443 : 80;
}

/**
 * The loopback ports an address needs reachable: its own (`page`, rewritten if it lands elsewhere)
 * and any its query names (`redirects`, never rewritten).
 */
export function loopbackTargets(url: string): { page: number | null; redirects: number[] } {
  const u = parse(url);
  if (!isWebUrl(u)) return { page: null, redirects: [] };
  const page = loopbackPort(url);
  const redirects = new Set<number>();
  for (const value of u.searchParams.values()) {
    const port = loopbackPort(value);
    if (port !== null && port !== page) redirects.add(port);
  }
  return { page, redirects: [...redirects] };
}

/** The address with its port replaced; the host is kept, so `localhost` stays `localhost`. */
export function withPort(url: string, port: number): string {
  const u = parse(url);
  if (!u) return url;
  u.port = String(port);
  return u.toString();
}

/**
 * Whether an address is an OAuth authorization request — the page a CLI's sign-in sends you to
 * (`agy`, `gh auth login --web`, `gcloud auth login`, an MCP server's OAuth). RFC 6749 §4.1.1 makes
 * `client_id` and `response_type` the required parameters; `redirect_uri` is what every CLI sends
 * besides, so either one with `client_id` is enough.
 */
export function isSignInUrl(url: string): boolean {
  const u = parse(url);
  if (!isWebUrl(u)) return false;
  const q = u.searchParams;
  return q.has('client_id') && (q.has('response_type') || q.has('redirect_uri'));
}

/**
 * The one place a page's destination is decided: the request's own target when it names one, else
 * the system browser for a sign-in page, else the user's setting, else the system browser.
 *
 * A sign-in page goes to the system browser even when the setting says "BeagleTerm browser",
 * because that is the only place the sign-in can work: the user's own browser has their accounts and
 * passkeys, and Google refuses to sign in inside an embedded WebView ("This browser or app may not be
 * secure"), which is what a panel is. An explicit `--panel` / Shift+click still opens it in a panel.
 */
export function resolveOpenTarget(requested: string | undefined | null, deps: Pick<BrowserOpenDeps, 'defaultTarget'>,
  url?: string): OpenTarget {
  if (requested === 'panel' || requested === 'system') return requested;
  if (url !== undefined && isSignInUrl(url)) return 'system';
  return deps.defaultTarget?.() === 'panel' ? 'panel' : 'system';
}

/** Where an address can be reached from this machine, and what it took to get there. */
export interface Reached {
  /** The address to load here: the original, with its port moved when the host's port landed elsewhere. */
  url: string;
  /** Whether the page's own port had to be tunnelled from the host. */
  forwarded: boolean;
  /** What the user should know: a forward made, a port that could not be, a sign-in that cannot return. */
  notes: string[];
  /** Whether any note is a problem rather than news. */
  trouble: boolean;
  /** The page's own port is on the host and could not be brought here: this address is another page, or none. */
  unreachable?: true;
}

/**
 * Makes an address on a host reachable from here: each loopback port it names is asked of the backend
 * (`forward:ensure`) for that host's session manager, and the page's own address is moved onto the
 * local port. A redirect port inside the query is forwarded but never rewritten (see the module note).
 * Without a session manager the address is taken as one on this machine and returned as it is.
 * `pageOnly`: only the page's own port; what its query names is another device's word.
 * Shared by `$BROWSER` opens (`handleUrlRequested`) and a terminal's `bctl open --panel` /
 * `browser open|navigate` (browser-panels), so the two cannot disagree about where a page is.
 */
export async function reachUrl(original: string, sessionManagerId: string | null | undefined,
  ensurePort: BrowserOpenDeps['ensurePort'], pageOnly = false): Promise<Reached> {
  let url = original;
  let forwarded = false;
  let unreachable = false;
  const notes: string[] = [];
  if (sessionManagerId) {
    const { page, redirects } = loopbackTargets(original);
    if (page !== null) {
      try {
        const ensured = await ensurePort(sessionManagerId, page);
        if (ensured.localPort !== page) url = withPort(original, ensured.localPort);
        if (ensured.forwarded) {
          forwarded = true;
          notes.push(ensured.localPort === page
            ? `Port ${page} is forwarded from the host.`
            : `Port ${page} on the host is forwarded to local port ${ensured.localPort}.`);
        }
      } catch (err) {
        unreachable = true;
        notes.push(`Port ${page} could not be forwarded from the host (${message(err)}).`);
      }
    }
    for (const port of pageOnly ? [] : redirects) {
      try {
        const ensured = await ensurePort(sessionManagerId, port);
        if (ensured.localPort !== port) {
          notes.push(`The sign-in returns to port ${port}, which is busy on this machine (forwarded to ${ensured.localPort} instead); the sign-in will not complete until port ${port} is free here.`);
        } else if (ensured.forwarded) {
          notes.push(`The sign-in's return port ${port} is forwarded from the host.`);
        }
      } catch (err) {
        notes.push(`The sign-in's return port ${port} could not be forwarded (${message(err)}); the sign-in may not complete.`);
      }
    }
  }
  return { url, forwarded, notes, trouble: notes.some((n) => /could not|will not|busy/.test(n)), ...(unreachable ? { unreachable } : {}) };
}

/** What a caller that shows its own error (a surface's button) is told when a page did not open. */
export const PAGE_NOT_OPENED = 'The page could not be opened.';
export const ONLY_ON_ITS_HOST = 'It is an address on the computer the page came from, which cannot be reached from here.';
export const ADDRESS_NOT_OPENED = 'The address could not be opened.';
export const NOT_A_WEB_ADDRESS = 'Only http and https addresses open as web pages.';

/**
 * Opens the page. Resolves to null when it opened, else to a short allowlisted reason — the detail
 * (the address, what failed) is in the error toast this raises, so a caller that has its own error
 * line (`SurfaceCard`) can say the press failed without repeating it. `followed`: the user followed a link in the app.
 */
export async function handleUrlRequested(payload: UrlRequestedPayload, deps: BrowserOpenDeps, followed = false): Promise<string | null> {
  const original = typeof payload.url === 'string' ? payload.url : '';
  if (!isWebUrl(parse(original))) return NOT_A_WEB_ADDRESS;
  const panel = resolveOpenTarget(payload.target, deps, original) === 'panel';
  const source = payload.sourceId || payload.processId || null;
  const sessionManagerId = payload.sessionManagerId || payload.sessionId
    || (source ? deps.sessionManagerOf?.(source) : undefined) || null;

  const { url, notes, trouble, unreachable } = await reachUrl(original, sessionManagerId, deps.ensurePort, payload.followed);
  if (unreachable && followed) {
    // The same address here is this computer's own page. (A program that asked for a page may still bring it up.)
    deps.notify('Could not open the page', `${original} — ${ONLY_ON_ITS_HOST} ${notes.join(' ')}`, 'error');
    return ONLY_ON_ITS_HOST;
  }
  try {
    if (panel) {
      const desktopId = deps.desktopFor(payload.processId);
      if (!desktopId) throw new Error('no desktop is open');
      await deps.openPanel(url, { desktopId, reusePanelId: payload.reusePanelId, besideProcessId: payload.besideProcessId });
    } else {
      await deps.openExternal(url);
    }
  } catch (err) {
    deps.notify('Could not open the page', `${url} — ${message(err)}. Open it yourself.${notes.length ? ' ' + notes.join(' ') : ''}`, 'error');
    return PAGE_NOT_OPENED;
  }
  if (notes.length) {
    deps.notify(panel ? 'Opened in a browser panel' : 'Opened in your browser', `${url} — ${notes.join(' ')}`,
      trouble ? 'warning' : 'info');
  }
  return null;
}

function message(err: unknown): string {
  return err instanceof Error ? err.message : String(err);
}

/** The started opener, which in-app links go through (`openPage`). */
let active: BrowserOpenDeps | null = null;

export function createBrowserOpen(deps: BrowserOpenDeps) {
  let unsubscribe: (() => void) | null = null;
  return {
    start() {
      unsubscribe ??= deps.subscribe((p) => { void handleUrlRequested(p, deps, p.followed); });
      active = deps;
    },
    stop() {
      unsubscribe?.();
      unsubscribe = null;
      if (active === deps) active = null;
    }
  };
}

/**
 * Open a page from inside the app — a server-ready toast, the ports drawer, a link clicked in a
 * terminal — the same way a program's `$BROWSER` request is: the host's localhost port forwarded
 * first, then wherever the user's setting says (leave `target` unset so it can), or the `target` an
 * explicit control names (a panel's "Open in system browser"). Pass whatever the link knows of where it came from
 * (`sessionManagerId`, a daemon `processId`, a notification `sourceId`); without any, the address
 * is taken as one on this machine. `window.open` is only the fallback before the app has started
 * the opener: in the desktop window it opens a bare WebView with none of the user's sign-ins.
 */
export function openPage(request: UrlRequestedPayload): Promise<string | null> {
  if (active) return handleUrlRequested(request, active, true);
  if (typeof request.url !== 'string' || !isWebUrl(parse(request.url))) return Promise.resolve(NOT_A_WEB_ADDRESS);
  // Without the opener nothing forwards a host's port, and here the address would be another machine's.
  if ((request.sessionManagerId || request.processId) && loopbackPort(request.url) !== null) return Promise.resolve(ONLY_ON_ITS_HOST);
  (nativeOpen ?? window.open)(request.url, '_blank', 'noopener');
  return Promise.resolve(null);
}

/** Hands a `mailto:` or `tel:` address to this machine's app for it. The address is in the message when that fails. */
export async function openInSystemApp(url: string): Promise<string | null> {
  if (!active) return ADDRESS_NOT_OPENED;
  try {
    await active.openExternal(url);
  } catch (err) {
    active.notify('Could not open the address', `${url} — ${message(err)}.`, 'error');
    return ADDRESS_NOT_OPENED;
  }
  return null;
}

/**
 * Makes a host's page reachable here (its localhost port forwarded, the address moved onto the local
 * port) for a caller that places the panel itself and needs its id — a served HTML page, whose server
 * is tied to that panel (served-html.ts). Before the opener has started, the address is used as is.
 */
export function reachPage(url: string, sessionManagerId: string | null | undefined): Promise<Reached> {
  if (!active) return Promise.resolve({ url, forwarded: false, notes: [], trouble: false });
  return reachUrl(url, sessionManagerId, active.ensurePort);
}

/** `window.open` as the WebView had it, before `installWindowOpenGuard` replaced it. */
let nativeOpen: typeof window.open | null = null;

/**
 * Nothing in the window may open a page behind the opener's back. `window.open` in the desktop
 * window is a bare WebView popup — none of the user's sign-ins, no forwarded port, no choice of
 * browser — and it is what any library (xterm's own OSC 8 default, a renderer's link) reaches for.
 * This routes every web address handed to it through `openPage`, like any other link with no
 * origin, and returns null (no window object, as for a blocked popup). Anything else — `about:blank`
 * for a print view, a blob — still goes to the WebView. Returns the uninstaller.
 */
export function installWindowOpenGuard(win: Window = window): () => void {
  const original = win.open;
  nativeOpen = original.bind(win);
  const guarded = (url?: string | URL, target?: string, features?: string): Window | null => {
    const href = url === undefined ? '' : String(url);
    if (isWebUrl(parse(href))) {
      void openPage({ url: href });
      return null;
    }
    return original.call(win, url, target, features);
  };
  win.open = guarded as typeof window.open;
  return () => {
    if (win.open === guarded) win.open = original;
    nativeOpen = null;
  };
}

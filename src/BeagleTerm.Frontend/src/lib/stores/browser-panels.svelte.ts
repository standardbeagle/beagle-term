import { flushSync } from 'svelte';
import { on, send } from '$lib/stores/messages';
import { tryRequest } from '$lib/stores/rpc';
import { toTargetUrl, type BridgeEvent } from '$lib/utils/browser-bridge-client';

/** Attachment kind for a browser panel. Mirrors `DesktopAttachmentKinds.Browser`. */
const BROWSER_ATTACHMENT_KIND = 'browser';

/** What the proxy lookup answers (`browser:proxy:result`). */
interface ProxyReply {
  proxyUrl: string;
  targetUrl: string;
  origin: string;
}

/** What the layout stores for a panel: the binding (an address), never the page. */
interface BrowserPanelPayload {
  url: string;
}

export interface BrowserAttachment {
  id: string;
  kind: string;
  payload?: Partial<BrowserPanelPayload> | null;
}

/**
 * Runs a page-level command against one panel's iframe. Registered by the mounted panel component;
 * absent while the panel is not showing (another desktop is active), which is reported as such.
 */
export type PageCaller = (cmd: string, args: Record<string, unknown>, timeoutMs?: number) => Promise<unknown>;

export interface BrowserPanel {
  readonly id: string;
  /** The real address the panel shows, as the user would type it. */
  url: string;
  title: string;
  /** Where the iframe points: the same page on the per-origin loopback proxy. */
  proxyUrl: string;
  /** Proxy origin and real origin of the current page, to translate addresses the page reports. */
  proxyBase: string;
  targetOrigin: string;
  /** Bumped to force the iframe to reload even when its address did not change. */
  reload: number;
  /** Set when the proxy lookup failed, so the panel can say why it is blank. */
  error: string | null;
}

/** A command as the backend sends it (`browser:command`). */
interface BrowserCommand {
  correlationId?: string;
  panelId?: string | null;
  cmd?: string;
  args?: Record<string, unknown> | null;
  /**
   * The daemon process whose token proved the request (`window.call`'s caller), absent from the
   * window's own control socket. It places an `open` on that terminal's desktop, and makes a
   * localhost address of its host reachable here first (`CallerPlacement`).
   */
  callerProcessId?: string | null;
}

/** What it took to make an address reachable from this machine (browser-open's `reachUrl`). */
export interface ReachedAddress {
  url: string;
  forwarded: boolean;
  notes: string[];
}

/**
 * How a command from a terminal is placed: wired by the app (App.svelte) to the desktop store and
 * to the same forwarding a `$BROWSER` open uses, so a panel a WSL/SSH terminal opens loads the port
 * this machine can actually reach.
 */
export interface CallerPlacement {
  /** The desktop showing that daemon process, if it is on screen. */
  desktopOf(callerProcessId: string): string | undefined;
  /** The address made reachable here for that process's host. */
  reach(url: string, callerProcessId: string): Promise<ReachedAddress>;
}

/** The commands that are about panels rather than pages. */
const PANEL_COMMANDS = new Set(['open', 'list', 'navigate', 'close', 'focus']);

let counter = 0;
function newPanelId(): string {
  counter += 1;
  return `browser-${Date.now().toString(36)}-${counter}`;
}

function summarise(p: BrowserPanel) {
  return { id: p.id, url: p.url, title: p.title };
}

/** The origin of an address, or null when it has none. */
function originOf(url: string): string | null {
  try {
    return new URL(url).origin;
  } catch {
    return null;
  }
}

/**
 * The answer to `open` and `navigate`: the panel, the address it loaded (`url`, after any forward),
 * the one it was asked for (`originalUrl`), whether an existing panel took it (`reused`), and whether
 * the host's port had to be tunnelled. `beaglectl open --panel` prints it.
 */
function opened(p: BrowserPanel, desktopId: string, originalUrl: string, reached: ReachedAddress, reused: boolean) {
  return {
    ...summarise(p),
    panelId: p.id,
    desktopId,
    originalUrl,
    reused,
    forwarded: reached.forwarded,
    ...(reached.notes.length ? { notes: reached.notes } : {})
  };
}

function createBrowserPanelStore() {
  // desktopId -> panels, in the order they were opened.
  let byDesktop = $state<Map<string, BrowserPanel[]>>(new Map());
  // Mounted iframes. Plain Map: a caller is a live handle, not state anything renders from.
  const callers = new Map<string, PageCaller>();
  let activeDesktop: () => string | null = () => null;
  let placement: CallerPlacement | null = null;
  let unsubscribeCommand: (() => void) | null = null;

  function panelsFor(desktopId: string | null): BrowserPanel[] {
    if (!desktopId) return [];
    return byDesktop.get(desktopId) ?? [];
  }

  function replace(desktopId: string, panels: BrowserPanel[]): void {
    const next = new Map(byDesktop);
    if (panels.length === 0) next.delete(desktopId);
    else next.set(desktopId, panels);
    byDesktop = next;
  }

  function locate(panelId: string): { desktopId: string; panel: BrowserPanel } | null {
    for (const [desktopId, panels] of byDesktop) {
      const panel = panels.find((p) => p.id === panelId);
      if (panel) return { desktopId, panel };
    }
    return null;
  }

  function persist(desktopId: string, panel: BrowserPanel): void {
    send('desktop:recordAttachment', {
      desktopId,
      id: panel.id,
      kind: BROWSER_ATTACHMENT_KIND,
      payload: { url: panel.url } satisfies BrowserPanelPayload
    });
  }

  async function lookup(url: string): Promise<ProxyReply> {
    const outcome = await tryRequest<ProxyReply>('browser:proxy', { url });
    if (!outcome.ok) throw new Error(outcome.error.message);
    return outcome.value;
  }

  function apply(panel: BrowserPanel, reply: ProxyReply): void {
    panel.url = reply.targetUrl;
    panel.proxyUrl = reply.proxyUrl;
    panel.proxyBase = new URL(reply.proxyUrl).origin;
    panel.targetOrigin = reply.origin;
    panel.error = null;
  }

  /** Opens a panel on `desktopId` showing `url`. Throws when the address cannot be proxied. */
  async function open(desktopId: string, url: string, opts: { id?: string; persist?: boolean } = {}): Promise<BrowserPanel> {
    const reply = await lookup(url);
    const panel = $state<BrowserPanel>({
      id: opts.id ?? newPanelId(),
      url: reply.targetUrl,
      title: '',
      proxyUrl: reply.proxyUrl,
      proxyBase: new URL(reply.proxyUrl).origin,
      targetOrigin: reply.origin,
      reload: 0,
      error: null
    });
    replace(desktopId, [...panelsFor(desktopId), panel]);
    flushSync();
    if (opts.persist !== false) persist(desktopId, panel);
    return panel;
  }

  async function navigate(panelId: string, url: string): Promise<BrowserPanel> {
    const found = locate(panelId);
    if (!found) throw new Error(`No browser panel ${panelId}`);
    const reply = await lookup(url);
    apply(found.panel, reply);
    found.panel.reload += 1;
    flushSync();
    persist(found.desktopId, found.panel);
    return found.panel;
  }

  /** The page told us where it is (every navigation inside the proxied origin). */
  function onPageEvent(panelId: string, event: BridgeEvent): void {
    const found = locate(panelId);
    if (!found) return;
    const { panel, desktopId } = found;
    if (event.event === 'navigate' && event.url) {
      // The page is leaving the proxied origin: hand it to a proxy for the new one.
      void navigate(panelId, event.url).catch((e) => {
        panel.error = e instanceof Error ? e.message : String(e);
        flushSync();
      });
      return;
    }
    if (event.title !== undefined) panel.title = event.title;
    if (event.url) {
      const real = toTargetUrl(event.url, panel.proxyBase, panel.targetOrigin);
      if (real !== panel.url) {
        panel.url = real;
        persist(desktopId, panel);
      }
    }
    flushSync();
  }

  function close(panelId: string): void {
    const found = locate(panelId);
    if (!found) return;
    callers.delete(panelId);
    replace(found.desktopId, panelsFor(found.desktopId).filter((p) => p.id !== panelId));
    flushSync();
    send('desktop:forgetAttachment', { id: panelId });
  }

  function registerCaller(panelId: string, caller: PageCaller): () => void {
    callers.set(panelId, caller);
    return () => {
      if (callers.get(panelId) === caller) callers.delete(panelId);
    };
  }

  /** The panel a command without a panel id means: the newest one on the active desktop. */
  function defaultPanel(): BrowserPanel | null {
    const desktop = activeDesktop();
    const panels = panelsFor(desktop);
    return panels.length > 0 ? panels[panels.length - 1] : null;
  }

  /** Wires how a terminal's commands are placed (see `CallerPlacement`). Returns the unwire. */
  function setCallerPlacement(p: CallerPlacement | null): () => void {
    placement = p;
    return () => {
      if (placement === p) placement = null;
    };
  }

  /** The newest panel on a desktop already showing the site (same origin) an address is on. */
  function showingSite(desktopId: string, url: string): BrowserPanel | null {
    const origin = originOf(url);
    if (!origin) return null;
    const panels = panelsFor(desktopId);
    for (let i = panels.length - 1; i >= 0; i--) {
      if (originOf(panels[i].url) === origin) return panels[i];
    }
    return null;
  }

  /** Runs one command (from the backend) and returns what to answer. */
  async function execute(command: BrowserCommand): Promise<unknown> {
    const cmd = command.cmd ?? '';
    const args = command.args ?? {};
    const caller = typeof command.callerProcessId === 'string' && command.callerProcessId ? command.callerProcessId : null;
    const reach = async (url: string): Promise<ReachedAddress> =>
      caller && placement ? placement.reach(url, caller) : { url, forwarded: false, notes: [] };

    if (cmd === 'list') {
      const desktop = activeDesktop();
      return {
        panels: [...byDesktop.entries()].flatMap(([d, ps]) =>
          ps.map((p) => ({ ...summarise(p), desktopId: d, active: d === desktop }))
        )
      };
    }

    if (cmd === 'open') {
      const url = typeof args.url === 'string' ? args.url : '';
      if (!url) throw new Error('url is required');
      // Beside the terminal that asked, when it is on screen; else the desktop the user is looking at.
      const desktop = (caller ? placement?.desktopOf(caller) : undefined) ?? activeDesktop();
      if (!desktop) throw new Error('No desktop is open to show the panel on');
      const reached = await reach(url);
      // reuse: a panel on that desktop already showing the site takes the page (and reloads it), so a
      // dev server opened again does not stack up panels.
      const existing = args.reuse === true ? showingSite(desktop, reached.url) : null;
      if (existing) return opened(await navigate(existing.id, reached.url), desktop, url, reached, true);
      return opened(await open(desktop, reached.url), desktop, url, reached, false);
    }

    const panel = command.panelId ? locate(command.panelId)?.panel : defaultPanel();
    if (!panel) {
      throw new Error(
        command.panelId ? `No browser panel ${command.panelId}` : 'No browser panel is open. Use open first.'
      );
    }

    if (cmd === 'close') {
      close(panel.id);
      return { closed: panel.id };
    }
    if (cmd === 'navigate') {
      const url = typeof args.url === 'string' ? args.url : '';
      if (!url) throw new Error('url is required');
      const desktop = locate(panel.id)?.desktopId ?? '';
      const reached = await reach(url);
      return opened(await navigate(panel.id, reached.url), desktop, url, reached, true);
    }
    if (cmd === 'focus') {
      return summarise(panel);
    }

    if (PANEL_COMMANDS.has(cmd)) throw new Error(`${cmd} is not supported`);

    const call = callers.get(panel.id);
    if (!call) throw new Error('The panel is not showing. Switch to its desktop and try again.');
    const timeout = typeof args.timeoutMs === 'number' ? args.timeoutMs + 2_000 : undefined;
    const result = await call(cmd, args, timeout);
    // Page-level answers always say where they came from, so a caller can tell panels apart.
    return result && typeof result === 'object' ? { ...(result as object), panelId: panel.id } : { value: result, panelId: panel.id };
  }

  /** Starts answering `browser:command`. Idempotent; returns the unsubscribe. */
  function start(getActiveDesktop: () => string | null): () => void {
    activeDesktop = getActiveDesktop;
    unsubscribeCommand?.();
    unsubscribeCommand = on<BrowserCommand>('browser:command', (command) => {
      const correlationId = command.correlationId;
      if (!correlationId) return; // an unanswerable command is dropped, never matched on null
      execute(command).then(
        (result) => send('browser:result', { correlationId, ok: true, result }),
        (e) => send('browser:result', { correlationId, ok: false, error: e instanceof Error ? e.message : String(e) })
      );
    });
    return () => {
      unsubscribeCommand?.();
      unsubscribeCommand = null;
    };
  }

  /**
   * Brings back the panels a desktop had. Their address is the whole binding; a page that has
   * moved on is simply loaded again. A failed lookup (target host gone) leaves no panel but also
   * forgets nothing — the attachment stays until the user closes a panel they can see.
   */
  function restore(desktopId: string, attachments: readonly BrowserAttachment[]): void {
    for (const a of attachments) {
      if (a.kind !== BROWSER_ATTACHMENT_KIND) continue;
      const url = a.payload?.url;
      if (!url || locate(a.id)) continue;
      void open(desktopId, url, { id: a.id, persist: false }).catch(() => {});
    }
  }

  /** The desktop went away; its attachment rows are removed by the layout. */
  function closeDesktop(desktopId: string): void {
    for (const p of panelsFor(desktopId)) callers.delete(p.id);
    replace(desktopId, []);
    flushSync();
  }

  /** Teardown, not closing: a reload must not erase what is persisted. */
  function reset(): void {
    callers.clear();
    byDesktop = new Map();
    flushSync();
  }

  return {
    panelsFor, open, navigate, close, onPageEvent, registerCaller, execute, start, setCallerPlacement, restore, closeDesktop, reset
  };
}

export const browserPanelStore = createBrowserPanelStore();

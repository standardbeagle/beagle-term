import { telemetryStore } from './telemetry.svelte';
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

/** What a legacy attachment row stored for a panel: the binding (an address), never the page. */
interface BrowserPanelPayload {
  url: string;
}

/**
 * A browser attachment row, as panels were persisted before they were desktop processes. Restore
 * turns each into a `browser` process once (`adoptLegacy`) and forgets the row.
 */
export interface BrowserAttachment {
  id: string;
  kind: string;
  payload?: Partial<BrowserPanelPayload> | null;
}

/**
 * Where panels are: the desktop layout. A panel IS a `browser` desktop process (types/desktop.ts)
 * with the panel's id, so which desktop shows it, whether it is a pane or docked, and its tab order
 * are the layout's — this store keeps only the page (address, proxy, title). Wired by the desktop
 * store (`start`), which owns the processes; a fake in tests.
 */
export interface BrowserLayout {
  /** The desktop the user is looking at. */
  activeDesktop(): string | null;
  /** The desktop whose processes include this panel, or null when no desktop shows it. */
  desktopOf(panelId: string): string | null;
  /** The panel processes of a desktop, in tab order. */
  panelIdsOn(desktopId: string): string[];
  /**
   * Adds the panel's process to a desktop, as a pane beside `beside` (the pane of the terminal that
   * asked) when given, else beside what is in front (or in front, past the pane limit), and persists
   * it. `show: false` adds it docked out of the way — a legacy panel adopted on restore — without
   * touching the front.
   */
  add(desktopId: string, panel: { id: string; url: string; title: string }, opts?: { show?: boolean; beside?: string }): void;
  /** Records what the page is on now: its address (the row's command) and title (its name). */
  update(panelId: string, change: { url?: string; title?: string }): void;
  /** Ends the panel's process — the user's close. The process store then calls `forget`. */
  remove(panelId: string): void;
  /** Brings the panel in front of its desktop: off the dock, and the foreground. */
  focus(panelId: string): void;
  /** Shows the panel as a pane beside what is in front (off the dock first). */
  tile(panelId: string): void;
  /** Puts the panel in the dock drawer. */
  dock(panelId: string): void;
}

/** The ways a panel can be shown (`present`): over the desktop, as a pane, docked, or in front. */
export type BrowserPresentation = 'modal' | 'tile' | 'dock' | 'front';
const PRESENTATIONS: readonly BrowserPresentation[] = ['modal', 'tile', 'dock', 'front'];

/**
 * Runs a page-level command against one panel's iframe. Registered by the mounted panel component —
 * mounted wherever the panel's process is, in a pane, behind another tab or docked — and absent only
 * while its page has not loaded (its address could not be proxied, or the desktop is not a tab).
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
  /** The page shown asked for a window of its own, which a panel does not give. */
  wantsWindow?: boolean;
  /** Bumped to force the iframe to reload even when its address did not change. */
  reload: number;
  /** Set when the proxy lookup failed, so the panel can say why it is blank. */
  error: string | null;
  /**
   * Shown as a modal: a large overlay over its desktop, in front of its pane or dock card, which
   * stay where they are and take it back when the modal is dismissed. A presentation of this
   * window, not layout: a reload brings the panel back where the layout has it.
   */
  modal: boolean;
}

/** A command as the backend sends it (`browser:command`). */
interface BrowserCommand {
  correlationId?: string;
  panelId?: string | null;
  cmd?: string;
  args?: Record<string, unknown> | null;
  /**
   * The daemon process whose token proved the request (`window.call`'s caller), absent from the
   * window's own control socket. It makes a localhost address of its host reachable here first
   * (`CallerPlacement`). Where an `open` goes is the daemon's decision, in its args (`OpenDecision`).
   */
  callerProcessId?: string | null;
}

/**
 * Where an open goes, as the daemon decided it (BrowserPanelReuse): the panel to navigate — or to open
 * under that id when this window no longer has it — and the terminal to put it beside. Absent ids mean
 * a fresh panel and the active desktop; this window never re-decides either.
 */
export interface OpenDecision {
  reusePanelId?: string | null;
  besideProcessId?: string | null;
}

/** What it took to make an address reachable from this machine (browser-open's `reachUrl`). */
export interface ReachedAddress {
  url: string;
  forwarded: boolean;
  notes: string[];
}

/**
 * How a command from a terminal is placed: wired by the app (window-start.ts) to the desktop store and
 * to the same forwarding a `$BROWSER` open uses, so a panel a WSL/SSH terminal opens loads the port
 * this machine can actually reach.
 */
export interface CallerPlacement {
  /**
   * Where that daemon process is on screen: its desktop, and the desktop process whose pane shows it
   * (a tile, or the tab whose block runs it). Undefined when no open desktop shows it.
   */
  paneOf(callerProcessId: string): { desktopId: string; processId?: string } | undefined;
  /** The address made reachable here for that process's host. */
  reach(url: string, callerProcessId: string): Promise<ReachedAddress>;
}

/** What a panel is called before its page says its title: the address's host. */
export function panelLabel(url: string, title = ''): string {
  if (title.trim()) return title.trim();
  try {
    return new URL(url).host || url;
  } catch {
    return url;
  }
}

/** The commands that are about panels rather than pages. */
const PANEL_COMMANDS = new Set(['open', 'list', 'navigate', 'close', 'focus', 'present', 'watch', 'unwatch']);

/** Most events forwarded in one `browser:telemetry`; the page batches at most every 100ms. */
const MAX_TELEMETRY_BATCH = 500;

/** A panel some daemon watches (`bctl browser watch`): its telemetry is forwarded, else dropped. */
interface Watch {
  bodies: boolean;
}

function isRecord(v: unknown): v is Record<string, unknown> {
  return !!v && typeof v === 'object' && !Array.isArray(v);
}

let counter = 0;
function newPanelId(): string {
  counter += 1;
  return `browser-${Date.now().toString(36)}-${counter}`;
}

function summarise(p: BrowserPanel) {
  return { id: p.id, url: p.url, title: p.title };
}

/**
 * The answer to `open` and `navigate`: the panel, the address it loaded (`url`, after any forward),
 * the one it was asked for (`originalUrl`), whether an existing panel took it (`reused`), and whether
 * the host's port had to be tunnelled. `bctl open --panel` prints it.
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
  // Page state by panel id (which is the panel's process id). Where each panel is: `layout`.
  let pages = $state<Map<string, BrowserPanel>>(new Map());
  // Mounted iframes. Plain Map: a caller is a live handle, not state anything renders from.
  const callers = new Map<string, PageCaller>();
  // Watched panels and their last load state. Plain Maps: nothing renders from them.
  const watching = new Map<string, Watch>();
  const loadStates = new Map<string, string>();
  let layout: BrowserLayout | null = null;
  let placement: CallerPlacement | null = null;
  let unsubscribeCommand: (() => void) | null = null;

  /** One panel's page, by its id (= its process id); undefined while its page is not loaded. */
  function get(panelId: string | null | undefined): BrowserPanel | undefined {
    return panelId ? pages.get(panelId) : undefined;
  }

  /** The loaded panels of a desktop, in its tab order. */
  function panelsFor(desktopId: string | null): BrowserPanel[] {
    if (!desktopId || !layout) return [];
    return layout.panelIdsOn(desktopId).map((id) => pages.get(id)).filter((p): p is BrowserPanel => !!p);
  }

  function setPage(panel: BrowserPanel): void {
    pages = new Map(pages).set(panel.id, panel);
  }

  function dropPage(panelId: string): void {
    if (!pages.has(panelId)) return;
    const next = new Map(pages);
    next.delete(panelId);
    pages = next;
  }

  function locate(panelId: string): { desktopId: string; panel: BrowserPanel } | null {
    const panel = pages.get(panelId);
    const desktopId = panel ? layout?.desktopOf(panelId) : null;
    return panel && desktopId ? { desktopId, panel } : null;
  }

  /** `from`: the origin of the page that led there, if one did; the panel's own record of it, never the page's word. */
  async function lookup(url: string, from?: string): Promise<ProxyReply> {
    const outcome = await tryRequest<ProxyReply>('browser:proxy', { url, windowOrigin: location.origin, from });
    if (!outcome.ok) throw new Error(outcome.error.message);
    return outcome.value;
  }

  function apply(panel: BrowserPanel, reply: ProxyReply): void {
    panel.url = reply.targetUrl;
    panel.proxyUrl = reply.proxyUrl;
    panel.proxyBase = new URL(reply.proxyUrl).origin;
    panel.targetOrigin = reply.origin;
    panel.error = null;
    panel.wantsWindow = false;
  }

  function newPage(id: string, reply: ProxyReply, title = ''): BrowserPanel {
    const page = $state<BrowserPanel>({
      id,
      url: reply.targetUrl,
      title,
      proxyUrl: reply.proxyUrl,
      proxyBase: new URL(reply.proxyUrl).origin,
      targetOrigin: reply.origin,
      reload: 0,
      error: null,
      modal: false
    });
    return page;
  }

  /**
   * Opens a panel on `desktopId` showing `url`: its page, and the `browser` process that places it
   * beside `opts.beside` (else beside what is in front), under `opts.id` when the daemon named one.
   * Throws when the address cannot be proxied (and adds nothing).
   */
  async function open(desktopId: string, url: string, opts: { id?: string; beside?: string } = {}): Promise<BrowserPanel> {
    telemetryStore.note('panel.browser');
    if (!layout) throw new Error('Browser panels are not ready yet');
    const reply = await lookup(url);
    const panel = newPage(opts.id || newPanelId(), reply);
    setPage(panel);
    layout.add(desktopId, { id: panel.id, url: panel.url, title: '' }, opts.beside ? { beside: opts.beside } : undefined);
    flushSync();
    return panel;
  }

  /**
   * One open as the daemon decided it (`OpenDecision`), for `window.call` and `$BROWSER` alike: the named
   * panel navigates wherever it is now; otherwise a panel opens under that id beside the terminal that
   * asked — on its desktop, in its column — or, when that terminal is not on screen here, on the active
   * desktop, and the answer says so. `url` is the address already made reachable here.
   */
  async function show(url: string, decision: OpenDecision):
    Promise<{ panel: BrowserPanel; desktopId: string; reused: boolean; notes: string[] }> {
    const notes: string[] = [];
    const id = decision.reusePanelId || null;
    if (id && layout?.desktopOf(id)) {
      const desktopId = layout.desktopOf(id)!;
      // The process is there but its page never loaded (its server was down): load it now, in place.
      if (!pages.has(id)) {
        const panel = await restore(id, url);
        if (!panel) throw new Error(`The address could not be opened in a browser panel`);
        layout.update(id, { url: panel.url });
        return { panel, desktopId, reused: true, notes };
      }
      return { panel: await navigate(id, url), desktopId, reused: true, notes };
    }
    const beside = decision.besideProcessId || null;
    const at = beside && placement ? placement.paneOf(beside) : undefined;
    if (beside && !at) notes.push('The terminal that asked is not on screen in this window: the panel was opened on the active desktop.');
    const desktopId = at?.desktopId ?? layout?.activeDesktop() ?? null;
    if (!desktopId) throw new Error('No desktop is open to show the panel on');
    const panel = await open(desktopId, url, { ...(id ? { id } : {}), ...(at?.processId ? { beside: at.processId } : {}) });
    return { panel, desktopId, reused: false, notes };
  }

  /**
   * Loads the page of a panel process the layout already holds (restore, a desktop another client
   * opened). Idempotent. A failed lookup (target host gone) loads nothing and forgets nothing: the
   * process stays, its pane says why it is blank, and only the user's close removes it.
   */
  async function restore(panelId: string, url: string, title = ''): Promise<BrowserPanel | null> {
    const existing = pages.get(panelId);
    if (existing) return existing;
    if (!url) return null;
    try {
      const reply = await lookup(url);
      if (pages.has(panelId)) return pages.get(panelId)!;
      const panel = newPage(panelId, reply, title);
      setPage(panel);
      flushSync();
      return panel;
    } catch {
      return null;
    }
  }

  /**
   * Panels recorded before they were processes (one `browser` attachment row each): each becomes a
   * process on the desktop it was on, docked so the restored layout stays as it was, and the row is
   * forgotten. A row whose process already exists (another window adopted it) is only forgotten.
   */
  function adoptLegacy(desktopId: string, attachments: readonly BrowserAttachment[]): void {
    for (const a of attachments) {
      if (a.kind !== BROWSER_ATTACHMENT_KIND) continue;
      const url = a.payload?.url;
      if (url && layout && !layout.desktopOf(a.id)) {
        layout.add(desktopId, { id: a.id, url, title: '' }, { show: false });
        void restore(a.id, url);
      }
      send('desktop:forgetAttachment', { id: a.id });
    }
  }

  async function navigate(panelId: string, url: string, from?: string): Promise<BrowserPanel> {
    const found = locate(panelId);
    if (!found) throw new Error(`No browser panel ${panelId}`);
    const reply = await lookup(url, from);
    apply(found.panel, reply);
    found.panel.reload += 1;
    flushSync();
    layout?.update(panelId, { url: found.panel.url });
    return found.panel;
  }

  /**
   * The page's telemetry, forwarded for the daemons watching the panel — only while one does. Addresses
   * the page saw on the loopback proxy are turned back into the real ones, and the bridge's own requests
   * are left out. Everything else (what may cross, redaction) is the backend's decision.
   */
  function forwardTelemetry(panel: BrowserPanel, event: BridgeEvent): void {
    const id = panel.id;
    const raw = Array.isArray(event.events) ? event.events : [];
    for (const e of raw) {
      if (isRecord(e) && e.type === 'load' && typeof e.state === 'string') loadStates.set(id, e.state);
    }
    if (!watching.has(id)) return;
    const real = (u: unknown) => (typeof u === 'string' ? toTargetUrl(u, panel.proxyBase, panel.targetOrigin) : u);
    const events: Record<string, unknown>[] = [];
    let dropped = typeof event.dropped === 'number' && event.dropped > 0 ? event.dropped : 0;
    for (const e of raw) {
      if (!isRecord(e) || typeof e.type !== 'string') continue;
      if (events.length >= MAX_TELEMETRY_BATCH) {
        dropped += 1;
        continue;
      }
      const out: Record<string, unknown> = { ...e };
      if ('url' in out) out.url = real(out.url);
      if (isRecord(out.source)) out.source = { ...out.source, url: real(out.source.url) };
      events.push(out);
    }
    if (events.length === 0 && dropped === 0) return;
    send('browser:telemetry', { panelId: id, events, dropped });
  }

  /** A watched panel went away: its watchers are told, once, and the watch ends here. */
  function endWatch(panelId: string, reason: 'panel-closed' | 'desktop-closed'): void {
    loadStates.delete(panelId);
    if (!watching.delete(panelId)) return;
    send('browser:telemetry', { panelId, events: [{ type: 'closed', reason }], dropped: 0 });
  }

  /** Tells a showing page whether to capture headers and bodies; a hidden one is told when it next loads. */
  function tellPage(panelId: string): void {
    const call = callers.get(panelId);
    if (!call) return;
    void call('telemetry', { bodies: watching.get(panelId)?.bodies ?? false }).catch(() => {});
  }

  /** The page told us where it is (every navigation inside the proxied origin). */
  function onPageEvent(panelId: string, event: BridgeEvent): void {
    const panel = pages.get(panelId);
    if (!panel) return;
    if (event.event === 'telemetry') {
      forwardTelemetry(panel, event);
      return;
    }
    // A fresh document starts without bodies capture; a watch that asked for them says so again.
    if (event.event === 'ready' && watching.get(panelId)?.bodies) tellPage(panelId);
    if (event.event === 'window') {
      panel.wantsWindow = true;
      flushSync();
      return;
    }
    if (event.event === 'navigate' && event.url) {
      // The page is leaving the proxied origin: hand it to a proxy for the new one.
      void navigate(panelId, event.url, panel.targetOrigin).catch((e) => {
        panel.error = e instanceof Error ? e.message : String(e);
        flushSync();
      });
      return;
    }
    const change: { url?: string; title?: string } = {};
    if (event.title !== undefined && event.title !== panel.title) {
      panel.title = event.title;
      change.title = event.title;
    }
    if (event.url) {
      const real = toTargetUrl(event.url, panel.proxyBase, panel.targetOrigin);
      // A page is on its own proxy; any other address is not where it is.
      if (real !== event.url && real !== panel.url) {
        panel.url = real;
        change.url = real;
      }
    }
    flushSync();
    if (change.url !== undefined || change.title !== undefined) layout?.update(panelId, change);
  }

  /** Shows the panel as a modal over its desktop, or takes it back to its pane or dock card. */
  function setModal(panelId: string, on: boolean): void {
    const panel = pages.get(panelId);
    if (!panel || panel.modal === on) return;
    panel.modal = on;
    flushSync();
  }

  /**
   * One way to show a panel. Modal leaves the layout as it is (the modal sits over it); the others
   * end a modal and place the panel through the layout, exactly as a terminal is placed.
   */
  function present(panelId: string, as: BrowserPresentation): void {
    if (as === 'modal') {
      setModal(panelId, true);
      return;
    }
    setModal(panelId, false);
    if (as === 'tile') layout?.tile(panelId);
    else if (as === 'dock') layout?.dock(panelId);
    else layout?.focus(panelId);
  }

  /** The user's close (the panel's ✕, an agent's `close`): its process ends, and with it the page. */
  function close(panelId: string): void {
    if (layout?.desktopOf(panelId)) layout.remove(panelId);
    else forget(panelId, 'panel-closed');
  }

  /**
   * The panel's process is gone (closed, or its desktop shut down): its page, caller and watch go.
   * Called by the process store; never removes the process itself.
   */
  function forget(panelId: string, reason: 'panel-closed' | 'desktop-closed' = 'panel-closed'): void {
    endWatch(panelId, reason);
    callers.delete(panelId);
    dropPage(panelId);
    flushSync();
  }

  function registerCaller(panelId: string, caller: PageCaller): () => void {
    callers.set(panelId, caller);
    return () => {
      if (callers.get(panelId) === caller) callers.delete(panelId);
    };
  }

  /** The panel a command without a panel id means: the newest one on the active desktop. */
  function defaultPanel(): BrowserPanel | null {
    const panels = panelsFor(layout?.activeDesktop() ?? null);
    return panels.length > 0 ? panels[panels.length - 1] : null;
  }

  /** Wires how a terminal's commands are placed (see `CallerPlacement`). Returns the unwire. */
  function setCallerPlacement(p: CallerPlacement | null): () => void {
    placement = p;
    return () => {
      if (placement === p) placement = null;
    };
  }

  /** Runs one command (from the backend) and returns what to answer. */
  async function execute(command: BrowserCommand): Promise<unknown> {
    const cmd = command.cmd ?? '';
    const args = command.args ?? {};
    const caller = typeof command.callerProcessId === 'string' && command.callerProcessId ? command.callerProcessId : null;
    const reach = async (url: string): Promise<ReachedAddress> =>
      caller && placement ? placement.reach(url, caller) : { url, forwarded: false, notes: [] };

    if (cmd === 'list') {
      const desktop = layout?.activeDesktop() ?? null;
      return {
        panels: [...pages.values()].flatMap((p) => {
          const d = layout?.desktopOf(p.id);
          return d ? [{ ...summarise(p), desktopId: d, active: d === desktop }] : [];
        })
      };
    }

    if (cmd === 'open') {
      const url = typeof args.url === 'string' ? args.url : '';
      if (!url) throw new Error('url is required');
      const reached = await reach(url);
      // Which panel, and beside whom, the daemon decided (BrowserPanelReuse); this only renders it.
      const decision: OpenDecision = {
        reusePanelId: typeof args.reusePanelId === 'string' ? args.reusePanelId : null,
        besideProcessId: typeof args.besideProcessId === 'string' ? args.besideProcessId : null
      };
      const shown = await show(reached.url, decision);
      const r = opened(shown.panel, shown.desktopId, url, reached, shown.reused);
      return shown.notes.length ? { ...r, notes: [...reached.notes, ...shown.notes] } : r;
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
      present(panel.id, 'front');
      return summarise(panel);
    }
    if (cmd === 'present') {
      const as = args.as;
      if (typeof as !== 'string' || !PRESENTATIONS.includes(as as BrowserPresentation)) {
        throw new Error(`as must be one of ${PRESENTATIONS.join(', ')}`);
      }
      present(panel.id, as as BrowserPresentation);
      return { ...summarise(panel), panelId: panel.id, presentation: as };
    }
    if (cmd === 'watch') {
      // A daemon's lease (renewed while it watches). `watching` says whether this window was already
      // reporting the panel: false after a reload, so the watchers learn what they missed.
      const was = watching.has(panel.id);
      watching.set(panel.id, { bodies: args.bodies === true });
      tellPage(panel.id);
      return {
        ...summarise(panel),
        panelId: panel.id,
        loadState: loadStates.get(panel.id) ?? 'complete',
        watching: was
      };
    }
    if (cmd === 'unwatch') {
      watching.delete(panel.id);
      tellPage(panel.id);
      return { unwatched: panel.id };
    }

    if (PANEL_COMMANDS.has(cmd)) throw new Error(`${cmd} is not supported`);

    // Mounted wherever the panel is — a pane, behind another tab, docked — so only a page that has
    // not loaded has no caller.
    const call = callers.get(panel.id);
    if (!call) throw new Error('The panel is not showing its page yet. Try again in a moment.');
    const timeout = typeof args.timeoutMs === 'number' ? args.timeoutMs + 2_000 : undefined;
    const result = await call(cmd, args, timeout);
    // Page-level answers always say where they came from, so a caller can tell panels apart.
    return result && typeof result === 'object' ? { ...(result as object), panelId: panel.id } : { value: result, panelId: panel.id };
  }

  /** Starts answering `browser:command`, placing panels through `l`. Idempotent; returns the stop. */
  function start(l: BrowserLayout): () => void {
    layout = l;
    unsubscribeCommand?.();
    const unsubscribe = on<BrowserCommand>('browser:command', (command) => {
      const correlationId = command.correlationId;
      if (!correlationId) return; // an unanswerable command is dropped, never matched on null
      execute(command).then(
        (result) => send('browser:result', { correlationId, ok: true, result }),
        (e) => send('browser:result', { correlationId, ok: false, error: e instanceof Error ? e.message : String(e) })
      );
    });
    unsubscribeCommand = unsubscribe;
    return () => {
      unsubscribe();
      if (unsubscribeCommand === unsubscribe) unsubscribeCommand = null;
    };
  }

  /**
   * The desktop's tab went (closed or shut down): the pages of its panels go with it. A closed
   * desktop keeps its processes on the daemon, and its pages load again when it is reattached.
   */
  function closeDesktop(panelIds: readonly string[]): void {
    for (const id of panelIds) forget(id, 'desktop-closed');
  }

  /** Teardown, not closing: a reload must not erase what is persisted. */
  function reset(): void {
    callers.clear();
    watching.clear();
    loadStates.clear();
    pages = new Map();
    flushSync();
  }

  return {
    get, panelsFor, open, show, restore, adoptLegacy, navigate, close, forget, setModal, present, onPageEvent, registerCaller,
    execute, start,
    setCallerPlacement, closeDesktop, reset
  };
}

export const browserPanelStore = createBrowserPanelStore();

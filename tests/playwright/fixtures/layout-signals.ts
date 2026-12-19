import type { BrowserContext, Page } from '@playwright/test';

/**
 * Signals for the two things the suite used to wait out with fixed sleeps around a reload:
 *
 *  - "the layout is saved" (was `waitForTimeout(800)`, sized for a frontend debounce that no
 *    longer exists): every layout mutation is a command the backend's LayoutHandler runs through
 *    ONE FIFO queue, and `desktop:restore` is a read queued behind them. So a correlated restore
 *    sent on the page's own socket answers only once everything the page sent before it has been
 *    applied — and its reply IS the persisted layout, which a caller can check.
 *  - "the restore has finished" (was `waitForTimeout(1500)` and the like): the frontend publishes
 *    `window.__beagleRestoreSettled` (stores/restore-settled.ts) — true once the layout request
 *    and every connect and liveness list the restore started have settled.
 */

/**
 * Exposes the app's backend WebSocket as `window.__beagleBackendSocket` on every document `target`
 * loads: the socket whose first Beagle message is `config:trace`, never Vite's. Install it before
 * the first navigation. The shared worker page has it already (fixtures/shared.ts); a spec that
 * makes its own context installs it on its page.
 */
export async function installBackendSocketSeam(target: Page | BrowserContext): Promise<void> {
  await target.addInitScript(() => {
    const NativeWebSocket = window.WebSocket;
    class CapturingWebSocket extends NativeWebSocket {
      constructor(url: string | URL, protocols?: string | string[]) {
        super(url, protocols);
        this.addEventListener('message', (event) => {
          try {
            const message = JSON.parse(String(event.data)) as { type?: string };
            if (message.type === 'config:trace') {
              (window as unknown as { __beagleBackendSocket?: WebSocket }).__beagleBackendSocket = this;
            }
          } catch {
            // Vite HMR traffic is not a Beagle message and must not claim the socket.
          }
        });
      }
    }
    window.WebSocket = CapturingWebSocket;
  });
}

/** The wire shape of one desktop in `desktop:restored`, as far as the specs read it. */
export interface PersistedDesktop {
  id: string;
  name: string;
  sortOrder?: number;
  isActive?: boolean;
  detachedAt?: string | null;
  foregroundProcessId?: string | null;
  processes: Array<{
    id: string;
    type: string;
    name?: string;
    command?: string | null;
    args?: string[] | null;
    daemonProcessId?: string | null;
    isForeground?: boolean;
    /** Where its desktop shows it: on the dock, or not. Absent: never placed, so not docked. */
    placement?: { kind?: 'drawer' | 'pane'; column?: string | null } | null;
  }>;
  attachments?: Array<{
    id: string;
    kind?: string;
    ownerProcessId?: string | null;
    /** Kind-specific state, parsed (an editor's `{ path, draft? }`, a widget's binding). */
    payload?: Record<string, unknown> | null;
  }>;
}

/**
 * The layout the backend holds once every layout command this page has sent so far has been
 * applied. Sent on the page's own socket (`__beagleBackendSocket`), with a correlation id of its
 * own: the page ignores a `desktop:restored` that answers another request.
 */
export async function persistedLayout(page: Page, timeoutMs = 10_000, hosts: readonly string[] = []): Promise<PersistedDesktop[]> {
  return page.evaluate(async ([budget, hostUris]) => {
    const socket = (window as unknown as { __beagleBackendSocket?: WebSocket }).__beagleBackendSocket;
    if (!socket) throw new Error('backend socket seam missing: installBackendSocketSeam(page) before the first goto');
    const correlationId = `e2e-layout-${crypto.randomUUID()}`;
    return new Promise<PersistedDesktop[]>((resolve, reject) => {
      const timer = setTimeout(() => {
        socket.removeEventListener('message', onMessage);
        reject(new Error('desktop:restore got no answer'));
      }, budget);
      function onMessage(e: MessageEvent) {
        const msg = JSON.parse(String(e.data)) as { type: string; payload?: { correlationId?: string; desktops?: PersistedDesktop[]; error?: string } };
        if (msg.payload?.correlationId !== correlationId) return;
        if (msg.type !== 'desktop:restored' && msg.type !== 'desktop:restore:error') return;
        clearTimeout(timer);
        socket!.removeEventListener('message', onMessage);
        if (msg.type === 'desktop:restore:error') reject(new Error(`desktop:restore failed: ${msg.payload?.error}`));
        else resolve(msg.payload?.desktops ?? []);
      }
      socket.addEventListener('message', onMessage);
      // A desktop a host's daemon owns is listed only for the hosts the request names (LayoutHandler.ListHostsAsync).
      const payload = hostUris.length > 0 ? { correlationId, hosts: hostUris } : { correlationId };
      socket.send(JSON.stringify({ type: 'desktop:restore', payload }));
    });
  }, [timeoutMs, [...hosts]] as const);
}

/**
 * Waits until the backend has applied every layout command this page has sent — and, with
 * `check`, until the persisted layout satisfies it (for a write that follows an asynchronous
 * reply, such as a PTY tile's daemon linkage recorded on `process:spawned`). Replaces the 800ms
 * "debounced save" sleep before a reload.
 */
export async function waitForLayoutPersisted(
  page: Page,
  check?: (desktops: PersistedDesktop[]) => boolean,
  timeoutMs = 15_000,
  /** Hosts whose daemons own desktops the check counts (their URIs): a host's desktops are its daemon's, not this computer's. */
  hosts: readonly string[] = []
): Promise<PersistedDesktop[]> {
  const deadline = Date.now() + timeoutMs;
  for (;;) {
    const desktops = await persistedLayout(page, Math.max(1_000, deadline - Date.now()), hosts);
    if (!check || check(desktops)) return desktops;
    if (Date.now() > deadline) {
      throw new Error(`the persisted layout never satisfied the check: ${JSON.stringify(desktops).slice(0, 600)}`);
    }
    await new Promise((r) => setTimeout(r, 100));
  }
}

/** How many attachments of `kind` the layout records, across every desktop. */
export function countAttachments(desktops: PersistedDesktop[], kind: string): number {
  return desktops.reduce((n, d) => n + (d.attachments ?? []).filter((a) => a.kind === kind).length, 0);
}

/**
 * Waits for the page's restore to settle: the layout has arrived (or been given up on) and every
 * connect and liveness list it started has answered, failed or timed out. Call it after a
 * navigation; the flag of a new document is unset until its boot begins, so this cannot see the
 * previous document's answer.
 */
export async function waitForRestoreSettled(page: Page, timeoutMs = 30_000): Promise<void> {
  await page.waitForFunction(
    () => (window as unknown as { __beagleRestoreSettled?: boolean }).__beagleRestoreSettled === true,
    undefined,
    { timeout: timeoutMs, polling: 50 }
  );
}

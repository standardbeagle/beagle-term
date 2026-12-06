/**
 * Start a terminal and run a command in it: a new desktop on a host (or this PC), whose shell runs
 * `command` once it has connected. "New session here" on a pinned project is this with a `cd`
 * (`cdCommand`); anything else that wants a fresh session doing something uses the same path.
 *
 * The command is an ordinary submission — visible in the session's history, like typing it — so a
 * `cd` is also the honest record of where the session went. It waits (bounded) for the desktop's
 * shell to connect, and says why when it gives up rather than leaving a desktop that silently did
 * nothing.
 */
import { desktopStore } from '$lib/stores/desktop.svelte';
import { hostDesktopsStore } from '$lib/stores/host-desktops.svelte';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';

export const CONNECT_BUDGET_MS = 180_000;
const POLL_MS = 250;

/** A PowerShell single-quoted literal: quotes doubled, nothing else interpreted. */
export function psLiteral(text: string): string {
  return `'${text.replace(/'/g, "''")}'`;
}

/**
 * Go to `path`, exactly as written: no wildcards, no escapes (run it with `bashMode: false`).
 * `Set-Location`, never `cd`: the session's `cd` is PsBash's bash-style command even in PowerShell
 * mode, and it refuses `-LiteralPath` ("A positional parameter cannot be found…").
 */
export function cdCommand(path: string): string {
  return `Set-Location -LiteralPath ${psLiteral(path)}`;
}

export type StartOutcome = { ok: true; desktopId: string } | { ok: false; reason: string };

export interface StartOptions {
  /** As typed in bash mode (the input's default) or as PowerShell. */
  bashMode?: boolean;
  signal?: AbortSignal;
  budgetMs?: number;
}

/** @param uri the host's connection URI; null for this PC. */
export function startSessionRunning(uri: string | null, command: string, options: StartOptions = {}): Promise<StartOutcome> {
  const desktopId = uri ? hostDesktopsStore.createOn(uri) : desktopStore.createDesktop();
  const deadline = Date.now() + (options.budgetMs ?? CONNECT_BUDGET_MS);

  return new Promise((resolve) => {
    let timer: ReturnType<typeof setInterval> | null = null;
    const finish = (outcome: StartOutcome) => {
      if (timer !== null) clearInterval(timer);
      timer = null;
      options.signal?.removeEventListener('abort', onAbort);
      resolve(outcome);
    };
    const onAbort = () => finish({ ok: false, reason: 'cancelled' });
    if (options.signal?.aborted) return finish({ ok: false, reason: 'cancelled' });
    options.signal?.addEventListener('abort', onAbort, { once: true });

    const attempt = () => {
      const desktop = desktopStore.desktops.find((d) => d.id === desktopId);
      if (!desktop) return finish({ ok: false, reason: 'the desktop was closed' });
      const proc = desktop.processes.find((p) => p.id === desktop.foregroundProcessId) ?? desktop.processes[0];
      const sm = proc?.sessionManagerId ? sessionManagerStore.getSessionManager(proc.sessionManagerId) : undefined;
      if (sm?.state === 'failed') return finish({ ok: false, reason: 'could not connect' });
      if (proc && sm?.state === 'connected') {
        const sent = desktopStore.executeOn({ desktopId, processId: proc.id }, command, options.bashMode ?? true);
        return finish(sent ? { ok: true, desktopId } : { ok: false, reason: 'the session would not take the command' });
      }
      if (Date.now() > deadline) finish({ ok: false, reason: 'the connection did not come up in time' });
    };
    timer = setInterval(attempt, POLL_MS);
    attempt();
  });
}

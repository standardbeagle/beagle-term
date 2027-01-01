/**
 * What the backend says of hosts and sessions, drawn on the tabs: a connect's progress, a closed session, a lost link,
 * and the sessions a reconnect found alive or ended.
 */
import type { DesktopContext } from './desktop-shared';
import { liveUpgradeStore } from './live-upgrade.svelte';
import { flushSync } from 'svelte';
import { on } from '$lib/stores/messages';
import { processConnectionKey } from '$lib/stores/connection.svelte';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import { notificationStore } from '$lib/stores/notifications.svelte';
import { summarizeLost, summarizeReconnected } from '$lib/utils/restart-messages';
import { hostLabelOf } from '$lib/utils/host-name';
import { isViewProcess } from '$lib/types/desktop';

export function subscribeDesktopLifecycle(ctx: DesktopContext): (() => void)[] {
  const { updateProcess, removeProcess } = ctx;
  const unsubs: (() => void)[] = [];

  unsubs.push(
    on<{ host: string; stage: string; message: string }>('workspace:progress', (payload) => {
      // EVERY tab waiting on this host, not the first one found. The progress is the shared
      // connection bootstrap — one SSH handshake and one server deploy that all tabs on the
      // host are waiting behind — so showing it on an arbitrary one of them left the others
      // sitting on a bare "Connecting..." for the same work. That was invisible while tabs
      // shared a session and there was only ever one; now that each tab has its own, several
      // can wait on one bootstrap.
      for (const desktop of ctx.getDesktops()) {
        const pending = desktop.processes.filter((p) => {
          if (p.type !== 'powershell' || p.state !== 'running' || p.sessionId) return false;
          const sm = p.sessionManagerId ? sessionManagerStore.getSessionManager(p.sessionManagerId) : undefined;
          return sm && sm.connectionKind !== 'local' && sm.connectionUri === payload.host;
        });
        if (pending.length > 0) {
          flushSync(() => {
            for (const proc of pending) {
              updateProcess(desktop.id, proc.id, (p) => ({ ...p, connectionStatus: payload.message }));
            }
          });
        }
      }
    })
  );

  unsubs.push(
    on<{ sessionId: string }>('session:closed', (payload) => {
      for (const desktop of ctx.getDesktops()) {
        const p = desktop.processes.find((p) => p.sessionId === payload.sessionId);
        if (p) {
          // flushSync: removes a closed session from a WS handler — paint now.
          flushSync(() => {
            removeProcess(desktop.id, p.id);
          });
          return;
        }
      }
    })
  );

  unsubs.push(
    on<{ connectionKey: string; state: string }>('connection:stateChanged', (payload) => {
      if (payload.state === 'disconnected' || payload.state === 'failed') {
        flushSync(() => {
          for (const desktop of ctx.getDesktops()) {
            for (const p of desktop.processes) {
              // An agent process is a chat's view; its chat reports its own link.
              if (!isViewProcess(p) && p.state !== 'exited' && processConnectionKey(p) === payload.connectionKey) {
                updateProcess(desktop.id, p.id, (pp) => ({ ...pp, state: 'detached' }));
              }
            }
          }
        });
      }
    })
  );

  unsubs.push(
    on<{
      connectionKey: string;
      alive: { sessionId: string; host: string; type: string }[];
      lost: string[];
      exited: { sessionId: string; exitCode: number | null; type: string }[];
      // Deliberately not acted on here: a daemon restart is a casualty the reconnect's rebind
      // re-establishes (and restore reports), and an unverified session is left exactly as it is.
      // Only `lost` / `exited` are proven ends (SessionReconciler on the backend).
      restarted?: string[];
      unverified?: string[];
    }>('session:reconciled', (payload) => {
      const { connectionKey, alive, lost, exited } = payload;

      flushSync(() => {
        for (const entry of alive) {
          for (const desktop of ctx.getDesktops()) {
            const p = desktop.processes.find((p) => p.sessionId === entry.sessionId);
            if (p && p.state === 'detached') {
              updateProcess(desktop.id, p.id, (pp) => ({ ...pp, state: 'running' }));
            }
          }
        }
        for (const sessionId of lost) {
          for (const desktop of ctx.getDesktops()) {
            const p = desktop.processes.find((p) => p.sessionId === sessionId);
            if (p) updateProcess(desktop.id, p.id, (pp) => ({ ...pp, state: 'exited' }));
          }
        }
        for (const entry of exited) {
          for (const desktop of ctx.getDesktops()) {
            const p = desktop.processes.find((p) => p.sessionId === entry.sessionId);
            if (p) updateProcess(desktop.id, p.id, (pp) => ({ ...pp, state: 'exited', exitCode: entry.exitCode ?? undefined }));
          }
        }
      });

      const hostname = hostLabelOf(connectionKey);

      // Coalesced across hosts, each host a line: starting the app (or an upgrade) reconnects
      // six machines at once, and that is ONE event to the user however many it is to us.
      // Ungrouped it buried what they had actually done under six announcements; grouped by a
      // bare count it named only the last host.
      // Not for a host being upgraded live with nothing cut off: that reconnect is the upgrade, and its badge's
      // status is all it says (live-upgrade store).
      if (alive.length > 0 && !liveUpgradeStore.statusOf(connectionKey)) {
        notificationStore.showToast(
          'Reconnected',
          `Reconnected to ${hostname} \u2014 ${alive.length} ${alive.length === 1 ? 'session' : 'sessions'} restored`,
          'success',
          { demand: 'Outcome', groupKey: 'reconnect:restored', summarize: summarizeReconnected,
            member: { id: connectionKey, label: hostname, count: alive.length } }
        );
      }
      const lostAndExited = lost.length + exited.length;
      if (lostAndExited > 0) {
        // A lost session is not merely news: the user has to decide whether to restart that
        // work or let it go, so it stays until they say otherwise — and each host's loss is a
        // failure line of its own. Grouped separately from the successes: mixing them would
        // let a count of restorations hide a loss.
        notificationStore.showToast(
          'Session lost',
          `${lostAndExited} ${lostAndExited === 1 ? 'session' : 'sessions'} lost on ${hostname}`,
          'warning',
          { demand: 'Decide', groupKey: 'reconnect:lost', summarize: summarizeLost,
            member: { id: connectionKey, label: hostname, count: lostAndExited, failed: true } }
        );
      }
    })
  );

  return unsubs;
}

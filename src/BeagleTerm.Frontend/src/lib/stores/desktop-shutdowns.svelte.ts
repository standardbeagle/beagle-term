/**
 * Shutting desktops down, as the window shows it: each desktop's progress or reason (read by its row),
 * the question on screen, and the two acts. The sequence and the words are `desktop-shutdown.ts`'s.
 */
import { flushSync } from 'svelte';
import { tryRequest } from './rpc';
import { desktopStore } from './desktop.svelte';
import { connectionStore } from './connection.svelte';
import { notificationStore } from './notifications.svelte';
import { hostDesktopsStore } from './host-desktops.svelte';
import { onDesktopEdit } from './desktop-edits';
import { windowOverlayManager } from './overlay-manager.svelte';
import { AGENT_CHAT_KINDS } from './desktop-overlay.svelte';
import { processActivity } from './process-activity.svelte';
import { activityClock } from './activity-clock.svelte';
import { processTitle } from './process-title';
import { hostLabelOf } from '$lib/utils/host-name';
import { namedWithAgent } from '$lib/utils/tile-title';
import { whyText } from '$lib/utils/activity-why';
import {
  clearOutDesktops, confirmShutdownDesktop,
  type ShutdownActs, type ShutdownPhase, type ShutdownPreview, type ShutdownQuestion, type ShutdownTarget, type WorkRecord
} from '$lib/utils/desktop-shutdown';

/** Failures that say nothing about whether the host can be reached: trying is the way to find out. */
const NOT_ABOUT_REACH = new Set<string>(['AuthFailed', 'Cancelled', 'DetachedByUser']);

/**
 * A record by name, and what it is doing in the daemon's words. A tile's record carries the desktop process's id, an
 * inline terminal's the daemon's own; a chat's, its session.
 */
function describeWork({ id, kind }: WorkRecord): { name: string; detail: string } | null {
  const processes = desktopStore.desktops.flatMap((d) => d.processes);
  if (kind === 'chat') {
    for (const overlay of windowOverlayManager()?.overlayStates.values() ?? []) {
      const slot = AGENT_CHAT_KINDS.map((k) => overlay.findChat(k, id)).find((s) => !!s);
      const chat = slot?.processId ? processes.find((p) => p.id === slot.processId) : undefined;
      if (chat) return { name: processTitle(chat), detail: '' };
    }
  }
  const tile = processes.find((p) => p.id === id);
  const daemonId = tile?.daemonProcessId ?? id;
  const activity = processActivity.get(daemonId);
  const named = processActivity.nameOf(daemonId);
  if (!named && !tile) return null;
  return {
    name: named ? namedWithAgent(activity?.agent, named) : processTitle(tile!),
    detail: activity?.why ? whyText(activity.why, activityClock.now) : ''
  };
}

function createDesktopShutdowns() {
  let phases = $state.raw<Record<string, ShutdownPhase>>({});

  function setPhase(id: string, phase: ShutdownPhase | null): void {
    const { [id]: _, ...rest } = phases;
    phases = phase ? { ...rest, [id]: phase } : rest;
  }
  /** Asked one at a time: a host that fails to connect minutes later must not replace a question on screen. */
  let queue = $state<{ question: ShutdownQuestion; answer: (yes: boolean) => void }[]>([]);

  const isOpenTab = (id: string) => desktopStore.desktops.some((d) => d.id === id);

  const acts: ShutdownActs = {
    async preview({ id }) {
      const host = hostDesktopsStore.ownerOf(id)?.uri;
      const outcome = await tryRequest<ShutdownPreview>('desktop:shutdownPreview', host ? { id, host } : { id });
      return outcome.ok
        ? { ok: true, value: outcome.value }
        : { ok: false, code: outcome.error.code === 'backend' ? 'owner-unreachable' : 'failed', message: outcome.error.message };
    },
    shutdown(id, options) {
      const host = hostDesktopsStore.ownerOf(id)?.uri;
      return desktopStore.shutdownDesktop(id, host ? { ...options, host } : options);
    },
    ownerLabel(id) {
      const owner = hostDesktopsStore.ownerOf(id);
      return owner ? hostLabelOf(owner.key, owner.label) : null;
    },
    ask: (question) => new Promise<boolean>((resolve) => {
      queue = [...queue, { question, answer: resolve }];
      flushSync();
    }),
    isDown(key) {
      const state = connectionStore.getConnectionState(key);
      return state?.state === 'reconnecting'
        || (state?.state === 'failed' && !NOT_ABOUT_REACH.has(state.failureReason ?? ''));
    },
    hostLabel: (h) => hostLabelOf(h.key, h.label),
    describe: describeWork,
    report(target, phase) {
      // A desktop with a row says why it was kept there; an open tab has none.
      const toast = phase?.phase === 'kept' && isOpenTab(target.id);
      setPhase(target.id, phase?.phase === 'done' || toast ? null : phase);
      flushSync();
      if (phase?.phase === 'kept' && toast && !phase.quiet) {
        notificationStore.showToast(`Could not shut down “${target.name}”`, phase.message, 'error',
          { origin: { desktopId: target.id } });
      }
    }
  };

  // A desktop that went, or was opened and closed again since, has nothing left to explain.
  onDesktopEdit((e) => { if (e.kind !== 'renamed' && !busy(e.id) && phases[e.id]) setPhase(e.id, null); });

  const busy = (id: string) => {
    const p = phases[id]?.phase;
    return p === 'checking' || p === 'stopping';
  };

  /** Never left "shutting down…" by a fault: the row would refuse every later click. */
  async function guarded<T>(targets: readonly ShutdownTarget[], run: () => Promise<T>): Promise<T | undefined> {
    try {
      return await run();
    } catch (err) {
      console.error('[desktop-shutdown]', err);
      for (const t of targets) if (busy(t.id)) acts.report(t, { phase: 'kept', message: 'It could not be shut down.' });
      return undefined;
    }
  }

  return {
    get question(): ShutdownQuestion | null {
      return queue[0]?.question ?? null;
    },
    answer(yes: boolean): void {
      const asked = queue[0];
      queue = queue.slice(1);
      flushSync();
      asked?.answer(yes);
    },
    phaseOf: (id: string): ShutdownPhase | undefined => phases[id],
    isBusy: busy,
    async one(target: ShutdownTarget): Promise<boolean> {
      if (busy(target.id)) return false;
      return (await guarded([target], () => confirmShutdownDesktop(target, acts))) ?? false;
    },
    async several(targets: readonly ShutdownTarget[]): Promise<void> {
      const free = targets.filter((t) => !busy(t.id));
      const result = await guarded(free, () => clearOutDesktops(free, acts));
      if (!result || result.declined) return;
      const total = result.shutDown.length + result.kept.length;
      if (result.kept.length === 0) {
        notificationStore.showToast(`Shut down ${total} ${total === 1 ? 'desktop' : 'desktops'}`, result.shutDown.join(', '), 'success');
      } else {
        notificationStore.showToast(
          `Shut down ${result.shutDown.length} of ${total} desktops`,
          result.kept.map((k) => `Kept “${k.name}”: ${k.why}`).join('\n'),
          'warning'
        );
      }
    },
    /** Test seam. */
    reset() {
      phases = {};
      queue = [];
    }
  };
}

export const desktopShutdowns = createDesktopShutdowns();

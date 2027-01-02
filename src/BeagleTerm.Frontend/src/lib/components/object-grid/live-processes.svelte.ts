import { flushSync } from 'svelte';
import type { ObjectData } from '$lib/types';
import { send, on } from '$lib/stores/messages';
import { formatBytes } from '$lib/stores/transfer.svelte';
import { count } from '$lib/utils/formats.svelte';
import { processIdOf } from '$lib/utils/object-actions';

interface ProcessUpdateData {
  /** Null when the host will not disclose the process's CPU time. */
  cpuPercent: number | null;
  workingSet: number;
  threadCount: number;
  handleCount: number;
  lastUpdate: number;
}

function isProcessKind(kind: string): boolean {
  return kind === 'process' || kind === 'processEntry';
}

/** Live CPU and memory for the processes a table lists, sampled on the host that listed them. */
export function createLiveProcesses(table: {
  readonly objects: ObjectData[];
  producingSessionManagerId(): string | undefined;
}) {
  // Live process updates. The watch is THIS table's: its id is on every message, so two tables
  // watching at once neither read each other's numbers nor end each other's watch.
  const watchId = crypto.randomUUID();
  let processUpdates = $state<Map<number, ProcessUpdateData>>(new Map());
  // One poll's `process:updated` messages, applied together (see the handler). Plain: not rendered.
  const pendingProcessUpdates = new Map<number, ProcessUpdateData>();
  let processUpdateTimer: ReturnType<typeof setTimeout> | null = null;
  const PROCESS_UPDATE_BATCH_MS = 50;
  let watchedPids = $state<Set<number>>(new Set());
  let isWatching = $state(false);
  let watchError = $state<string | null>(null);
  // Plain, not $state: read in the unmount teardown, where signals show pre-batch values.
  let watchRequested = false;

  // Check if we have process objects
  const hasProcesses = $derived(table.objects.some(obj => isProcessKind(obj.kind)));

  // Get PIDs from process objects
  function getProcessPids(): number[] {
    return table.objects
      .filter(obj => isProcessKind(obj.kind))
      .map(processIdOf)
      .filter((pid): pid is number => pid !== null);
  }

  function stopWatchingLocally() {
    watchRequested = false;
    isWatching = false;
    watchedPids = new Set();
    processUpdates = new Map();
  }

  // Toggle live process watching
  function toggleWatching() {
    watchError = null;
    if (isWatching) {
      send('process:unwatch', { watchId });
      stopWatchingLocally();
    } else {
      const pids = getProcessPids();
      if (pids.length > 0) {
        // Sampled on the host that listed these pids: the same number names a different
        // process — or none — on any other machine, this one included.
        send('process:watch', { watchId, pids, sessionManagerId: table.producingSessionManagerId() });
        watchRequested = true;
        isWatching = true;
        watchedPids = new Set(pids);
      }
    }
  }

  function liveUpdate(obj: ObjectData): ProcessUpdateData | undefined {
    if (!isProcessKind(obj.kind)) return undefined;
    const pid = processIdOf(obj);
    return pid === null ? undefined : processUpdates.get(pid);
  }

  // Get live CPU value for a process
  function getLiveCpu(obj: ObjectData): string | null {
    const cpu = liveUpdate(obj)?.cpuPercent;
    return cpu == null ? null : count(cpu, 1);
  }

  function getLiveMemory(obj: ObjectData): string | null {
    const update = liveUpdate(obj);
    return update ? formatBytes(update.workingSet) : null;
  }

  // Check if a value was recently updated (within last 2 seconds)
  function isRecentlyUpdated(obj: ObjectData): boolean {
    const update = liveUpdate(obj);
    return update ? Date.now() - update.lastUpdate < 2000 : false;
  }

  /** Subscribes to this table's watch; the answer ends the subscriptions and the watch. */
  function start(): () => void {
    const unsubs: (() => void)[] = [];
    // Delayed work (the process-update batch); cleared on unmount.
    const cleanupTimers = new Set<ReturnType<typeof setTimeout>>();

    // Process metrics for THIS table's watch. Anything without our watchId is another table's,
    // or a PTY's `process:exited` (same message name, keyed by processId) — not ours.
    unsubs.push(on<{
      watchId?: string;
      pid: number;
      processName: string;
      cpuPercent: number | null;
      workingSet: number;
      threadCount: number;
      handleCount: number;
    }>('process:updated', (payload) => {
      if (payload.watchId !== watchId) return;
      // The host sends one message per watched pid per poll. Copying the whole map and flushing
      // the table for each was O(n) per message — O(n²) work every second for a listing of n
      // processes, for as long as Live was on. One poll's updates are applied together.
      pendingProcessUpdates.set(payload.pid, {
        cpuPercent: payload.cpuPercent,
        workingSet: payload.workingSet,
        threadCount: payload.threadCount,
        handleCount: payload.handleCount,
        lastUpdate: Date.now()
      });
      if (processUpdateTimer !== null) return;
      processUpdateTimer = setTimeout(() => {
        if (processUpdateTimer !== null) cleanupTimers.delete(processUpdateTimer);
        processUpdateTimer = null;
        if (pendingProcessUpdates.size === 0) return;
        const next = new Map(processUpdates);
        for (const [pid, update] of pendingProcessUpdates) next.set(pid, update);
        pendingProcessUpdates.clear();
        processUpdates = next;
        flushSync();
      }, PROCESS_UPDATE_BATCH_MS);
      cleanupTimers.add(processUpdateTimer);
    }));

    unsubs.push(on<{ watchId?: string; pid: number }>('process:exited', (payload) => {
      if (payload.watchId !== watchId) return;
      pendingProcessUpdates.delete(payload.pid);
      processUpdates = new Map([...processUpdates].filter(([pid]) => pid !== payload.pid));
      watchedPids = new Set([...watchedPids].filter(p => p !== payload.pid));
      if (watchedPids.size === 0) isWatching = false; // the backend ends a watch with nothing left
      flushSync();
    }));

    // The host stopped answering, or cannot sample at all: say so instead of a frozen "Live".
    unsubs.push(on<{ watchId?: string; error: string }>('process:watchError', (payload) => {
      if (payload.watchId !== watchId) return;
      stopWatchingLocally();
      watchError = payload.error;
      flushSync();
    }));

    return () => {
      unsubs.forEach(u => u());
      cleanupTimers.forEach(id => clearTimeout(id));
      cleanupTimers.clear();
      processUpdateTimer = null;
      pendingProcessUpdates.clear();
      // End this table's watch — and only this table's.
      if (watchRequested) send('process:unwatch', { watchId });
    };
  }

  return {
    get hasProcesses() { return hasProcesses; },
    get isWatching() { return isWatching; },
    get watchError() { return watchError; },
    get watchedCount() { return watchedPids.size; },
    start, toggleWatching, getLiveCpu, getLiveMemory, isRecentlyUpdated
  };
}

export type LiveProcesses = ReturnType<typeof createLiveProcesses>;

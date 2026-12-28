/**
 * Where the app is in its own update lifecycle. The backend's UpdateService owns the answer (it
 * schedules the checks, holds the downloaded package and does the swap); this store remembers the
 * latest `update:state` and sends the user's three requests. Nothing is applied without an
 * explicit `apply`. Programs in the local terminals keep running, unless `endsSessions` says otherwise.
 */
import { flushSync } from 'svelte';
import { on, send, onConnectionChange } from './messages';
import { notificationStore } from './notifications.svelte';
import { ENDS_SESSIONS_QUESTION } from '$lib/utils/app-menu';

export type UpdatePhase = 'disabled' | 'idle' | 'checking' | 'available' | 'downloading' | 'ready' | 'error';

export interface UpdateState {
  phase: UpdatePhase;
  currentVersion: string;
  availableVersion?: string | null;
  notes?: string | null;
  sizeBytes?: number;
  progress?: number;
  error?: string | null;
  lastCheckedAt?: string | null;
  /** Set when this install cannot update itself (Linux, macOS): the command that upgrades it in place. */
  manualUpgradeCommand?: string | null;
  /** Whether restarting to update ends the local sessions: their server runs from the folder that is replaced. */
  endsSessions?: boolean;
  /** The version the last restart was to put in and did not. */
  notInstalled?: string | null;
}

const PHASES = new Set<string>(['disabled', 'idle', 'checking', 'available', 'downloading', 'ready', 'error']);

function createUpdateStore() {
  let state = $state<UpdateState>({ phase: 'disabled', currentVersion: '' });
  let announced: string | null = null;
  let toldNotInstalled = false;
  /** A restart was asked for while nothing was to end by it; the backend answers only when that has changed. */
  let pressed = false;
  let unsubs: Array<() => void> = [];

  function apply(payload: Partial<UpdateState>) {
    // An unknown phase is no information: keep what we had rather than render a guess.
    if (!payload.phase || !PHASES.has(payload.phase)) return;
    state = { ...state, ...payload, phase: payload.phase } as UpdateState;
    flushSync();

    if (pressed && state.phase === 'ready' && state.endsSessions) {
      pressed = false;
      if (confirm(ENDS_SESSIONS_QUESTION)) restart();
    }

    if (state.notInstalled && !toldNotInstalled) {
      toldNotInstalled = true;
      notificationStore.showToast(
        'The update was not installed',
        `BeagleTerm ${state.notInstalled} could not replace the running version: a program or a terminal is using its folder. `
          + 'Close it and try again, or run the installer.',
        'warning'
      );
    }

    // Tell the user once per version, on the surface they already watch.
    if (state.phase === 'available' && state.availableVersion && announced !== state.availableVersion) {
      announced = state.availableVersion;
      notificationStore.showToast(
        'Update available',
        state.manualUpgradeCommand
          ? `BeagleTerm ${state.availableVersion} is available. Run the installer again to upgrade.`
          : `BeagleTerm ${state.availableVersion} is ready to download.`,
        'info'
      );
    }
  }

  /** Says whether the user was asked about ending local sessions; without that the backend ends none. */
  function restart() {
    pressed = !state.endsSessions;
    send('update:apply', { endsSessions: !!state.endsSessions });
  }

  return {
    get state() {
      return state;
    },
    /** Whether the UI should offer anything at all. */
    get visible() {
      return state.phase === 'available' || state.phase === 'downloading' || state.phase === 'ready';
    },
    check: () => send('update:check', {}),
    /** Whether the user upgrades by running a command (no in-app download). */
    get manual() {
      return !!state.manualUpgradeCommand;
    },
    download: () => send('update:download', {}),
    /** Call it after asking when `state.endsSessions`. */
    apply: restart,
    start() {
      if (unsubs.length) return;
      unsubs = [
        on<Partial<UpdateState>>('update:state', apply),
        // The service outlives a page reload; ask again so a fresh page learns what it missed.
        onConnectionChange((c) => {
          if (c.status === 'connected') send('update:get', {});
        })
      ];
    },
    stop() {
      for (const u of unsubs) u();
      unsubs = [];
    },
    /** Test seam. */
    apply_: apply,
    reset() {
      state = { phase: 'disabled', currentVersion: '' };
      announced = null;
      toldNotInstalled = false;
      pressed = false;
    }
  };
}

export const updateStore = createUpdateStore();
updateStore.start();

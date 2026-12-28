/**
 * What the restore pipeline could not do, and what the user can do about it.
 *
 * Restore is a tree of requests — `desktop:restore`, then per process `sm:connect`, then per
 * recorded attachment a list/verify and an attach. Every one of them can be answered with
 * silence, and until this store existed silence had no surface at all: the root request had no
 * deadline and no retry, so a lost `desktop:restored` left a blank window with a *connected*
 * status bar; a failed `sm:connect` became placeholder text inside a disabled textarea; and a
 * list that timed out was indistinguishable from a list that said "gone".
 *
 * Three separable things live here because they answer the same question ("what is broken, and
 * what is the button?") at three scales:
 *
 *  - the BOOTSTRAP phase — did the layout itself arrive;
 *  - per-PROCESS connect failures — a tab whose runspace never came up;
 *  - VERIFY failures — a recorded attachment we could not prove alive or dead. Per contract C2
 *    these never delete anything: "could not verify" keeps the record and offers a retry.
 *
 * Nothing here is persisted. It describes this page's attempt to come back, and a reload starts
 * that attempt again.
 */

import type { HostSetup } from './connection.svelte';

/** How far the initial `desktop:restore` got. */
export type BootstrapPhase = 'idle' | 'loading' | 'ready' | 'failed';

export interface VerifyFailure {
  /** Stable id so a marker can be dismissed. */
  id: string;
  /** The desktop whose attachments could not be verified, when it is known. */
  desktopId?: string;
  /** The tile it is about, when it is about one: closing the tile ends the report. */
  processId?: string;
  sessionManagerId: string;
  /** What could not be verified, in the user's words — "terminals", "/acp agent chats". */
  what: string;
  message: string;
  retry: () => void;
}

export interface ConnectFailure {
  processId: string;
  desktopId: string;
  message: string;
  /** What the host needs, when the backend could say (a card with the command instead of a bare retry). */
  setup?: HostSetup;
  /** The host's name for that card. */
  host?: string;
  /** `byUser`: somebody pressed Retry, so a host they had disconnected is connected again (user-open.ts). */
  retry: (byUser?: boolean) => void;
}

/**
 * Bounded, because a page that reconnects in a loop against a wedged host reports one failure per
 * attempt per attachment and would otherwise grow without limit for the life of the tab. Oldest
 * first: the newest failure is the one describing the state the user is in now.
 */
const MAX_VERIFY_FAILURES = 20;

function createRestoreStatusStore() {
  let phase = $state<BootstrapPhase>('idle');
  let attempt = $state(0);
  let error = $state<string | null>(null);
  let verifyFailures = $state<VerifyFailure[]>([]);
  let connectFailures = $state<Map<string, ConnectFailure>>(new Map());

  /** Set by the bootstrap so the empty state's Retry button can re-run it. */
  let retryBootstrap: (() => void) | null = null;

  return {
    get phase() {
      return phase;
    },
    /** 1-based attempt counter, so "Retrying (2 of 3)…" can be shown without a second signal. */
    get attempt() {
      return attempt;
    },
    get error() {
      return error;
    },
    get verifyFailures() {
      return verifyFailures;
    },

    /** True while the layout has never arrived — what an empty desktop area must distinguish. */
    get isBootstrapFailed() {
      return phase === 'failed';
    },

    beginBootstrap(retry: () => void) {
      retryBootstrap = retry;
      phase = 'loading';
      attempt = 1;
      error = null;
    },

    /** A retry of the root request is in flight; keeps the surface in `loading`. */
    noteBootstrapAttempt(n: number) {
      attempt = n;
      phase = 'loading';
    },

    bootstrapSucceeded() {
      phase = 'ready';
      error = null;
    },

    bootstrapFailed(message: string) {
      phase = 'failed';
      error = message;
    },

    /** Re-runs the bootstrap. No-op when nothing registered one (tests, or before initialize). */
    retry() {
      const retryFn = retryBootstrap;
      if (!retryFn) return;
      phase = 'loading';
      error = null;
      retryFn();
    },

    /**
     * A recorded attachment could not be verified. The records are KEPT — this is the surface
     * that says so and offers another attempt (contract C2).
     */
    reportVerifyFailure(input: Omit<VerifyFailure, 'id'>): string {
      const id = crypto.randomUUID();
      const next = [...verifyFailures, { ...input, id }];
      verifyFailures = next.length > MAX_VERIFY_FAILURES
        ? next.slice(next.length - MAX_VERIFY_FAILURES)
        : next;
      return id;
    },

    dismissVerifyFailure(id: string) {
      verifyFailures = verifyFailures.filter((f) => f.id !== id);
    },

    /** Drops every failure recorded against a session manager — it answered, so they are stale. */
    clearVerifyFailures(sessionManagerId: string) {
      if (!verifyFailures.some((f) => f.sessionManagerId === sessionManagerId)) return;
      verifyFailures = verifyFailures.filter((f) => f.sessionManagerId !== sessionManagerId);
    },

    clearVerifyFailureOf(processId: string) {
      if (!verifyFailures.some((f) => f.processId === processId)) return;
      verifyFailures = verifyFailures.filter((f) => f.processId !== processId);
    },

    /** Re-runs one verification and drops its entry — the retry replaces the report. */
    retryVerify(id: string) {
      const entry = verifyFailures.find((f) => f.id === id);
      if (!entry) return;
      verifyFailures = verifyFailures.filter((f) => f.id !== id);
      entry.retry();
    },

    connectFailure(processId: string): ConnectFailure | undefined {
      return connectFailures.get(processId);
    },

    reportConnectFailure(input: ConnectFailure) {
      const next = new Map(connectFailures);
      next.set(input.processId, input);
      connectFailures = next;
    },

    clearConnectFailure(processId: string) {
      if (!connectFailures.has(processId)) return;
      const next = new Map(connectFailures);
      next.delete(processId);
      connectFailures = next;
    },

    /** Re-runs a process's `sm:connect` under the same session key and clears the marker. */
    retryConnect(processId: string, byUser = false) {
      const entry = connectFailures.get(processId);
      if (!entry) return;
      this.clearConnectFailure(processId);
      entry.retry(byUser);
    },

    reset() {
      phase = 'idle';
      attempt = 0;
      error = null;
      verifyFailures = [];
      connectFailures = new Map();
      retryBootstrap = null;
    }
  };
}

export const restoreStatus = createRestoreStatusStore();

/**
 * `pty:unverified` — the pane whose remote session could not be VERIFIED.
 *
 * The daemon-side session is very likely still running: the GUI's transport either had its
 * re-attach REFUSED after a bridge loss, or exhausted its reconnect budget. Neither is an exit,
 * and routing it to `pty:exited` would be the older, worse bug — an exit DELETES the record,
 * removes the tile and reaps the session (see `PtyEventCoordinator.WireSessionUnverified`).
 *
 * So this freezes, it never removes. The tile stays, the scrollback stays, the layout record
 * stays (no `desktop:forgetAttachment`), and the process drops to `detached` — the same state a
 * deliberate `pty:detach` produces, meaning "not live in THIS client", not "gone". The
 * interruption store carries the reason to `PaneInterruptionMarker`, which is where the user
 * finds out and where Retry lives.
 *
 * Thawing is on EVIDENCE, never on optimism: a Retry that painted the pane live before the
 * daemon answered would be the same lie the silence was. Output (`pty:output` / `pty:richOutput`),
 * a fresh `pty:created`, or a `pty:foregrounded` are each proof the session is reachable again.
 *
 * Lives outside `desktop.svelte.ts` on purpose (`.claude/rules/god-objects`): that store is on
 * the watch list and this is a self-contained subscription set.
 */
import { flushSync } from 'svelte';
import { on } from '$lib/stores/messages';
import { tryRequest } from '$lib/stores/rpc';
import { interruptions } from '$lib/stores/interruptions.svelte';
import { processConnectionKey } from '$lib/stores/connection.svelte';
import type { DesktopContext } from './desktop-shared';

export interface PtyUnverifiedPayload {
  sessionId: string;
  reason: string;
}

/** The transport's words for a session another client took (`WorkspacePtyTransport`). */
const DISPLACED = /taken over/i;

export function createPtyUnverified(ctx: DesktopContext) {
  /**
   * Only the sessions THIS module froze. Thawing anything else would resurrect a process that a
   * deliberate `pty:detach` or a background put into the same state.
   */
  const frozen = new Set<string>();

  /**
   * Mirrors the `pty:exited` lookup in `desktop.svelte.ts`: scan every desktop for the process
   * bound to this pty-space session id. Deliberately NOT filtered on `type === 'pty'` — a remote
   * PowerShell tab opened through `workspace:openTab` is bound in the same id space and loses its
   * link the same way.
   */
  function find(sessionId: string) {
    for (const desktop of ctx.getDesktops()) {
      const proc = desktop.processes.find((p) => p.sessionId === sessionId);
      if (proc) return { desktopId: desktop.id, proc };
    }
    return undefined;
  }

  /**
   * Re-issues the ATTACH for a frozen session, and thaws only if the daemon hands it back.
   *
   * This used to send `pty:foreground`, which was the wrong request for the only state it is ever
   * called from: foreground resolves a session that is already live and cannot make a transport
   * re-run its `session.attach`. Both freeze causes — reconnect exhausted, and an attach the
   * daemon refused — are exactly the ones where no further `BridgeReconnected` will arrive, so
   * Retry did nothing and the pane stayed frozen forever.
   *
   * `pty:reattach` is correlated (`.claude/rules/correlation-ids`): a deadline on SILENCE that the
   * GUI's `rpc:progress` heartbeat restarts, so a slow reconnect is not reported as a dead one,
   * and a lost reply fails instead of hanging. The GUI budgets its own attempt at 30 s; this
   * allows for that plus the round trip.
   *
   * A refusal is not an exit — the backend re-reports `pty:unverified`, which re-freezes — so the
   * failure path deliberately does nothing here beyond leaving the marker where it is.
   */
  async function retry(sessionId: string) {
    const outcome = await tryRequest<{ sessionId?: string }>(
      'pty:reattach',
      { sessionId },
      {
        resultTypes: ['pty:reattached'],
        errorTypes: ['pty:reattach:error'],
        timeoutMs: 35_000
      }
    );

    // Thaw on EVIDENCE only. `pty:reattached` is the daemon having handed the session back;
    // painting the pane live before that reply would be the same lie the silence was.
    if (outcome.ok) thaw(sessionId);
  }

  function freeze(sessionId: string, reason: string) {
    const match = find(sessionId);
    if (!match) return;
    if (frozen.has(sessionId)) return;
    frozen.add(sessionId);

    // The pane only LOOKS frozen once the casualty is shown: most of these recover on the first
    // quiet retry, and a pane that flashed "Unverified" for a second each time was the noise.
    const paintFrozen = () => {
      if (!frozen.has(sessionId)) return;
      const current = find(sessionId);
      if (!current) return;
      ctx.updateProcess(current.desktopId, current.proc.id, (p) => ({
        ...p,
        state: 'detached',
        connectionStatus: 'Unverified — could not confirm this session is still attached'
      }));
      // Mutated from a WebSocket handler or a timer, outside Svelte's event flow: paint now
      // (`.claude/rules/flush-sync` — bare call after the write, so it also holds in tests).
      flushSync();
    };

    interruptions.report({
      sessionManagerId: match.proc.sessionManagerId ?? '',
      connectionKey: processConnectionKey(match.proc),
      sessionIds: [sessionId],
      reason: 'unverified',
      what: match.proc.type === 'pty' ? 'terminal' : 'session',
      detail: reason,
      // No `retire`. The record is NOT proof of death — the session may well be running — and
      // retiring it would be exactly the `desktop:forgetAttachment` this whole path exists to
      // avoid. Dismiss hides the marker; the layout record survives the reload.
      // `retry` never rejects (`tryRequest` settles to an outcome), so the marker can fire and
      // forget it while the quiet recovery awaits it.
      retry: () => retry(sessionId),
      // A displaced session is a verdict, not a blip: retrying would only be refused again.
      recoverQuietly: !DISPLACED.test(reason),
      onSurface: paintFrozen
    });
  }

  /** Proof of life: unfreeze, drop the marker, restore the tile to running. */
  function thaw(sessionId: string) {
    if (!frozen.delete(sessionId)) return;
    const match = find(sessionId);
    if (match) {
      ctx.updateProcess(match.desktopId, match.proc.id, (p) => ({
        ...p,
        state: p.state === 'detached' ? 'running' : p.state,
        connectionStatus: undefined
      }));
      // Same rule as paintFrozen.
      flushSync();
    }
    interruptions.clearSession(sessionId);
  }

  function subscribe(): (() => void)[] {
    const unsubs: (() => void)[] = [];

    unsubs.push(
      on<PtyUnverifiedPayload>('pty:unverified', (payload) => {
        if (!payload?.sessionId) return;
        freeze(payload.sessionId, payload.reason ?? 'the connection could not be verified');
      })
    );

    // Evidence the session is reachable again. Output is the strongest of the three — bytes
    // came back — and the other two are the attach itself answering.
    for (const type of [
      'pty:output',
      'pty:richOutput',
      'pty:created',
      'pty:foregrounded',
      // Not only ours: a `pty:reattached` for a session this store froze is proof of life
      // whoever asked for it, so the pane thaws even if the requester's promise was dropped.
      'pty:reattached'
    ]) {
      unsubs.push(
        on<{ sessionId?: string }>(type, (payload) => {
          if (payload?.sessionId) thaw(payload.sessionId);
        })
      );
    }

    return unsubs;
  }

  return {
    subscribe,
    retry,
    /** Test seam / pane query: is this session currently frozen by an unverified report? */
    isFrozen: (sessionId: string) => frozen.has(sessionId),
    /** Test seam: dropped on store re-initialize so a fresh page starts with nothing frozen. */
    reset: () => frozen.clear()
  };
}

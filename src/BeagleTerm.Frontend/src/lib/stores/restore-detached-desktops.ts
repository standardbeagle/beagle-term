/**
 * What this page knows of its detached desktops: the live bindings it still holds for those it detached itself (a
 * reattach rebinds to them), and the record of every one, from which the work a stop cut off is restarted when its
 * host comes up (detached-restart.ts).
 */
import { send, on } from '$lib/stores/messages';
import { processConnectionKey } from '$lib/stores/connection.svelte';
import { connectionKindFromString } from '$lib/utils/connection';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import { processStore } from '$lib/stores/process.svelte';
import type { Desktop } from '$lib/types/desktop';
import { verifyRecords, type RestoreVerdicts } from './restore-verdict';
import { restartInlinePty, resumeInlinePty } from './inline-pty-restart';
import { createDetachedRestart, type DetachedDesktopWire, type DetachedProcessWire } from './detached-restart';
import type { RestoreDeps } from './desktop-restore';
import type { RestoreWork } from './restore-work';
import { processRestoresAgents } from './restore-agents';

/** The live bindings a detached desktop's processes had when their tab went away. */
export interface DetachedProcessBinding {
  sessionId?: string;
  sessionManagerId?: string;
  /** A desktop-level PTY tile — its session is verified or spawned, never a PowerShell runspace. */
  pty?: boolean;
  /**
   * A legacy desktop-level PTY tile: restored from a record with no daemon process to verify and
   * no args to spawn (see renderRestoredLayout). It has no session to lose, so it must not turn a
   * warm reattach cold, and there is nothing to bring back.
   */
  inert?: boolean;
}

export type DetachedDesktops = ReturnType<typeof createDetachedDesktops>;

export function createDetachedDesktops(deps: RestoreDeps, { work }: { work: RestoreWork }) {
  const { ctx } = deps;
  const { lifetime, listRequest } = work;

  /** The connection key of a recorded host, the same way for a tab and for a detached desktop's process. */
  const recordedHostKey = (source: { kind?: string | null; uri?: string | null } | undefined) =>
    processConnectionKey({ source: source?.kind ? { kind: source.kind, uri: source.uri ?? undefined } : undefined });

  /**
   * What a stop or replace cut off on a detached desktop, restarted when its host comes up for this page
   * (detached-restart.ts). The daemon's ledger decides; this only asks and spawns.
   */
  const detachedRestart = createDetachedRestart({
    connect: (_desktopId, p: DetachedProcessWire) => {
      const remote = !!(p.sourceKind && p.sourceKind !== 'local' && p.sourceUri);
      const kind = remote ? connectionKindFromString(p.sourceKind!) : 'local';
      const key = p.sessionKey ?? p.id;
      const connect = p.connectionProfileId
        ? sessionManagerStore.createSessionManager(kind, remote ? p.sourceUri! : null, undefined, key, { profileId: p.connectionProfileId })
        : sessionManagerStore.createSessionManager(kind, remote ? p.sourceUri! : null, undefined, key);
      const born = lifetime();
      return connect.then((r) => (born === lifetime() ? r.sessionManagerId ?? null : null));
    },
    list: (sessionManagerId, records) => new Promise((resolve) => {
      listRequest<{ verdicts?: RestoreVerdicts; resumable?: unknown; continuable?: unknown }>(
        'sm:list-processes', 'sm:processes', ['sm:error'],
        { sessionManagerId, verify: verifyRecords(records.map((r) => ({ id: r.sessionId, daemonInstanceId: r.daemonInstanceId }))) },
        sessionManagerId, (outcome) => resolve(outcome.ok ? outcome.value : null));
    }),
    restart: (rec, sessionManagerId, spawn) => restartInlinePty({
      rules: () => deps.resumeRules?.() ?? [],
      spawn: (_owner, label, info) => spawn(label, info),
      ...(deps.restartCwd ? { cwd: deps.restartCwd } : {})
    }, '', rec, sessionManagerId),
    resume: (cmd, sessionManagerId, continueOf, spawn) =>
      resumeInlinePty({ spawn: (_owner, label, info) => spawn(label, info) }, '', cmd, sessionManagerId, continueOf),
    spawn: (desktopId, ownerProcessId, sessionManagerId) => (info, onSpawned) => {
      const command = info.command ?? '';
      if (!command) return false;
      const correlationId = processStore.spawnProcess(sessionManagerId, command, 120, 32, info.args, true, info.cwd,
        undefined, { desktopId, ownerProcessId, executionId: `detached-restart:${info.continueOf ?? command}` }, info.continueOf);
      let timer: ReturnType<typeof setTimeout> | undefined;
      const unsub = on<{ correlationId?: string; processId?: string; daemonInstanceId?: string; command?: string; args?: string[]; cwd?: string }>(
        'process:spawned', (payload) => {
          if (payload.correlationId !== correlationId || !payload.processId) return;
          unsub();
          if (timer) clearTimeout(timer);
          onSpawned({
            processId: payload.processId,
            daemonInstanceId: payload.daemonInstanceId ?? sessionManagerStore.getSessionManager(sessionManagerId)?.daemonInstanceId,
            command: payload.command ?? command,
            args: payload.args ?? info.args,
            ...(payload.cwd ?? info.cwd ? { cwd: payload.cwd ?? info.cwd } : {})
          });
        });
      timer = setTimeout(unsub, 60_000);
      return true;
    },
    moveRecord: (desktopId, lost, ownerProcessId, spawned) => {
      const owner = detachedOwner(desktopId, ownerProcessId);
      send('desktop:recordAttachment', {
        desktopId, id: spawned.processId, kind: 'pty', ownerProcessId, command: lost.command,
        sourceKind: owner?.sourceKind ?? undefined, sourceUri: owner?.sourceUri ?? undefined,
        daemonInstanceId: spawned.daemonInstanceId,
        payload: { ...(spawned.cwd ? { cwd: spawned.cwd } : {}), argv: [spawned.command, ...spawned.args] }
      });
      send('desktop:forgetAttachment', { id: lost.sessionId, reason: 'continued' });
      // A desktop this page detached itself held the lost terminal's block: its reattach comes back cold, so it
      // attaches to the restart instead of showing the block that died.
      forgetDetached(desktopId);
    },
    keyOf: (p) => recordedHostKey({ kind: p.sourceKind, uri: p.sourceUri }),
    log: (message) => console.info(message)
  });

  let detachedWire: DetachedDesktopWire[] = [];
  const detachedOwner = (desktopId: string, processId: string) =>
    detachedWire.find((d) => d.id === desktopId)?.processes?.find((p) => p.id === processId);

  /**
   * desktopId → processId → what that process was bound to when its tab was detached IN THIS
   * PAGE. Consumed by the reattach path; a reload empties it, which is exactly when the cold
   * path is right.
   */
  const detachedBindings = new Map<string, Map<string, DetachedProcessBinding>>();
  /** Those of them another window closed or reopened: their bindings say what to stop, not what to rebind. */
  const changedElsewhere = new Set<string>();

  /** A layout reply was rendered: the detached desktops whose cut-off terminals come back when their host comes up. */
  function noteListed(allDesktops: any[], only?: string) {
    detachedWire = only
      ? detachedWire.filter((d) => d.id !== only || allDesktops.some((x: any) => x.id === only && !!x.detachedAt))
      : allDesktops.filter((d: any) => !!d.detachedAt);
    detachedRestart.setDetached(detachedWire);
  }

  /** The desktop, detached before this page loaded, whose record has the /claude chat on a daemon process. */
  function detachedWithClaudeChat(chatId: string): { desktopId: string; processId: string } | undefined {
    for (const d of detachedWire) {
      const chat = d.processes?.find((p) => p.type === 'agent' && p.command === 'claude' && p.sessionKey === chatId);
      if (chat && ctx.getDetachedDesktops().some((x) => x.id === d.id)) return { desktopId: d.id, processId: chat.id };
    }
    return undefined;
  }

  /**
   * Records a desktop's live process bindings as its tab is detached.
   *
   * Inert means a legacy tile, classified by what its RECORD can prove — the same test restore uses
   * for "will this process bring its own agents back" — never by "has no session yet". A tile still
   * mid-verify or mid-spawn when its tab closed has no session manager either, and calling it inert
   * made a same-page reattach skip it: a blank tile until reload, its agent chats neither queued nor
   * reported.
   */
  function rememberDetached(desktop: Desktop) {
    const bindings = new Map<string, DetachedProcessBinding>();
    for (const p of desktop.processes) {
      bindings.set(p.id, {
        sessionId: p.sessionId,
        sessionManagerId: p.sessionManagerId,
        pty: p.type === 'pty',
        inert: p.type === 'pty' && !processRestoresAgents(p)
      });
    }
    detachedBindings.set(desktop.id, bindings);
    changedElsewhere.delete(desktop.id);
  }

  /** Another window closed or reopened it: this page's next reattach of it reads the whole record. */
  function noteChangedElsewhere(desktopId: string) {
    changedElsewhere.add(desktopId);
  }

  /** Drops a detached desktop's remembered bindings — it was shut down, or reattached cold. */
  function forgetDetached(desktopId: string) {
    detachedBindings.delete(desktopId);
  }

  function shutdownBindings(desktopId: string) {
    return Array.from(detachedBindings.get(desktopId) ?? [], ([id, binding]) => ({
      id, sessionId: binding.sessionId, sessionManagerId: binding.sessionManagerId
    }));
  }

  /**
   * The bindings a reattach can rebind to, if every one of them is still backed by a connected
   * session manager. A partial answer is no answer: rebinding half a desktop and cold-starting
   * the rest would run the two paths against one process list.
   *
   * Two exceptions, both desktop-level PTY tiles, neither of which makes the answer partial: a
   * legacy (inert) tile has nothing to bind, and a tile whose verify or spawn was still in flight
   * when its tab closed has no session manager YET — `rebindWarm` brings it back the way a cold
   * restore would, on its own. A PowerShell process with no session id is different: its tab was
   * closed between the connect and `session:created`, whose reply then had no tab to land on, so
   * a warm rebind would restore it with input disabled for good. That desktop goes cold.
   *
   * So does one another window closed or reopened: that window may have started terminals or opened panels on it that this page
   * never held, and only the cold path reads the whole record.
   */
  function takeWarmBindings(desktopId: string): Map<string, DetachedProcessBinding> | undefined {
    const bindings = detachedBindings.get(desktopId);
    if (!bindings) return undefined;
    detachedBindings.delete(desktopId);
    if (changedElsewhere.delete(desktopId)) return undefined;
    for (const b of bindings.values()) {
      if (b.inert) continue;
      if (b.pty && !b.sessionManagerId) continue;
      if (!b.sessionManagerId) return undefined;
      if (!b.pty && !b.sessionId) return undefined;
      if (sessionManagerStore.getSessionManager(b.sessionManagerId)?.state !== 'connected') {
        return undefined;
      }
    }
    return bindings;
  }

  return {
    recordedHostKey,
    hostUp: detachedRestart.hostUp,
    noteListed,
    detachedWithClaudeChat,
    rememberDetached,
    noteChangedElsewhere,
    forgetDetached,
    shutdownBindings,
    takeWarmBindings,
    /** The session managers the bindings name are gone: a reattach reads the whole record. */
    clearBindings: () => detachedBindings.clear()
  };
}

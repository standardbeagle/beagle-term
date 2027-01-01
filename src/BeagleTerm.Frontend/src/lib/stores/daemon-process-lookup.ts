/**
 * Where a daemon process, a session or a chat is in this page: the one search behind a notification's target, a task's
 * "Open worker", the look the page reports and the dock's Unplaced rule.
 */
import type { DesktopContext } from './desktop-shared';
import type { DesktopMembership } from './desktop-membership';
import type { ProcessRuntime } from './process-runtime';
import type { DaemonProcessLocation } from './process-attention';
import {
  resolveNotificationTarget as resolveTarget, type NotificationTarget, type NotificationTargetDeps
} from './notification-target';
import type { FrontendNotification } from '$lib/types/notification-types';
import { consoleStore } from '$lib/stores/console.svelte';
import { findSessionProcess } from '$lib/utils/object-actions';
import type { ExecutionTarget } from '$lib/stores/execution-actions.svelte';

export interface DaemonProcessLookupDeps {
  ctx: DesktopContext;
  membership: DesktopMembership;
  runtime: ProcessRuntime;
  /** A detached desktop of an earlier page that has the /claude chat on a daemon process (desktop-restore.ts). */
  detachedWithClaudeChat(daemonProcessId: string): { desktopId: string; processId: string } | undefined;
  /** The tab a command typed now is for (execution-actions). */
  captureTarget(): ExecutionTarget | null | undefined;
}

export function createDaemonProcessLookup(deps: DaemonProcessLookupDeps) {
  const { ctx, membership, runtime } = deps;

  /**
   * A daemon process wherever it is: a tile (on a tab or a detached desktop), or the live terminal
   * of a running block, which belongs to the process that holds the block.
   */
  function findDaemonProcessOwner(daemonProcessId: string):
    { desktopId: string; processId: string; detached: boolean; label: string; executionId?: string } | undefined {
    if (!daemonProcessId) return undefined;
    const tile = membership.find((p) => (p.daemonProcessId ?? p.id) === daemonProcessId);
    if (tile) return { desktopId: tile.desktopId, processId: tile.process.id, detached: tile.detached, label: tile.process.name };
    for (const [processId, state] of ctx.processStateEntries()) {
      const block = state.executions.find((e) => !e.endTime && (runtime.liveSession(e.id) === daemonProcessId
        || e.outputs.some((o) => o.type === 'pty' && o.attachSessionId === daemonProcessId)));
      if (!block) continue;
      const owner = membership.ownerOf(processId);
      if (!owner) return undefined;
      return { desktopId: owner.desktopId, processId, detached: owner.detached, label: block.command || 'A terminal', executionId: block.id };
    }
    return undefined;
  }

  /**
   * The daemon processes one pane shows: a tile's own terminal, and the live terminals of the blocks
   * running in it (a program run from the command bar). The reverse of `findDaemonProcessOwner`, for
   * the look the page reports (process-look.svelte.ts).
   */
  function daemonProcessesInPane(desktopId: string, processId: string): string[] {
    const desktop = ctx.getDesktops().find((d) => d.id === desktopId);
    const tile = desktop?.processes.find((p) => p.id === processId);
    if (!tile) return [];
    const out = new Set<string>();
    if (tile.daemonProcessId) out.add(tile.daemonProcessId);
    for (const e of ctx.getProcessState(processId)?.executions ?? []) {
      if (e.endTime) continue;
      const live = runtime.liveSession(e.id);
      if (live) out.add(live);
      for (const o of e.outputs) if (o.type === 'pty' && o.attachSessionId) out.add(o.attachSessionId);
    }
    return [...out];
  }

  /**
   * Where a daemon process is showing in this page right now — its tile (a desktop process), or
   * the block whose live terminal it is — on an open desktop. Undefined when nothing on the page
   * shows it. A task's "Open worker" goes here (tasks.svelte.ts `workerKey`).
   */
  function locateDaemonProcessPane(daemonProcessId: string):
    { desktopId: string; processId: string; executionId?: string } | undefined {
    const found = findDaemonProcessOwner(daemonProcessId);
    if (!found || found.detached) return undefined;
    return { desktopId: found.desktopId, processId: found.processId, executionId: found.executionId };
  }

  /** The DETACHED desktop holding a daemon process, when one does: reattaching it is how to see the process. */
  function detachedDesktopShowing(daemonProcessId: string): { desktopId: string; name: string } | undefined {
    const found = findDaemonProcessOwner(daemonProcessId);
    const entry = found?.detached ? ctx.getDetachedDesktops().find((d) => d.id === found.desktopId) : undefined;
    return entry ? { desktopId: entry.id, name: entry.name } : undefined;
  }

  /** The desktop, open or detached, that has the /claude chat on a daemon process. */
  function locateClaudeChat(daemonProcessId: string): { desktopId: string; processId: string; detached: boolean } | undefined {
    const found = membership.find((p) => p.type === 'agent' && p.agentKind === 'claude' && p.agentChatId === daemonProcessId);
    if (found) return { desktopId: found.desktopId, processId: found.process.id, detached: found.detached };
    const recorded = deps.detachedWithClaudeChat(daemonProcessId);
    return recorded && { ...recorded, detached: true };
  }

  /** The same for an /acp chat, by its session id. */
  function locateAcpChat(sessionId: string): { desktopId: string; processId: string; detached: boolean } | undefined {
    const found = membership.find((p) => p.type === 'agent' && p.agentKind === 'acp' && p.agentChatId === sessionId);
    return found && { desktopId: found.desktopId, processId: found.process.id, detached: found.detached };
  }

  /**
   * The open desktop showing a daemon process — as a tile, or as the live terminal of a block (a
   * program run from the command bar). Activity is reported by daemon process id; only this store
   * knows both places such a process can be on screen. Undefined for a detached desktop: it has no
   * tab to light.
   */
  function locateDaemonProcess(daemonProcessId: string): DaemonProcessLocation | undefined {
    const found = findDaemonProcessOwner(daemonProcessId);
    if (!found || found.detached) return undefined;
    const d = ctx.getDesktops().find((x) => x.id === found.desktopId);
    return { desktopId: found.desktopId, desktopName: d?.name, label: found.label };
  }

  const at = (owner: { desktopId: string; process?: { id: string }; processId?: string } | undefined) =>
    owner ? { desktopId: owner.desktopId, processId: owner.process?.id ?? owner.processId } : undefined;

  /**
   * The lookups `resolveNotificationTarget` runs on (notification-target.ts — the one resolution of
   * notification → desktop + pane). Backend `sourceId`s arrive from two id-spaces — a PTY session
   * id or a process id — so `findSource` checks both rather than making the caller guess.
   */
  const notificationTargetDeps: NotificationTargetDeps = {
    findProcess: (processId) => at(membership.ownerOf(processId)),
    findDaemonProcess: (id) => at(findDaemonProcessOwner(id)),
    findSessionManager: (smId) => (smId ? at(membership.find((p) => p.sessionManagerId === smId)) : undefined),
    findSource: (sourceId) =>
      at(membership.find((p) => p.sessionId === sourceId))
      ?? at(membership.ownerOf(sourceId))
      ?? at(findDaemonProcessOwner(sourceId)),
    desktop: (id) => {
      const tab = ctx.getDesktops().find((d) => d.id === id);
      if (tab) return { name: tab.name, detached: false };
      const away = ctx.getDetachedDesktops().find((d) => d.id === id);
      return away ? { name: away.name, detached: true } : undefined;
    }
  };

  /**
   * The session manager behind a source — a PTY session id, a desktop process id, or a daemon process
   * (tile or a block's live terminal) — i.e. the host its localhost addresses live on. A block's
   * terminal answers with the manager of the PowerShell process that holds it: the same host.
   */
  function sessionManagerOfSource(sourceId: string): string | undefined {
    if (!sourceId) return undefined;
    const direct = membership.find((p) => p.sessionId === sourceId) ?? membership.ownerOf(sourceId);
    if (direct?.process.sessionManagerId) return direct.process.sessionManagerId;
    const owner = findDaemonProcessOwner(sourceId);
    return owner ? membership.ownerOf(owner.processId)?.process.sessionManagerId : undefined;
  }

  function resolveNotificationTarget(n: FrontendNotification): NotificationTarget {
    return resolveTarget(n, notificationTargetDeps);
  }

  /**
   * The console that has session `smId`, as its own or as another machine's (docs/features/cli.md): the one in front if it does, else
   * one on the active desktop. Never a terminal, a chat or a viewer: they can have the session of the console they were opened from.
   */
  function consoleOfSession(smId: string): { desktopId: string; processId: string } | undefined {
    const all = ctx.getDesktops().flatMap((d) => d.processes.filter((p) => p.type === 'powershell' && (p.sessionManagerId === smId
      || consoleStore.machineShellsOf(p.id).some((s) => s.sessionManagerId === smId))).map((p) => ({ desktopId: d.id, processId: p.id })));
    const front = deps.captureTarget()?.processId;
    return all.find((c) => c.processId === front) ?? all.find((c) => c.desktopId === ctx.getActiveDesktopId()) ?? all[0];
  }

  /** Where session `smId` is, as a target: a process that holds it, else a console that has it as another machine's shell. */
  function placeOfSession(smId: string): ExecutionTarget | null {
    const own = findSessionProcess(ctx.getDesktops(), ctx.getActiveDesktopId(), smId);
    if (own) return own;
    const at = consoleOfSession(smId);
    const shell = at && consoleStore.machineShellsOf(at.processId).find((s) => s.sessionManagerId === smId);
    return at && shell ? { ...at, shell } : null;
  }

  /**
   * The daemon process ids of every terminal this window's blocks show, live or still attaching —
   * "placed", for the dock's Unplaced rule. A tile put back into the main panel (mergeTile) is
   * removed from the layout at once, and its block records its own attachment only when the
   * attach lands; without these ids the terminal read as "shown nowhere" for that gap.
   */
  function inlineTerminalIds(): string[] {
    const ids = new Set<string>();
    for (const [, state] of ctx.processStateEntries()) {
      for (const e of state.executions) {
        const live = runtime.liveSession(e.id);
        if (live) ids.add(live);
        for (const o of e.outputs) if (o.type === 'pty' && o.attachSessionId) ids.add(o.attachSessionId);
      }
    }
    return [...ids];
  }

  return {
    findDaemonProcessOwner, daemonProcessesInPane, locateDaemonProcessPane, detachedDesktopShowing, locateClaudeChat,
    locateAcpChat, locateDaemonProcess, sessionManagerOfSource, resolveNotificationTarget, consoleOfSession,
    placeOfSession, inlineTerminalIds
  };
}

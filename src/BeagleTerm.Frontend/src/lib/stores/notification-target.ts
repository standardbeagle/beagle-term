/**
 * Where a notification came from, as something the user can go to.
 *
 * The one resolution of "notification → desktop + pane". The toast's action, the drawer's action
 * and the Blocked route to the attention path all ask it, so they cannot disagree about whether a
 * source is reachable — a toast offering "Go to" for a source the attention path could not find,
 * or the reverse, is exactly the drift a second copy of this would produce.
 *
 * Two inputs, in this order:
 *   - `origin` — set by a frontend raiser that knows what it is reporting on (an interruption's
 *     owner process, the desktop a shutdown failed for, a daemon process asking for input).
 *   - `sourceId` — a backend notification's source: a PTY session id or a background process id
 *     (watch rules see both id-spaces). `'frontend'` names nothing.
 *
 * Resolved when SHOWN, never when raised: the desktop may have been switched away from, detached
 * or shut down since, and a target captured at raise time would send the user to a tab that is no
 * longer there. Pure — the desktop store supplies the lookups (App.svelte wires them), which keeps
 * this testable without the store and keeps the store's import of the notification store one-way.
 */
import type { FrontendNotification } from '$lib/types/notification-types';

/** A process found on a desktop. `processId` is absent when only the desktop is known. */
export interface SourceLocation {
  desktopId: string;
  processId?: string;
}

export interface DesktopSummary {
  name?: string;
  /** On the Detached list: still running, but not a tab, so there is nothing to switch to. */
  detached: boolean;
}

export interface NotificationTargetDeps {
  /** A desktop process by id, on a tab or on a detached desktop this page remembers. */
  findProcess(processId: string): SourceLocation | undefined;
  /** A daemon process — a PTY tile, or the live terminal of a block. */
  findDaemonProcess(daemonProcessId: string): SourceLocation | undefined;
  /** The first process using a session manager. */
  findSessionManager(sessionManagerId: string): SourceLocation | undefined;
  /** A backend `sourceId`: a PTY session id, a desktop process id, or a daemon process id. */
  findSource(sourceId: string): SourceLocation | undefined;
  /** A desktop by id, tab or detached; undefined once it has been shut down. */
  desktop(desktopId: string): DesktopSummary | undefined;
}

export type NotificationTarget =
  /** Reachable: switch to the desktop, and bring the process forward when there is one. */
  | { kind: 'focus'; desktopId: string; desktopName?: string; processId?: string }
  /** Its desktop is detached. Said, not acted on: there is no tab to switch to. */
  | { kind: 'detached'; desktopId: string; desktopName?: string }
  /** The raiser named a source and it no longer exists anywhere — its desktop was shut down. */
  | { kind: 'gone' }
  /** Nothing to go to: an app-wide notice, or a source the frontend has no way to place. */
  | { kind: 'none' };

const NONE: NotificationTarget = { kind: 'none' };
const GONE: NotificationTarget = { kind: 'gone' };

/** Sources that name nothing: frontend-generated notifications with no origin. */
const NO_SOURCE = new Set(['', 'frontend']);

export function resolveNotificationTarget(
  n: Pick<FrontendNotification, 'sourceId' | 'origin'>,
  deps: NotificationTargetDeps
): NotificationTarget {
  const origin = n.origin;
  if (origin && (origin.processId || origin.daemonProcessId || origin.sessionManagerId || origin.desktopId)) {
    // Most specific first; a process that has gone falls back to the desktop the raiser named.
    const located =
      (origin.processId ? deps.findProcess(origin.processId) : undefined)
      ?? (origin.daemonProcessId ? deps.findDaemonProcess(origin.daemonProcessId) : undefined)
      ?? (origin.sessionManagerId ? deps.findSessionManager(origin.sessionManagerId) : undefined)
      ?? (origin.desktopId ? { desktopId: origin.desktopId } : undefined);
    // The raiser said what it was about and none of it exists any more. That is worth saying —
    // unlike a backend source we never could place, this one was real and has gone.
    if (!located) return GONE;
    return onDesktop(located, deps) ?? GONE;
  }

  if (NO_SOURCE.has(n.sourceId ?? '')) return NONE;
  const located = deps.findSource(n.sourceId);
  // Not "gone": a PowerShell job's id or a background process never had a desktop to begin with,
  // and claiming it was shut down would be a guess presented as a fact.
  if (!located) return NONE;
  return onDesktop(located, deps) ?? NONE;
}

function onDesktop(located: SourceLocation, deps: NotificationTargetDeps): NotificationTarget | undefined {
  const desktop = deps.desktop(located.desktopId);
  if (!desktop) return undefined;
  if (desktop.detached) return { kind: 'detached', desktopId: located.desktopId, desktopName: desktop.name };
  return {
    kind: 'focus',
    desktopId: located.desktopId,
    desktopName: desktop.name,
    ...(located.processId ? { processId: located.processId } : {})
  };
}

/** The button's words for a reachable target, and the note for one that is not. */
export function describeNotificationTarget(target: NotificationTarget): { action?: string; label?: string; note?: string } {
  switch (target.kind) {
    case 'focus': {
      const where = target.desktopName ? `“${target.desktopName}”` : 'its desktop';
      return {
        action: 'Go to source',
        label: target.processId ? `Show the source of this notification on ${where}` : `Switch to ${where}`
      };
    }
    case 'detached':
      return {
        note: target.desktopName
          ? `On detached desktop “${target.desktopName}” — reattach it from the sidebar`
          : 'Its desktop is detached — reattach it from the sidebar'
      };
    case 'gone':
      return { note: 'Its desktop is no longer open' };
    default:
      return {};
  }
}

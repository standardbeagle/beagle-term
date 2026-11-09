import { diagnosticsSnapshot } from './client-diagnostics';

/** The slice of a desktop the report summarises. Counts only: names and paths can carry anything. */
interface DesktopLike {
  processes: { type: string; state?: string }[];
}

interface InterruptionLike {
  reason: string;
  what?: string;
  sessionIds: string[];
}

export interface ClientStateSources {
  desktops: DesktopLike[];
  interruptions: InterruptionLike[];
  activeDesktopIndex?: number;
}

/**
 * The frontend's half of a report: recent errors, which sessions were interrupted and why, and the
 * SHAPE of the layout (how many desktops, how many processes of each kind). It carries no terminal
 * contents, command history, file names or window titles: a report that needs those can ask for
 * them in its description. The backend redacts this again; this keeps it small and non-sensitive
 * at the source.
 */
export function buildClientState(src: ClientStateSources): Record<string, unknown> {
  const byKind = (d: DesktopLike) => {
    const counts: Record<string, number> = {};
    for (const p of d.processes) counts[p.type] = (counts[p.type] ?? 0) + 1;
    return counts;
  };
  return {
    userAgent: typeof navigator === 'undefined' ? undefined : navigator.userAgent,
    viewport: typeof window === 'undefined' ? undefined : { width: window.innerWidth, height: window.innerHeight },
    recentErrors: diagnosticsSnapshot(),
    interruptions: src.interruptions.map((i) => ({ reason: i.reason, what: i.what, sessions: i.sessionIds.length })),
    layout: {
      desktops: src.desktops.length,
      active: src.activeDesktopIndex,
      processesPerDesktop: src.desktops.map(byKind),
    },
  };
}

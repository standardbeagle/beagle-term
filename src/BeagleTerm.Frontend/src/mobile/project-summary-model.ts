/**
 * The project summary on a phone: the project view's data (#97, each host's `project.summary`), for the Summary tab
 * of a project sheet. Pure; the sheet asks and draws.
 *
 * A phone's project is one host's project (`ProjectGroup`: a host key and that host's project key), so it asks that
 * host for that project in detail — `project:summary {hostKey, key}`, which adds turns and commits — and reads the
 * answer with the window's own rules (`parseSummaryHosts`, `mergeProjects`). Nothing here decides what a project is
 * doing: every figure is the daemon's.
 *
 * Prompt text. The daemon gives it only to a connection that declared itself the user's window. A paired phone is
 * served by the web host, which is the user's REMOTE window to each daemon, and the device's scopes are the web
 * host's to enforce (DeviceGate): observe already includes watching any terminal's screen, where the same prompt
 * was typed. So the phone shows the user's own prompts, and says so when a host did not send them.
 */
import { mergeProjects, parseSummaryHosts, timeShares } from '$lib/utils/project-summary';
import type { ProjectTiming, ProjectView } from '$lib/types/project-summary';

/** How often an open Summary tab asks again: the same cadence as the window's detail panel. */
export const SUMMARY_POLL_MS = 5_000;
/** A summary takes a /proc read and, in detail, `git log` per worktree: give it the backend's per-host budget and more. */
export const SUMMARY_TIMEOUT_MS = 25_000;

export interface MobileSummary {
  /** The project as its host reports it, or null when it reported nothing for it. */
  view: ProjectView | null;
  /** Why there is no answer, in words; null when the host answered. */
  error: string | null;
}

/** Words for a host that answered without a summary. */
export const SUMMARY_WORDS = {
  notConnected: 'Your computer is not connected to this project’s host right now.',
  unsupported: 'BeagleTerm on this project’s host is too old to summarize projects. Update it to see this.',
  quiet: 'Nothing has happened in this project recently enough to summarize.'
} as const;

/** One host's detail reply, for the project `key` on host `hostKey`. */
export function summaryOf(reply: unknown, hostKey: string, key: string): MobileSummary {
  const hosts = parseSummaryHosts(reply).filter((h) => h.hostKey === hostKey);
  const host = hosts[0];
  if (!host) return { view: null, error: SUMMARY_WORDS.notConnected };
  if (host.unsupported) return { view: null, error: SUMMARY_WORDS.unsupported };
  if (host.error) return { view: null, error: host.error };
  const view = mergeProjects(hosts).find((v) => v.parts.some((p) => p.hostKey === hostKey && p.summary.key === key)) ?? null;
  return { view, error: null };
}

/** One segment of the agents' time split, over a 100-unit-wide strip (drawn as SVG: the phone's CSP has no style attributes). */
export interface TimeSegment {
  state: 'working' | 'needs-input' | 'idle';
  x: number;
  width: number;
}

/** The agents' time split as strip segments, empty segments left out; empty when nothing was observed. */
export function timeSegments(t: Pick<ProjectTiming, 'workingMs' | 'needsInputMs' | 'idleMs'>): TimeSegment[] {
  const s = timeShares(t);
  const out: TimeSegment[] = [];
  let x = 0;
  for (const [state, width] of [['working', s.working], ['needs-input', s.needsInput], ['idle', s.idle]] as const) {
    if (width <= 0) continue;
    out.push({ state, x, width });
    x += width;
  }
  return out;
}

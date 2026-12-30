/**
 * What runs in the background, gathered into the items the dock draws among its docked terminals: terminals no desktop
 * shows and PowerShell jobs. The rules (what an item is called, its order, how it ended) are pure, in
 * work-items.ts; what kind of work it is, is the session server's word (work-kinds.svelte.ts).
 *
 * `gatherWork` is read inside a `$derived`. It draws nothing and ends nothing: an item is a view of a record its own store holds.
 */
import { askText } from '$lib/utils/ask-text';
import type { Desktop, DesktopProcess } from '$lib/types/desktop';
import type { PowerShellJob } from '$lib/types';
import type { DaemonActivity } from './process-activity.svelte';
import { processActivityState } from '$lib/utils/process-activity-state';
import { parseWorkDescription, type WorkItem } from '$lib/utils/work-items';
import { unplacedLabel, type UnplacedProcess } from '$lib/utils/unplaced';
import { hostLabelOf } from '$lib/utils/host-name';
import { reviewPlaceName } from '$lib/utils/review-list';
import { unplacedStore, type UnplacedHost } from './unplaced.svelte';
import { backgroundJobs } from './background-jobs.svelte';
import { workKinds, type WorkAsk } from './work-kinds.svelte';
import { sessionManagerStore } from './session-manager.svelte';
import { remoteConnectionKey } from './connection.svelte';
import { processProjectName } from './process-identity';

/** An item and the record behind it: what its presses act on. */
export type WorkEntry =
  | { item: WorkItem; source: 'terminal'; process: UnplacedProcess; host: UnplacedHost }
  | { item: WorkItem; source: 'job'; job: PowerShellJob };

const at = (iso: string | null | undefined): number | null => {
  const t = iso ? Date.parse(iso) : NaN;
  return Number.isFinite(t) ? t : null;
};

const ENDED_JOB: Record<string, string> = { Completed: 'done', Failed: 'failed', Stopped: 'stopped' };

const DAEMON_STATES: readonly string[] = ['needs-input', 'working', 'idle'];

export function unplacedState(p: UnplacedProcess) {
  const daemon = (DAEMON_STATES.includes(p.state) ? p.state : 'unknown') as DaemonActivity;
  // `isAgent` is a chat tile's: an agent running in a terminal has no chat, and its state is the daemon's.
  return processActivityState({ isAgent: false, exited: false, daemon, suspended: false, executing: false });
}

/** The desktop process a session's work belongs to, on this desktop or another. */
function ownerOf(sessionId: string | undefined, desktops: readonly Desktop[]): DesktopProcess | undefined {
  if (!sessionId) return undefined;
  for (const d of desktops) {
    const p = d.processes.find((q) => q.sessionManagerId === sessionId || q.sessionId === sessionId);
    if (p) return p;
  }
  return undefined;
}

/** Where a session's work runs: its project, host and folder. The home folder is no project. */
function placeOf(sessionId: string | undefined, desktops: readonly Desktop[]) {
  const owner = ownerOf(sessionId, desktops);
  const sessionManagerId = owner?.sessionManagerId ?? sessionId ?? null;
  const sm = sessionManagerId ? sessionManagerStore.getSessionManager(sessionManagerId) : undefined;
  // A folder that is no repository names the project, except the home folder: that is where a shell starts, not work.
  const project = (owner && processProjectName(owner)) || reviewPlaceName(sm?.repo, sm?.cwd);
  const homeOnly = !!sm?.cwd && sm.cwd === sm.env?.home && sm.repo?.state !== 'repo';
  const key = remoteConnectionKey(sessionManagerId);
  return {
    project: homeOnly && project === reviewPlaceName(null, sm.cwd) ? null : project,
    host: key ? hostLabelOf(key, sm?.hostLabel) : null, cwd: sm?.cwd ?? null, sessionManagerId
  };
}

function terminalEntry(process: UnplacedProcess, host: UnplacedHost): WorkEntry {
  const state = unplacedState(process);
  return {
    source: 'terminal', process, host,
    item: {
      ...parseWorkDescription(process.kind ? process : { ...process, kind: process.agent ? 'agent' : 'terminal' }),
      id: `terminal:${process.processId}`, source: 'terminal', ref: process.processId,
      commandLine: [process.command, ...(process.args ?? [])].join(' '),
      name: process.title || process.agent ? unplacedLabel(process) : null,
      project: process.project?.name ?? null,
      host: host.uri ? hostLabelOf(host.key, host.label) : null,
      running: true, needsUser: state === 'needs-input', asks: state === 'needs-input' ? askText(process.evidence) : null, failed: false, seen: false, state, ended: null,
      startedAt: at(process.startedAt), endedAt: null, agent: process.agent ?? null
    }
  };
}

function jobEntry(job: PowerShellJob, desktops: readonly Desktop[]): { entry: WorkEntry; ask: WorkAsk } {
  const place = placeOf(job.sessionManagerId, desktops);
  const line = job.command?.trim() || job.name;
  const ask: WorkAsk = { sessionManagerId: place.sessionManagerId, command: line, cwd: place.cwd, job: true };
  const ended = ENDED_JOB[job.state] ?? null;
  // PowerShell's own word for a job that waits for an answer.
  const blocked = job.state === 'Blocked';
  return {
    ask,
    entry: {
      source: 'job', job,
      item: {
        ...workKinds.of(ask), id: `job:${job.instanceId}`, source: 'job', ref: job.instanceId, commandLine: line,
        // `Job3` is a number PowerShell gave it; a name someone chose is what the user looks for.
        name: /^Job\d+$/.test(job.name) ? null : job.name,
        project: place.project, host: place.host, running: ended === null, needsUser: blocked,
        failed: job.state === 'Failed', seen: job.seen ?? false, state: blocked ? 'needs-input' : ended === null ? 'working' : 'ready',
        ended, startedAt: at(job.startTime), endedAt: at(job.endTime), agent: null
      }
    }
  };
}

/** Everything in the background, for the dock of `desktop`: a session is looked for on it before the others. */
export function gatherWork(desktop: Desktop, desktops: readonly Desktop[]): { entries: WorkEntry[]; asks: WorkAsk[] } {
  const near = [desktop, ...desktops.filter((d) => d.id !== desktop.id)];
  const jobs = backgroundJobs.jobs.map((j) => jobEntry(j, near));
  return {
    entries: [
      // A service is one line of its own (services.svelte.ts) until it waits for the user: then it is an entry like any other.
      ...unplacedStore.hosts.flatMap((h) => h.processes.filter((p) => !p.service || p.state === 'needs-input').map((p) => terminalEntry(p, h))),
      ...jobs.map((j) => j.entry)
    ],
    asks: jobs.map((j) => j.ask)
  };
}

/**
 * PowerShell jobs of every session this window is connected to (`job:*`), and their output.
 *
 * A store, not a list component: a job's changes and completion must land whatever the dock draws (its column may be
 * closed, collapsed or showing another view). Jobs belong to the session manager that announced them, and every control is addressed to it.
 */
import { flushSync } from 'svelte';
import type {
  PowerShellJob,
  JobDiscoveredPayload,
  JobStateChangedPayload,
  JobRemovedPayload,
  JobOutputPayload,
  JobOutputCursor,
  JobListPayload
} from '$lib/types';
import { send, on } from './messages';
import { tryRequest } from './rpc';

/** What this window has been given of one job's output. */
export interface JobOutput {
  output: unknown[];
  errors: string[];
  warnings: string[];
  dropped: number;
  /** How far it has read: a refresh asks only for what lies past it, and appends that. */
  cursor?: JobOutputCursor;
  loading: boolean;
  /** Why the last read failed; the next one clears it as it starts. */
  error?: string;
}

const NO_OUTPUT: JobOutput = { output: [], errors: [], warnings: [], dropped: 0, loading: false };

export const isJobRunning = (state: string): boolean => state === 'Running' || state === 'NotStarted';

function createBackgroundJobsStore() {
  let jobs = $state.raw<PowerShellJob[]>([]);
  let outputs = $state.raw<ReadonlyMap<string, JobOutput>>(new Map());
  /** Jobs whose output is on screen, with how many places show it: new output is read as it comes. */
  const watched = new Map<string, number>();
  /** Every manager that listed jobs here, asked again when the subscriptions come back. */
  const owners = new Set<string>();
  let holders = 0;
  let unsubs: Array<() => void> = [];
  /** The read under way per job. */
  const reads = new Map<string, AbortController>();

  function ownerOf(id: string): string | undefined {
    return jobs.find((j) => j.instanceId === id)?.sessionManagerId;
  }

  function setOutput(id: string, change: Partial<JobOutput>) {
    outputs = new Map(outputs).set(id, { ...(outputs.get(id) ?? NO_OUTPUT), ...change });
  }

  function dropOutput(id: string) {
    if (outputs.has(id)) outputs = new Map([...outputs].filter(([k]) => k !== id));
  }

  function listFor(sessionManagerId: string) {
    owners.add(sessionManagerId);
    send('listJobs', { sessionManagerId });
  }

  /**
   * Reads what the job has produced since the last read. One read per job at a time: a second would ask from the same
   * cursor and append the same entries twice. `again` is the user's own press: it takes the place of a read under way,
   * which may be waiting for an answer that never comes.
   */
  async function readOutput(id: string, again = false) {
    const running = reads.get(id);
    if (running && !again) return;
    running?.abort();
    const read = new AbortController();
    reads.set(id, read);
    const { signal } = read;
    const after = outputs.get(id)?.cursor ?? { output: 0, errors: 0, warnings: 0 };
    setOutput(id, { loading: true, error: undefined });
    const outcome = await tryRequest<JobOutputPayload>(
      'getJobOutput',
      // A cursor read never consumes; `keep` only matters to a host too old to know cursors.
      { instanceId: id, keep: true, after, sessionManagerId: ownerOf(id) },
      { resultTypes: ['job:output'], errorTypes: ['getJobOutput:error'], signal }
    );
    if (signal.aborted) return;
    reads.delete(id);
    // Removed while the read was in flight: there is nothing to attach the answer to.
    if (!jobs.some((j) => j.instanceId === id)) { dropOutput(id); flushSync(); return; }
    if (!outcome.ok) {
      setOutput(id, { loading: false, ...(outcome.error.code === 'aborted' ? {} : { error: outcome.error.message }) });
      flushSync();
      return;
    }
    const p = outcome.value;
    const had = outputs.get(id) ?? NO_OUTPUT;
    // No cursor in the reply is a whole snapshot (`keep`), which REPLACES what is shown.
    const more = p.next !== undefined && p.next !== null && had.cursor !== undefined;
    outputs = new Map(outputs).set(id, {
      output: more ? [...had.output, ...p.output] : p.output,
      errors: more ? [...had.errors, ...p.errors] : p.errors,
      warnings: more ? [...had.warnings, ...p.warnings] : p.warnings,
      // Both figures are totals for the job as retained, so they replace rather than add.
      dropped: p.droppedTotal ?? p.droppedCount ?? 0,
      cursor: p.next ?? undefined,
      loading: false
    });
    flushSync();
  }

  function subscribe() {
    unsubs = [
      on<JobListPayload>('job:list', (payload) => {
        // One list per owning session manager: replace that manager's jobs only.
        const owner = payload.sessionManagerId;
        const incoming = payload.jobs.map((j) => ({ ...j, sessionManagerId: j.sessionManagerId ?? owner }));
        jobs = owner ? [...jobs.filter((j) => j.sessionManagerId !== owner), ...incoming] : incoming;
        flushSync();
      }),
      on<JobDiscoveredPayload>('job:discovered', (p) => {
        if (jobs.some((j) => j.instanceId === p.instanceId)) return;
        jobs = [...jobs, {
          id: p.id, instanceId: p.instanceId, name: p.name, state: p.state, hasMoreData: p.hasMoreData, command: p.command,
          startTime: p.startTime, endTime: p.endTime, sessionManagerId: p.sessionManagerId ?? p.sessionId
        }];
        flushSync();
      }),
      on<JobStateChangedPayload>('job:stateChanged', (p) => {
        jobs = jobs.map((j) => j.instanceId === p.instanceId ? { ...j, state: p.state, hasMoreData: p.hasMoreData, endTime: p.endTime } : j);
        flushSync();
      }),
      on<JobRemovedPayload>('job:removed', ({ instanceId }) => {
        jobs = jobs.filter((j) => j.instanceId !== instanceId);
        dropOutput(instanceId);
        flushSync();
      }),
      // Seen in another window.
      on<{ instanceId: string }>('job:seen', ({ instanceId }) => { noteSeen(instanceId); flushSync(); }),
      on<{ id: number; instanceId: string }>('job:outputAvailable', ({ instanceId }) => {
        jobs = jobs.map((j) => (j.instanceId === instanceId ? { ...j, hasMoreData: true } : j));
        if (watched.has(instanceId)) void readOutput(instanceId);
        flushSync();
      }),
      // Each manager's jobs are listed when THIS page connects it. An unscoped list at start ran before any connect, so
      // it fanned out over whatever the backend's registry held (managers earlier page loads had left there), and after
      // a backend restart the registry is empty then, so jobs still running in the daemon never appeared.
      on<{ sessionManagerId?: string }>('sm:connected', ({ sessionManagerId }) => {
        if (sessionManagerId) listFor(sessionManagerId);
      })
    ];
    for (const owner of owners) send('listJobs', { sessionManagerId: owner });
  }

  function unsubscribe() {
    for (const read of reads.values()) read.abort();
    reads.clear();
    unsubs.forEach((u) => u());
    unsubs = [];
    // An aborted read never settles its own flag.
    outputs = new Map([...outputs].map(([k, v]) => [k, v.loading ? { ...v, loading: false } : v]));
  }

  function noteSeen(id: string) {
    jobs = jobs.map((j) => (j.instanceId === id ? { ...j, seen: true } : j));
  }

  /** The user has seen how it ended: kept with the job on its host, so a reload does not show it again. */
  function markSeen(id: string) {
    noteSeen(id);
    send('job:markSeen', { instanceId: id, sessionManagerId: ownerOf(id) });
  }

  function stop(id: string) {
    send('stopJob', { instanceId: id, sessionManagerId: ownerOf(id) });
  }

  return {
    get jobs(): readonly PowerShellJob[] {
      return jobs;
    },
    outputOf(id: string): JobOutput {
      return outputs.get(id) ?? NO_OUTPUT;
    },
    /** Its output is on screen: read now, and whenever the job has more. Returns the release. */
    watch(id: string): () => void {
      watched.set(id, (watched.get(id) ?? 0) + 1);
      void readOutput(id);
      let released = false;
      return () => {
        if (released) return;
        released = true;
        const left = (watched.get(id) ?? 1) - 1;
        if (left > 0) watched.set(id, left);
        else watched.delete(id);
      };
    },
    refresh: (id: string) => void readOutput(id, true),
    markSeen,
    stop,
    /** Takes it off its session's list; one still running is stopped first. */
    remove(id: string) {
      const job = jobs.find((j) => j.instanceId === id);
      if (job && isJobRunning(job.state)) stop(id);
      send('removeJob', { instanceId: id, force: true, sessionManagerId: ownerOf(id) });
      dropOutput(id);
    },
    start(): () => void {
      if (holders++ === 0) subscribe();
      let stopped = false;
      return () => {
        if (stopped) return;
        stopped = true;
        if (--holders === 0) unsubscribe();
      };
    },
    /** Test reset. */
    reset() {
      unsubscribe();
      holders = 0;
      jobs = [];
      outputs = new Map();
      watched.clear();
      owners.clear();
    }
  };
}

export const backgroundJobs = createBackgroundJobsStore();

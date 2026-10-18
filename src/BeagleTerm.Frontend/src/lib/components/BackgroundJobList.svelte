<script lang="ts">
  import { onMount } from 'svelte';
  import type {
    PowerShellJob,
    JobDiscoveredPayload,
    JobStateChangedPayload,
    JobRemovedPayload,
    JobOutputPayload,
    JobOutputCursor,
    JobListPayload
  } from '$lib/types';
  import { send, on } from '$lib/stores/messages';
  import { tryRequest } from '$lib/stores/rpc';

  interface Props {
    expandedSection: string | null;
    onExpandSection: (section: string | null) => void;
    onCountChange: (running: number, total: number) => void;
  }

  let { expandedSection, onExpandSection, onCountChange }: Props = $props();

  let jobs = $state<PowerShellJob[]>([]);
  let expandedJobId = $state<string | null>(null);
  /**
   * What this list has been given of one job's output. `cursor` is how far it has read: every
   * request asks only for what lies past it, so a refresh appends what is new instead of the
   * retained output all over again.
   */
  interface JobOutputState {
    output: unknown[];
    errors: string[];
    warnings: string[];
    dropped: number;
    cursor?: JobOutputCursor;
    /** Why the last read failed. Cleared by the next one that succeeds. */
    readError?: string;
  }

  let jobOutputs = $state<Map<string, JobOutputState>>(new Map());
  let loadingJobOutputs = $state<Set<string>>(new Set());

  let destroyed = false;
  const lifetime = new AbortController();

  // Jobs belong to the session manager that announced them; every control is addressed to it.
  function ownerOf(instanceId: string): string | undefined {
    return jobs.find((j) => j.instanceId === instanceId)?.sessionManagerId;
  }

  function isJobRunning(state: string): boolean {
    return state === 'Running' || state === 'NotStarted';
  }

  function isJobFailed(state: string): boolean {
    return state === 'Failed' || state === 'Stopped';
  }

  let runningCount = $derived(jobs.filter((j) => j.state === 'Running').length);

  $effect(() => {
    onCountChange(runningCount, jobs.length);
  });

  // Collapse when another section takes focus
  $effect(() => {
    if (expandedSection !== null && expandedSection !== 'job') {
      expandedJobId = null;
    }
  });

  onMount(() => {
    const unsubs = [
      on<JobListPayload>('job:list', (payload) => {
        // One list per owning session manager: replace that manager's jobs only.
        const owner = payload.sessionManagerId;
        const incoming = payload.jobs.map((j) => ({ ...j, sessionManagerId: j.sessionManagerId ?? owner }));
        jobs = owner ? [...jobs.filter((j) => j.sessionManagerId !== owner), ...incoming] : incoming;
      }),
      on<JobDiscoveredPayload>('job:discovered', (payload) => {
        if (!jobs.find((j) => j.instanceId === payload.instanceId)) {
          jobs = [
            ...jobs,
            {
              id: payload.id,
              instanceId: payload.instanceId,
              name: payload.name,
              state: payload.state,
              hasMoreData: payload.hasMoreData,
              command: payload.command,
              startTime: payload.startTime,
              endTime: payload.endTime,
              sessionManagerId: payload.sessionManagerId ?? payload.sessionId
            }
          ];
        }
      }),
      on<JobStateChangedPayload>('job:stateChanged', (payload) => {
        jobs = jobs.map((j) =>
          j.instanceId === payload.instanceId
            ? { ...j, state: payload.state, hasMoreData: payload.hasMoreData, endTime: payload.endTime }
            : j
        );
      }),
      on<JobRemovedPayload>('job:removed', (payload) => {
        jobs = jobs.filter((j) => j.instanceId !== payload.instanceId);
        if (expandedJobId === payload.instanceId) {
          expandedJobId = null;
        }
        jobOutputs = new Map([...jobOutputs].filter(([key]) => key !== payload.instanceId));
      }),
      on<{ id: number; instanceId: string }>('job:outputAvailable', (payload) => {
        jobs = jobs.map((j) => (j.instanceId === payload.instanceId ? { ...j, hasMoreData: true } : j));
        if (expandedJobId === payload.instanceId) void readOutput(payload.instanceId);
      }),
      // Each manager's jobs are listed when THIS page connects it. An unscoped list at mount ran
      // before any connect, so it fanned out over whatever the backend's registry held — every
      // manager earlier page loads had left there (sixteen at once in an E2E run), none of them
      // this page's — and after a backend restart the registry is empty at that moment, so jobs
      // still running in the daemon never appeared until one of them changed state.
      on<{ sessionManagerId?: string }>('sm:connected', (payload) => {
        if (payload.sessionManagerId) send('listJobs', { sessionManagerId: payload.sessionManagerId });
      })
    ];

    return () => {
      destroyed = true;
      lifetime.abort();
      unsubs.forEach((u) => u());
    };
  });

  /**
   * Reads what a job has produced since this list last read it.
   *
   * A correlated request, so every way it can end clears the spinner: the reply, a backend error
   * (which arrives as `getJobOutput:error` and used to have no listener at all), silence, and a
   * dropped link. One read per job at a time — a second would ask from the same cursor and
   * append the same entries twice.
   */
  async function readOutput(instanceId: string) {
    if (loadingJobOutputs.has(instanceId)) return;
    loadingJobOutputs = new Set([...loadingJobOutputs, instanceId]);

    const before = jobOutputs.get(instanceId);
    const outcome = await tryRequest<JobOutputPayload>(
      'getJobOutput',
      {
        instanceId,
        // A cursor read never consumes; `keep` only matters to a host too old to know cursors.
        keep: true,
        after: before?.cursor ?? { output: 0, errors: 0, warnings: 0 },
        sessionManagerId: ownerOf(instanceId)
      },
      { resultTypes: ['job:output'], errorTypes: ['getJobOutput:error'], signal: lifetime.signal }
    );
    if (destroyed) return;

    loadingJobOutputs = new Set([...loadingJobOutputs].filter((id) => id !== instanceId));
    // Removed while the read was in flight: there is nothing to attach the answer to.
    if (!jobs.some((j) => j.instanceId === instanceId)) return;

    const current = jobOutputs.get(instanceId);
    if (!outcome.ok) {
      if (outcome.error.code === 'aborted') return;
      jobOutputs = new Map(jobOutputs).set(instanceId, {
        output: current?.output ?? [],
        errors: current?.errors ?? [],
        warnings: current?.warnings ?? [],
        dropped: current?.dropped ?? 0,
        cursor: current?.cursor,
        readError: outcome.error.message
      });
      return;
    }

    const payload = outcome.value;
    // No cursor in the reply means the host answered with a whole snapshot (`keep`): that
    // REPLACES what is shown. Appending a snapshot is what duplicated every line on refresh.
    const incremental = payload.next !== undefined && payload.next !== null && current !== undefined;
    jobOutputs = new Map(jobOutputs).set(instanceId, {
      output: incremental ? [...current.output, ...payload.output] : payload.output,
      errors: incremental ? [...current.errors, ...payload.errors] : payload.errors,
      warnings: incremental ? [...current.warnings, ...payload.warnings] : payload.warnings,
      // Both figures are totals for the job as retained, so they replace rather than add.
      dropped: payload.droppedTotal ?? payload.droppedCount ?? 0,
      cursor: payload.next ?? undefined
    });
  }

  function toggleExpand(instanceId: string) {
    if (expandedJobId === instanceId) {
      expandedJobId = null;
      onExpandSection(null);
    } else {
      expandedJobId = instanceId;
      onExpandSection('job');
      // Always: a job that kept running while collapsed has output past the cursor.
      void readOutput(instanceId);
    }
  }

  function refreshOutput(instanceId: string) {
    void readOutput(instanceId);
  }

  function stopJob(instanceId: string) {
    send('stopJob', { instanceId, sessionManagerId: ownerOf(instanceId) });
  }

  function removeJob(instanceId: string, force: boolean = false) {
    send('removeJob', { instanceId, force, sessionManagerId: ownerOf(instanceId) });
    if (expandedJobId === instanceId) {
      expandedJobId = null;
    }
    jobOutputs = new Map([...jobOutputs].filter(([key]) => key !== instanceId));
  }

  function closeJob(e: MouseEvent, instanceId: string, state: string) {
    e.stopPropagation();
    if (state === 'Running') {
      stopJob(instanceId);
    }
    removeJob(instanceId, true);
  }

  function formatDuration(start?: string, end?: string): string {
    if (!start) return '-';
    const startDate = new Date(start);
    const endDate = end ? new Date(end) : new Date();
    const seconds = Math.floor((endDate.getTime() - startDate.getTime()) / 1000);
    if (seconds < 60) return `${seconds}s`;
    if (seconds < 3600) return `${Math.floor(seconds / 60)}m ${seconds % 60}s`;
    return `${Math.floor(seconds / 3600)}h ${Math.floor((seconds % 3600) / 60)}m`;
  }

  export function stopAll() {
    jobs.filter((j) => isJobRunning(j.state)).forEach((j) => stopJob(j.instanceId));
  }

  export function clearAll() {
    jobs.filter((j) => isJobRunning(j.state)).forEach((j) => stopJob(j.instanceId));
    jobs.forEach((j) => removeJob(j.instanceId, true));
  }

  export function resetExpanded() {
    expandedJobId = null;
  }
</script>

{#if jobs.length > 0}
  <div class="section-header">
    <span class="section-title">PowerShell Jobs</span>
    <span class="section-count">{jobs.length}</span>
  </div>
{/if}

{#each jobs as job (job.instanceId)}
  {@const isExpanded = expandedJobId === job.instanceId}
  {@const output = jobOutputs.get(job.instanceId)}
  {@const isLoading = loadingJobOutputs.has(job.instanceId)}
  {@const running = isJobRunning(job.state)}
  {@const failed = isJobFailed(job.state)}

  <article class="process-card job-card" class:expanded={isExpanded} class:running class:failed>
    <div class="card-header" role="button" tabindex="0" onclick={() => toggleExpand(job.instanceId)} onkeydown={(e) => e.key === 'Enter' && toggleExpand(job.instanceId)}>
      <div class="status-indicator">
        {#if running}
          <span class="spinner"></span>
        {:else if job.state === 'Completed'}
          <span class="icon success">&#x2713;</span>
        {:else}
          <span class="icon error">&#x2717;</span>
        {/if}
      </div>

      <div class="card-info">
        <code class="command">{job.command ?? job.name}</code>
        <div class="meta">
          <span class="job-badge">Job #{job.id}</span>
          <span class="duration">{formatDuration(job.startTime, job.endTime)}</span>
          <span class="state" class:error={failed}>{job.state}</span>
        </div>
      </div>

      <div class="expand-icon">{isExpanded ? '\u25BC' : '\u25B6'}</div>

      <button
        type="button"
        class="close-btn"
        onclick={(e) => closeJob(e, job.instanceId, job.state)}
        title={running ? 'Stop and remove' : 'Remove'}
      >
        &times;
      </button>
    </div>

    {#if isExpanded}
      <div class="card-body">
        <div class="output-toolbar">
          <button type="button" class="toolbar-btn" onclick={() => refreshOutput(job.instanceId)} title="Receive output">
            &#x21BB; Receive
          </button>
          {#if running}
            <button type="button" class="toolbar-btn danger" onclick={() => stopJob(job.instanceId)} title="Stop job">
              &#x25A0; Stop
            </button>
          {:else}
            <button type="button" class="toolbar-btn danger" onclick={() => removeJob(job.instanceId)} title="Remove job">
              &times; Remove
            </button>
          {/if}
        </div>

        <div class="output-content">
          {#if output?.readError}
            <div class="error-output">Could not read the job's output: {output.readError}</div>
          {/if}
          {#if !output || (output.output.length === 0 && output.errors.length === 0 && output.warnings.length === 0)}
            {#if isLoading}
              <div class="loading">Receiving output...</div>
            {:else if !output?.readError}
              <div class="no-output">{job.hasMoreData ? 'Click Receive to get output' : 'No output'}</div>
            {/if}
          {:else}
            {#if output.errors.length > 0}
              {#each output.errors as error}
                <div class="error-output">{error}</div>
              {/each}
            {/if}
            {#if output.warnings.length > 0}
              {#each output.warnings as warning}
                <div class="warning-output">{warning}</div>
              {/each}
            {/if}
            {#each output.output as item}
              <div class="job-output-line">{typeof item === 'object' ? JSON.stringify(item) : String(item)}</div>
            {/each}
            {#if output.dropped > 0}
              <div class="truncation-notice">
                Output limit reached — {output.dropped.toLocaleString()} later
                {output.dropped === 1 ? 'entry was' : 'entries were'} discarded to bound memory.
              </div>
            {/if}
          {/if}
        </div>
      </div>
    {/if}
  </article>
{/each}

<style>
  .section-header {
    display: flex;
    align-items: center;
    justify-content: space-between;
    padding: var(--spacing-xs) var(--spacing-sm);
    margin-top: var(--spacing-sm);
    color: var(--fg-muted);
    font-size: 0.75em;
    text-transform: uppercase;
    letter-spacing: 0.5px;
  }

  .section-header:first-child {
    margin-top: 0;
  }

  .section-title {
    font-weight: 600;
  }

  .section-count {
    background-color: var(--bg-tertiary);
    padding: 1px 6px;
    border-radius: 8px;
  }

  .process-card {
    background-color: var(--bg-primary);
    border: 1px solid var(--border-color);
    border-radius: 6px;
    overflow: hidden;
    transition: border-color 0.15s;
  }

  .process-card:hover {
    border-color: var(--fg-muted);
  }

  .process-card.running {
    border-left: 3px solid var(--accent-blue);
  }

  .process-card.failed {
    border-left: 3px solid var(--accent-red);
  }

  .process-card.expanded {
    border-color: var(--accent-blue);
  }

  .job-card {
    border-left-color: var(--category-accent);
  }

  .job-card.running {
    border-left-color: var(--category-accent);
  }

  .card-header {
    display: flex;
    align-items: center;
    gap: var(--spacing-sm);
    width: 100%;
    padding: var(--spacing-sm) var(--spacing-md);
    background: transparent;
    border: none;
    text-align: left;
    cursor: pointer;
    color: var(--fg-primary);
    transition: background-color 0.1s;
  }

  .card-header:hover {
    background-color: var(--bg-hover);
  }

  .status-indicator {
    width: 20px;
    display: flex;
    justify-content: center;
    flex-shrink: 0;
  }

  .spinner {
    width: 14px;
    height: 14px;
    border: 2px solid var(--fg-muted);
    border-top-color: var(--category-accent);
    border-radius: 50%;
    animation: spin 1s linear infinite;
  }

  @keyframes spin {
    to {
      transform: rotate(360deg);
    }
  }

  .icon {
    font-size: 0.95em;
  }

  .icon.success {
    color: var(--accent-green);
  }

  .icon.error {
    color: var(--accent-red);
  }

  .card-info {
    flex: 1;
    min-width: 0;
  }

  .command {
    display: block;
    font-family: var(--font-mono);
    font-size: 0.9em;
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
    color: var(--fg-primary);
  }

  .meta {
    display: flex;
    gap: var(--spacing-sm);
    margin-top: 2px;
    color: var(--fg-muted);
    font-size: 0.8em;
  }

  .job-badge {
    background-color: var(--category-accent);
    color: white;
    padding: 0 4px;
    border-radius: 3px;
    font-size: 0.85em;
  }

  .state {
    color: var(--fg-secondary);
  }

  .state.error {
    color: var(--accent-red);
  }

  .expand-icon {
    color: var(--fg-muted);
    font-size: 0.75em;
    transition: transform 0.15s;
  }

  .close-btn {
    padding: 0 6px;
    background: transparent;
    border: none;
    color: var(--fg-muted);
    font-size: 1.1em;
    cursor: pointer;
    opacity: 0;
    transition: all 0.1s;
    line-height: 1;
  }

  .card-header:hover .close-btn {
    opacity: 1;
  }

  .close-btn:hover {
    color: var(--accent-red);
  }

  .card-body {
    border-top: 1px solid var(--border-color);
  }

  .output-toolbar {
    display: flex;
    justify-content: flex-end;
    gap: var(--spacing-xs);
    padding: var(--spacing-xs) var(--spacing-sm);
    background-color: var(--bg-tertiary);
    border-bottom: 1px solid var(--border-color);
  }

  .toolbar-btn {
    padding: 3px 8px;
    background: transparent;
    border: 1px solid var(--border-color);
    border-radius: 4px;
    color: var(--fg-secondary);
    font-size: 0.8em;
    cursor: pointer;
    transition: all 0.1s;
  }

  .toolbar-btn:hover {
    background-color: var(--bg-hover);
    color: var(--fg-primary);
  }

  .toolbar-btn.danger:hover {
    border-color: var(--accent-red);
    color: var(--accent-red);
  }

  .output-content {
    max-height: 300px;
    overflow-y: auto;
    padding: var(--spacing-sm);
    font-family: var(--font-mono);
    font-size: 0.85em;
    background-color: var(--bg-secondary);
  }

  .loading,
  .no-output {
    padding: var(--spacing-md);
    text-align: center;
    color: var(--fg-muted);
    font-style: italic;
  }

  .error-output {
    color: var(--accent-red);
    padding: var(--spacing-xs) 0;
    white-space: pre-wrap;
    word-break: break-word;
  }

  .warning-output {
    color: var(--intent-warning);
    padding: var(--spacing-xs) 0;
    white-space: pre-wrap;
    word-break: break-word;
  }

  .job-output-line {
    padding: 2px 0;
    white-space: pre-wrap;
    word-break: break-word;
  }

  .truncation-notice {
    padding: var(--spacing-xs) var(--spacing-sm);
    margin-top: var(--spacing-xs);
    border-left: 2px solid var(--intent-warning);
    background: var(--surface-raised);
    color: var(--text-muted);
    font-size: 0.85em;
  }
</style>

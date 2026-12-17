<script lang="ts">
  import { onMount } from 'svelte';
  import type {
    BackgroundProcess,
    BackgroundListPayload,
    BackgroundCompletedPayload,
    BackgroundOutputPayload,
    BackgroundOutputStreamPayload,
    RichTerminalOutput
  } from '$lib/types';
  import { send, on } from '$lib/stores/messages';
  import { causeWords, outcomeTone, parseRunOutcome } from '$lib/utils/run-outcome';
  import { startPendingAttempt } from '$lib/stores/agent-attempt';
  import OutputBlock from './OutputBlock.svelte';
  import ObjectTable from './ObjectTable.svelte';
  import WidgetRenderer from './widgets/WidgetRenderer.svelte';

  interface Props {
    expandedSection: string | null;
    onExpandSection: (section: string | null) => void;
    onCountChange: (running: number, total: number) => void;
  }

  let { expandedSection, onExpandSection, onCountChange }: Props = $props();

  let processes = $state<BackgroundProcess[]>([]);
  let expandedProcessId = $state<string | null>(null);
  let processOutputs = $state<Map<string, RichTerminalOutput[]>>(new Map());
  let loadingOutputs = $state<Set<string>>(new Set());
  /**
   * Output fetches that never got an answer, by process id. The fetch was a bare send ended only
   * by `background:output`, so a backend that did not answer left "Loading output..." up for good;
   * it now ends in this message, and the toolbar's Refresh asks again.
   */
  let outputErrors = $state<Map<string, string>>(new Map());
  const outputWaits = new Map<string, () => void>();
  const OUTPUT_SILENCE_MS = 20_000;

  function settleOutputWait(id: string) {
    outputWaits.get(id)?.();
    outputWaits.delete(id);
  }

  function fetchOutput(id: string) {
    settleOutputWait(id);
    loadingOutputs = new Set([...loadingOutputs, id]);
    if (outputErrors.has(id)) outputErrors = new Map([...outputErrors].filter(([k]) => k !== id));
    const correlationId = crypto.randomUUID();
    outputWaits.set(id, startPendingAttempt({
      correlationId,
      timeoutMs: OUTPUT_SILENCE_MS,
      onSilence: () => {
        settleOutputWait(id);
        if (!loadingOutputs.has(id)) return;
        loadingOutputs = new Set([...loadingOutputs].filter((x) => x !== id));
        outputErrors = new Map(outputErrors).set(id, 'The backend did not answer with this process\'s output.');
      }
    }));
    send('getBackgroundOutput', { processId: id, correlationId });
  }
  // Per-process count of outputs the server discarded to stay within its retention cap.
  // Non-zero means the outputs we hold are a tail, not the whole run — say so rather than
  // presenting a truncated log as complete.
  let processDropped = $state<Map<string, number>>(new Map());

  let runningCount = $derived(processes.filter((p) => p.isRunning).length);

  $effect(() => {
    onCountChange(runningCount, processes.length);
  });

  // Collapse when another section takes focus
  $effect(() => {
    if (expandedSection !== null && expandedSection !== 'process') {
      expandedProcessId = null;
    }
  });

  onMount(() => {
    const unsubs = [
      on<BackgroundListPayload>('background:list', (payload) => {
        processes = payload.processes;
      }),
      on<BackgroundCompletedPayload>('background:completed', (payload) => {
        processes = processes.map((p) =>
          p.id === payload.processId
            ? { ...p, isRunning: false, exitCode: payload.exitCode, wasCancelled: payload.cancelled, outcome: payload.outcome }
            : p
        );
      }),
      on<BackgroundOutputPayload>('background:output', (payload) => {
        settleOutputWait(payload.processId);
        processOutputs = new Map(processOutputs).set(payload.processId, payload.outputs);
        processDropped = new Map(processDropped).set(
          payload.processId, payload.droppedOutputCount ?? 0);
        loadingOutputs = new Set([...loadingOutputs].filter((id) => id !== payload.processId));
      }),
      // A refusal (the process is gone) is an answer too: end the wait with it, rather than leave
      // "Loading output..." up until the silence deadline says less.
      on<{ processId?: string; error?: string }>('getBackgroundOutput:error', (payload) => {
        const id = payload.processId;
        if (!id || !loadingOutputs.has(id)) return;
        settleOutputWait(id);
        loadingOutputs = new Set([...loadingOutputs].filter((x) => x !== id));
        outputErrors = new Map(outputErrors).set(id, payload.error ?? 'The output could not be read.');
      }),
      on<BackgroundOutputStreamPayload>('background:output:stream', (payload) => {
        const existing = processOutputs.get(payload.processId);
        if (existing) {
          processOutputs = new Map(processOutputs).set(payload.processId, [...existing, payload.output]);
        } else {
          processOutputs = new Map(processOutputs).set(payload.processId, [payload.output]);
        }
      }),
      on('background:removed', () => {
        send('listBackgroundProcesses', {});
      }),
      // A new background process is announced, not listed: without this it appeared only when the
      // panel next mounted — a running process with no card to see, refresh, kill or remove it from.
      on('background:created', () => {
        send('listBackgroundProcesses', {});
      })
    ];

    send('listBackgroundProcesses', {});

    return () => {
      for (const id of [...outputWaits.keys()]) settleOutputWait(id);
      unsubs.forEach((u) => u());
    };
  });

  function toggleExpand(id: string) {
    if (expandedProcessId === id) {
      expandedProcessId = null;
      onExpandSection(null);
    } else {
      expandedProcessId = id;
      onExpandSection('process');
      if (!processOutputs.has(id)) fetchOutput(id);
    }
  }

  function refreshOutput(id: string) {
    fetchOutput(id);
  }

  function killProcess(id: string) {
    send('killBackgroundProcess', { processId: id });
  }

  function removeProcess(id: string) {
    send('removeBackgroundProcess', { processId: id });
    if (expandedProcessId === id) {
      expandedProcessId = null;
    }
    processOutputs = new Map([...processOutputs].filter(([key]) => key !== id));
    processDropped = new Map([...processDropped].filter(([key]) => key !== id));
  }

  function closeProcess(e: MouseEvent, id: string, isRunning: boolean) {
    e.stopPropagation();
    if (isRunning) {
      killProcess(id);
    }
    removeProcess(id);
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

  export function killAll() {
    processes.filter((p) => p.isRunning).forEach((p) => killProcess(p.id));
  }

  export function clearAll() {
    processes.filter((p) => p.isRunning).forEach((p) => killProcess(p.id));
    processes.forEach((p) => removeProcess(p.id));
  }

  export function resetExpanded() {
    expandedProcessId = null;
  }
</script>

{#if processes.length > 0}
  <div class="section-header">
    <span class="section-title">Backgrounded Commands</span>
    <span class="section-count">{processes.length}</span>
  </div>
{/if}

{#each processes as proc (proc.id)}
  {@const isExpanded = expandedProcessId === proc.id}
  {@const outputs = processOutputs.get(proc.id) ?? []}
  {@const isLoading = loadingOutputs.has(proc.id)}
  {@const droppedCount = processDropped.get(proc.id) ?? proc.droppedOutputCount ?? 0}

  {@const tone = proc.isRunning ? undefined : proc.exitCode === 0 ? 'success' : outcomeTone(parseRunOutcome(proc.outcome))}
  <!-- Red only for the machinery's fault (the outcome's `alerts`); a command that failed its tests gave a verdict. -->
  <article class="process-card" class:expanded={isExpanded} class:running={proc.isRunning} class:failed={tone === 'alarm'}
    class:finding={tone === 'finding'} data-tone={tone}>
    <div class="card-header" role="button" tabindex="0" onclick={() => toggleExpand(proc.id)} onkeydown={(e) => e.key === 'Enter' && toggleExpand(proc.id)}>
      <div class="status-indicator">
        {#if proc.isRunning}
          <span class="spinner"></span>
        {:else if proc.exitCode === 0}
          <span class="icon success">&#x2713;</span>
        {:else if tone === 'alarm'}
          <span class="icon error">&#x2717;</span>
        {:else}
          <span class="icon finding">&#x25C6;</span>
        {/if}
      </div>

      <div class="card-info">
        <code class="command">{proc.command}</code>
        <div class="meta">
          <span class="duration">{formatDuration(proc.startTime, proc.endTime)}</span>
          {#if !proc.isRunning && proc.exitCode !== undefined}
            <span class="exit-code" class:error={tone === 'alarm'} title={causeWords(parseRunOutcome(proc.outcome)) ?? undefined}>
              exit {proc.exitCode}
            </span>
          {/if}
        </div>
      </div>

      <div class="expand-icon">{isExpanded ? '\u25BC' : '\u25B6'}</div>

      <button
        type="button"
        class="close-btn"
        onclick={(e) => closeProcess(e, proc.id, proc.isRunning)}
        title={proc.isRunning ? 'Kill and remove' : 'Remove'}
      >
        &times;
      </button>
    </div>

    {#if isExpanded}
      <div class="card-body">
        <div class="output-toolbar">
          <button type="button" class="toolbar-btn" onclick={() => refreshOutput(proc.id)} title="Refresh output">
            &#x21BB;
          </button>
          {#if proc.isRunning}
            <button type="button" class="toolbar-btn danger" onclick={() => killProcess(proc.id)} title="Kill process">
              &#x25A0; Kill
            </button>
          {:else}
            <button type="button" class="toolbar-btn danger" onclick={() => removeProcess(proc.id)} title="Remove">
              &times; Remove
            </button>
          {/if}
        </div>

        <div class="output-content">
          {#if isLoading}
            <div class="loading">Loading output...</div>
          {:else if outputErrors.has(proc.id)}
            <div class="no-output" data-testid="background-output-error">
              {outputErrors.get(proc.id)} Use ↻ to try again.
            </div>
          {:else if outputs.length === 0}
            <div class="no-output">No output yet</div>
          {:else}
            {#if droppedCount > 0}
              <div class="truncation-notice">
                Showing the most recent output only — {droppedCount.toLocaleString()} earlier
                {droppedCount === 1 ? 'entry was' : 'entries were'} discarded to bound memory.
              </div>
            {/if}
            {#each outputs as output}
              {#if output.type === 'text'}
                <OutputBlock block={output.block} />
              {:else if output.type === 'object'}
                <ObjectTable objects={[output.data]} />
              {:else if output.type === 'error'}
                <div class="error-output">{output.message}</div>
              {:else if output.type === 'widget'}
                <WidgetRenderer widget={output.widget} />
              {/if}
            {/each}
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

  .process-card.finding {
    border-left: 3px solid var(--intent-info);
  }

  .icon.finding {
    color: var(--intent-info);
  }

  .process-card.expanded {
    border-color: var(--accent-blue);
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
    border-top-color: var(--accent-blue);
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

  .exit-code.error {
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

  .truncation-notice {
    padding: var(--spacing-xs) var(--spacing-sm);
    margin-bottom: var(--spacing-xs);
    border-left: 2px solid var(--intent-warning);
    background: var(--surface-raised);
    color: var(--text-muted);
    font-size: 0.85em;
  }
</style>

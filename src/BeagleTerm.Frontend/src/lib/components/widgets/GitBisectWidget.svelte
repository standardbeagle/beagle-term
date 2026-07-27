<script lang="ts">
  import { onMount, onDestroy } from 'svelte';
  import { send, on } from '$lib/stores/messages';

  interface Props {
    data: Record<string, unknown>;
  }

  let { data }: Props = $props();

  interface BisectLogEntry {
    hash: string | null;
    action: string;
    message: string;
  }

  interface BisectState {
    isActive: boolean;
    status: string;
    current: string | null;
    good: string[];
    bad: string | null;
    stepsRemaining: number | null;
    firstBad: string | null;
  }

  // State from props
  const isActive = $derived(data.IsActive as boolean ?? false);
  const status = $derived(data.Status as string ?? 'inactive');
  const current = $derived(data.Current as string ?? '');
  const good = $derived((data.Good as string[]) ?? []);
  const bad = $derived(data.Bad as string ?? '');
  const stepsRemaining = $derived(data.StepsRemaining as number | null ?? null);
  const firstBad = $derived(data.FirstBad as string ?? '');
  const logEntries = $derived((data.Log as BisectLogEntry[]) ?? []);

  // Computed values
  const isFound = $derived(status === 'found');
  const goodCount = $derived(good.length);
  const commandEntries = $derived(logEntries.filter(e => e.action !== 'comment'));

  const progressPercent = $derived.by(() => {
    if (!isActive || stepsRemaining === null) return 0;
    const totalSteps = commandEntries.length + stepsRemaining;
    if (totalSteps === 0) return 100;
    return Math.round((commandEntries.length / totalSteps) * 100);
  });

  // Start form state
  let badRef = $state('HEAD');
  let goodRef = $state('');
  let starting = $state(false);

  // Loading state for actions
  let actionLoading = $state(false);

  let unsubs: (() => void)[] = [];

  onMount(() => {
    unsubs.push(on<{ state?: BisectState; log?: BisectLogEntry[]; error?: string; success?: boolean }>('git:bisect:result', () => {
      starting = false;
      actionLoading = false;
    }));
  });

  onDestroy(() => {
    unsubs.forEach(u => u());
  });

  function handleStart() {
    if (!badRef.trim() || !goodRef.trim()) return;
    starting = true;
    send('git:bisect:start', { bad: badRef.trim(), good: goodRef.trim() });
  }

  function handleStartKeydown(event: KeyboardEvent) {
    if (event.key === 'Enter') {
      event.preventDefault();
      handleStart();
    }
  }

  function handleGood() {
    actionLoading = true;
    send('git:bisect:good', {});
  }

  function handleBad() {
    actionLoading = true;
    send('git:bisect:bad', {});
  }

  function handleSkip() {
    actionLoading = true;
    send('git:bisect:skip', {});
  }

  function handleReset() {
    actionLoading = true;
    send('git:bisect:reset', {});
  }

  function getActionClass(action: string): string {
    if (action === 'good') return 'log-good';
    if (action === 'bad') return 'log-bad';
    if (action === 'skip') return 'log-skip';
    return 'log-other';
  }
</script>

<div class="widget git-bisect">
  {#if !isActive}
    <!-- Start bisect form -->
    <div class="start-form">
      <div class="form-header">Start Git Bisect</div>
      <div class="form-fields">
        <label class="form-field">
          <span class="field-label">Bad (broken) commit:</span>
          <input
            type="text"
            class="field-input"
            bind:value={badRef}
            placeholder="HEAD"
            onkeydown={handleStartKeydown}
            disabled={starting}
          />
        </label>
        <label class="form-field">
          <span class="field-label">Good (working) commit:</span>
          <input
            type="text"
            class="field-input"
            bind:value={goodRef}
            placeholder="commit hash or tag"
            onkeydown={handleStartKeydown}
            disabled={starting}
          />
        </label>
      </div>
      <button
        type="button"
        class="start-btn"
        onclick={handleStart}
        disabled={!badRef.trim() || !goodRef.trim() || starting}
      >
        {starting ? 'Starting...' : 'Start Bisect'}
      </button>
    </div>
  {:else}
    <!-- Active bisect session -->
    <div class="bisect-header">
      <div class="status-row">
        <span class="status-label">Status:</span>
        <span class="status-value" class:status-found={isFound} class:status-active={!isFound}>
          {isFound ? 'Found' : 'Bisecting'}
        </span>
        {#if stepsRemaining !== null}
          <span class="steps-badge">~{stepsRemaining} steps left</span>
        {/if}
      </div>

      {#if current}
        <div class="current-row">
          <span class="current-label">Testing:</span>
          <code class="current-hash">{current}</code>
        </div>
      {/if}

      <!-- Progress bar -->
      <div class="progress-bar">
        <div class="progress-fill" style="width: {progressPercent}%"></div>
      </div>
      <div class="progress-info">
        <span>{goodCount} good</span>
        <span>{bad ? '1 bad' : '0 bad'}</span>
        <span>{progressPercent}%</span>
      </div>
    </div>

    {#if isFound && firstBad}
      <!-- Result display -->
      <div class="result-panel">
        <div class="result-label">First bad commit:</div>
        <code class="result-hash">{firstBad}</code>
      </div>
    {/if}

    {#if !isFound}
      <!-- Action buttons -->
      <div class="action-buttons">
        <button
          type="button"
          class="action-btn good-btn"
          onclick={handleGood}
          disabled={actionLoading}
          title="Mark current commit as good"
        >
          Good
        </button>
        <button
          type="button"
          class="action-btn bad-btn"
          onclick={handleBad}
          disabled={actionLoading}
          title="Mark current commit as bad"
        >
          Bad
        </button>
        <button
          type="button"
          class="action-btn skip-btn"
          onclick={handleSkip}
          disabled={actionLoading}
          title="Skip current commit (untestable)"
        >
          Skip
        </button>
      </div>
    {/if}

    <!-- History log -->
    {#if commandEntries.length > 0}
      <div class="log-panel">
        <div class="log-header">Bisect log</div>
        <div class="log-entries">
          {#each commandEntries as entry}
            <div class="log-entry">
              <span class="log-action {getActionClass(entry.action)}">{entry.action}</span>
              {#if entry.hash}
                <code class="log-hash">{entry.hash.length > 8 ? entry.hash.slice(0, 8) : entry.hash}</code>
              {/if}
            </div>
          {/each}
        </div>
      </div>
    {/if}

    <!-- Reset button -->
    <div class="reset-row">
      <button
        type="button"
        class="reset-btn"
        onclick={handleReset}
        disabled={actionLoading}
      >
        Reset Bisect
      </button>
    </div>
  {/if}
</div>

<style>
  .git-bisect {
    border: 1px solid var(--border-color);
    border-radius: 6px;
    background-color: var(--bg-secondary);
    font-size: 0.85em;
    font-family: var(--font-mono);
    overflow: hidden;
  }

  /* Start form */
  .start-form {
    padding: 12px;
  }

  .form-header {
    font-weight: 600;
    color: var(--fg-primary);
    margin-bottom: 10px;
  }

  .form-fields {
    display: flex;
    flex-direction: column;
    gap: 8px;
    margin-bottom: 10px;
  }

  .form-field {
    display: flex;
    flex-direction: column;
    gap: 3px;
  }

  .field-label {
    font-size: 0.85em;
    color: var(--fg-muted);
  }

  .field-input {
    padding: 4px 8px;
    background-color: var(--bg-primary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    color: var(--fg-primary);
    font-family: var(--font-mono);
    font-size: 0.9em;
  }

  .field-input:focus {
    outline: none;
    border-color: var(--accent);
  }

  .field-input:disabled {
    opacity: 0.5;
  }

  .start-btn {
    padding: 5px 14px;
    background-color: var(--accent);
    border: none;
    border-radius: 4px;
    color: white;
    font-size: 0.85em;
    font-family: var(--font-mono);
    cursor: pointer;
    font-weight: 500;
  }

  .start-btn:hover:not(:disabled) {
    opacity: 0.9;
  }

  .start-btn:disabled {
    opacity: 0.4;
    cursor: not-allowed;
  }

  /* Active bisect header */
  .bisect-header {
    padding: 10px 12px;
    border-bottom: 1px solid var(--border-color);
  }

  .status-row {
    display: flex;
    align-items: center;
    gap: 6px;
    margin-bottom: 6px;
  }

  .status-label {
    color: var(--fg-muted);
  }

  .status-value {
    font-weight: 600;
  }

  .status-active {
    color: var(--intent-warning);
  }

  .status-found {
    color: var(--intent-success);
  }

  .steps-badge {
    font-size: 0.8em;
    padding: 1px 6px;
    border-radius: 8px;
    background-color: var(--bg-tertiary);
    color: var(--fg-muted);
    margin-left: auto;
  }

  .current-row {
    display: flex;
    align-items: center;
    gap: 6px;
    margin-bottom: 8px;
  }

  .current-label {
    color: var(--fg-muted);
  }

  .current-hash {
    font-weight: 600;
    color: var(--accent);
    background-color: color-mix(in srgb, var(--accent) 10%, var(--bg-secondary));
    padding: 1px 5px;
    border-radius: 3px;
  }

  /* Progress bar */
  .progress-bar {
    height: 4px;
    background-color: var(--bg-tertiary);
    border-radius: 2px;
    overflow: hidden;
    margin-bottom: 4px;
  }

  .progress-fill {
    height: 100%;
    background-color: var(--accent);
    border-radius: 2px;
    transition: width 0.3s ease;
  }

  .progress-info {
    display: flex;
    justify-content: space-between;
    font-size: 0.8em;
    color: var(--fg-muted);
  }

  /* Result panel */
  .result-panel {
    padding: 10px 12px;
    background-color: color-mix(in srgb, var(--intent-success) 8%, var(--bg-secondary));
    border-bottom: 1px solid var(--border-color);
  }

  .result-label {
    font-size: 0.85em;
    color: var(--fg-muted);
    margin-bottom: 4px;
  }

  .result-hash {
    font-weight: 600;
    color: var(--intent-error);
    word-break: break-all;
  }

  /* Action buttons */
  .action-buttons {
    display: flex;
    gap: 6px;
    padding: 8px 12px;
    border-bottom: 1px solid var(--border-color);
  }

  .action-btn {
    flex: 1;
    padding: 5px 10px;
    border: none;
    border-radius: 4px;
    color: white;
    font-size: 0.85em;
    font-family: var(--font-mono);
    cursor: pointer;
    font-weight: 500;
    transition: opacity 0.1s;
  }

  .action-btn:hover:not(:disabled) {
    opacity: 0.9;
  }

  .action-btn:disabled {
    opacity: 0.4;
    cursor: not-allowed;
  }

  .good-btn {
    background-color: var(--intent-success);
  }

  .bad-btn {
    background-color: var(--intent-error);
  }

  .skip-btn {
    background-color: var(--intent-warning);
  }

  /* Log panel */
  .log-panel {
    border-bottom: 1px solid var(--border-color);
  }

  .log-header {
    padding: 6px 12px;
    font-size: 0.85em;
    font-weight: 500;
    color: var(--fg-muted);
    background-color: var(--bg-tertiary);
    border-bottom: 1px solid var(--border-color);
  }

  .log-entries {
    padding: 4px 12px;
    max-height: 150px;
    overflow-y: auto;
  }

  .log-entry {
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 2px 0;
  }

  .log-action {
    font-size: 0.85em;
    font-weight: 500;
    padding: 1px 5px;
    border-radius: 3px;
    min-width: 4em;
    text-align: center;
  }

  .log-good {
    background-color: color-mix(in srgb, var(--intent-success) 15%, var(--bg-tertiary));
    color: var(--intent-success);
  }

  .log-bad {
    background-color: color-mix(in srgb, var(--intent-error) 15%, var(--bg-tertiary));
    color: var(--intent-error);
  }

  .log-skip {
    background-color: color-mix(in srgb, var(--intent-warning) 15%, var(--bg-tertiary));
    color: var(--intent-warning);
  }

  .log-other {
    background-color: var(--bg-tertiary);
    color: var(--fg-muted);
  }

  .log-hash {
    font-size: 0.85em;
    color: var(--fg-secondary);
  }

  /* Reset row */
  .reset-row {
    padding: 8px 12px;
  }

  .reset-btn {
    padding: 4px 12px;
    background: var(--bg-tertiary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    color: var(--fg-secondary);
    font-size: 0.85em;
    font-family: var(--font-mono);
    cursor: pointer;
    transition: all 0.1s;
  }

  .reset-btn:hover:not(:disabled) {
    background-color: color-mix(in srgb, var(--intent-error) 15%, var(--bg-tertiary));
    border-color: var(--intent-error);
    color: var(--intent-error);
  }

  .reset-btn:disabled {
    opacity: 0.4;
    cursor: not-allowed;
  }
</style>

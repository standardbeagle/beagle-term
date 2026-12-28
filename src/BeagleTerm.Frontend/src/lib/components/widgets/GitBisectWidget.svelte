<script lang="ts">
  import type { GitClient } from '$lib/stores/git';
  import { extractBisectState, getActionClass, formatLogHash } from './git-bisect';
  import { refillOnChange } from './git-watch';
  import { nextRead, type OnPanelData } from '$lib/utils/read-order';

  interface Props {
    data: Record<string, unknown>;
    /** Session-bound RPC surface. Carries the panel repository binding; frozen clients no-op. */
    client: GitClient;
    /** False while the hosting panel is frozen. */
    connected?: boolean;
    /** Hand the post-action bisect state back to the panel, which owns `data`. */
    onData?: OnPanelData;
    /** Re-derive on repository changes (off when another widget already watches). */
    autoRefresh?: boolean;
  }

  let { data, client, connected = true, onData, autoRefresh = true }: Props = $props();

  // Follow the repository: re-derive this panel when HEAD, the index or a ref moves.
  $effect(() => {
    if (!connected || !autoRefresh || !onData) return;
    const push = onData;
    return refillOnChange('gitBisect', client, () => data, (next, read) => push(next, read));
  });


  // One reader for every producer of `data` (the PowerShell object, the restore refill's nested
  // camelCase RPC reply, and this widget's own post-action write) — see extractBisectState.
  const bisect = $derived(extractBisectState(data));
  const isActive = $derived(bisect.isActive);
  const status = $derived(bisect.status);
  const current = $derived(bisect.current ?? '');
  const good = $derived(bisect.good);
  const bad = $derived(bisect.bad ?? '');
  const stepsRemaining = $derived(bisect.stepsRemaining);
  const firstBad = $derived(bisect.firstBad ?? '');
  const logEntries = $derived(bisect.logEntries);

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
  let actionError = $state<string | null>(null);

  /**
   * Every `git:bisect:*` call answers with the post-action bisect state (`{ state, log }`), which
   * is the whole point of running one — so it is applied, not discarded. The previous version
   * subscribed to the broadcast `git:bisect:result` and did nothing with the payload except clear
   * its spinner, leaving the widget showing the state from before the step.
   *
   * The reply is camelCase (the RPC contract) while `data` is PascalCase (the PowerShell object),
   * so it is normalised here rather than teaching the template two spellings of every field.
   */
  async function runBisect(method: string, params: Record<string, unknown> = {}): Promise<void> {
    actionError = null;
    const outcome = await client.call<{ state?: Record<string, unknown>; log?: Array<Record<string, unknown>>; error?: string }>(
      method,
      params
    );
    starting = false;
    actionLoading = false;
    if (!outcome.ok) {
      if (outcome.error.code !== 'aborted') actionError = outcome.error.message;
      return;
    }
    if (outcome.value.error) {
      actionError = outcome.value.error;
      return;
    }
    const s = outcome.value.state ?? {};
    // A restored panel's `data` is the refill's nested `{ state, log }`, which the reader prefers
    // over flat fields — carried along, it would keep showing the state from before this step.
    const { state: _staleState, log: _staleLog, ...rest } = data;
    onData?.({
      ...rest,
      IsActive: s.isActive ?? false,
      Status: s.status ?? 'inactive',
      Current: s.current ?? null,
      Good: s.good ?? [],
      Bad: s.bad ?? null,
      StepsRemaining: s.stepsRemaining ?? null,
      FirstBad: s.firstBad ?? null,
      Log: (outcome.value.log ?? []).map((e) => ({
        Hash: e.hash ?? null,
        Action: e.action ?? '',
        Message: e.message ?? ''
      }))
    }, { asked: nextRead() });
  }

  function handleStart() {
    if (!badRef.trim() || !goodRef.trim()) return;
    starting = true;
    void runBisect('git:bisect:start', { bad: badRef.trim(), good: goodRef.trim() });
  }

  function handleStartKeydown(event: KeyboardEvent) {
    if (event.key === 'Enter') {
      event.preventDefault();
      handleStart();
    }
  }

  function handleGood() {
    actionLoading = true;
    void runBisect('git:bisect:good');
  }

  function handleBad() {
    actionLoading = true;
    void runBisect('git:bisect:bad');
  }

  function handleSkip() {
    actionLoading = true;
    void runBisect('git:bisect:skip');
  }

  function handleReset() {
    actionLoading = true;
    void runBisect('git:bisect:reset');
  }
</script>

<div class="widget git-bisect">
  <!-- A bisect step that failed has to say so: the action buttons look identical either way. -->
  {#if actionError}
    <p class="bisect-error" role="alert">{actionError}</p>
  {/if}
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
            disabled={starting || !connected}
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
            disabled={starting || !connected}
          />
        </label>
      </div>
      <button
        type="button"
        class="start-btn"
        onclick={handleStart}
        disabled={!badRef.trim() || !goodRef.trim() || starting || !connected}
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
          disabled={actionLoading || !connected}
          title="Mark current commit as good"
        >
          Good
        </button>
        <button
          type="button"
          class="action-btn bad-btn"
          onclick={handleBad}
          disabled={actionLoading || !connected}
          title="Mark current commit as bad"
        >
          Bad
        </button>
        <button
          type="button"
          class="action-btn skip-btn"
          onclick={handleSkip}
          disabled={actionLoading || !connected}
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
                <code class="log-hash">{formatLogHash(entry.hash)}</code>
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
        disabled={actionLoading || !connected}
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
    color: var(--text-on-accent);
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

  .bisect-error {
    margin: 0 0 8px;
    padding: 6px 8px;
    border-radius: 4px;
    font-size: 0.8rem;
    color: var(--intent-error, #e06c6c);
    background: color-mix(in srgb, var(--intent-error, #e06c6c) 10%, transparent);
  }
</style>

<script lang="ts">
  import { onMount, onDestroy } from 'svelte';
  import { send, on } from '$lib/stores/messages';
  import {
    parseConflicts,
    applyResolutions,
    type ConflictParseResult,
  } from '$lib/utils/merge-conflict';

  interface Props {
    data: Record<string, unknown>;
  }

  let { data }: Props = $props();

  // Merge state from data
  const isMerging = $derived((data.IsMerging ?? data.isMerging ?? false) as boolean);
  const isRebasing = $derived((data.IsRebasing ?? data.isRebasing ?? false) as boolean);
  const isCherryPicking = $derived((data.IsCherryPicking ?? data.isCherryPicking ?? false) as boolean);
  const mergeHead = $derived((data.MergeHead ?? data.mergeHead ?? '') as string);
  const message = $derived((data.Message ?? data.message ?? '') as string);
  const conflictedFilePaths = $derived(
    ((data.ConflictedFiles ?? data.conflictedFiles ?? []) as Array<{ path?: string; Path?: string }>)
      .map(f => f.path ?? f.Path ?? '')
      .filter(Boolean)
  );

  // Rebase state
  const rebaseData = $derived(data.Rebase ?? data.rebase);
  const rebaseStep = $derived(rebaseData ? (rebaseData as Record<string, unknown>).currentStep as number : 0);
  const rebaseTotal = $derived(rebaseData ? (rebaseData as Record<string, unknown>).totalSteps as number : 0);
  const rebaseDone = $derived(
    rebaseData
      ? ((rebaseData as Record<string, unknown>).done as Array<{ action: string; hash: string; subject: string }>) ?? []
      : []
  );
  const rebaseTodo = $derived(
    rebaseData
      ? ((rebaseData as Record<string, unknown>).todo as Array<{ action: string; hash: string; subject: string }>) ?? []
      : []
  );
  const isInteractiveRebase = $derived(
    rebaseData ? ((rebaseData as Record<string, unknown>).isInteractive as boolean) ?? false : false
  );

  const operationLabel = $derived(
    isMerging ? 'Merge' : isRebasing ? 'Rebase' : isCherryPicking ? 'Cherry-pick' : 'Conflict'
  );

  // UI state
  let selectedFilePath = $state<string | null>(null);
  let conflictParsed = $state<ConflictParseResult | null>(null);
  let conflictLoading = $state(false);
  let actionInProgress = $state(false);
  let feedback = $state<{ msg: string; type: 'success' | 'error' } | null>(null);
  let feedbackTimer: ReturnType<typeof setTimeout> | null = null;
  let resolvedFiles = $state<Set<string>>(new Set());

  // Rebase todo editing
  let editingTodo = $state(false);
  let editableTodo = $state<Array<{ action: string; hash: string; subject: string }>>([]);

  let unsubs: (() => void)[] = [];

  function showFeedback(msg: string, type: 'success' | 'error') {
    feedback = { msg, type };
    if (feedbackTimer) clearTimeout(feedbackTimer);
    feedbackTimer = setTimeout(() => { feedback = null; }, 4000);
  }

  onMount(() => {
    unsubs.push(on<{ path: string; content: string; regions: unknown[]; conflictCount: number; error?: string }>(
      'git:conflictFile:result', (p) => {
        conflictLoading = false;
        if (p.error) {
          showFeedback(p.error, 'error');
          return;
        }
        conflictParsed = parseConflicts(p.content);
      }
    ));

    unsubs.push(on<{ success: boolean; error?: string }>('git:resolveFile:result', (p) => {
      actionInProgress = false;
      if (p.success && selectedFilePath) {
        resolvedFiles = new Set([...resolvedFiles, selectedFilePath]);
        showFeedback(`Resolved: ${selectedFilePath}`, 'success');
        selectedFilePath = null;
        conflictParsed = null;
        send('git:statusRefresh', {});
      } else {
        showFeedback(p.error ?? 'Failed to resolve', 'error');
      }
    }));

    unsubs.push(on<{ success: boolean; error?: string }>('git:checkoutConflict:result', (p) => {
      actionInProgress = false;
      if (p.success && selectedFilePath) {
        resolvedFiles = new Set([...resolvedFiles, selectedFilePath]);
        showFeedback(`Accepted version for: ${selectedFilePath}`, 'success');
        send('git:statusRefresh', {});
      } else {
        showFeedback(p.error ?? 'Failed', 'error');
      }
    }));

    // Merge/rebase action results
    const actionResultHandler = (label: string) => (p: { success: boolean; error?: string }) => {
      actionInProgress = false;
      if (p.success) {
        showFeedback(`${label} successful`, 'success');
        send('git:statusRefresh', {});
      } else {
        showFeedback(p.error ?? `${label} failed`, 'error');
      }
    };

    unsubs.push(on('git:merge:abort:result', actionResultHandler('Merge abort')));
    unsubs.push(on('git:merge:continue:result', actionResultHandler('Merge continue')));
    unsubs.push(on('git:rebase:abort:result', actionResultHandler('Rebase abort')));
    unsubs.push(on('git:rebase:continue:result', actionResultHandler('Rebase continue')));
    unsubs.push(on('git:rebase:skip:result', actionResultHandler('Rebase skip')));
    unsubs.push(on('git:rebase:editTodo:result', (p: { success: boolean }) => {
      editingTodo = false;
      if (p.success) showFeedback('Todo list updated', 'success');
    }));
  });

  onDestroy(() => {
    unsubs.forEach(u => u());
    if (feedbackTimer) clearTimeout(feedbackTimer);
  });

  function loadConflictFile(path: string) {
    selectedFilePath = path;
    conflictParsed = null;
    conflictLoading = true;
    send('git:conflictFile', { path });
  }

  function resolveRegion(index: number, choice: 'ours' | 'theirs' | 'both') {
    if (!conflictParsed) return;
    conflictParsed.regions[index].resolution = choice;
    conflictParsed.regions[index].customContent = null;
    conflictParsed = { ...conflictParsed };
  }

  function saveResolution() {
    if (!conflictParsed || !selectedFilePath) return;
    const content = applyResolutions(conflictParsed);
    if (content === null) {
      showFeedback('Resolve all conflicts first', 'error');
      return;
    }
    actionInProgress = true;
    send('git:resolveFile', { path: selectedFilePath, content });
  }

  function acceptOurs(path: string) {
    actionInProgress = true;
    selectedFilePath = path;
    send('git:checkoutConflict', { path, side: '--ours' });
  }

  function acceptTheirs(path: string) {
    actionInProgress = true;
    selectedFilePath = path;
    send('git:checkoutConflict', { path, side: '--theirs' });
  }

  function abortOperation() {
    actionInProgress = true;
    if (isMerging) send('git:merge:abort', {});
    else if (isRebasing) send('git:rebase:abort', {});
    else if (isCherryPicking) send('git:cherryPick:abort', {});
  }

  function continueOperation() {
    actionInProgress = true;
    if (isMerging) send('git:merge:continue', {});
    else if (isRebasing) send('git:rebase:continue', {});
    else if (isCherryPicking) send('git:cherryPick:continue', {});
  }

  function skipRebaseStep() {
    actionInProgress = true;
    send('git:rebase:skip', {});
  }

  function startEditTodo() {
    editableTodo = rebaseTodo.map(e => ({ ...e }));
    editingTodo = true;
  }

  function moveTodoEntry(index: number, direction: -1 | 1) {
    const newIndex = index + direction;
    if (newIndex < 0 || newIndex >= editableTodo.length) return;
    const temp = editableTodo[index];
    editableTodo[index] = editableTodo[newIndex];
    editableTodo[newIndex] = temp;
    editableTodo = [...editableTodo];
  }

  function changeTodoAction(index: number, action: string) {
    editableTodo[index] = { ...editableTodo[index], action };
    editableTodo = [...editableTodo];
  }

  function saveTodo() {
    send('git:rebase:editTodo', { entries: editableTodo });
  }

  const unresolvedCount = $derived(
    conflictParsed ? conflictParsed.regions.filter(r => r.resolution === null).length : 0
  );

  const allFilesResolved = $derived(
    conflictedFilePaths.length > 0 && conflictedFilePaths.every(p => resolvedFiles.has(p))
  );
</script>

<div class="widget git-conflict-card">
  <!-- Header -->
  <div class="conflict-header">
    <div class="header-left">
      <span class="operation-badge" class:merge={isMerging} class:rebase={isRebasing} class:cherry={isCherryPicking}>
        {operationLabel}
      </span>
      {#if mergeHead}
        <span class="merge-head" title={mergeHead}>{mergeHead.substring(0, 8)}</span>
      {/if}
      {#if isRebasing && rebaseTotal > 0}
        <span class="rebase-progress">{rebaseStep}/{rebaseTotal}</span>
      {/if}
      <span class="conflict-count">{conflictedFilePaths.length} conflict{conflictedFilePaths.length !== 1 ? 's' : ''}</span>
    </div>
    <div class="header-actions">
      {#if isRebasing}
        <button type="button" class="action-btn" onclick={skipRebaseStep} disabled={actionInProgress} title="Skip this commit">
          Skip
        </button>
      {/if}
      <button type="button" class="action-btn continue-btn" onclick={continueOperation}
        disabled={actionInProgress || !allFilesResolved}
        title={allFilesResolved ? 'Continue' : 'Resolve all conflicts first'}>
        Continue
      </button>
      <button type="button" class="action-btn abort-btn" onclick={abortOperation} disabled={actionInProgress}>
        Abort
      </button>
    </div>
  </div>

  <!-- Feedback -->
  {#if feedback}
    <div class="feedback-toast" class:success={feedback.type === 'success'} class:error={feedback.type === 'error'}>
      {feedback.msg}
    </div>
  {/if}

  <!-- Merge message -->
  {#if message}
    <div class="merge-message">{message}</div>
  {/if}

  <!-- Rebase progress -->
  {#if isRebasing && rebaseTotal > 0}
    <div class="rebase-progress-section">
      <div class="rebase-bar">
        <div class="rebase-bar-fill" style:width="{Math.round((rebaseStep / rebaseTotal) * 100)}%"></div>
      </div>
      {#if isInteractiveRebase}
        <div class="rebase-todo-header">
          <span class="section-label">Rebase plan</span>
          {#if !editingTodo}
            <button type="button" class="toolbar-btn" onclick={startEditTodo}>Edit</button>
          {:else}
            <button type="button" class="toolbar-btn" onclick={saveTodo}>Save</button>
            <button type="button" class="toolbar-btn" onclick={() => editingTodo = false}>Cancel</button>
          {/if}
        </div>

        <!-- Done entries -->
        {#if rebaseDone.length > 0}
          <div class="todo-section done-section">
            {#each rebaseDone as entry}
              <div class="todo-entry done">
                <span class="todo-action" style:color="var(--fg-muted)">{entry.action}</span>
                <span class="todo-hash">{entry.hash.substring(0, 7)}</span>
                <span class="todo-subject">{entry.subject}</span>
                <span class="todo-done-mark">&#x2713;</span>
              </div>
            {/each}
          </div>
        {/if}

        <!-- Current / Todo entries -->
        {#if editingTodo}
          <div class="todo-section">
            {#each editableTodo as entry, i}
              <div class="todo-entry editable">
                <select class="todo-action-select" value={entry.action} onchange={(e) => changeTodoAction(i, (e.target as HTMLSelectElement).value)}>
                  <option value="pick">pick</option>
                  <option value="reword">reword</option>
                  <option value="edit">edit</option>
                  <option value="squash">squash</option>
                  <option value="fixup">fixup</option>
                  <option value="drop">drop</option>
                </select>
                <span class="todo-hash">{entry.hash.substring(0, 7)}</span>
                <span class="todo-subject">{entry.subject}</span>
                <div class="todo-move-btns">
                  <button type="button" class="move-btn" onclick={() => moveTodoEntry(i, -1)} disabled={i === 0}>&uarr;</button>
                  <button type="button" class="move-btn" onclick={() => moveTodoEntry(i, 1)} disabled={i === editableTodo.length - 1}>&darr;</button>
                </div>
              </div>
            {/each}
          </div>
        {:else if rebaseTodo.length > 0}
          <div class="todo-section">
            {#each rebaseTodo as entry}
              <div class="todo-entry">
                <span class="todo-action" data-action={entry.action}>{entry.action}</span>
                <span class="todo-hash">{entry.hash.substring(0, 7)}</span>
                <span class="todo-subject">{entry.subject}</span>
              </div>
            {/each}
          </div>
        {/if}
      {/if}
    </div>
  {/if}

  <!-- Conflicted files list -->
  <div class="conflict-files">
    <div class="section-label-row">
      <span class="section-label">Conflicted files</span>
    </div>
    {#each conflictedFilePaths as filePath}
      <div class="conflict-file-row" class:resolved={resolvedFiles.has(filePath)} class:selected={selectedFilePath === filePath}>
        <button type="button" class="conflict-file-btn" onclick={() => loadConflictFile(filePath)}>
          <span class="conflict-icon">{resolvedFiles.has(filePath) ? '&#x2713;' : '&#x2716;'}</span>
          <span class="conflict-file-path">{filePath}</span>
        </button>
        <div class="conflict-file-actions">
          <button type="button" class="quick-resolve-btn ours" onclick={() => acceptOurs(filePath)} title="Accept ours" disabled={actionInProgress}>
            Ours
          </button>
          <button type="button" class="quick-resolve-btn theirs" onclick={() => acceptTheirs(filePath)} title="Accept theirs" disabled={actionInProgress}>
            Theirs
          </button>
        </div>
      </div>
    {/each}
  </div>

  <!-- Conflict resolution editor -->
  {#if selectedFilePath && !resolvedFiles.has(selectedFilePath)}
    <div class="conflict-editor">
      {#if conflictLoading}
        <div class="editor-loading">Loading conflicts for {selectedFilePath}...</div>
      {:else if conflictParsed}
        <div class="editor-toolbar">
          <span class="editor-file-path">{selectedFilePath}</span>
          <span class="editor-count">{unresolvedCount} of {conflictParsed.totalCount} unresolved</span>
          <button type="button" class="toolbar-btn save-btn" onclick={saveResolution}
            disabled={unresolvedCount > 0 || actionInProgress}>
            {actionInProgress ? '...' : 'Save & Mark Resolved'}
          </button>
        </div>

        <div class="conflict-regions">
          {#each conflictParsed.regions as region, i}
            <div class="conflict-region" class:resolved={region.resolution !== null}>
              <div class="region-header">
                <span class="region-label">Conflict {i + 1}</span>
                <div class="region-actions">
                  <button type="button" class="resolve-btn" class:active={region.resolution === 'ours'}
                    onclick={() => resolveRegion(i, 'ours')}>
                    Accept Current
                  </button>
                  <button type="button" class="resolve-btn" class:active={region.resolution === 'theirs'}
                    onclick={() => resolveRegion(i, 'theirs')}>
                    Accept Incoming
                  </button>
                  <button type="button" class="resolve-btn" class:active={region.resolution === 'both'}
                    onclick={() => resolveRegion(i, 'both')}>
                    Accept Both
                  </button>
                </div>
              </div>

              <div class="region-content">
                <div class="side ours-side" class:chosen={region.resolution === 'ours' || region.resolution === 'both'}>
                  <div class="side-label">
                    <span class="side-tag ours-tag">Current</span>
                    {#if region.oursLabel}
                      <span class="side-ref">{region.oursLabel}</span>
                    {/if}
                  </div>
                  <pre class="side-code">{region.ours || '(empty)'}</pre>
                </div>

                {#if region.base !== null}
                  <div class="side base-side">
                    <div class="side-label">
                      <span class="side-tag base-tag">Base</span>
                    </div>
                    <pre class="side-code">{region.base || '(empty)'}</pre>
                  </div>
                {/if}

                <div class="side theirs-side" class:chosen={region.resolution === 'theirs' || region.resolution === 'both'}>
                  <div class="side-label">
                    <span class="side-tag theirs-tag">Incoming</span>
                    {#if region.theirsLabel}
                      <span class="side-ref">{region.theirsLabel}</span>
                    {/if}
                  </div>
                  <pre class="side-code">{region.theirs || '(empty)'}</pre>
                </div>
              </div>
            </div>
          {/each}
        </div>
      {/if}
    </div>
  {/if}
</div>

<style>
  .git-conflict-card {
    border: 1px solid var(--intent-error);
    border-radius: 6px;
    background-color: var(--bg-secondary);
    font-size: 0.85em;
    font-family: var(--font-mono);
    overflow: hidden;
  }

  /* ── Header ─────────────────────────── */
  .conflict-header {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: 8px;
    padding: 8px 12px;
    background: linear-gradient(90deg, color-mix(in srgb, var(--intent-error) 12%, var(--bg-tertiary)), var(--bg-tertiary));
    border-bottom: 1px solid var(--border-color);
  }

  .header-left {
    display: flex;
    align-items: center;
    gap: 8px;
    min-width: 0;
  }

  .operation-badge {
    padding: 2px 8px;
    border-radius: 3px;
    font-size: 0.85em;
    font-weight: 600;
    text-transform: uppercase;
    letter-spacing: 0.03em;
  }

  .operation-badge.merge {
    background-color: color-mix(in srgb, var(--accent) 20%, var(--bg-secondary));
    color: var(--accent);
  }

  .operation-badge.rebase {
    background-color: color-mix(in srgb, var(--ansi-magenta) 20%, var(--bg-secondary));
    color: var(--ansi-magenta);
  }

  .operation-badge.cherry {
    background-color: color-mix(in srgb, var(--intent-warning) 20%, var(--bg-secondary));
    color: var(--intent-warning);
  }

  .merge-head {
    font-size: 0.85em;
    color: var(--fg-muted);
  }

  .rebase-progress {
    font-size: 0.85em;
    color: var(--fg-muted);
  }

  .conflict-count {
    font-size: 0.85em;
    color: var(--intent-error);
    font-weight: 500;
  }

  .header-actions {
    display: flex;
    gap: 4px;
    flex-shrink: 0;
  }

  .action-btn {
    padding: 3px 8px;
    background: var(--bg-secondary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: var(--fg-secondary);
    font-family: var(--font-mono);
    font-size: 0.85em;
    cursor: pointer;
    transition: all 0.1s;
  }

  .action-btn:hover:not(:disabled) {
    background-color: var(--bg-hover);
    color: var(--fg-primary);
  }

  .action-btn:disabled { opacity: 0.4; cursor: not-allowed; }

  .continue-btn:not(:disabled) {
    border-color: color-mix(in srgb, var(--intent-success) 40%, var(--border-color));
    color: var(--intent-success);
  }

  .continue-btn:hover:not(:disabled) {
    background-color: color-mix(in srgb, var(--intent-success) 12%, var(--bg-secondary));
  }

  .abort-btn:hover:not(:disabled) {
    background-color: color-mix(in srgb, var(--intent-error) 12%, var(--bg-secondary));
    border-color: var(--intent-error);
    color: var(--intent-error);
  }

  /* ── Feedback ─────────────────────────── */
  .feedback-toast {
    padding: 4px 12px;
    font-size: 0.85em;
    text-align: center;
  }

  .feedback-toast.success {
    background-color: color-mix(in srgb, var(--intent-success) 12%, var(--bg-secondary));
    color: var(--intent-success);
  }

  .feedback-toast.error {
    background-color: color-mix(in srgb, var(--intent-error) 12%, var(--bg-secondary));
    color: var(--intent-error);
  }

  .merge-message {
    padding: 6px 12px;
    font-size: 0.9em;
    color: var(--fg-secondary);
    border-bottom: 1px solid var(--border-color);
    background-color: color-mix(in srgb, var(--accent) 5%, var(--bg-secondary));
  }

  /* ── Rebase progress ───────────────────── */
  .rebase-progress-section {
    border-bottom: 1px solid var(--border-color);
  }

  .rebase-bar {
    height: 3px;
    background-color: var(--bg-tertiary);
  }

  .rebase-bar-fill {
    height: 100%;
    background-color: var(--ansi-magenta);
    transition: width 0.3s ease;
  }

  .rebase-todo-header {
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 4px 12px;
  }

  .section-label {
    font-size: 0.8em;
    font-weight: 600;
    color: var(--fg-muted);
    text-transform: uppercase;
    letter-spacing: 0.05em;
  }

  .toolbar-btn {
    padding: 1px 6px;
    background: var(--bg-tertiary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: var(--fg-muted);
    font-size: 0.8em;
    font-family: var(--font-mono);
    cursor: pointer;
    transition: all 0.1s;
  }

  .toolbar-btn:hover { color: var(--fg-primary); border-color: var(--fg-muted); }

  .todo-section {
    max-height: 150px;
    overflow-y: auto;
  }

  .done-section {
    opacity: 0.6;
  }

  .todo-entry {
    display: flex;
    align-items: center;
    gap: 6px;
    padding: 2px 12px;
    font-size: 0.9em;
  }

  .todo-entry.done { color: var(--fg-muted); }

  .todo-action {
    width: 50px;
    flex-shrink: 0;
    font-weight: 500;
  }

  .todo-action[data-action="pick"] { color: var(--intent-success); }
  .todo-action[data-action="reword"] { color: var(--accent); }
  .todo-action[data-action="edit"] { color: var(--intent-warning); }
  .todo-action[data-action="squash"] { color: var(--ansi-magenta); }
  .todo-action[data-action="fixup"] { color: var(--ansi-magenta); }
  .todo-action[data-action="drop"] { color: var(--intent-error); }

  .todo-hash {
    color: var(--accent);
    flex-shrink: 0;
    width: 55px;
  }

  .todo-subject {
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    min-width: 0;
  }

  .todo-done-mark {
    color: var(--intent-success);
    margin-left: auto;
    flex-shrink: 0;
  }

  .todo-action-select {
    width: 65px;
    padding: 1px 2px;
    background: var(--bg-primary);
    border: 1px solid var(--border-color);
    border-radius: 2px;
    color: var(--fg-primary);
    font-family: var(--font-mono);
    font-size: 0.9em;
    flex-shrink: 0;
  }

  .todo-move-btns {
    display: flex;
    gap: 2px;
    margin-left: auto;
    flex-shrink: 0;
  }

  .move-btn {
    padding: 0 4px;
    background: var(--bg-tertiary);
    border: 1px solid var(--border-color);
    border-radius: 2px;
    color: var(--fg-muted);
    font-size: 0.85em;
    cursor: pointer;
  }

  .move-btn:hover:not(:disabled) { color: var(--fg-primary); }
  .move-btn:disabled { opacity: 0.3; cursor: not-allowed; }

  /* ── Conflicted files ──────────────────── */
  .conflict-files {
    border-bottom: 1px solid var(--border-color);
  }

  .section-label-row {
    padding: 4px 12px;
  }

  .conflict-file-row {
    display: flex;
    align-items: center;
    padding: 2px 12px;
    transition: background-color 0.1s;
  }

  .conflict-file-row:hover { background-color: var(--bg-hover); }
  .conflict-file-row.selected { background-color: color-mix(in srgb, var(--accent) 8%, var(--bg-secondary)); }
  .conflict-file-row.resolved { opacity: 0.6; }

  .conflict-file-btn {
    display: flex;
    align-items: center;
    gap: 6px;
    flex: 1;
    background: transparent;
    border: none;
    color: var(--fg-primary);
    font-family: var(--font-mono);
    font-size: 1em;
    cursor: pointer;
    text-align: left;
    padding: 2px 0;
    min-width: 0;
  }

  .conflict-icon {
    flex-shrink: 0;
    width: 1.5em;
    text-align: center;
  }

  .conflict-file-row:not(.resolved) .conflict-icon { color: var(--intent-error); }
  .conflict-file-row.resolved .conflict-icon { color: var(--intent-success); }

  .conflict-file-path {
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .conflict-file-actions {
    display: flex;
    gap: 3px;
    flex-shrink: 0;
    opacity: 0;
    transition: opacity 0.1s;
  }

  .conflict-file-row:hover .conflict-file-actions { opacity: 1; }

  .quick-resolve-btn {
    padding: 1px 6px;
    background: var(--bg-tertiary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: var(--fg-muted);
    font-size: 0.8em;
    font-family: var(--font-mono);
    cursor: pointer;
    transition: all 0.1s;
  }

  .quick-resolve-btn.ours:hover {
    background-color: color-mix(in srgb, var(--accent) 15%, var(--bg-tertiary));
    border-color: var(--accent);
    color: var(--accent);
  }

  .quick-resolve-btn.theirs:hover {
    background-color: color-mix(in srgb, var(--intent-success) 15%, var(--bg-tertiary));
    border-color: var(--intent-success);
    color: var(--intent-success);
  }

  .quick-resolve-btn:disabled { opacity: 0.4; cursor: not-allowed; }

  /* ── Conflict editor ───────────────────── */
  .conflict-editor {
    border-top: 1px solid var(--border-color);
    max-height: 500px;
    overflow-y: auto;
  }

  .editor-loading {
    padding: 16px;
    text-align: center;
    color: var(--fg-muted);
    font-style: italic;
  }

  .editor-toolbar {
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 6px 12px;
    background-color: var(--bg-tertiary);
    border-bottom: 1px solid var(--border-color);
    position: sticky;
    top: 0;
    z-index: 1;
  }

  .editor-file-path {
    font-weight: 500;
    color: var(--fg-primary);
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    min-width: 0;
  }

  .editor-count {
    font-size: 0.85em;
    color: var(--fg-muted);
    margin-left: auto;
    flex-shrink: 0;
  }

  .save-btn:not(:disabled) {
    background-color: var(--intent-success);
    border-color: var(--intent-success);
    color: white;
  }

  .save-btn:hover:not(:disabled) { filter: brightness(1.1); }

  /* ── Conflict regions ──────────────────── */
  .conflict-regions {
    padding: 0;
  }

  .conflict-region {
    border-bottom: 1px solid var(--border-color);
  }

  .conflict-region:last-child { border-bottom: none; }

  .conflict-region.resolved {
    opacity: 0.7;
  }

  .region-header {
    display: flex;
    align-items: center;
    justify-content: space-between;
    padding: 4px 12px;
    background-color: color-mix(in srgb, var(--intent-error) 6%, var(--bg-secondary));
    border-bottom: 1px solid var(--border-color);
  }

  .conflict-region.resolved .region-header {
    background-color: color-mix(in srgb, var(--intent-success) 6%, var(--bg-secondary));
  }

  .region-label {
    font-size: 0.85em;
    font-weight: 500;
    color: var(--fg-muted);
  }

  .region-actions {
    display: flex;
    gap: 3px;
  }

  .resolve-btn {
    padding: 2px 8px;
    background: var(--bg-tertiary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: var(--fg-secondary);
    font-size: 0.8em;
    font-family: var(--font-mono);
    cursor: pointer;
    transition: all 0.1s;
  }

  .resolve-btn:hover {
    background-color: var(--bg-hover);
    color: var(--fg-primary);
    border-color: var(--fg-muted);
  }

  .resolve-btn.active {
    background-color: color-mix(in srgb, var(--accent) 20%, var(--bg-tertiary));
    border-color: var(--accent);
    color: var(--accent);
    font-weight: 500;
  }

  .region-content {
    display: flex;
    gap: 0;
  }

  .side {
    flex: 1;
    min-width: 0;
    border-right: 1px solid var(--border-color);
  }

  .side:last-child { border-right: none; }

  .side.chosen {
    background-color: color-mix(in srgb, var(--accent) 5%, var(--bg-secondary));
  }

  .side-label {
    display: flex;
    align-items: center;
    gap: 6px;
    padding: 3px 8px;
    border-bottom: 1px solid var(--border-color);
    background-color: var(--bg-tertiary);
  }

  .side-tag {
    padding: 1px 5px;
    border-radius: 2px;
    font-size: 0.75em;
    font-weight: 600;
    text-transform: uppercase;
    letter-spacing: 0.03em;
  }

  .ours-tag {
    background-color: color-mix(in srgb, var(--accent) 20%, var(--bg-secondary));
    color: var(--accent);
  }

  .theirs-tag {
    background-color: color-mix(in srgb, var(--intent-success) 20%, var(--bg-secondary));
    color: var(--intent-success);
  }

  .base-tag {
    background-color: color-mix(in srgb, var(--fg-muted) 15%, var(--bg-secondary));
    color: var(--fg-muted);
  }

  .side-ref {
    font-size: 0.8em;
    color: var(--fg-muted);
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .side-code {
    margin: 0;
    padding: 6px 8px;
    font-size: 0.9em;
    line-height: 1.4;
    white-space: pre-wrap;
    word-break: break-word;
    color: var(--fg-primary);
    min-height: 24px;
    overflow-x: auto;
  }

  .ours-side .side-code {
    background-color: color-mix(in srgb, var(--accent) 4%, var(--bg-primary));
  }

  .theirs-side .side-code {
    background-color: color-mix(in srgb, var(--intent-success) 4%, var(--bg-primary));
  }

  .base-side .side-code {
    background-color: var(--bg-primary);
    color: var(--fg-secondary);
  }
</style>

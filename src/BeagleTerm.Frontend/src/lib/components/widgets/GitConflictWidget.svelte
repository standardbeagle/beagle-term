<script lang="ts">
  import { onDestroy, untrack } from 'svelte';
  import type { GitClient } from '$lib/stores/git';
  import { refillOnChange } from './git-watch';
  import { nextRead, type OnPanelData } from '$lib/utils/read-order';
  import {
    parseConflicts,
    applyResolutions,
    type ConflictParseResult,
  } from '$lib/utils/merge-conflict';
  import { conflictSides, extractMergeState, operationInProgress } from './git-conflict';
  import { ConfirmGate } from './git-ops';

  interface Props {
    data: Record<string, unknown>;
    /** Session-bound RPC surface. Carries the panel repository binding; frozen clients no-op. */
    client: GitClient;
    /** False while the hosting panel is frozen. */
    connected?: boolean;
    /** Hand refreshed merge/rebase state back to the panel, which owns `data`. */
    onData?: OnPanelData;
    /** Re-derive on repository changes (off when another widget already watches). */
    autoRefresh?: boolean;
  }

  let { data, client, connected = true, onData, autoRefresh = true }: Props = $props();

  // Follow the repository: re-derive this panel when HEAD, the index or a ref moves.
  $effect(() => {
    if (!connected || !autoRefresh || !onData) return;
    const push = onData;
    return refillOnChange('gitConflict', client, () => data, (next, read) => push(next, read));
  });


  // Both producers of `data` (the PowerShell object and the camelCase `git:mergeState` reply)
  // through one reader — see git-conflict.ts.
  const merge = $derived(extractMergeState(data));
  const isMerging = $derived(merge.isMerging);
  const isRebasing = $derived(merge.isRebasing);
  const isCherryPicking = $derived(merge.isCherryPicking);
  const isReverting = $derived(merge.isReverting);
  const mergeHead = $derived(merge.mergeHead);
  const message = $derived(merge.message);
  const conflictedFilePaths = $derived(merge.conflictedFiles);
  const sides = $derived(conflictSides(merge));

  // Rebase state
  const rebaseStep = $derived(merge.rebase?.currentStep ?? 0);
  const rebaseTotal = $derived(merge.rebase?.totalSteps ?? 0);
  const rebaseDone = $derived(merge.rebase?.done ?? []);
  const rebaseTodo = $derived(merge.rebase?.todo ?? []);
  const isInteractiveRebase = $derived(merge.rebase?.isInteractive ?? false);

  const operationLabel = $derived(
    isMerging ? 'Merge' : isRebasing ? 'Rebase' : isCherryPicking ? 'Cherry-pick' : isReverting ? 'Revert' : 'Conflict'
  );

  // UI state
  let selectedFilePath = $state<string | null>(null);
  let conflictParsed = $state<ConflictParseResult | null>(null);
  let conflictLoading = $state(false);
  let actionInProgress = $state(false);
  let feedback = $state<{ msg: string; type: 'success' | 'error' } | null>(null);
  let feedbackTimer: ReturnType<typeof setTimeout> | null = null;

  onDestroy(() => {
    if (feedbackTimer) clearTimeout(feedbackTimer);
    if (armTimer) clearTimeout(armTimer);
  });

  // Abort and Skip throw away conflict answers, so each takes a second press.
  const gate = new ConfirmGate();
  let armed = $state<string | null>(null);
  let armTimer: ReturnType<typeof setTimeout> | null = null;
  function disarm() {
    if (armTimer) clearTimeout(armTimer);
    armTimer = null;
    armed = null;
    gate.disarm();
  }
  function confirmed(key: 'abort' | 'skip'): boolean {
    if (gate.press(key, Date.now())) {
      disarm();
      return true;
    }
    armed = key;
    if (armTimer) clearTimeout(armTimer);
    armTimer = setTimeout(disarm, 4000);
    return false;
  }

  let resolvedFiles = $state<Set<string>>(new Set());

  // Which stop this is. A file can conflict again at a later commit, so what was chosen for one stop
  // says nothing about the next.
  const operationStep = $derived(
    `${operationLabel}:${merge.mergeHead}:${merge.rebase?.currentCommit ?? ''}:${rebaseStep}`
  );
  $effect(() => {
    void operationStep;
    untrack(() => {
      selectedFilePath = null;
      conflictParsed = null;
      disarm();
    });
  });
  // Fresh state is the truth about what is still unresolved: a file it lists is, whatever was
  // pressed here before.
  $effect(() => {
    void data;
    untrack(() => { resolvedFiles = new Set(); });
  });

  // Rebase todo editing
  let editingTodo = $state(false);
  let editableTodo = $state<Array<{ action: string; hash: string; subject: string }>>([]);
  /** The plan as it stood when Edit was pressed: the host saves the edit only over this one. */
  let todoAsOpened: Array<{ action: string; hash: string; subject: string }> = [];
  // An edit belongs to one rebase; the next one starts from its own plan.
  $effect(() => { if (!isRebasing) editingTodo = false; });

  function showFeedback(msg: string, type: 'success' | 'error') {
    feedback = { msg, type };
    if (feedbackTimer) clearTimeout(feedbackTimer);
    feedbackTimer = setTimeout(() => { feedback = null; }, 4000);
  }

  /**
   * Every conflict action goes through the panel's client, so it names the repository it is
   * resolving. These were bare `send()` calls with no session and no correlation: two conflict
   * panels open on two repositories both consumed each other's `git:resolveFile:result`, and each
   * would mark ITS selected file resolved on the other's success.
   */
  async function act(
    method: string,
    params: Record<string, unknown>,
    label: string,
    onSuccess?: () => void
  ): Promise<boolean> {
    actionInProgress = true;
    const outcome = await client.call<{ success?: boolean; error?: string }>(method, params);
    actionInProgress = false;

    if (!outcome.ok) {
      if (outcome.error.code !== 'aborted') showFeedback(outcome.error.message, 'error');
      return false;
    }
    if (outcome.value.success === false) {
      // Continue and Skip also "fail" when the next commit conflicts: the state has moved on, and
      // the view must show the new conflict rather than the one just answered.
      const before = operationStep;
      await refreshMergeState();
      if (method !== 'git:rebase:editTodo' && hasOperation && operationStep !== before) showFeedback('Stopped at the next commit that conflicts', 'error');
      else showFeedback(outcome.value.error ?? `${label} failed`, 'error');
      return false;
    }
    onSuccess?.();
    showFeedback(`${label} successful`, 'success');
    await refreshMergeState();
    return true;
  }

  /**
   * Re-read merge/rebase state after anything that could have changed it, and hand it to the
   * panel. Previously each action fired `git:statusRefresh` and ignored the answer, so the banner
   * kept claiming a merge was in progress after it had been aborted.
   */
  async function refreshMergeState(): Promise<void> {
    const asked = nextRead();
    const outcome = await client.call<Record<string, unknown>>('git:mergeState');
    if (!outcome.ok) return;
    // Replaced, not merged over the old payload: a PowerShell-spawned panel's `data` is PascalCase
    // and the reply camelCase, so a merge kept both spellings side by side and the stale one could
    // still be read — the banner went on saying "Merge" after the merge was aborted.
    const repoPath = data.RepoPath;
    onData?.(repoPath === undefined ? outcome.value : { RepoPath: repoPath, ...outcome.value }, { asked });
  }

  async function loadConflictFile(path: string) {
    selectedFilePath = path;
    conflictParsed = null;
    conflictLoading = true;

    const outcome = await client.call<{ content?: string; error?: string }>('git:conflictFile', { path });
    conflictLoading = false;
    // The user may have selected a different file while this was in flight.
    if (selectedFilePath !== path) return;
    if (!outcome.ok) {
      if (outcome.error.code !== 'aborted') showFeedback(outcome.error.message, 'error');
      return;
    }
    conflictParsed = parseConflicts(outcome.value.content ?? '');
  }

  function resolveRegion(index: number, choice: 'ours' | 'theirs' | 'both') {
    if (!conflictParsed) return;
    conflictParsed.regions[index].resolution = choice;
    conflictParsed.regions[index].customContent = null;
    conflictParsed = { ...conflictParsed };
  }

  async function saveResolution() {
    if (!conflictParsed || !selectedFilePath) return;
    const content = applyResolutions(conflictParsed);
    if (content === null) {
      showFeedback('Resolve all conflicts first', 'error');
      return;
    }
    const path = selectedFilePath;
    const ok = await act('git:resolveFile', { path, content }, `Resolved: ${path}`, () => {
      resolvedFiles = new Set([...resolvedFiles, path]);
      selectedFilePath = null;
      conflictParsed = null;
    });
    if (!ok) return;
  }

  async function acceptSide(path: string, side: '--ours' | '--theirs') {
    selectedFilePath = path;
    // `git checkout --ours/--theirs` rewrites the working file and leaves the index entry
    // unmerged, so the file is not resolved yet: Continue would fail with "you need to resolve
    // your current index first". Marking it resolved (`git add`, git:resolveFile with no content)
    // is the second half of the same act.
    actionInProgress = true;
    const checkedOut = await client.call<{ success?: boolean; error?: string }>('git:checkoutConflict', { path, side });
    actionInProgress = false;
    if (!checkedOut.ok) {
      if (checkedOut.error.code !== 'aborted') showFeedback(checkedOut.error.message, 'error');
      return;
    }
    if (checkedOut.value.success === false) {
      showFeedback(checkedOut.value.error ?? 'Accept failed', 'error');
      return;
    }
    await act('git:resolveFile', { path }, `Accepted version for: ${path}`, () => {
      resolvedFiles = new Set([...resolvedFiles, path]);
    });
  }

  function acceptOurs(path: string) {
    void acceptSide(path, '--ours');
  }

  function acceptTheirs(path: string) {
    void acceptSide(path, '--theirs');
  }

  /** The in-progress operation decides which abort/continue applies. */
  function currentOperation(): { abort: string; continue: string; label: string } | null {
    if (isMerging) return { abort: 'git:merge:abort', continue: 'git:merge:continue', label: 'Merge' };
    if (isRebasing) return { abort: 'git:rebase:abort', continue: 'git:rebase:continue', label: 'Rebase' };
    if (isCherryPicking) {
      return { abort: 'git:cherryPick:abort', continue: 'git:cherryPick:continue', label: 'Cherry-pick' };
    }
    return null;
  }

  // A revert has no abort/continue route on the wire, so its buttons must say so rather than do
  // nothing when clicked.
  const hasOperation = $derived(operationInProgress(merge));

  function abortOperation() {
    const op = currentOperation();
    if (op && confirmed('abort')) void act(op.abort, {}, `${op.label} abort`);
  }

  function continueOperation() {
    const op = currentOperation();
    if (op) void act(op.continue, {}, `${op.label} continue`);
  }

  function skipRebaseStep() {
    if (confirmed('skip')) void act('git:rebase:skip', {}, 'Rebase skip');
  }

  function startEditTodo() {
    editableTodo = rebaseTodo.map(e => ({ ...e }));
    todoAsOpened = rebaseTodo.map(e => ({ ...e }));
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

  async function saveTodo() {
    const ok = await act('git:rebase:editTodo', { entries: editableTodo, expected: todoAsOpened }, 'Todo list updated');
    if (ok) editingTodo = false;
  }

  const unresolvedCount = $derived(
    conflictParsed ? conflictParsed.regions.filter(r => r.resolution === null).length : 0
  );

  // True for an empty list too: a file leaves the list when it is resolved, so after the last one
  // there is nothing left but to continue.
  const allFilesResolved = $derived(conflictedFilePaths.every(p => resolvedFiles.has(p)));
  const editorOpen = $derived(
    selectedFilePath !== null && conflictedFilePaths.includes(selectedFilePath) && !resolvedFiles.has(selectedFilePath)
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
        <button type="button" class="action-btn" onclick={skipRebaseStep} disabled={actionInProgress || !connected} title="Leave this commit out of the branch and go on">
          {armed === 'skip' ? 'Confirm skip' : 'Skip'}
        </button>
      {/if}
      <button type="button" class="action-btn continue-btn" onclick={continueOperation}
        disabled={actionInProgress || !connected || !allFilesResolved || !hasOperation}
        title={!hasOperation ? 'No merge, rebase or cherry-pick to continue here' : allFilesResolved ? 'Continue' : 'Resolve all conflicts first'}>
        Continue
      </button>
      <button type="button" class="action-btn abort-btn" onclick={abortOperation} disabled={actionInProgress || !connected || !hasOperation}
        title={hasOperation ? `Stop the ${operationLabel.toLowerCase()} and go back to before it started. Conflict answers so far are lost.` : 'No merge, rebase or cherry-pick to abort here'}>
        {armed === 'abort' ? 'Confirm abort' : 'Abort'}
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
          <span class="conflict-icon">{resolvedFiles.has(filePath) ? '\u2713' : '\u2716'}</span>
          <span class="conflict-file-path">{filePath}</span>
        </button>
        <div class="conflict-file-actions">
          <button type="button" class="quick-resolve-btn ours" onclick={() => acceptOurs(filePath)} title={`Take the whole file from ${sides.ours.name}${sides.ours.detail ? `: ${sides.ours.detail}` : ''}`} disabled={actionInProgress || !connected}>
            Use {sides.ours.name}
          </button>
          <button type="button" class="quick-resolve-btn theirs" onclick={() => acceptTheirs(filePath)} title={`Take the whole file from ${sides.theirs.name}${sides.theirs.detail ? `: ${sides.theirs.detail}` : ''}`} disabled={actionInProgress || !connected}>
            Use {sides.theirs.name}
          </button>
        </div>
      </div>
    {/each}
  </div>

  <!-- Conflict resolution editor -->
  {#if editorOpen}
    <div class="conflict-editor">
      {#if conflictLoading}
        <div class="editor-loading">Loading conflicts for {selectedFilePath}...</div>
      {:else if conflictParsed}
        <div class="editor-toolbar">
          <span class="editor-file-path">{selectedFilePath}</span>
          <span class="editor-count">{unresolvedCount} of {conflictParsed.totalCount} unresolved</span>
          <button type="button" class="toolbar-btn save-btn" onclick={saveResolution}
            disabled={unresolvedCount > 0 || actionInProgress || !connected}>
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
                    Use {sides.ours.name}
                  </button>
                  <button type="button" class="resolve-btn" class:active={region.resolution === 'theirs'}
                    onclick={() => resolveRegion(i, 'theirs')}>
                    Use {sides.theirs.name}
                  </button>
                  <button type="button" class="resolve-btn" class:active={region.resolution === 'both'}
                    onclick={() => resolveRegion(i, 'both')}>
                    Use both
                  </button>
                </div>
              </div>

              <div class="region-content">
                <div class="side ours-side" class:chosen={region.resolution === 'ours' || region.resolution === 'both'}>
                  <div class="side-label">
                    <span class="side-tag ours-tag">From {sides.ours.name}</span>
                    {#if sides.ours.detail || region.oursLabel}
                      <span class="side-ref" title={sides.ours.detail || region.oursLabel}>{sides.ours.detail || region.oursLabel}</span>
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
                    <span class="side-tag theirs-tag">From {sides.theirs.name}</span>
                    {#if sides.theirs.detail || region.theirsLabel}
                      <span class="side-ref" title={sides.theirs.detail || region.theirsLabel}>{sides.theirs.detail || region.theirsLabel}</span>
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
    max-width: 18em;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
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
    white-space: nowrap;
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

<script lang="ts">
  import { onMount, onDestroy } from 'svelte';
  import { send, on } from '$lib/stores/messages';
  import {
    extractGitStatusData,
    formatRelativeTime,
    type DiffHunk,
    type GitBranchEntry,
    type GitLogEntry,
    type GitCommitDetail,
  } from './git-status';
  import GitDiffViewer from './GitDiffViewer.svelte';
  import GitStagingPanel from './GitStagingPanel.svelte';
  import GitCommitForm from './GitCommitForm.svelte';

  interface Props {
    data: Record<string, unknown>;
  }

  let { data }: Props = $props();

  // Extract typed data
  const status = $derived(extractGitStatusData(data));
  const branch = $derived(status.branch);
  const files = $derived(status.files);
  const counts = $derived(status.counts);
  const totalChanges = $derived(counts.staged + counts.unstaged + counts.untracked);
  const hasConflicts = $derived((data.HasConflicts ?? false) as boolean);

  // Merge state (loaded on demand when conflicts detected)
  let mergeState = $state<Record<string, unknown> | null>(null);
  let mergeStateLoading = $state(false);

  // Active panel tab
  type PanelTab = 'changes' | 'log' | 'branches';
  let activeTab = $state<PanelTab>('changes');

  // Diff state (owned by parent, passed to children)
  let selectedFile = $state<{ path: string; zone: 'staged' | 'unstaged' | 'untracked' } | null>(null);
  let diffContent = $state<string>('');
  let diffLoading = $state(false);
  let diffHunks = $state<DiffHunk[]>([]);

  // Commit state
  let committing = $state(false);

  // Action state
  let pushing = $state(false);
  let pulling = $state(false);
  let fetching = $state(false);
  let actionFeedback = $state<{ message: string; type: 'success' | 'error' } | null>(null);
  let feedbackTimer: ReturnType<typeof setTimeout> | null = null;

  // Log panel state
  let logEntries = $state<GitLogEntry[]>([]);
  let logLoading = $state(false);
  let expandedCommit = $state<string | null>(null);
  let commitDetails = $state<Map<string, GitCommitDetail>>(new Map());
  let commitDetailLoading = $state<string | null>(null);

  // Branches panel state
  let branches = $state<GitBranchEntry[]>([]);
  let branchesLoading = $state(false);
  let showRemoteBranches = $state(false);

  let unsubs: (() => void)[] = [];

  function showFeedback(message: string, type: 'success' | 'error') {
    actionFeedback = { message, type };
    if (feedbackTimer) clearTimeout(feedbackTimer);
    feedbackTimer = setTimeout(() => { actionFeedback = null; }, 4000);
  }

  onMount(() => {
    unsubs.push(on<{ files: Array<{ path: string; hunks: Array<{ header: string; lines: Array<{ type: string; content: string }> }> }>; stats: unknown }>('git:diff:result', (payload) => {
      if (!selectedFile) return;
      const fileDiff = payload.files?.find(f => f.path === selectedFile!.path);
      if (fileDiff) {
        const rawLines = fileDiff.hunks.flatMap(h => [h.header, ...h.lines.map(l => {
          const prefix = l.type === 'added' ? '+' : l.type === 'deleted' ? '-' : ' ';
          return prefix + l.content;
        })]);
        diffContent = rawLines.join('\n');
        diffHunks = fileDiff.hunks.map(h => ({
          header: h.header,
          lines: h.lines.map(l => {
            const prefix = l.type === 'added' ? '+' : l.type === 'deleted' ? '-' : ' ';
            return prefix + l.content;
          }),
          selected: true,
        }));
      } else {
        diffContent = '';
        diffHunks = [];
      }
      diffLoading = false;
    }));

    unsubs.push(on<Record<string, unknown>>('git:statusRefresh:result', () => {
      committing = false;
    }));

    // Push/Pull/Fetch results
    unsubs.push(on<{ success: boolean; output?: string; error?: string }>('git:push:result', (p) => {
      pushing = false;
      if (p.success) {
        showFeedback('Pushed successfully', 'success');
        send('git:statusRefresh', {});
      } else {
        showFeedback(p.error ?? 'Push failed', 'error');
      }
    }));

    unsubs.push(on<{ success: boolean; output?: string; error?: string }>('git:pull:result', (p) => {
      pulling = false;
      if (p.success) {
        showFeedback('Pulled successfully', 'success');
        send('git:statusRefresh', {});
      } else {
        showFeedback(p.error ?? 'Pull failed', 'error');
      }
    }));

    unsubs.push(on<{ success: boolean; output?: string; error?: string }>('git:fetch:result', (p) => {
      fetching = false;
      if (p.success) {
        showFeedback('Fetched successfully', 'success');
        send('git:statusRefresh', {});
      } else {
        showFeedback(p.error ?? 'Fetch failed', 'error');
      }
    }));

    // Log result
    unsubs.push(on<{ commits: GitLogEntry[] }>('git:log:result', (p) => {
      logEntries = p.commits ?? [];
      logLoading = false;
    }));

    // Commit detail result
    unsubs.push(on<GitCommitDetail & { error?: string }>('git:commitDetailData', (p) => {
      commitDetailLoading = null;
      if (p.error || !p.hash) return;
      commitDetails = new Map(commitDetails).set(p.hash, p);
    }));

    // Branches result
    unsubs.push(on<{ branches: GitBranchEntry[] }>('git:branches:result', (p) => {
      branches = p.branches ?? [];
      branchesLoading = false;
    }));

    // Merge state result
    unsubs.push(on<Record<string, unknown>>('git:mergeState:result', (p) => {
      mergeState = p;
      mergeStateLoading = false;
    }));

    // Auto-load merge state when conflicts are present
    if (hasConflicts) {
      mergeStateLoading = true;
      send('git:mergeState', {});
    }
  });

  onDestroy(() => {
    unsubs.forEach(u => u());
    if (feedbackTimer) clearTimeout(feedbackTimer);
  });

  // File selection / diff
  function selectFile(path: string, zone: 'staged' | 'unstaged' | 'untracked') {
    if (selectedFile?.path === path && selectedFile?.zone === zone) {
      selectedFile = null;
      diffContent = '';
      diffHunks = [];
      return;
    }
    selectedFile = { path, zone };
    diffContent = '';
    diffHunks = [];
    if (zone === 'untracked') return;
    diffLoading = true;
    send('git:diff', { path, staged: zone === 'staged' });
  }

  function stageFile(path: string) {
    send('git:stage', { paths: [path] });
    send('git:statusRefresh', {});
  }

  function unstageFile(path: string) {
    send('git:unstage', { paths: [path] });
    send('git:statusRefresh', {});
  }

  function stageAll() {
    const allPaths = [
      ...files.unstaged.map(f => f.path),
      ...files.untracked.map(f => f.path),
    ];
    if (allPaths.length > 0) {
      send('git:stage', { paths: allPaths });
      send('git:statusRefresh', {});
    }
  }

  function unstageAll() {
    const allPaths = files.staged.map(f => f.path);
    if (allPaths.length > 0) {
      send('git:unstage', { paths: allPaths });
      send('git:statusRefresh', {});
    }
  }

  function stageHunk(hunk: DiffHunk) {
    const patch = hunk.header + '\n' + hunk.lines.join('\n');
    send('git:stageHunk', { patch });
    send('git:statusRefresh', {});
  }

  function toggleHunkSelection(index: number) {
    diffHunks = diffHunks.map((h, i) =>
      i === index ? { ...h, selected: !h.selected } : h
    );
  }

  // Commit
  function handleCommit(message: string) {
    committing = true;
    send('git:commit', { message, amend: false });
    send('git:statusRefresh', {});
  }

  // Actions
  function handlePush() {
    pushing = true;
    send('git:push', {});
  }

  function handlePull() {
    pulling = true;
    send('git:pull', {});
  }

  function handleFetch() {
    fetching = true;
    send('git:fetch', { prune: true });
  }

  // Tab switching
  function switchTab(tab: PanelTab) {
    activeTab = tab;
    if (tab === 'log' && logEntries.length === 0) {
      logLoading = true;
      send('git:log', { count: 15 });
    }
    if (tab === 'branches' && branches.length === 0) {
      branchesLoading = true;
      send('git:branches', { all: true });
    }
  }

  function refreshLog() {
    logLoading = true;
    expandedCommit = null;
    send('git:log', { count: 15 });
  }

  function toggleCommitDetail(hash: string) {
    if (expandedCommit === hash) {
      expandedCommit = null;
      return;
    }
    expandedCommit = hash;
    if (!commitDetails.has(hash)) {
      commitDetailLoading = hash;
      send('git:commitDetail', { hash });
    }
  }

  function refreshBranches() {
    branchesLoading = true;
    send('git:branches', { all: showRemoteBranches });
  }

  const localBranches = $derived(branches.filter(b => !b.isRemote));
  const remoteBranches = $derived(branches.filter(b => b.isRemote));
</script>

<div class="widget git-status-card">
  <!-- Header bar: branch + actions -->
  <div class="card-header">
    <div class="header-left">
      <span class="branch-icon">&#x2442;</span>
      <span class="branch-name">{branch.branch}</span>
      {#if branch.trackingBranch}
        <span class="tracking-label">&rarr; {branch.trackingBranch}</span>
      {/if}
      {#if branch.ahead > 0}
        <span class="sync-badge ahead">&uarr;{branch.ahead}</span>
      {/if}
      {#if branch.behind > 0}
        <span class="sync-badge behind">&darr;{branch.behind}</span>
      {/if}
      {#if status.branch && totalChanges === 0 && branch.ahead === 0 && branch.behind === 0}
        <span class="sync-badge clean">&#x2713;</span>
      {/if}
    </div>
    <div class="header-actions">
      <button
        type="button"
        class="action-btn"
        onclick={handleFetch}
        disabled={fetching}
        title="Fetch (git fetch --prune)"
      >
        {fetching ? '...' : '&#x21BB;'} Fetch
      </button>
      <button
        type="button"
        class="action-btn"
        onclick={handlePull}
        disabled={pulling}
        title="Pull (git pull)"
      >
        {pulling ? '...' : '&#x2193;'} Pull
      </button>
      <button
        type="button"
        class="action-btn push-btn"
        onclick={handlePush}
        disabled={pushing || branch.ahead === 0}
        title={branch.ahead === 0 ? 'Nothing to push' : `Push ${branch.ahead} commit(s)`}
      >
        {pushing ? '...' : '&#x2191;'} Push
      </button>
    </div>
  </div>

  <!-- Feedback toast -->
  {#if actionFeedback}
    <div class="feedback-toast" class:success={actionFeedback.type === 'success'} class:error={actionFeedback.type === 'error'}>
      {actionFeedback.message}
    </div>
  {/if}

  <!-- Merge/Rebase conflict banner -->
  {#if hasConflicts && mergeState}
    {#await import('./GitConflictWidget.svelte') then { default: GitConflictWidget }}
      <GitConflictWidget data={mergeState} />
    {/await}
  {:else if hasConflicts && mergeStateLoading}
    <div class="conflict-banner">Loading conflict state...</div>
  {:else if hasConflicts}
    <div class="conflict-banner">
      <span class="conflict-banner-icon">&#x26A0;</span>
      Merge conflicts detected
      <button type="button" class="conflict-banner-btn" onclick={() => { mergeStateLoading = true; send('git:mergeState', {}); }}>
        View conflicts
      </button>
    </div>
  {/if}

  <!-- Tab bar -->
  <div class="tab-bar">
    <button
      type="button"
      class="tab-btn"
      class:active={activeTab === 'changes'}
      onclick={() => switchTab('changes')}
    >
      Changes
      {#if totalChanges > 0}
        <span class="tab-count">{totalChanges}</span>
      {/if}
    </button>
    <button
      type="button"
      class="tab-btn"
      class:active={activeTab === 'log'}
      onclick={() => switchTab('log')}
    >
      Log
    </button>
    <button
      type="button"
      class="tab-btn"
      class:active={activeTab === 'branches'}
      onclick={() => switchTab('branches')}
    >
      Branches
    </button>
  </div>

  <!-- Changes panel -->
  {#if activeTab === 'changes'}
    <div class="panel changes-panel">
      <GitCommitForm
        stagedCount={counts.staged}
        {committing}
        onCommit={handleCommit}
      />

      <GitStagingPanel
        stagedFiles={files.staged}
        unstagedFiles={files.unstaged}
        untrackedFiles={files.untracked}
        stagedCount={counts.staged}
        unstagedCount={counts.unstaged}
        untrackedCount={counts.untracked}
        {selectedFile}
        onSelectFile={selectFile}
        onStageFile={stageFile}
        onUnstageFile={unstageFile}
        onStageAll={stageAll}
        onUnstageAll={unstageAll}
      />

      <GitDiffViewer
        {selectedFile}
        {diffLoading}
        {diffHunks}
        {diffContent}
        onToggleHunkSelection={toggleHunkSelection}
        onStageHunk={stageHunk}
      />
    </div>
  {/if}

  <!-- Log panel -->
  {#if activeTab === 'log'}
    <div class="panel log-panel">
      <div class="panel-toolbar">
        <button type="button" class="toolbar-btn" onclick={refreshLog} disabled={logLoading}>
          &#x21BB; Refresh
        </button>
      </div>
      {#if logLoading}
        <div class="panel-loading">Loading log...</div>
      {:else if logEntries.length === 0}
        <div class="panel-empty">No commits found</div>
      {:else}
        <div class="log-list">
          {#each logEntries as commit}
            {@const isExpanded = expandedCommit === commit.hash}
            {@const detail = commitDetails.get(commit.hash)}
            {@const isLoading = commitDetailLoading === commit.hash}
            <div class="log-entry" class:expanded={isExpanded}>
              <button type="button" class="log-entry-clickable" onclick={() => toggleCommitDetail(commit.hash)}>
                <div class="log-entry-header">
                  <span class="log-expand-icon">{isExpanded ? '▾' : '▸'}</span>
                  <span class="log-hash">{commit.shortHash}</span>
                  <span class="log-date">{formatRelativeTime(commit.authorDate)}</span>
                </div>
                <div class="log-subject">{commit.subject}</div>
                <div class="log-author">{commit.author}</div>
              </button>
              {#if isExpanded}
                <div class="log-detail">
                  {#if isLoading}
                    <div class="log-detail-loading">Loading...</div>
                  {:else if detail}
                    {#if detail.body}
                      <pre class="log-body">{detail.body}</pre>
                    {/if}
                    <div class="log-stats-summary">
                      <span class="log-stat-files">{detail.filesChanged} file{detail.filesChanged !== 1 ? 's' : ''}</span>
                      {#if detail.totalInsertions > 0}
                        <span class="log-stat-add">+{detail.totalInsertions}</span>
                      {/if}
                      {#if detail.totalDeletions > 0}
                        <span class="log-stat-del">-{detail.totalDeletions}</span>
                      {/if}
                    </div>
                    {#if detail.files.length > 0}
                      <div class="log-file-list">
                        {#each detail.files as file}
                          <div class="log-file-row">
                            <span class="log-file-path">{file.path}</span>
                            <span class="log-file-stats">
                              {#if file.isBinary}
                                <span class="log-stat-binary">binary</span>
                              {:else}
                                {#if file.insertions > 0}<span class="log-stat-add">+{file.insertions}</span>{/if}
                                {#if file.deletions > 0}<span class="log-stat-del">-{file.deletions}</span>{/if}
                              {/if}
                            </span>
                          </div>
                        {/each}
                      </div>
                    {/if}
                    {#if detail.tags.length > 0 || detail.branches.length > 0}
                      <div class="log-refs">
                        {#each detail.tags as tag}
                          <span class="log-ref-tag">{tag}</span>
                        {/each}
                        {#each detail.branches as br}
                          <span class="log-ref-branch">{br}</span>
                        {/each}
                      </div>
                    {/if}
                  {/if}
                </div>
              {/if}
            </div>
          {/each}
        </div>
      {/if}
    </div>
  {/if}

  <!-- Branches panel -->
  {#if activeTab === 'branches'}
    <div class="panel branches-panel">
      <div class="panel-toolbar">
        <button type="button" class="toolbar-btn" onclick={refreshBranches} disabled={branchesLoading}>
          &#x21BB; Refresh
        </button>
        <label class="toolbar-toggle">
          <input
            type="checkbox"
            bind:checked={showRemoteBranches}
            onchange={() => refreshBranches()}
          />
          Remote
        </label>
      </div>
      {#if branchesLoading}
        <div class="panel-loading">Loading branches...</div>
      {:else}
        {#if localBranches.length > 0}
          <div class="branch-section">
            <div class="branch-section-label">Local</div>
            {#each localBranches as b}
              <div class="branch-row" class:current={b.isCurrent}>
                <span class="branch-indicator">{b.isCurrent ? '*' : ' '}</span>
                <span class="branch-row-name">{b.name}</span>
                {#if b.trackingBranch}
                  <span class="branch-tracking">{b.trackingBranch}</span>
                {/if}
                {#if b.ahead > 0}
                  <span class="sync-badge ahead small">&uarr;{b.ahead}</span>
                {/if}
                {#if b.behind > 0}
                  <span class="sync-badge behind small">&darr;{b.behind}</span>
                {/if}
                {#if b.lastCommitSubject}
                  <span class="branch-commit-subject" title={b.lastCommitSubject}>{b.lastCommitSubject}</span>
                {/if}
              </div>
            {/each}
          </div>
        {/if}
        {#if showRemoteBranches && remoteBranches.length > 0}
          <div class="branch-section">
            <div class="branch-section-label">Remote</div>
            {#each remoteBranches as b}
              <div class="branch-row remote">
                <span class="branch-indicator">&nbsp;</span>
                <span class="branch-row-name">{b.name}</span>
                {#if b.lastCommitSubject}
                  <span class="branch-commit-subject" title={b.lastCommitSubject}>{b.lastCommitSubject}</span>
                {/if}
              </div>
            {/each}
          </div>
        {/if}
      {/if}
    </div>
  {/if}
</div>

<style>
  .git-status-card {
    border: 1px solid var(--border-color);
    border-radius: 6px;
    background-color: var(--bg-secondary);
    font-size: 0.85em;
    font-family: var(--font-mono);
    overflow: hidden;
  }

  /* -- Header --------------------------------- */
  .card-header {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: 8px;
    padding: 8px 12px;
    background-color: var(--bg-tertiary);
    border-bottom: 1px solid var(--border-color);
  }

  .header-left {
    display: flex;
    align-items: center;
    gap: 6px;
    min-width: 0;
    overflow: hidden;
  }

  .branch-icon {
    color: var(--fg-muted);
    flex-shrink: 0;
  }

  .branch-name {
    font-weight: 600;
    color: var(--fg-primary);
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .tracking-label {
    font-size: 0.85em;
    color: var(--fg-muted);
    white-space: nowrap;
  }

  .sync-badge {
    font-size: 0.75em;
    padding: 1px 5px;
    border-radius: 3px;
    font-weight: 500;
    white-space: nowrap;
    flex-shrink: 0;
  }

  .sync-badge.ahead {
    background-color: color-mix(in srgb, var(--intent-success) 15%, var(--bg-tertiary));
    color: var(--intent-success);
  }

  .sync-badge.behind {
    background-color: color-mix(in srgb, var(--intent-error) 15%, var(--bg-tertiary));
    color: var(--intent-error);
  }

  .sync-badge.clean {
    background-color: color-mix(in srgb, var(--intent-success) 12%, var(--bg-tertiary));
    color: var(--intent-success);
  }

  .sync-badge.small {
    font-size: 0.7em;
    padding: 0 4px;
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
    white-space: nowrap;
    transition: all 0.1s;
  }

  .action-btn:hover:not(:disabled) {
    background-color: var(--bg-hover);
    color: var(--fg-primary);
    border-color: var(--fg-muted);
  }

  .action-btn:disabled {
    opacity: 0.4;
    cursor: not-allowed;
  }

  .action-btn.push-btn:not(:disabled) {
    border-color: color-mix(in srgb, var(--intent-success) 40%, var(--border-color));
    color: var(--intent-success);
  }

  .action-btn.push-btn:hover:not(:disabled) {
    background-color: color-mix(in srgb, var(--intent-success) 12%, var(--bg-secondary));
  }

  /* -- Feedback toast ------------------------- */
  .feedback-toast {
    padding: 4px 12px;
    font-size: 0.85em;
    text-align: center;
    animation: fadeIn 0.15s ease-out;
  }

  .feedback-toast.success {
    background-color: color-mix(in srgb, var(--intent-success) 12%, var(--bg-secondary));
    color: var(--intent-success);
  }

  .feedback-toast.error {
    background-color: color-mix(in srgb, var(--intent-error) 12%, var(--bg-secondary));
    color: var(--intent-error);
  }

  @keyframes fadeIn {
    from { opacity: 0; }
    to { opacity: 1; }
  }

  /* -- Tab bar -------------------------------- */
  .tab-bar {
    display: flex;
    border-bottom: 1px solid var(--border-color);
    background-color: var(--bg-secondary);
  }

  .tab-btn {
    flex: 1;
    padding: 6px 12px;
    background: transparent;
    border: none;
    border-bottom: 2px solid transparent;
    color: var(--fg-muted);
    font-family: var(--font-mono);
    font-size: 0.9em;
    cursor: pointer;
    transition: all 0.1s;
    display: flex;
    align-items: center;
    justify-content: center;
    gap: 6px;
  }

  .tab-btn:hover {
    color: var(--fg-primary);
    background-color: var(--bg-hover);
  }

  .tab-btn.active {
    color: var(--fg-primary);
    border-bottom-color: var(--accent);
    font-weight: 500;
  }

  .tab-count {
    font-size: 0.8em;
    padding: 0 5px;
    border-radius: 8px;
    background-color: color-mix(in srgb, var(--intent-warning) 15%, var(--bg-tertiary));
    color: var(--intent-warning);
  }

  /* -- Panels --------------------------------- */
  .panel {
    max-height: 420px;
    overflow-y: auto;
  }

  .panel-toolbar {
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 6px 12px;
    border-bottom: 1px solid var(--border-color);
    background-color: var(--bg-tertiary);
  }

  .toolbar-btn {
    padding: 2px 8px;
    background: var(--bg-secondary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: var(--fg-secondary);
    font-family: var(--font-mono);
    font-size: 0.85em;
    cursor: pointer;
    transition: all 0.1s;
  }

  .toolbar-btn:hover:not(:disabled) {
    background-color: var(--bg-hover);
    color: var(--fg-primary);
  }

  .toolbar-btn:disabled {
    opacity: 0.5;
  }

  .toolbar-toggle {
    display: flex;
    align-items: center;
    gap: 4px;
    font-size: 0.85em;
    color: var(--fg-muted);
    cursor: pointer;
    margin-left: auto;
  }

  .toolbar-toggle input {
    accent-color: var(--accent);
    cursor: pointer;
  }

  .panel-loading,
  .panel-empty {
    padding: 16px;
    text-align: center;
    color: var(--fg-muted);
    font-style: italic;
  }

  /* -- Log panel ------------------------------ */
  .log-list {
    padding: 0;
  }

  .log-entry {
    border-bottom: 1px solid var(--border-color);
    transition: background-color 0.1s;
  }

  .log-entry:last-child {
    border-bottom: none;
  }

  .log-entry.expanded {
    background-color: color-mix(in srgb, var(--accent) 4%, var(--bg-secondary));
  }

  .log-entry-clickable {
    display: block;
    width: 100%;
    padding: 6px 12px;
    background: transparent;
    border: none;
    color: inherit;
    font-family: var(--font-mono);
    font-size: 1em;
    cursor: pointer;
    text-align: left;
    transition: background-color 0.1s;
  }

  .log-entry-clickable:hover {
    background-color: var(--bg-hover);
  }

  .log-entry-header {
    display: flex;
    align-items: center;
    gap: 8px;
  }

  .log-expand-icon {
    font-size: 0.7em;
    color: var(--fg-muted);
    width: 1em;
    text-align: center;
    flex-shrink: 0;
  }

  .log-hash {
    color: var(--accent);
    font-weight: 500;
    flex-shrink: 0;
  }

  .log-date {
    font-size: 0.85em;
    color: var(--fg-muted);
    margin-left: auto;
    flex-shrink: 0;
  }

  .log-subject {
    color: var(--fg-primary);
    margin-top: 2px;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .log-author {
    font-size: 0.85em;
    color: var(--fg-muted);
    margin-top: 1px;
  }

  /* -- Expanded commit detail ----------------- */
  .log-detail {
    padding: 4px 12px 8px 28px;
    border-top: 1px solid var(--border-color);
    animation: fadeIn 0.15s ease-out;
  }

  .log-detail-loading {
    padding: 8px 0;
    color: var(--fg-muted);
    font-style: italic;
  }

  .log-body {
    margin: 4px 0 8px;
    padding: 6px 8px;
    background-color: var(--bg-primary);
    border-radius: 3px;
    font-size: 0.9em;
    color: var(--fg-secondary);
    white-space: pre-wrap;
    word-break: break-word;
    line-height: 1.4;
  }

  .log-stats-summary {
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 4px 0;
    font-size: 0.85em;
    font-weight: 500;
  }

  .log-stat-files {
    color: var(--fg-secondary);
  }

  .log-stat-add {
    color: var(--diff-added);
  }

  .log-stat-del {
    color: var(--diff-removed);
  }

  .log-stat-binary {
    color: var(--fg-muted);
    font-style: italic;
  }

  .log-file-list {
    max-height: 200px;
    overflow-y: auto;
    margin: 4px 0;
  }

  .log-file-row {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: 8px;
    padding: 2px 4px;
    border-radius: 2px;
    font-size: 0.85em;
    transition: background-color 0.1s;
  }

  .log-file-row:hover {
    background-color: var(--bg-hover);
  }

  .log-file-path {
    color: var(--fg-primary);
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    min-width: 0;
  }

  .log-file-stats {
    display: flex;
    gap: 6px;
    flex-shrink: 0;
    font-size: 0.9em;
  }

  .log-refs {
    display: flex;
    flex-wrap: wrap;
    gap: 4px;
    margin-top: 6px;
  }

  .log-ref-tag {
    font-size: 0.8em;
    padding: 1px 5px;
    border-radius: 3px;
    background-color: color-mix(in srgb, var(--intent-warning) 15%, var(--bg-tertiary));
    color: var(--intent-warning);
  }

  .log-ref-branch {
    font-size: 0.8em;
    padding: 1px 5px;
    border-radius: 3px;
    background-color: color-mix(in srgb, var(--accent) 15%, var(--bg-tertiary));
    color: var(--accent);
  }

  /* -- Branches panel ------------------------- */
  .branch-section {
    padding-bottom: 4px;
  }

  .branch-section + .branch-section {
    border-top: 1px solid var(--border-color);
  }

  .branch-section-label {
    padding: 4px 12px 2px;
    font-size: 0.8em;
    font-weight: 600;
    color: var(--fg-muted);
    text-transform: uppercase;
    letter-spacing: 0.05em;
  }

  .branch-row {
    display: flex;
    align-items: center;
    gap: 6px;
    padding: 4px 12px;
    transition: background-color 0.1s;
    overflow: hidden;
  }

  .branch-row:hover {
    background-color: var(--bg-hover);
  }

  .branch-row.current {
    background-color: color-mix(in srgb, var(--accent) 6%, var(--bg-secondary));
  }

  .branch-indicator {
    width: 1em;
    text-align: center;
    color: var(--intent-success);
    font-weight: 600;
    flex-shrink: 0;
  }

  .branch-row-name {
    font-weight: 500;
    color: var(--fg-primary);
    white-space: nowrap;
    flex-shrink: 0;
  }

  .branch-row.remote .branch-row-name {
    color: var(--fg-secondary);
  }

  .branch-tracking {
    font-size: 0.85em;
    color: var(--fg-muted);
    white-space: nowrap;
    flex-shrink: 0;
  }

  .branch-commit-subject {
    font-size: 0.85em;
    color: var(--fg-muted);
    margin-left: auto;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    min-width: 0;
  }

  /* -- Conflict banner ------------------------ */
  .conflict-banner {
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 6px 12px;
    background-color: color-mix(in srgb, var(--intent-error) 10%, var(--bg-secondary));
    border-bottom: 1px solid color-mix(in srgb, var(--intent-error) 30%, var(--border-color));
    color: var(--intent-error);
    font-size: 0.9em;
    font-weight: 500;
  }

  .conflict-banner-icon {
    flex-shrink: 0;
  }

  .conflict-banner-btn {
    margin-left: auto;
    padding: 2px 8px;
    background: var(--bg-tertiary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: var(--fg-secondary);
    font-size: 0.85em;
    font-family: var(--font-mono);
    cursor: pointer;
    transition: all 0.1s;
  }

  .conflict-banner-btn:hover {
    background-color: var(--bg-hover);
    color: var(--fg-primary);
    border-color: var(--fg-muted);
  }
</style>

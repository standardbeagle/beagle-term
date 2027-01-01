<script lang="ts">
  import When from '$lib/components/When.svelte';
  import { onDestroy, tick, untrack } from 'svelte';
  import type { GitClient } from '$lib/stores/git';
  import { nextRead, type OnPanelData } from '$lib/utils/read-order';
  import { formatElapsed } from '$lib/utils/live-shelf';
  import { gitTransferOf } from './git-transfer.svelte';
  import {
    extractGitStatusData,
    formatRelativeTime,
    diffLinePrefix,
    hunkPatch,
    type DiffHunk,
    type GitBranchEntry,
    type GitLogEntry,
    type GitCommitDetail,
    normalizeStatusReply,
    type GitStatusReply,
  } from './git-status';
  import GitDiffViewer from './GitDiffViewer.svelte';
  import GitStagingPanel from './GitStagingPanel.svelte';
  import GitCommitForm from './GitCommitForm.svelte';
  import GitRefsPanel from './GitRefsPanel.svelte';
  import { ConfirmGate, refNameProblem, readStartOutcome } from './git-ops';
  import { extractMergeState, operationInProgress } from './git-conflict';
  import { keybindingsStore, type GitAction } from '$lib/stores/keybindings.svelte';
  import { watchGitRepo } from './git-watch';

  interface Props {
    data: Record<string, unknown>;
    /** Session-bound RPC surface. Every call carries the binding; frozen clients short-circuit. */
    client: GitClient;
    /** False while the hosting panel is frozen. */
    connected?: boolean;
    /** Push a refreshed status payload back to the panel, which owns `data`. */
    onData?: OnPanelData;
    /** Open another panel on the same repository. */
    onSpawn?: (kind: string, args: Record<string, string> | null) => void;
  }

  let { data, client, connected = true, onData, onSpawn }: Props = $props();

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
  /** The last unprompted load failed — stops the effect below from re-issuing it in a loop. */
  let mergeStateFailed = $state(false);

  // Active panel tab
  type PanelTab = 'changes' | 'log' | 'branches' | 'stash' | 'tags' | 'reflog' | 'restore';
  let activeTab = $state<PanelTab>('changes');

  // Diff state (owned by parent, passed to children)
  let selectedFile = $state<{ path: string; zone: 'staged' | 'unstaged' | 'untracked' } | null>(null);
  let diffContent = $state<string>('');
  let diffLoading = $state(false);
  let diffHunks = $state<DiffHunk[]>([]);
  let diffOldPath: string | null = null;

  // Commit state
  let committing = $state(false);

  // Action state
  let actionFeedback = $state<{ message: string; type: 'success' | 'error' | 'info' } | null>(null);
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

  // New-branch form (Branches tab). `newBranchBase` empty means HEAD.
  let branchFormOpen = $state(false);
  let newBranchName = $state('');
  let newBranchBase = $state('');
  const newBranchProblem = $derived(newBranchName ? refNameProblem(newBranchName) : null);
  let branchNameInput = $state<HTMLInputElement | null>(null);

  // A repository operation (merge / rebase / cherry-pick / branch create) is running.
  let operating = $state(false);
  /** A commit the Tags tab should tag instead of HEAD ("Tag this commit" from the log). */
  let tagTarget = $state<string | null>(null);

  let root = $state<HTMLDivElement | null>(null);
  let refsPanel = $state<{ reload: () => Promise<void> } | null>(null);

  // Two-step confirm for the acts that rewrite or merge history.
  const gate = new ConfirmGate();
  let armed = $state<string | null>(null);
  let armTimer: ReturnType<typeof setTimeout> | null = null;
  function confirmed(key: string): boolean {
    if (gate.press(key, Date.now())) {
      armed = null;
      return true;
    }
    armed = key;
    if (armTimer) clearTimeout(armTimer);
    armTimer = setTimeout(() => { armed = null; gate.disarm(); }, 4000);
    return false;
  }

  /**
   * Re-read the repository and hand the result to the panel.
   *
   * Every mutation goes through here rather than firing `git:statusRefresh` and hoping. The old
   * code sent the refresh fire-and-forget and its only listener set `committing = false` — the
   * status on screen was never actually replaced, so a stage or a commit left the panel showing
   * the state from before the change.
   */
  async function refreshStatus(): Promise<void> {
    // Never touches `committing`: every mutation (stage, push, pull, fetch) refreshes through here,
    // and clearing it here re-enabled Commit while a commit was still in flight. Each operation
    // owns its own flag and clears it in its own finally.
    const asked = nextRead();
    const outcome = await client.call<GitStatusReply>('git:statusRefresh');
    if (!outcome.ok) {
      // An aborted call is the panel being frozen or closed, which is not a failure to report.
      if (outcome.error.code !== 'aborted') showFeedback(outcome.error.message, 'error');
      return;
    }
    // The RPC reply is camelCase with ordinal enums; `data` is the PowerShell object shape.
    // Handing the reply straight through would blank every field the template reads.
    const next = normalizeStatusReply(outcome.value);
    onData?.(next, { asked });
    void followSelection(extractGitStatusData(next).files);
  }

  /** The diff on screen follows the repository: what was staged or committed is no longer offered for staging. */
  async function followSelection(now: typeof files): Promise<void> {
    if (!selectedFile) return;
    const { path, zone } = selectedFile;
    if (now[zone].some((f) => f.path === path)) await loadDiff(path, zone);
    else clearSelection();
  }

  function clearSelection() {
    selectedFile = null;
    diffContent = '';
    diffHunks = [];
  }

  /** Run a mutation, report its failure, and re-read the repository on success. */
  /** Resolves true when the mutation itself succeeded (the follow-up refresh may still fail). */
  async function mutate(method: string, params: Record<string, unknown>, failure: string): Promise<boolean> {
    const outcome = await client.call<{ success?: boolean; error?: string }>(method, params);
    if (!outcome.ok) {
      if (outcome.error.code !== 'aborted') showFeedback(outcome.error.message, 'error');
      return false;
    }
    if (outcome.value.success === false) {
      showFeedback(outcome.value.error ?? failure, 'error');
      return false;
    }
    await refreshStatus();
    return true;
  }

  function showFeedback(message: string, type: 'success' | 'error' | 'info') {
    actionFeedback = { message, type };
    if (feedbackTimer) clearTimeout(feedbackTimer);
    feedbackTimer = setTimeout(() => { actionFeedback = null; }, 4000);
  }


  // ---- Repository actions -------------------------------------------------
  //
  // Each one goes through `client`, so every request carries the panel's sessionId + cwd and its
  // reply is matched by correlation id. Previously these were bare `send()` calls with no session
  // and no correlation: the backend resolved whatever session it defaulted to, and every reply was
  // a broadcast that any other open git widget would also consume.

  // File selection / diff
  async function selectFile(path: string, zone: 'staged' | 'unstaged' | 'untracked') {
    if (selectedFile?.path === path && selectedFile?.zone === zone) {
      clearSelection();
      return;
    }
    clearSelection();
    selectedFile = { path, zone };
    diffLoading = zone !== 'untracked';
    await loadDiff(path, zone);
  }

  /** Reads the selected file's diff. What is shown stays until the answer is here, and an unticked hunk stays unticked. */
  async function loadDiff(path: string, zone: 'staged' | 'unstaged' | 'untracked') {
    if (zone === 'untracked') return;

    const outcome = await client.call<{
      files?: Array<{
        path: string;
        oldPath?: string | null;
        hunks: Array<{ header: string; lines: Array<{ type: unknown; content: string }> }>;
      }>;
    }>('git:diff', { path, staged: zone === 'staged' });

    diffLoading = false;
    // The selection may have moved on while the diff was in flight.
    if (selectedFile?.path !== path || selectedFile?.zone !== zone) return;
    if (!outcome.ok) {
      if (outcome.error.code !== 'aborted') showFeedback(outcome.error.message, 'error');
      return;
    }

    const fileDiff = outcome.value.files?.find((f) => f.path === path);
    if (!fileDiff) {
      diffContent = '';
      diffHunks = [];
      diffOldPath = null;
      return;
    }
    diffOldPath = fileDiff.oldPath ?? null;
    const prefixed = (l: { type: unknown; content: string }) => diffLinePrefix(l.type) + l.content;
    diffContent = fileDiff.hunks.flatMap((h) => [h.header, ...h.lines.map(prefixed)]).join('\n');
    const unticked = new Set(diffHunks.filter((h) => !h.selected).map((h) => h.lines.join('\n')));
    diffHunks = fileDiff.hunks.map((h) => {
      const lines = h.lines.map(prefixed);
      return { header: h.header, lines, selected: !unticked.has(lines.join('\n')) };
    });
  }

  function stageFile(path: string) {
    void mutate('git:stage', { paths: [path] }, 'Stage failed');
  }

  function unstageFile(path: string) {
    void mutate('git:unstage', { paths: [path] }, 'Unstage failed');
  }

  function stageAll() {
    const allPaths = [
      ...files.unstaged.map(f => f.path),
      ...files.untracked.map(f => f.path),
    ];
    if (allPaths.length > 0) void mutate('git:stage', { paths: allPaths }, 'Stage failed');
  }

  function unstageAll() {
    const allPaths = files.staged.map(f => f.path);
    if (allPaths.length > 0) void mutate('git:unstage', { paths: allPaths }, 'Unstage failed');
  }

  function stageHunk(hunk: DiffHunk) {
    if (!selectedFile) return;
    const patch = hunkPatch(selectedFile.path, diffOldPath, hunk);
    void mutate('git:stageHunk', { patch }, 'Stage hunk failed');
  }

  function toggleHunkSelection(index: number) {
    diffHunks = diffHunks.map((h, i) =>
      i === index ? { ...h, selected: !h.selected } : h
    );
  }

  // Commit
  function handleCommit(message: string): Promise<boolean> {
    committing = true;
    // Cleared on EVERY outcome. Only refreshStatus cleared it, and mutate skips the refresh on a
    // failed, refused or timed-out commit — which left the button on "..." and the commit form
    // disabled until the panel was closed. The result tells the form whether to keep the message.
    return mutate('git:commit', { message, amend: false }, 'Commit failed')
      .finally(() => { committing = false; });
  }

  // Push / pull / fetch. It outlives this component, so how it ended is read from there, and the repository is then
  // re-read so the ahead/behind counters reflect what just happened.
  const transfer = $derived(gitTransferOf(client));
  let now = $state(Date.now());
  const transferTime = $derived(transfer.running ? formatElapsed(now - transfer.running.startedAt) : '');

  $effect(() => {
    if (!transfer.running) return;
    now = Date.now();
    const timer = setInterval(() => { now = Date.now(); }, 1000);
    return () => clearInterval(timer);
  });

  $effect(() => {
    if (!transfer.ended) return;
    untrack(() => {
      const ended = transfer.takeEnded()!;
      showFeedback(ended.message, ended.type);
      if (ended.type === 'success') void refreshStatus();
    });
  });

  // A push beside a commit or rebase that is on its way would send the branch as it was before.
  const pushMustWait = $derived(committing || operating);

  function handlePush() {
    if (!pushMustWait) void transfer.start('push');
  }

  function handlePull() {
    void transfer.start('pull');
  }

  function handleFetch() {
    void transfer.start('fetch');
  }

  // Tab switching
  function switchTab(tab: PanelTab) {
    activeTab = tab;
    if (tab === 'log' && logEntries.length === 0) void loadLog();
    if (tab === 'branches' && branches.length === 0) void loadBranches(showRemoteBranches);
    if (tab !== 'tags') tagTarget = null;
  }

  async function loadLog(): Promise<void> {
    logLoading = true;
    const outcome = await client.call<{ commits?: GitLogEntry[] }>('git:log', { count: 15 });
    logLoading = false;
    if (!outcome.ok) {
      if (outcome.error.code !== 'aborted') showFeedback(outcome.error.message, 'error');
      return;
    }
    logEntries = outcome.value.commits ?? [];
  }

  function refreshLog() {
    expandedCommit = null;
    void loadLog();
  }

  async function toggleCommitDetail(hash: string) {
    if (expandedCommit === hash) {
      expandedCommit = null;
      return;
    }
    expandedCommit = hash;
    if (commitDetails.has(hash)) return;

    commitDetailLoading = hash;
    const outcome = await client.call<GitCommitDetail>('git:commitDetail', { hash });
    commitDetailLoading = null;
    if (!outcome.ok || !outcome.value.hash) return;
    commitDetails = new Map(commitDetails).set(outcome.value.hash, outcome.value);
  }

  async function loadBranches(all: boolean): Promise<void> {
    branchesLoading = true;
    const outcome = await client.call<{ branches?: GitBranchEntry[] }>('git:branches', { all });
    branchesLoading = false;
    if (!outcome.ok) {
      if (outcome.error.code !== 'aborted') showFeedback(outcome.error.message, 'error');
      return;
    }
    branches = outcome.value.branches ?? [];
  }

  function refreshBranches() {
    void loadBranches(showRemoteBranches);
  }

  async function loadMergeState(): Promise<void> {
    mergeStateLoading = true;
    mergeStateFailed = false;
    const outcome = await client.call<Record<string, unknown>>('git:mergeState');
    mergeStateLoading = false;
    if (!outcome.ok) {
      mergeStateFailed = true;
      return;
    }
    mergeState = outcome.value;
  }

  // Conflicts are the one thing worth fetching unprompted: the banner that reports them is
  // useless without the state behind it. Re-runs when the bound repo reports conflicts again.
  //
  // Once per conflict episode, not once per failure: a failed load leaves `mergeState` null and
  // `mergeStateLoading` false, which is exactly this effect's trigger, so without the failed
  // flag a load that keeps failing re-issued itself forever. After a failure the banner's
  // "View conflicts" button is the retry.
  $effect(() => {
    if (!hasConflicts) {
      mergeStateFailed = false;
      return;
    }
    if (connected && mergeState === null && !mergeStateLoading && !mergeStateFailed) void loadMergeState();
  });

  onDestroy(() => {
    if (feedbackTimer) clearTimeout(feedbackTimer);
    if (armTimer) clearTimeout(armTimer);
  });

  /**
   * Start a merge, rebase or cherry-pick. Whatever it reports, the status is re-read; on conflicts
   * the merge state is re-loaded so the conflict view in the banner takes over at once.
   */
  async function startOperation(
    kind: 'merge' | 'rebase' | 'cherry-pick',
    method: string,
    params: Record<string, unknown>,
    target: string,
  ): Promise<void> {
    operating = true;
    const outcome = await client.call(method, params);
    operating = false;
    if (!outcome.ok) {
      if (outcome.error.code !== 'aborted') showFeedback(outcome.error.message, 'error');
      return;
    }
    const result = readStartOutcome(kind, target, outcome.value);
    showFeedback(result.message, result.ok ? 'success' : 'error');
    mergeState = null;
    mergeStateFailed = false;
    await refreshStatus();
    if (result.conflicts) await loadMergeState();
    if (logEntries.length) void loadLog();
    if (branches.length) refreshBranches();
  }

  function mergeBranch(name: string) {
    if (!confirmed(`merge:${name}`)) return;
    void startOperation('merge', 'git:merge', { branch: name, noFf: false, squash: false }, name);
  }

  function rebaseOnto(name: string) {
    if (!confirmed(`rebase:${name}`)) return;
    void startOperation('rebase', 'git:rebase', { onto: name, interactive: false }, name);
  }

  function cherryPick(hash: string, shortHash: string) {
    if (!confirmed(`pick:${hash}`)) return;
    void startOperation('cherry-pick', 'git:cherryPick', { hash }, shortHash);
  }

  async function openBranchForm(base = '') {
    activeTab = 'branches';
    if (branches.length === 0) void loadBranches(showRemoteBranches);
    branchFormOpen = true;
    newBranchBase = base;
    await tick();
    branchNameInput?.focus();
  }

  async function createBranch(): Promise<void> {
    const name = newBranchName.trim();
    if (!name || newBranchProblem) return;
    operating = true;
    const outcome = await client.call<{ success?: boolean; error?: string }>(
      'git:branch:create',
      { name, base: newBranchBase.trim() || undefined },
    );
    if (!outcome.ok) {
      operating = false;
      if (outcome.error.code !== 'aborted') showFeedback(outcome.error.message, 'error');
      return;
    }
    if (outcome.value.success === false) {
      operating = false;
      showFeedback(outcome.value.error ?? `Could not create ${name}`, 'error');
      return;
    }
    showFeedback(`Created ${name}`, 'success');
    operating = false;
    newBranchName = '';
    newBranchBase = '';
    branchFormOpen = false;
    await refreshStatus();
    refreshBranches();
  }

  function tagCommit(hash: string) {
    tagTarget = hash;
    activeTab = 'tags';
  }

  const TAB_FOR: Partial<Record<GitAction, PanelTab>> = {
    'git:tab-changes': 'changes',
    'git:tab-log': 'log',
    'git:tab-branches': 'branches',
    'git:tab-stash': 'stash',
    'git:tab-tags': 'tags',
    'git:tab-reflog': 'reflog',
    'git:tab-restore': 'restore',
  };

  /**
   * Follow the repository (git-watch.ts): a commit, checkout, stage or ref move from anywhere —
   * this panel, a terminal, another tool — re-reads the status and whatever tab is open.
   */
  async function followRepository(): Promise<void> {
    await refreshStatus();
    if (hasConflicts || mergeState) await loadMergeState();
    if (activeTab === 'log') await loadLog();
    else if (activeTab === 'branches') await loadBranches(showRemoteBranches);
    else if (refsPanel) await refsPanel.reload();
  }

  $effect(() => {
    if (!connected) return;
    return watchGitRepo(client.target, followRepository);
  });

  /** The panel's keymap (KEYMAP.git in stores/keybindings.svelte.ts). */
  function handleKeydown(event: KeyboardEvent) {
    const action = keybindingsStore.matchGitAction(event);
    if (!action || !connected) return;
    event.preventDefault();
    event.stopPropagation();
    const tab = TAB_FOR[action];
    if (tab) {
      switchTab(tab);
      return;
    }
    switch (action) {
      case 'git:refresh':
        void refreshStatus();
        if (activeTab === 'log') refreshLog();
        else if (activeTab === 'branches') refreshBranches();
        else if (refsPanel) void refsPanel.reload();
        break;
      case 'git:fetch': handleFetch(); break;
      case 'git:pull': handlePull(); break;
      case 'git:push': handlePush(); break;
      case 'git:stage-all': stageAll(); break;
      case 'git:unstage-all': unstageAll(); break;
      case 'git:commit':
        activeTab = 'changes';
        void tick().then(() => root?.querySelector<HTMLTextAreaElement>('textarea')?.focus());
        break;
      case 'git:stash':
        void mutate('git:stash:push', { includeUntracked: false }, 'Nothing to stash').then(() => {
          if (refsPanel) void refsPanel.reload();
        });
        break;
      case 'git:new-branch': void openBranchForm(); break;
    }
  }

  const localBranches = $derived(branches.filter(b => !b.isRemote));
  const remoteBranches = $derived(branches.filter(b => b.isRemote));

</script>

<!-- The panel's keymap: keys bubble up from its buttons; text fields are left alone. -->
<!-- svelte-ignore a11y_no_noninteractive_element_interactions -->
<div class="widget git-status-card" bind:this={root} role="region" aria-label="Git status" onkeydown={handleKeydown}>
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
        disabled={!!transfer.running || !connected}
        title="Fetch (git fetch --prune)"
      >
        {'\u21BB'} Fetch{transfer.running?.kind === 'fetch' ? ` ${transferTime}` : ''}
      </button>
      <button
        type="button"
        class="action-btn"
        onclick={handlePull}
        disabled={!!transfer.running || !connected}
        title="Pull (git pull)"
      >
        {'\u2193'} Pull{transfer.running?.kind === 'pull' ? ` ${transferTime}` : ''}
      </button>
      <button
        type="button"
        class="action-btn push-btn"
        onclick={handlePush}
        disabled={!!transfer.running || pushMustWait || !connected || branch.ahead === 0}
        title={branch.ahead === 0 ? 'Nothing to push' : `Push ${branch.ahead} commit(s)`}
      >
        {'\u2191'} Push{transfer.running?.kind === 'push' ? ` ${transferTime}` : ''}
      </button>
      {#if transfer.running?.cancellable}
        <button type="button" class="action-btn" onclick={() => transfer.cancel()} title={`Cancel the ${transfer.running.kind}`}>Cancel</button>
      {/if}
    </div>
  </div>

  <!-- Feedback toast -->
  {#if actionFeedback}
    <div class="feedback-toast" class:success={actionFeedback.type === 'success'} class:error={actionFeedback.type === 'error'}>
      {actionFeedback.message}
    </div>
  {/if}

  <!-- Merge/Rebase conflict banner -->
  <!-- Stays after the last file is resolved: that is when Continue is needed. -->
  {#if mergeState && (hasConflicts || operationInProgress(extractMergeState(mergeState)))}
    {#await import('./GitConflictWidget.svelte') then { default: GitConflictWidget }}
      <!-- Same repository, so the same bound client: the nested view must never resolve conflicts
           in a different working tree from the status above it. -->
      <GitConflictWidget
        data={mergeState}
        {client}
        {connected}
        autoRefresh={false}
        onData={(next) => { mergeState = next; }}
      />
    {/await}
  {:else if hasConflicts && mergeStateLoading}
    <div class="conflict-banner">Loading conflict state...</div>
  {:else if hasConflicts}
    <div class="conflict-banner">
      <span class="conflict-banner-icon">&#x26A0;</span>
      Merge conflicts detected
      <button type="button" class="conflict-banner-btn" onclick={() => { mergeState = null; void loadMergeState(); }}>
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
    {#each [['stash', 'Stash'], ['tags', 'Tags'], ['reflog', 'Reflog'], ['restore', 'Restore points']] as [tab, label] (tab)}
      <button
        type="button"
        class="tab-btn"
        class:active={activeTab === tab}
        onclick={() => switchTab(tab as PanelTab)}
      >
        {label}
      </button>
    {/each}
  </div>

  <!-- Changes panel -->
  {#if activeTab === 'changes'}
    <div class="panel changes-panel">
      <GitCommitForm
        stagedCount={counts.staged}
        {committing}
        disabled={!connected}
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
        disabled={!connected}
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
        <button type="button" class="toolbar-btn" onclick={refreshLog} disabled={logLoading || !connected}>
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
                  <span class="log-date"><When at={commit.authorDate}>{formatRelativeTime(commit.authorDate)}</When></span>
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
                    <div class="log-actions">
                      <button type="button" class="row-btn" disabled={!connected || operating}
                        onclick={() => cherryPick(commit.hash, commit.shortHash)}
                        title="Apply this commit on top of the current branch">
                        {armed === `pick:${commit.hash}` ? 'Confirm cherry-pick' : 'Cherry-pick'}
                      </button>
                      <button type="button" class="row-btn" disabled={!connected} onclick={() => tagCommit(commit.hash)}>Tag…</button>
                      <button type="button" class="row-btn" disabled={!connected} onclick={() => openBranchForm(commit.hash)}>Branch here…</button>
                    </div>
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
        <button type="button" class="toolbar-btn" onclick={refreshBranches} disabled={branchesLoading || !connected}>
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
        <button type="button" class="toolbar-btn" onclick={() => (branchFormOpen ? (branchFormOpen = false) : openBranchForm())} disabled={!connected}>
          + New branch
        </button>
      </div>
      {#if branchFormOpen}
        <form class="branch-form" onsubmit={(e) => { e.preventDefault(); void createBranch(); }}>
          <input type="text" bind:this={branchNameInput} bind:value={newBranchName} placeholder="Branch name"
            aria-label="New branch name" aria-invalid={!!newBranchProblem} disabled={operating}
            onkeydown={(e) => { if (e.key === 'Escape') branchFormOpen = false; }} />
          <input type="text" bind:value={newBranchBase} placeholder="from HEAD" aria-label="Start point" disabled={operating} />
          <button type="submit" class="toolbar-btn" disabled={operating || !newBranchName.trim() || !!newBranchProblem}>Create</button>
        </form>
        {#if newBranchProblem}<div class="field-problem">{newBranchProblem}</div>{/if}
      {/if}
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
                {#if !b.isCurrent}
                  {@render branchActions(b.name)}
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
                {@render branchActions(b.name)}
              </div>
            {/each}
          </div>
        {/if}
      {/if}
    </div>
  {/if}

  {#if activeTab === 'stash' || activeTab === 'tags' || activeTab === 'reflog' || activeTab === 'restore'}
    {#key activeTab}
      <GitRefsPanel
        bind:this={refsPanel}
        kind={activeTab}
        {client}
        {connected}
        {tagTarget}
        onChanged={refreshStatus}
        onFeedback={showFeedback}
        onBranchAt={(hash) => openBranchForm(hash)}
      />
    {/key}
  {/if}
</div>

{#snippet branchActions(name: string)}
  <span class="branch-actions">
    {#if onSpawn}
      <button type="button" class="row-btn" disabled={!connected} onclick={() => onSpawn('gitHistory', { onto: name })}
        title="See what a rebase onto {name} would do, without changing anything">
        Preview rebase
      </button>
    {/if}
    <button type="button" class="row-btn" disabled={!connected || operating} onclick={() => mergeBranch(name)}
      title="Merge {name} into the current branch">
      {armed === `merge:${name}` ? 'Confirm merge' : 'Merge'}
    </button>
    <button type="button" class="row-btn" disabled={!connected || operating} onclick={() => rebaseOnto(name)}
      title="Rebase the current branch onto {name}">
      {armed === `rebase:${name}` ? 'Confirm rebase' : 'Rebase onto'}
    </button>
  </span>
{/snippet}

<style>
  .branch-form {
    display: flex;
    gap: 6px;
    align-items: center;
    padding: 4px 0;
  }
  .branch-form input[type='text'] {
    flex: 1 1 auto;
    min-width: 0;
    background: var(--bg-secondary);
    color: var(--fg-primary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    font: inherit;
    font-size: calc(11 * var(--px));
    padding: 2px 6px;
  }
  .branch-form input[aria-invalid='true'] {
    border-color: var(--accent-red, #d66);
  }
  .field-problem {
    color: var(--accent-red, #d66);
    font-size: calc(11 * var(--px));
  }
  .branch-actions,
  .log-actions {
    display: inline-flex;
    gap: 4px;
    margin-left: auto;
    flex: 0 0 auto;
  }
  .log-actions {
    margin: 4px 0;
  }
  /* Faded, never visibility: hidden: a hidden button cannot take focus, so no key could reach it. */
  .branch-actions {
    opacity: 0;
  }
  .branch-row:hover .branch-actions,
  .branch-row:focus-within .branch-actions {
    opacity: 1;
  }
  @media (hover: none) {
    .branch-actions {
      opacity: 1;
    }
  }
  .row-btn {
    background: var(--bg-secondary);
    color: var(--fg-primary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    font-size: calc(10 * var(--px));
    padding: 0 6px;
    cursor: pointer;
  }
  .row-btn:disabled {
    opacity: 0.5;
    cursor: default;
  }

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

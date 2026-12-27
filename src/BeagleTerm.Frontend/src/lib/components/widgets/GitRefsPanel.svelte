<script lang="ts">
  /**
   * The git status panel's Stash, Tags, Reflog and Restore points tabs. Same bound client as the status above it,
   * so every call addresses the panel's own repository. Destructive acts (drop a stash, delete a
   * tag or restore point) take a second press to confirm; a stash pop or apply that conflicts hands over to the
   * status panel's conflict view through `onChanged`.
   */
  import When from '$lib/components/When.svelte';
  import type { GitClient } from '$lib/stores/git';
  import { formatRelativeTime } from './git-status';
  import {
    parseStashList, parseTags, parseReflog, refNameProblem, ConfirmGate,
    type GitStashEntry, type GitTagEntry, type GitReflogEntry
  } from './git-ops';
  import { extractApplied, yoursText } from './history-apply';
  import {
    parseRestorePoints, goBackBlocked, goBackHint, goBackRefusalText, keptText, deleteHint,
    type RestorePoint, type RestorePoints
  } from './restore-points';

  interface Props {
    kind: 'stash' | 'tags' | 'reflog' | 'restore';
    client: GitClient;
    connected: boolean;
    /** The repository changed: re-read the status (and with it, any conflicts). */
    onChanged: () => Promise<void> | void;
    onFeedback: (message: string, type: 'success' | 'error') => void;
    /** Create a branch at a commit (the reflog's recovery path). */
    onBranchAt?: (hash: string) => void;
    /** Tag this commit instead of HEAD (the log's "Tag…"). */
    tagTarget?: string | null;
  }

  let { kind, client, connected, onChanged, onFeedback, onBranchAt, tagTarget = null }: Props = $props();

  let loading = $state(false);
  let busy = $state(false);
  let stashes = $state<GitStashEntry[]>([]);
  let tags = $state<GitTagEntry[]>([]);
  let reflog = $state<GitReflogEntry[]>([]);
  let restore = $state.raw<RestorePoints | null>(null);
  /** Stays until the next act: it can be about where the branch is. */
  let restoreProblem = $state<string | null>(null);
  let listProblem = $state<string | null>(null);
  let latestReload = 0;

  let stashMessage = $state('');
  let includeUntracked = $state(false);
  let tagName = $state('');
  let tagMessage = $state('');
  const tagProblem = $derived(tagName ? refNameProblem(tagName) : null);

  const gate = new ConfirmGate();
  let armed = $state<string | null>(null);
  let armTimer: ReturnType<typeof setTimeout> | null = null;

  /** First press arms (the button asks to confirm), second runs. */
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

  const LIST = {
    stash: 'git:stash:list', tags: 'git:tag:list', reflog: 'git:reflog', restore: 'git:historyRestorePoints'
  } as const;

  export async function reload(): Promise<void> {
    loading = true;
    const mine = ++latestReload;
    const method = LIST[kind];
    const outcome = await client.call(method, kind === 'reflog' ? { count: 50 } : {});
    // An answer that a later one has overtaken shows the repository as it was.
    if (mine !== latestReload) return;
    loading = false;
    if (!outcome.ok) {
      if (outcome.error.code === 'aborted') return;
      if (kind === 'restore') listProblem = `The restore points could not be read. ${outcome.error.message}`;
      else onFeedback(outcome.error.message, 'error');
      return;
    }
    if (kind === 'stash') stashes = parseStashList(outcome.value);
    else if (kind === 'tags') tags = parseTags(outcome.value);
    else if (kind === 'reflog') reflog = parseReflog(outcome.value);
    else {
      const list = parseRestorePoints(outcome.value);
      listProblem = list ? null : 'git could not read the restore points.';
      if (list) restore = list;
    }
  }

  $effect(() => {
    void kind;
    if (connected) void reload();
  });

  /** Runs one mutation; on success re-reads this tab and the status. */
  async function run(method: string, params: Record<string, unknown>, done: string, failed: string): Promise<boolean> {
    busy = true;
    const outcome = await client.call<{ success?: boolean; error?: string }>(method, params);
    busy = false;
    if (!outcome.ok) {
      if (outcome.error.code !== 'aborted') onFeedback(outcome.error.message, 'error');
      if (kind === 'restore') await reload();
      return false;
    }
    if (outcome.value.success === false) {
      onFeedback(outcome.value.error ?? failed, 'error');
      // A pop or apply that conflicted still changed the tree: the status must show it.
      await Promise.all([onChanged(), kind === 'restore' ? reload() : undefined]);
      return false;
    }
    onFeedback(done, 'success');
    await Promise.all([reload(), onChanged()]);
    return true;
  }

  export async function stashPush(): Promise<void> {
    const message = stashMessage.trim();
    const ok = await run('git:stash:push', { message: message || undefined, includeUntracked }, 'Stashed', 'Nothing to stash, or stash failed');
    if (ok) stashMessage = '';
  }

  function stashApply(s: GitStashEntry, pop: boolean) {
    void run(pop ? 'git:stash:pop' : 'git:stash:apply', { index: s.index, hash: s.hash || undefined },
      pop ? `Popped stash@{${s.index}}` : `Applied stash@{${s.index}}`, 'The stash did not apply cleanly');
  }

  function stashDrop(s: GitStashEntry) {
    if (!confirmed(`drop:${s.hash || s.index}`)) return;
    void run('git:stash:drop', { index: s.index, hash: s.hash || undefined }, `Dropped stash@{${s.index}}`, 'Drop failed');
  }

  async function tagCreate() {
    if (tagProblem || !tagName.trim()) return;
    const ok = await run('git:tag:create', { name: tagName.trim(), message: tagMessage.trim() || undefined, hash: tagTarget ?? undefined },
      `Tagged ${tagName.trim()}`, 'Tag failed');
    if (ok) { tagName = ''; tagMessage = ''; }
  }

  function tagDelete(t: GitTagEntry) {
    if (!confirmed(`tag:${t.name}`)) return;
    void run('git:tag:delete', { name: t.name }, `Deleted tag ${t.name}`, 'Delete failed');
  }

  async function goBack(p: RestorePoint) {
    if (!restore || goBackBlocked(restore, p) || !confirmed(`back:${p.name}`)) return;
    restoreProblem = null;
    busy = true;
    const outcome = await client.call<Record<string, unknown>>('git:historyGoBack', { restorePoint: p.name, head: restore.head, stack: p.with });
    busy = false;
    if (!outcome.ok) {
      // It can have been done all the same: only the answer is missing.
      restoreProblem = `${outcome.error.message} See in the Log tab where the branch is before you try again.`;
    } else {
      const reply = extractApplied(outcome.value);
      if ('refusal' in reply) restoreProblem = [goBackRefusalText(reply.refusal), reply.message].filter(Boolean).join('\n');
      else {
        const trouble = reply.leftOut !== null || reply.notChecked || reply.notWritten.length > 0 || reply.notMoved.length > 0 || reply.stillOnTop !== null || reply.stillStaged;
        onFeedback(`${reply.branch} is back on ${reply.after.slice(0, 7)}. Where it was is a restore point too.${trouble ? ` ${yoursText(reply)}` : ''}`, trouble ? 'error' : 'success');
      }
    }
    // Also after a refusal or a lost answer: the branch may have moved.
    await Promise.all([reload(), onChanged()]);
  }

  function restoreDelete(p: RestorePoint) {
    if (!confirmed(`restore:${p.name}`)) return;
    restoreProblem = null;
    void run('git:historyForget', { restorePoint: p.name, hash: p.hash, ...(p.onlyHere === null ? {} : { onlyHere: p.onlyHere }) }, 'Restore point deleted', 'Delete failed');
  }
</script>

<div class="panel refs-panel" data-kind={kind}>
  <div class="panel-toolbar">
    <button type="button" class="toolbar-btn" onclick={() => reload()} disabled={loading || !connected}>&#x21BB; Refresh</button>
  </div>

  {#if kind === 'stash'}
    <form class="inline-form" onsubmit={(e) => { e.preventDefault(); void stashPush(); }}>
      <input type="text" placeholder="Stash message (optional)" bind:value={stashMessage} disabled={!connected || busy} aria-label="Stash message" />
      <label class="toolbar-toggle"><input type="checkbox" bind:checked={includeUntracked} disabled={!connected || busy} /> untracked</label>
      <button type="submit" class="toolbar-btn" disabled={!connected || busy}>Stash</button>
    </form>
    {#if loading}
      <div class="panel-loading">Loading stashes...</div>
    {:else if stashes.length === 0}
      <div class="panel-empty">No stashes</div>
    {:else}
      {#each stashes as s (s.hash || s.index)}
        <div class="ref-row">
          <span class="ref-name">stash@&#123;{s.index}&#125;</span>
          <span class="ref-subject" title={s.message}>{s.message}</span>
          <span class="ref-date"><When at={s.date}>{formatRelativeTime(s.date)}</When></span>
          <button type="button" class="row-btn" disabled={!connected || busy} onclick={() => stashApply(s, true)} title="Apply and remove (git stash pop)">Pop</button>
          <button type="button" class="row-btn" disabled={!connected || busy} onclick={() => stashApply(s, false)} title="Apply and keep (git stash apply)">Apply</button>
          <button type="button" class="row-btn danger" disabled={!connected || busy} onclick={() => stashDrop(s)}>
            {armed === `drop:${s.hash || s.index}` ? 'Confirm drop' : 'Drop'}
          </button>
        </div>
      {/each}
    {/if}
  {:else if kind === 'tags'}
    <form class="inline-form" onsubmit={(e) => { e.preventDefault(); void tagCreate(); }}>
      <input type="text" placeholder={tagTarget ? `Tag name (at ${tagTarget.slice(0, 7)})` : 'Tag name (at HEAD)'} bind:value={tagName} disabled={!connected || busy} aria-label="Tag name" aria-invalid={!!tagProblem} />
      <input type="text" placeholder="Message (annotated tag)" bind:value={tagMessage} disabled={!connected || busy} aria-label="Tag message" />
      <button type="submit" class="toolbar-btn" disabled={!connected || busy || !tagName.trim() || !!tagProblem}>Tag</button>
    </form>
    {#if tagProblem}<div class="field-problem">{tagProblem}</div>{/if}
    {#if loading}
      <div class="panel-loading">Loading tags...</div>
    {:else if tags.length === 0}
      <div class="panel-empty">No tags</div>
    {:else}
      {#each tags as t (t.name)}
        <div class="ref-row">
          <span class="ref-name">{t.name}</span>
          <span class="ref-hash">{t.hash.slice(0, 7)}</span>
          <span class="ref-subject" title={t.message ?? ''}>{t.message ?? (t.isAnnotated ? '' : 'lightweight')}</span>
          {#if t.date}<span class="ref-date"><When at={t.date}>{formatRelativeTime(t.date)}</When></span>{/if}
          <button type="button" class="row-btn danger" disabled={!connected || busy} onclick={() => tagDelete(t)}>
            {armed === `tag:${t.name}` ? 'Confirm delete' : 'Delete'}
          </button>
        </div>
      {/each}
    {/if}
  {:else if kind === 'restore'}
    {#each [restoreProblem, listProblem] as problem, i (i)}
      {#if problem}<div class="field-problem" role="alert">{problem}</div>{/if}
    {/each}
    {#if restore === null}
      {#if !listProblem}<div class="panel-loading">Loading restore points...</div>{/if}
    {:else if restore.points.length === 0}
      <div class="panel-empty">No restore points. Applying a rebase preview makes one.</div>
    {:else}
      {@const list = restore}
      <div class="panel-note">Each one keeps the commits a branch had before a rebase was applied. They stay until you delete them.</div>
      {#each list.points as p (p.name)}
        {@const blocked = goBackBlocked(list, p)}
        <div class="ref-row">
          <span class="ref-name">{p.branch}</span>
          <span class="ref-hash">{p.hash.slice(0, 7)}</span>
          <span class="ref-subject" title={p.subject}>{p.subject}</span>
          <span class="ref-action">{keptText(p)}</span>
          {#if p.made}<span class="ref-date"><When at={p.made}>{formatRelativeTime(p.made)}</When></span>{/if}
          <button type="button" class="row-btn" disabled={!connected || busy || blocked !== null} onclick={() => goBack(p)}
            title={blocked ?? `Put ${p.branch} back on these commits`}>{armed === `back:${p.name}` ? 'Confirm go back' : 'Go back'}</button>
          {#if onBranchAt}
            <button type="button" class="row-btn" disabled={!connected || p.broken} onclick={() => onBranchAt?.(p.hash)} title="Create a branch at this commit">Branch here</button>
          {/if}
          <button type="button" class="row-btn danger" disabled={!connected || busy} onclick={() => restoreDelete(p)} title={deleteHint(p)}>
            {armed === `restore:${p.name}` ? 'Confirm delete' : 'Delete'}
          </button>
        </div>
        {#if armed === `restore:${p.name}`}<div class="field-problem" role="status">{deleteHint(p)}</div>
        {:else if armed === `back:${p.name}`}<div class="field-problem" role="status">{goBackHint(p)}</div>
        {:else if blocked}<div class="blocked">Go back: {blocked}</div>{/if}
      {/each}
      {#if list.total > list.points.length}
        <div class="panel-note">Showing the newest {list.points.length} of {list.total}.</div>
      {/if}
    {/if}
  {:else}
    {#if loading}
      <div class="panel-loading">Loading reflog...</div>
    {:else if reflog.length === 0}
      <div class="panel-empty">No reflog entries</div>
    {:else}
      {#each reflog as e, i (e.hash + i)}
        <div class="ref-row">
          <span class="ref-hash">{e.shortHash}</span>
          <span class="ref-action">{e.action}</span>
          <span class="ref-subject" title={e.message}>{e.message}</span>
          <span class="ref-date"><When at={e.date}>{formatRelativeTime(e.date)}</When></span>
          {#if onBranchAt}
            <button type="button" class="row-btn" disabled={!connected} onclick={() => onBranchAt?.(e.hash)} title="Create a branch at this commit">Branch here</button>
          {/if}
        </div>
      {/each}
    {/if}
  {/if}
</div>

<style>
  .panel-toolbar {
    display: flex;
    gap: 6px;
    align-items: center;
    padding: 4px 0;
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
  }
  .toolbar-btn:hover:not(:disabled) {
    background-color: var(--bg-hover);
    color: var(--fg-primary);
  }
  .toolbar-btn:disabled {
    opacity: 0.5;
    cursor: default;
  }
  .toolbar-toggle {
    display: inline-flex;
    gap: 4px;
    align-items: center;
    font-size: calc(11 * var(--px));
    color: var(--fg-secondary);
  }
  .panel-loading,
  .panel-note,
  .panel-empty {
    color: var(--fg-muted);
    font-size: calc(11 * var(--px));
    padding: 8px 0;
  }
  .refs-panel {
    display: flex;
    flex-direction: column;
    gap: 2px;
  }
  .inline-form {
    display: flex;
    gap: 6px;
    align-items: center;
    padding: 4px 0;
  }
  .inline-form input[type='text'] {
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
  .inline-form input[aria-invalid='true'] {
    border-color: var(--accent-red, #d66);
  }
  .field-problem {
    color: var(--accent-red, #d66);
    font-size: calc(11 * var(--px));
  }
  .blocked {
    color: var(--fg-muted);
    font-size: calc(10 * var(--px));
    padding-bottom: 4px;
  }
  .ref-row {
    display: flex;
    align-items: baseline;
    gap: 8px;
    padding: 2px 0;
    font-size: calc(11 * var(--px));
    min-width: 0;
  }
  .ref-name,
  .ref-hash {
    font-family: var(--font-mono);
    flex: 0 0 auto;
  }
  .ref-hash,
  .ref-date,
  .ref-action {
    color: var(--fg-muted);
  }
  .ref-subject {
    flex: 1 1 auto;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }
  .row-btn {
    flex: 0 0 auto;
    background: var(--bg-secondary);
    color: var(--fg-primary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    font-size: calc(10 * var(--px));
    padding: 0 6px;
    cursor: pointer;
  }
  .row-btn.danger {
    color: var(--accent-red, #d66);
  }
  .row-btn:disabled {
    opacity: 0.5;
    cursor: default;
  }
</style>

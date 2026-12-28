<!--
  The conversations of a /claude chat's project, to open one again (`/resume`). The host reads the list and starts the CLI; this
  shows the rows, asks where to go on when a conversation's folder is gone, and hands over what the host answered. It stays open
  when a conversation could not be resumed: nothing else is opened in its place.
-->
<script lang="ts">
  import { onMount, tick, untrack } from 'svelte';
  import { clock, full } from '$lib/utils/formats.svelte';
  import {
    listConversations, nestConversations, resumeConversation,
    type AskingChat, type ClaudeConversation, type ConversationState, type ResumeAnswer, type ResumeFolder
  } from '$lib/stores/claude-conversations';

  interface Props {
    from: AskingChat;
    /** Words the list opens searched for. */
    query?: string;
    /** A conversation to open at once (`/resume <id>`). */
    pick?: string | null;
    onClose: () => void;
    /** The host started the conversation in this chat process. */
    onResumed: (chat: Extract<ResumeAnswer, { status: 'resumed' }>) => void;
    /** Goes to the chat or terminal that has a conversation. Null, or why it could not, in the user's words. */
    onShow: (holder: { processId: string; sessionManagerId?: string; state: ConversationState; title: string }) => Promise<string | null>;
  }

  let { from, query = '', pick = null, onClose, onResumed, onShow }: Props = $props();

  const SEARCH_PAUSE_MS = 200;
  const now = Date.now();

  let text = $state(untrack(() => query));
  let items = $state.raw<ClaudeConversation[]>([]);
  let cursor = $state<string | null>(null);
  let reading = $state(true);
  let listError = $state<string | null>(null);
  /** The conversation being opened. */
  let opening = $state<{ id: string; copy: boolean } | null>(null);
  let failure = $state<{ id: string; message: string } | null>(null);
  /** The conversation whose folder is gone, until the user says where to go on. */
  let gone = $state<(Extract<ResumeAnswer, { status: 'folder-gone' }> & { id: string }) | null>(null);

  let dialog: HTMLDivElement;
  let search: HTMLInputElement;
  let request: AbortController | null = null;
  /** The user closed the list: an answer that comes later takes them nowhere, and closes no list opened since. */
  let closed = false;

  const rows = $derived(nestConversations(items));

  /** Reads on until there is something to show: a search's page can be empty with more behind it. */
  async function read(more: boolean) {
    request?.abort();
    const mine = (request = new AbortController());
    reading = true;
    listError = null;
    let at = more ? cursor : null;
    let got = more ? items : [];
    const before = got.length;
    do {
      const page = await listConversations(from, { query: text.trim(), cursor: at }, mine.signal);
      if (mine.signal.aborted) return;
      if (!page.ok) {
        listError = page.error.message;
        break;
      }
      const have = new Set(got.map((c) => c.id));
      got = [...got, ...page.value.items.filter((c) => !have.has(c.id))];
      at = page.value.nextCursor ?? null;
    } while (at && got.length === before);
    items = got;
    cursor = at;
    reading = false;
  }

  let pause: ReturnType<typeof setTimeout> | undefined;
  function searched() {
    clearTimeout(pause);
    pause = setTimeout(() => { void read(false); }, SEARCH_PAUSE_MS);
  }

  onMount(() => {
    void read(false);
    if (pick) void open(pick);
    search.focus();
    return () => { closed = true; clearTimeout(pause); request?.abort(); };
  });

  const titleOf = (id: string) => items.find((c) => c.id === id)?.title ?? id;

  async function open(id: string, folder?: ResumeFolder) {
    if (opening) return;
    // The pressed button is disabled now and would drop the focus out of the list, and Escape with it.
    dialog.focus();
    opening = { id, copy: folder === 'copy' };
    failure = null;
    if (folder === undefined || gone?.id !== id) gone = null;
    const outcome = await resumeConversation(from, id, folder);
    if (!outcome.ok) {
      opening = null;
      failure = { id, message: outcome.error.message };
      await backTo(id);
      return;
    }
    const answer = outcome.value;
    if (answer.status === 'resumed') {
      // Also when the list was closed meanwhile: the host runs the chat, and it must not run where nobody sees it.
      onResumed(answer);
      if (!closed) onClose();
      return;
    }
    if (closed) return;
    if (answer.status === 'folder-gone') {
      opening = null;
      gone = { ...answer, id };
      await tick();
      dialog?.querySelector<HTMLElement>('[data-testid="resume-gone"] button')?.focus();
      return;
    }
    const why = answer.processId
      ? await onShow({ processId: answer.processId, sessionManagerId: answer.sessionManagerId ?? undefined, state: answer.state, title: titleOf(id) })
      : 'This conversation is just being opened somewhere else. Try again in a moment.';
    opening = null;
    if (why) {
      failure = { id, message: why };
      await backTo(id);
    } else if (!closed) onClose();
  }

  /** The keyboard goes on at the row that was tried, unless the user is somewhere else by now. */
  async function backTo(id: string) {
    await tick();
    if (!closed && document.activeElement === dialog) (dialog.querySelector<HTMLElement>(`[data-id="${CSS.escape(id)}"] .row`) ?? search).focus();
  }

  const STATES: Record<ConversationState, string> = {
    closed: 'Closed', open: 'Open in a chat', terminal: 'Open in a terminal', resting: 'Finished thread', starting: 'Starting'
  };

  /** What pressing the row does, for the tooltip. */
  function says(c: ClaudeConversation): string {
    if (c.state === 'open' || c.state === 'terminal' || c.state === 'resting') return `Go to it. ${c.cwd}`;
    return c.folderExists ? `Resume it in ${c.cwd}` : `Its folder is gone: ${c.cwd}`;
  }

  const folderName = (path: string) => path.split(/[\\/]/).filter(Boolean).at(-1) ?? path;

  function onKey(e: KeyboardEvent) {
    if (e.key === 'Escape') {
      e.stopPropagation();
      if (gone) { gone = null; search.focus(); } else onClose();
      return;
    }
    if (e.key !== 'ArrowDown' && e.key !== 'ArrowUp') return;
    const all = [...dialog.querySelectorAll<HTMLElement>('.row')];
    const at = all.indexOf(document.activeElement as HTMLElement);
    const next = e.key === 'ArrowDown' ? at + 1 : at - 1;
    e.preventDefault();
    if (next < 0) search.focus(); else all[Math.min(next, all.length - 1)]?.focus();
  }
</script>

{#snippet failed(id: string)}
  {#if failure?.id === id}<p class="error" role="alert" data-testid="resume-failure">{failure.message}</p>{/if}
{/snippet}

{#snippet choices(id: string)}
  {#if gone?.id === id}
    <div class="gone" role="group" aria-label="Where to go on" data-testid="resume-gone">
      <p>Its folder is gone: <code>{gone.cwd}</code>. Where should it go on?</p>
      {#if gone.canRecreate}
        <button type="button" disabled={!!opening} onclick={() => { void open(id, 'recreate'); }}>Make the worktree again on {gone.branch}</button>
      {/if}
      {#if gone.project}
        <button type="button" disabled={!!opening} onclick={() => { void open(id, 'project'); }}>In the project folder, {gone.project}</button>
        <button type="button" disabled={!!opening} onclick={() => { void open(id, 'copy'); }}>A copy in a new worktree</button>
      {:else}
        <p class="muted">Its project's folder is not there either, so it cannot be resumed here.</p>
      {/if}
      <button type="button" onclick={() => { gone = null; search.focus(); }}>Cancel</button>
    </div>
  {/if}
{/snippet}

<!-- svelte-ignore a11y_click_events_have_key_events -->
<div class="backdrop" role="presentation" onclick={onClose}>
  <!-- svelte-ignore a11y_click_events_have_key_events -->
  <div class="dialog" role="dialog" aria-modal="true" aria-label="Resume a conversation" tabindex="-1" bind:this={dialog}
    data-testid="claude-resume-list" onclick={(e) => e.stopPropagation()} onkeydown={onKey}>
    <header>
      <strong>Resume a conversation</strong>
      <input type="search" bind:this={search} bind:value={text} oninput={searched} maxlength="200"
        placeholder="Search by title, folder or branch" aria-label="Search conversations" data-testid="resume-search" />
      <button data-panel-close type="button" class="close" aria-label="Close" onclick={onClose}>×</button>
    </header>

    {#if opening}
      <p class="muted" role="status" data-testid="resume-opening">{opening.copy ? 'Copying' : 'Opening'} “{titleOf(opening.id)}”…</p>
    {/if}
    <!-- One named by its id that is not among the rows still says what became of it. -->
    {#if pick && !items.some((c) => c.id === pick)}{@render failed(pick)}{@render choices(pick)}{/if}
    {#if listError}<p class="error" role="alert">{listError}</p>{/if}

    <ul class="rows">
      {#each rows as { conversation: c, depth } (c.id)}
        {@const at = Date.parse(c.lastActivity)}
        <li style:padding-left="{Math.min(depth, 3) * 1.25}rem" data-testid="resume-row" data-id={c.id} data-depth={depth}>
          <div class="line">
            <button type="button" class="row" disabled={!!opening} title={says(c)} onclick={() => { void open(c.id); }}>
              <span class="title">{#if depth > 0}<span class="from" aria-label="Started from the one above">↳</span>{/if}{c.title}</span>
              <span class="facts">
                <time datetime={c.lastActivity} title={full(at)}>{clock(at, now)}</time>
                <span title={c.cwd}>{folderName(c.cwd)}{c.folderExists ? '' : ' (folder gone)'}</span>
                {#if c.branch}<span>{c.branch}</span>{/if}
                <span class="state" class:live={c.state !== 'closed'} data-testid="resume-state">{STATES[c.state]}</span>
              </span>
            </button>
            <button type="button" class="copy" disabled={!!opening} data-testid="resume-copy" aria-label="Continue a copy of {c.title} in a new worktree"
              title="Continue a copy in a new worktree and branch. This one stays as it is." onclick={() => { void open(c.id, 'copy'); }}>Copy to new worktree</button>
          </div>
          {@render failed(c.id)}
          {@render choices(c.id)}
        </li>
      {/each}
    </ul>

    {#if reading}
      <p class="muted" role="status">Reading conversations…</p>
    {:else if cursor}
      <button type="button" class="more" data-testid="resume-more" onclick={() => { void read(true); }}>Show older</button>
    {:else if rows.length === 0 && !listError}
      <p class="muted" data-testid="resume-none">{text.trim() ? 'No conversation matches.' : 'This project has no earlier conversations on this computer.'}</p>
    {/if}
  </div>
</div>

<style>
  .backdrop { position: fixed; inset: 0; z-index: 1000; display: flex; align-items: center; justify-content: center;
    background: color-mix(in srgb, var(--bg-primary, #000) 55%, transparent); }
  .dialog { width: min(820px, 92vw); height: min(640px, 86vh); display: flex; flex-direction: column; background: var(--bg-secondary, var(--bg-primary));
    border: 1px solid var(--border); border-radius: 6px; outline: none; overflow: hidden; }
  header { display: flex; align-items: center; gap: 0.75rem; padding: 0.5rem 0.75rem; border-bottom: 1px solid var(--border); }
  input { flex: 1; min-width: 0; padding: 0.3rem 0.5rem; font: inherit; color: inherit; background: var(--bg-primary); border: 1px solid var(--border); border-radius: 4px; }
  .close { background: transparent; border: none; color: inherit; cursor: pointer; font-size: 1.25rem; line-height: 1; }
  .rows { list-style: none; margin: 0; padding: 0.25rem 0; overflow: auto; flex: 1; min-height: 0; }
  .line { display: flex; align-items: center; gap: 0.5rem; padding: 0 0.5rem; }
  .row { flex: 1; min-width: 0; display: flex; flex-direction: column; gap: 0.15rem; padding: 0.4rem 0.5rem; text-align: left; font: inherit;
    color: inherit; background: transparent; border: none; border-radius: 4px; cursor: pointer; }
  .row:hover:not(:disabled), .row:focus-visible { background: color-mix(in srgb, var(--accent, currentColor) 14%, transparent); }
  .title { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .from { margin-right: 0.35rem; opacity: 0.7; }
  .facts { display: flex; flex-wrap: wrap; gap: 0 0.9rem; font-size: 0.85em; color: var(--text-muted); }
  .facts span { max-width: 22rem; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .state.live { color: var(--accent-green); }
  .copy, .gone button, .more { font: inherit; font-size: 0.85em; color: inherit; background: transparent; border: 1px solid var(--border);
    border-radius: 4px; padding: 0.25rem 0.6rem; cursor: pointer; }
  .copy { flex: none; }
  .copy:hover:not(:disabled), .gone button:hover:not(:disabled), .more:hover { background: color-mix(in srgb, currentColor 10%, transparent); }
  button:disabled { cursor: default; opacity: 0.6; }
  .gone { display: flex; flex-wrap: wrap; align-items: center; gap: 0.5rem; margin: 0.25rem 1rem 0.5rem; }
  .gone p { flex-basis: 100%; margin: 0; overflow-wrap: anywhere; }
  .more { margin: 0.5rem auto; }
  .error, .muted { margin: 0.4rem 1rem; }
  .muted { opacity: 0.75; }
  .error { color: var(--accent-red); overflow-wrap: anywhere; }
</style>

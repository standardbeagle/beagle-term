<!--
  The conversations of a /claude chat's project, to open one again (`/resume`), in the shared ConversationList. The host reads the
  list and starts the CLI; this says what Claude's rows show and offer, asks where to go on when a conversation's folder is gone,
  and hands over what the host answered. It stays open when a conversation could not be resumed: nothing else is opened in its place.
-->
<script lang="ts">
  import { onMount, tick, untrack } from 'svelte';
  import ConversationList from './ConversationList.svelte';
  import { clock } from '$lib/utils/formats.svelte';
  import { formatBytes } from '$lib/utils/format-bytes';
  import {
    listConversations, previewConversation, renameConversation, resumeConversation,
    type AskingChat, type ConversationPreview, type ClaudeConversation, type ConversationState, type ResumeAnswer, type ResumeFolder
  } from '$lib/stores/claude-conversations';

  interface Props {
    from: AskingChat;
    /** Words the list opens searched for. */
    query?: string;
    /** A conversation to open at once (`/resume <id>`). */
    pick?: string | null;
    /** The newest conversation of the asking folder is opened at once (`/claude --continue`). */
    latest?: boolean;
    onClose: () => void;
    /** The host started the conversation in this chat process. */
    onResumed: (chat: Extract<ResumeAnswer, { status: 'resumed' }>) => void;
    /** Goes to the chat or terminal that has a conversation. Null, or why it could not, in the user's words. */
    onShow: (holder: { processId: string; sessionManagerId?: string; state: ConversationState; title: string }) => Promise<string | null>;
  }

  let { from, query = '', pick = null, latest = false, onClose, onResumed, onShow }: Props = $props();

  const now = Date.now();

  let items = $state.raw<ClaudeConversation[]>([]);
  let listError = $state<string | null>(null);
  /** The conversation being opened. */
  let opening = $state<{ id: string; copy: boolean } | null>(null);
  let failure = $state<{ id: string; message: string } | null>(null);
  /** The conversation whose folder is gone, until the user says where to go on. */
  let gone = $state<(Extract<ResumeAnswer, { status: 'folder-gone' }> & { id: string }) | null>(null);

  /** The conversation opened without a press on its row: named by the command, or the newest. */
  let named = $state<string | null>(untrack(() => pick));
  let nothingToContinue = $state(false);
  /** The row whose details are shown. */
  let detail = $state.raw<{ id: string; preview?: ConversationPreview; error?: string } | null>(null);
  let previewing: AbortController | null = null;
  /** The name being typed, for the row whose details are shown. */
  let naming = $state<{ text: string; saving: boolean; error?: string } | null>(null);

  let list: ConversationList<ClaudeConversation>;
  let dialog = $state<HTMLDivElement>();
  /** The user closed the list: an answer that comes later takes them nowhere, and closes no list opened since. */
  let closed = false;
  const lifetime = new AbortController();

  onMount(() => {
    if (pick) void open(pick);
    else if (latest) void openLatest();
    list.focusSearch();
    return () => { closed = true; lifetime.abort(); previewing?.abort(); };
  });

  /** Asks the host by itself: the list may show other folders of the project first. */
  async function openLatest() {
    let cursor: string | null = null;
    do {
      const page = await listConversations(from, { here: true, limit: 1, cursor }, lifetime.signal);
      if (closed || opening) return;
      if (!page.ok) { listError = page.error.message; return; }
      const newest = page.value.items[0];
      // An older session server does not know `here` (nor `size`) and answers with the project's newest: another folder's is not meant.
      if (newest && (newest.size !== undefined || newest.cwd === from.cwd)) { named = newest.id; void open(newest.id); return; }
      cursor = page.value.nextCursor ?? null;
    } while (cursor);
    nothingToContinue = true;
  }

  async function toggleDetails(id: string) {
    previewing?.abort();
    naming = null;
    if (detail?.id === id) { detail = null; return; }
    detail = { id };
    const mine = (previewing = new AbortController());
    const got = await previewConversation(from.sessionManagerId, id, mine.signal);
    if (mine.signal.aborted) return;
    detail = got.ok ? { id, preview: got.value } : { id, error: got.error.message };
  }

  async function startNaming(c: ClaudeConversation) {
    naming = { text: c.title, saving: false };
    await tick();
    dialog?.querySelector<HTMLInputElement>('[data-testid="resume-name"]')?.select();
  }

  async function saveName(id: string) {
    if (!naming || naming.saving) return;
    naming.saving = true;
    const got = await renameConversation(from, id, naming.text.trim());
    if (closed) return;
    if (got.ok) items = items.map((c) => (c.id === id ? { ...c, ...got.value } : c));
    // Meanwhile the user may have gone to another row's details.
    if (!naming || detail?.id !== id) return;
    if (got.ok) { naming = null; await tick(); detailsButton(id)?.focus(); }
    else naming = { text: naming.text, saving: false, error: got.error.message };
  }

  const detailsButton = (id: string) => dialog?.querySelector<HTMLElement>(`[data-id="${CSS.escape(id)}"] .details-open`);

  function onNameKey(e: KeyboardEvent, id: string) {
    e.stopPropagation();
    if (e.key === 'Enter' && !e.isComposing) { e.preventDefault(); void saveName(id); }
    else if (e.key === 'Escape') { e.preventDefault(); naming = null; detailsButton(id)?.focus(); }
  }

  const titleOf = (id: string) => items.find((c) => c.id === id)?.title ?? id;

  async function open(id: string, folder?: ResumeFolder) {
    if (opening) return;
    // The pressed button is disabled now and would drop the focus out of the list, and Escape with it.
    dialog?.focus();
    opening = { id, copy: folder === 'copy' || folder === 'fork' };
    failure = null;
    if (folder === undefined || gone?.id !== id) gone = null;
    const outcome = await resumeConversation(from, id, folder);
    if (!outcome.ok) {
      opening = null;
      failure = { id, message: outcome.error.message };
      await list?.backTo(id);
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
      await list?.backTo(id);
    } else if (!closed) onClose();
  }

  const STATES: Record<ConversationState, string> = {
    closed: 'Closed', open: 'Open in a chat', terminal: 'Open in a terminal', resting: 'Finished thread', starting: 'Starting'
  };

  /** What pressing the row does, for the tooltip. */
  function says(c: ClaudeConversation): string {
    if (c.state === 'open' || c.state === 'terminal' || c.state === 'resting') return `Go to it. ${c.cwd}`;
    return c.folderExists ? `Resume it in ${c.cwd}` : `Its folder is gone: ${c.cwd}`;
  }

  /** Escape while the list asks where to go on takes back only that. */
  function escaped(): boolean {
    const asked = gone !== null;
    gone = null;
    return asked;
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
        <button type="button" class="small" disabled={!!opening} onclick={() => { void open(id, 'recreate'); }}>Make the worktree again on {gone.branch}</button>
      {/if}
      {#if gone.project}
        <button type="button" class="small" disabled={!!opening} onclick={() => { void open(id, 'project'); }}>In the project folder, {gone.project}</button>
        <button type="button" class="small" disabled={!!opening} onclick={() => { void open(id, 'copy'); }}>A copy in a new worktree</button>
      {:else}
        <p class="muted">Its project's folder is not there either, so it cannot be resumed here.</p>
      {/if}
      <button type="button" class="small" onclick={() => { gone = null; list.focusSearch(); }}>Cancel</button>
    </div>
  {/if}
{/snippet}

{#snippet details(c: ClaudeConversation)}
  <div class="details" role="group" aria-label="Details of {c.title}" data-testid="resume-detail">
    {#if naming}
      <div class="naming">
        <input type="text" bind:value={naming.text} maxlength="200" disabled={naming.saving} aria-label="Name of the conversation"
          placeholder="Empty: its own title" data-testid="resume-name" onkeydown={(e) => onNameKey(e, c.id)} />
        <button type="button" class="small" disabled={naming.saving} onclick={() => { void saveName(c.id); }}>Save name</button>
        <button type="button" class="small" onclick={() => { naming = null; }}>Cancel</button>
      </div>
      {#if naming.error}<p class="error" role="alert">{naming.error}</p>{/if}
    {:else}
      <div class="naming">
        <button type="button" class="small" data-testid="resume-rename" onclick={() => { void startNaming(c); }}>Rename</button>
        <button type="button" class="small" disabled={!!opening || !c.folderExists} data-testid="resume-fork" onclick={() => { void open(c.id, 'fork'); }}
          title={c.folderExists ? `Continue a copy in the same folder, ${c.cwd}. This one stays as it is.` : 'Its folder is gone.'}>Copy in the same folder</button>
      </div>
    {/if}
    {#if detail?.error}
      <p class="error" role="alert">{detail.error}</p>
    {:else if !detail?.preview}
      <p class="muted" role="status">Reading the last messages…</p>
    {:else}
      {#if detail.preview.earlier}<p class="muted">The last messages:</p>{/if}
      <ol class="said" data-testid="resume-preview">
        {#each detail.preview.items as said, i (i)}
          <li>
            <span class="who">{said.role === 'user' ? 'You' : 'Claude'}{#if said.at && !Number.isNaN(Date.parse(said.at))}, <time datetime={said.at}>{clock(Date.parse(said.at), now)}</time>{/if}</span>
            <span class="words">{said.text}</span>
          </li>
        {:else}
          <li class="muted">No message could be read near its end.</li>
        {/each}
      </ol>
    {/if}
  </div>
{/snippet}

{#snippet above()}
  {#if opening}
    <p class="muted" role="status" data-testid="resume-opening">{opening.copy ? 'Copying' : 'Opening'} “{titleOf(opening.id)}”…</p>
  {/if}
  <!-- One named by its id that is not among the rows still says what became of it. -->
  {#if named && !items.some((c) => c.id === named)}{@render failed(named)}{@render choices(named)}{/if}
  {#if nothingToContinue}<p class="muted" role="status" data-testid="resume-no-latest">There is no earlier conversation in {from.cwd} to continue.</p>{/if}
{/snippet}

{#snippet facts(c: ClaudeConversation)}
  {#if c.branch}<span>{c.branch}</span>{/if}
  {#if c.size}<span title="Size of the conversation's file, with what the tools answered">{formatBytes(c.size)}</span>{/if}
  <span class="state" class:live={c.state !== 'closed'} data-testid="resume-state">{STATES[c.state]}</span>
{/snippet}

{#snippet actions(c: ClaudeConversation)}
  <button type="button" class="small details-open" aria-expanded={detail?.id === c.id} aria-label="Details of {c.title}"
    data-testid="resume-details" onclick={() => { void toggleDetails(c.id); }}>Details</button>
  <button type="button" class="small" disabled={!!opening} data-testid="resume-copy" aria-label="Continue a copy of {c.title} in a new worktree"
    title="Continue a copy in a new worktree and branch. This one stays as it is." onclick={() => { void open(c.id, 'copy'); }}>Copy to new worktree</button>
{/snippet}

{#snippet under(c: ClaudeConversation)}
  {@render failed(c.id)}
  {@render choices(c.id)}
  {#if detail?.id === c.id}{@render details(c)}{/if}
{/snippet}

<ConversationList bind:this={list} bind:items bind:error={listError} bind:dialog finds="title, folder or branch" testid="claude-resume-list" {query}
  read={(what, signal) => listConversations(from, what, signal)} none="This project has no earlier conversations on this computer."
  busy={!!opening} {says} onPick={(c) => { void open(c.id); }} {onClose} onEscape={escaped} {above} {facts} {actions} {under} />

<style>
  .state.live { color: var(--tx-done); }
  .gone { display: flex; flex-wrap: wrap; align-items: center; gap: 0.5rem; margin: 0.25rem 1rem 0.5rem; }
  .gone p { flex-basis: 100%; margin: 0; overflow-wrap: anywhere; }
  .details { margin: 0.25rem 1rem 0.6rem; padding: 0.5rem 0.75rem; border-left: 2px solid var(--border); }
  .naming { display: flex; flex-wrap: wrap; gap: 0.5rem; }
  .said { list-style: none; margin: 0.5rem 0 0; padding: 0; display: flex; flex-direction: column; gap: 0.5rem; max-height: 16rem; overflow: auto; }
  .who { display: block; font-size: 0.85em; color: var(--text-muted); }
  .words { white-space: pre-wrap; overflow-wrap: anywhere; }
</style>

<!--
  Earlier conversations to go back to: the dialog with its search box, its rows and the keyboard. Where the conversations are read,
  what else a row says and offers, and what a press on it does, is the caller's (ClaudeResumeList).
-->
<script lang="ts" generics="T extends ListedConversation">
  import { onMount, tick, untrack, type Snippet } from 'svelte';
  import { clock, full } from '$lib/utils/formats.svelte';
  import { nestConversations, type ListedConversation } from '$lib/stores/claude-conversations';
  import type { RpcOutcome } from '$lib/stores/rpc';

  interface Props {
    /** One page, newest first. A search's page can be empty with more behind it. */
    read: (what: { query: string; cursor: string | null }, signal: AbortSignal) => Promise<RpcOutcome<{ items: T[]; nextCursor?: string | null }>>;
    /** Words the list opens searched for. */
    query?: string;
    /** Said when there is no conversation at all; null: the caller says it above the rows. */
    none: string | null;
    /** What the search looks in. */
    finds: string;
    testid: string;
    /** A conversation is being opened: no other row can be pressed. */
    busy: boolean;
    /** What pressing the row does, for the tooltip. */
    says: (c: T) => string;
    onPick: (c: T) => void;
    onClose: () => void;
    /** Takes an Escape for something the caller has open in the list. False: the list closes. */
    onEscape?: () => boolean;
    /** Above the rows: what became of a conversation that is not among them. */
    above?: Snippet;
    /** More words in the row. */
    facts?: Snippet<[T]>;
    /** Buttons beside the row. */
    actions?: Snippet<[T]>;
    /** What stands open under the row. */
    under?: Snippet<[T]>;
    items?: T[];
    error?: string | null;
    dialog?: HTMLDivElement;
  }

  let {
    read, query = '', none, finds, testid, busy, says, onPick, onClose, onEscape, above, facts, actions, under,
    items = $bindable([]), error = $bindable(null), dialog = $bindable()
  }: Props = $props();

  const SEARCH_PAUSE_MS = 200;
  const now = Date.now();

  let text = $state(untrack(() => query));
  let cursor = $state<string | null>(null);
  let reading = $state(true);
  let search: HTMLInputElement;
  let request: AbortController | null = null;

  const rows = $derived(nestConversations(items));

  /** Reads on until there is something to show. */
  async function readPage(more: boolean) {
    request?.abort();
    const mine = (request = new AbortController());
    reading = true;
    error = null;
    let at = more ? cursor : null;
    let got = more ? items : [];
    const before = got.length;
    do {
      const page = await read({ query: text.trim(), cursor: at }, mine.signal);
      if (mine.signal.aborted) return;
      if (!page.ok) {
        error = page.error.message;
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
    pause = setTimeout(() => { void readPage(false); }, SEARCH_PAUSE_MS);
  }

  onMount(() => {
    void readPage(false);
    search.focus();
    return () => { clearTimeout(pause); request?.abort(); };
  });

  export function focusSearch() { search.focus(); }

  /** The keyboard goes on at the row that was tried, unless the user is somewhere else by now. */
  export async function backTo(id: string) {
    await tick();
    if (dialog && document.activeElement === dialog) (dialog.querySelector<HTMLElement>(`[data-id="${CSS.escape(id)}"] .row`) ?? search).focus();
  }

  const folderName = (path: string) => path.split(/[\\/]/).filter(Boolean).at(-1) ?? path;

  function onKey(e: KeyboardEvent) {
    if (e.key === 'Escape') {
      e.stopPropagation();
      if (onEscape?.()) search.focus(); else onClose();
      return;
    }
    if (e.key !== 'ArrowDown' && e.key !== 'ArrowUp') return;
    const all = [...dialog!.querySelectorAll<HTMLElement>('.row')];
    const at = all.indexOf(document.activeElement as HTMLElement);
    const next = e.key === 'ArrowDown' ? at + 1 : at - 1;
    e.preventDefault();
    if (next < 0) search.focus(); else all[Math.min(next, all.length - 1)]?.focus();
  }
</script>

<!-- svelte-ignore a11y_click_events_have_key_events -->
<div class="backdrop" role="presentation" onclick={onClose}>
  <!-- svelte-ignore a11y_click_events_have_key_events -->
  <div class="dialog" role="dialog" aria-modal="true" aria-label="Resume a conversation" tabindex="-1" bind:this={dialog}
    data-testid={testid} onclick={(e) => e.stopPropagation()} onkeydown={onKey}>
    <header>
      <strong>Resume a conversation</strong>
      <input type="search" bind:this={search} bind:value={text} oninput={searched} maxlength="200"
        placeholder="Search by {finds}" aria-label="Search conversations" data-testid="resume-search" />
      <button data-panel-close type="button" class="close" aria-label="Close" onclick={onClose}>×</button>
    </header>

    {@render above?.()}
    {#if error}<p class="error" role="alert">{error}</p>{/if}

    <ul class="rows">
      {#each rows as { conversation: c, depth } (c.id)}
        {@const at = Date.parse(c.lastActivity ?? '')}
        <li style:padding-left="{Math.min(depth, 3) * 1.25}rem" data-testid="resume-row" data-id={c.id} data-depth={depth}>
          <div class="line">
            <button type="button" class="row" disabled={busy} title={says(c)} onclick={() => onPick(c)}>
              <span class="title">{#if depth > 0}<span class="from" aria-label="Started from the one above">↳</span>{/if}{c.title}</span>
              <span class="facts">
                {#if !Number.isNaN(at)}<time datetime={c.lastActivity} title={full(at)}>{clock(at, now)}</time>{/if}
                <span title={c.cwd}>{folderName(c.cwd)}{c.folderExists ? '' : ' (folder gone)'}</span>
                {@render facts?.(c)}
              </span>
            </button>
            {@render actions?.(c)}
          </div>
          {@render under?.(c)}
        </li>
      {/each}
    </ul>

    {#if reading}
      <p class="muted" role="status">Reading conversations…</p>
    {:else if cursor}
      <button type="button" class="more" data-testid="resume-more" onclick={() => { void readPage(true); }}>Show older</button>
    {:else if rows.length === 0 && !error && none}
      <p class="muted" data-testid="resume-none">{text.trim() ? 'No conversation matches.' : none}</p>
    {/if}
  </div>
</div>

<!-- What a caller puts in (:global) looks like the list's own. -->
<style>
  .backdrop { position: fixed; inset: 0; z-index: 1000; display: flex; align-items: center; justify-content: center;
    background: color-mix(in srgb, var(--bg-primary, #000) 55%, transparent); }
  .dialog { width: min(820px, 92vw); height: min(640px, 86vh); display: flex; flex-direction: column; background: var(--bg-secondary, var(--bg-primary));
    border: 1px solid var(--border); border-radius: 6px; outline: none; overflow: hidden; }
  header { display: flex; align-items: center; gap: 0.75rem; padding: 0.5rem 0.75rem; border-bottom: 1px solid var(--border); }
  .dialog :global(input) { flex: 1; min-width: 0; padding: 0.3rem 0.5rem; font: inherit; color: inherit; background: var(--bg-primary); border: 1px solid var(--border); border-radius: 4px; }
  .close { background: transparent; border: none; color: inherit; cursor: pointer; font-size: 1.25rem; line-height: 1; }
  .rows { list-style: none; margin: 0; padding: 0.25rem 0; overflow: auto; flex: 1; min-height: 0; }
  .line { display: flex; align-items: center; gap: 0.5rem; padding: 0 0.5rem; }
  .row { flex: 1; min-width: 0; display: flex; flex-direction: column; gap: 0.15rem; padding: 0.4rem 0.5rem; text-align: left; font: inherit;
    color: inherit; background: transparent; border: none; border-radius: 4px; cursor: pointer; }
  .row:hover:not(:disabled), .row:focus-visible { background: color-mix(in srgb, var(--accent, currentColor) 14%, transparent); }
  .title { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .from { margin-right: 0.35rem; color: var(--text-muted); }
  .facts { display: flex; flex-wrap: wrap; gap: 0 0.9rem; font-size: 0.85em; color: var(--text-muted); }
  .facts :global(span) { max-width: 22rem; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .dialog :global(.small), .more { font: inherit; font-size: 0.85em; color: inherit; background: transparent; border: 1px solid var(--border);
    border-radius: 4px; padding: 0.25rem 0.6rem; cursor: pointer; }
  .line :global(.small) { flex: none; }
  .dialog :global(.small:hover:not(:disabled)), .more:hover { background: color-mix(in srgb, currentColor 10%, transparent); }
  .dialog :global(button:disabled) { cursor: default; opacity: 0.6; }
  .more { margin: 0.5rem auto; }
  .dialog :global(:is(.error, .muted)) { margin: 0.4rem 1rem; }
  .dialog :global(.muted) { color: var(--text-muted); }
  .dialog :global(.error) { color: var(--tx-error); overflow-wrap: anywhere; }
</style>

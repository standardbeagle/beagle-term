<script lang="ts">
  /**
   * A host note (spec v11 §4.2, §5.3): a level-2 row under a desktop whose host is not connected —
   * "Reconnecting to prod-db · try 3 of 5", "prod-db unreachable · sessions kept" — with that
   * state's acts. Shown only while something is wrong; a connected host has no note.
   *
   * Like every tree row it has no focusable descendants: its buttons are `aria-hidden` spans for
   * the pointer, Enter performs the first act, and the row menu offers all of them. The tree owns
   * the keys and the tab stop; this row only renders `tabindex` from `tabStop`.
   */
  import { hostNoteAccessibleName, type HostActName, type HostNote } from '$lib/utils/connection-summary';
  import StateOrb from './StateOrb.svelte';
  import RailIcon from './rail-icons.svelte';

  interface Props {
    note: HostNote;
    rowKey: string;
    connectionKey: string;
    tabStop: boolean;
    posinset: number;
    setsize: number;
    onAct: (act: HostActName) => void;
    onMenu: (e: MouseEvent) => void;
  }

  let { note, rowKey, connectionKey, tabStop, posinset, setsize, onAct, onMenu }: Props = $props();

  const busy = $derived(note.acts[0]?.disabled === true || note.phrases[0]?.startsWith('Reconnecting') || note.phrases[0]?.startsWith('Connecting to'));

  function act(e: MouseEvent, name: HostActName, disabled?: boolean) {
    e.stopPropagation();
    if (!disabled) onAct(name);
  }
</script>

<!-- svelte-ignore a11y_click_events_have_key_events (the tree owns the keys) -->
<div
  class="note"
  class:err={note.tone === 'err'}
  role="treeitem"
  aria-level={2}
  aria-selected={false}
  aria-posinset={posinset}
  aria-setsize={setsize}
  aria-label={hostNoteAccessibleName(note)}
  tabindex={tabStop ? 0 : -1}
  data-testid="host-note"
  data-row-key={rowKey}
  data-connection-key={connectionKey}
  oncontextmenu={(e) => { e.preventDefault(); onMenu(e); }}
>
  <span class="lead"><StateOrb state={busy ? 'stalled' : 'off'} /></span>
  <span class="body">
    <span class="w">
      {#each note.phrases as p, i (i)}<span class="ph">{p}</span>{/each}
    </span>
    {#if note.message}
      <span class="msg" data-testid="host-note-message">{note.message}</span>
    {/if}
    <span class="acts">
      {#each note.acts as a, i (a.act)}
        <!-- svelte-ignore a11y_no_static_element_interactions -->
        <span
          class="btn"
          class:q={i > 0}
          class:off={a.disabled}
          aria-hidden="true"
          data-act={a.act}
          onclick={(e) => act(e, a.act, a.disabled)}
        >{#if i === 0 && (a.act === 'reconnect' || a.act === 'reconnect-now')}<RailIcon name="retry" />{/if}{a.label}</span>
      {/each}
    </span>
  </span>
</div>

<style>
  .note {
    display: flex;
    align-items: flex-start;
    gap: 6px;
    margin: 1px 6px 2px 0;
    padding: 5px 8px 5px 6px;
    border-radius: 4px;
    border: 1px solid var(--border);
    background: var(--surface-overlay);
    font-size: var(--fs-meta);
    line-height: 1.35;
    color: var(--text-primary);
    outline: none;
  }

  .note:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: -2px;
  }

  .lead {
    flex: none;
    width: 14px;
    height: 18px;
    display: grid;
    place-items: center;
  }

  .body {
    flex: 1;
    min-width: 0;
    display: flex;
    flex-wrap: wrap;
    gap: 4px 8px;
  }

  .w {
    flex: 1 1 100%;
    min-width: 0;
    display: flex;
    flex-wrap: wrap;
  }

  /* Phrases wrap between, never inside; a line never starts with the separator. */
  .ph {
    white-space: nowrap;
  }

  /* Why a host is down can be a whole clause ("its C library (glibc) is too old…"). */
  .note.err .ph {
    white-space: normal;
  }

  .ph + .ph::before {
    content: '·';
    margin: 0 5px;
    color: var(--text-muted);
  }

  .note.err .ph:first-child {
    color: var(--tx-error);
    font-weight: 600;
  }

  .msg {
    flex: 1 1 100%;
    color: var(--tx-warn);
    overflow-wrap: anywhere;
  }

  .acts {
    display: flex;
    flex-wrap: wrap;
    gap: 6px;
  }

  .btn {
    display: inline-flex;
    align-items: center;
    gap: 4px;
    height: 24px;
    padding: 0 9px;
    border-radius: 4px;
    border: 1px solid var(--border-strong);
    background: var(--surface-raised);
    color: var(--text-primary);
    cursor: pointer;
    white-space: nowrap;
  }

  .btn:hover {
    background: var(--surface-hover);
  }

  .btn.q {
    border-color: transparent;
    background: transparent;
    color: var(--text-muted);
  }

  .btn.q:hover {
    color: var(--text-primary);
    background: var(--rail-hover);
  }

  .btn.off {
    opacity: 0.6;
    cursor: default;
  }
</style>

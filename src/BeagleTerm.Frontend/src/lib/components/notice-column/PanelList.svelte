<script lang="ts">
  /**
   * Everything that asks or is to be read, over what the panel shows (NoticeColumn): a few rows around the shown one, one line alone
   * where there is little room, and all of it when opened.
   */
  import type { Post } from '$lib/stores/posts.svelte';
  import { DISMISS_ALL_HINT, dismissAllLabel } from '$lib/stores/post-model';
  import { questionsStore } from '$lib/stores/questions.svelte';
  import { activityClock } from '$lib/stores/activity-clock.svelte';
  import { noticeColumn } from '$lib/stores/notice-column.svelte';
  import { PANEL_ROWS, type PanelItem } from '$lib/utils/panel-items';
  import { ago } from '$lib/utils/review-list';

  interface Props {
    items: readonly PanelItem[];
    /** Where what is shown is in them; -1 when it is not. */
    at: number;
    /** It came since the panel opened, and nobody has looked at it. */
    isNew: (key: string) => boolean;
    /** The whole list is open. */
    open: boolean;
    /** No rows while it is closed. */
    oneLine: boolean;
    /** The listed messages that "Dismiss all" takes. */
    toDismiss: readonly Post[];
    onchoose: (item: PanelItem) => void;
    ondismissall: () => void;
  }

  let { items, at, isNew, open = $bindable(), oneLine, toDismiss, onchoose, ondismissall }: Props = $props();

  const questions = questionsStore();

  const LIST_ROWS = 4;
  const rows = $derived.by(() => {
    if (open) return items.slice(0, PANEL_ROWS);
    if (oneLine) return [];
    const first = Math.max(0, Math.min(at - 1, items.length - LIST_ROWS));
    return items.slice(first, first + LIST_ROWS);
  });

  /** Keeps the shown row in the list's view, moving nothing but the list. */
  function inView(el: HTMLElement, on: boolean) {
    const show = (now: boolean) => {
      const list = el.closest<HTMLElement>('.rows');
      if (!now || !list) return;
      const row = el.getBoundingClientRect();
      const seen = list.getBoundingClientRect();
      if (row.top < seen.top) list.scrollTop -= seen.top - row.top;
      else if (row.bottom > seen.bottom) list.scrollTop += row.bottom - seen.bottom;
    };
    show(on);
    return { update: show };
  }
</script>

<div class="list" class:open data-testid="notice-column-list" data-folded={rows.length === 0 || undefined}>
  <div class="list-top">
  {#if items.length > rows.length || open}
    <button type="button" class="fold" data-testid="notice-column-fold" aria-expanded={open} onclick={() => (open = !open)}>
      <span>{open ? 'Back to what is shown' : `all ${items.length}`} <span aria-hidden="true">{open ? '\u25B4' : '\u25BE'}</span></span>
    </button>
  {/if}
  {#if toDismiss.length}
    <button type="button" class="link dismiss-all" data-testid="notice-column-dismiss-all" title={DISMISS_ALL_HINT} onclick={ondismissall}>{dismissAllLabel(toDismiss.length)}</button>
  {/if}
  </div>
  {#if rows.length}
    <ul class="rows" aria-label="Everything that asks or is to be read">
      {#each rows as i (i.key)}
        {@const detail = [questions.isSkipped(i.key) && !isNew(i.key) ? 'skipped' : '', i.key === noticeColumn.shownKey ? i.what : i.detail, ago(new Date(i.since).toISOString(), activityClock.now)].filter(Boolean).join(' \u00b7 ')}
        <li>
          <button type="button" class="row" data-testid="notice-column-row" data-item-key={i.key} data-new={isNew(i.key) || undefined}
            title={`${i.title}\n${isNew(i.key) ? 'New \u00b7 ' : ''}${detail}`}
            aria-current={i.key === noticeColumn.shownKey || undefined} use:inView={open && i.key === noticeColumn.shownKey} onclick={() => onchoose(i)}>
            <span class="dot" class:asks={i.asks} aria-hidden="true"></span>
            <span class="title">{i.title}</span>
            <span class="detail">{#if isNew(i.key)}<b>New</b>{' \u00b7 '}{/if}{detail}</span>
          </button>
        </li>
      {/each}
      {#if open && items.length > PANEL_ROWS}<li class="detail">and {items.length - PANEL_ROWS} more in the Inbox</li>{/if}
    </ul>
  {/if}
</div>

<style>
  .list {
    flex: none;
    border-bottom: 1px solid var(--border);
  }
  .list-top {
    display: flex;
    align-items: center;
  }
  .list-top .fold {
    flex: 1;
    min-width: 0;
  }
  .dismiss-all {
    flex: none;
    margin: 2px 6px 2px auto;
  }
  .rows {
    list-style: none;
    margin: 0;
    padding: 0;
  }
  /* The whole list lies over what is shown, which keeps its place under it: one scrollbar, the list's. */
  .list.open {
    flex: 1 1 100%;
    min-height: 0;
    display: flex;
    flex-direction: column;
    border-bottom: none;
  }
  .list.open > .rows {
    flex: 1;
    min-height: 0;
    overflow-y: auto;
  }
  .row,
  .fold {
    display: grid;
    width: 100%;
    border: none;
    background: transparent;
    color: var(--text-primary);
    font: inherit;
    text-align: left;
    padding: 5px 10px;
    cursor: pointer;
  }
  .row {
    grid-template-columns: 12px minmax(0, 1fr);
    align-items: baseline;
  }
  .fold {
    grid-template-columns: minmax(0, 1fr) max-content;
    gap: 8px;
  }
  .row:hover,
  .fold:hover {
    background: var(--bg-hover);
  }
  .row[aria-current] {
    background: var(--bg-secondary);
    box-shadow: inset 3px 0 0 var(--accent-blue);
  }
  .dot {
    width: 6px;
    height: 6px;
    border-radius: 50%;
    border: 1px solid var(--text-muted);
  }
  .dot.asks {
    border-color: var(--accent-yellow);
    background: var(--accent-yellow);
  }
  .title {
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }
  .row .detail {
    grid-column: 2;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }
  .detail {
    color: var(--text-muted);
  }
  .detail b {
    color: var(--accent-blue);
  }
  .link {
    border: none;
    background: transparent;
    color: var(--accent-blue);
    font: inherit;
    cursor: pointer;
    padding: 0 2px;
  }
</style>

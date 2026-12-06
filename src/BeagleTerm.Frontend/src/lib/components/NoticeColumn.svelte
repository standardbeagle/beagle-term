<script lang="ts">
  /**
   * The desktop's notice column: one project notice read at a readable width in a full-height
   * column docked on the right of the desktop's tiles, beside the ports drawer's edge — opened from the
   * rail's queue ("Open beside"), switched by opening another, resized from its left edge, closed with
   * its ×. Not a modal: the terminals stay usable beside it.
   *
   * It renders what the notices store holds for its binding (noticeColumn), never a copy of its own:
   * a re-post under the same key updates it in place, and a notice that leaves stays on screen as its
   * last copy, marked withdrawn / dismissed / removed — never vanishing under the reader. Actions,
   * Mark read and Dismiss do what they do in the rail (notice-acts.ts is the one copy).
   */
  import { onMount } from 'svelte';
  import { notices, type NoticeGoneReason } from '$lib/stores/notices.svelte';
  import { noticeColumn, NOTICE_COLUMN_MIN_WIDTH, NOTICE_COLUMN_MAX_WIDTH, NOTICE_COLUMN_DEFAULT_WIDTH } from '$lib/stores/notice-column.svelte';
  import { getOverlayManager } from '$lib/stores/overlay-manager.svelte';
  import { railClock } from '$lib/stores/rail.svelte';
  import { markdownRenderer } from '$lib/utils/markdown-renderer.svelte';
  import { handleMarkdownClick } from '$lib/utils/markdown-actions';
  import { ago } from '$lib/utils/review-list';
  import { hostLabelOf } from '$lib/utils/host-name';
  import { frameDocument } from '$lib/components/surfaces/SurfaceFrame.svelte';
  import { KIND_WORD, noticeHeadline, noticeStateWord, openNoticePage, pressNoticeAction } from '$lib/utils/notice-acts';

  interface Props {
    desktopId: string;
  }

  let { desktopId }: Props = $props();

  let overlays: ReturnType<typeof getOverlayManager> | undefined;
  try {
    overlays = getOverlayManager();
  } catch {
    overlays = undefined;
  }

  const GONE_WORD: Record<NoticeGoneReason, string> = {
    withdrawn: 'Withdrawn by the agent that posted it.',
    dismissed: 'Dismissed.',
    'over-cap': "Removed: its host's notice limit was reached.",
    removed: 'No longer posted on its host.'
  };

  const ref = $derived(noticeColumn.refOf(desktopId));
  const live = $derived(ref ? notices.find(ref.hostKey, ref.noticeId) : undefined);
  const gone = $derived(ref && !live ? notices.gone(ref.hostKey, ref.noticeId) : undefined);
  const shown = $derived(live ?? gone?.notice);
  /** `live`, a reason it left, `missing` (its host listed without it) or `waiting` (host not heard yet). */
  const status = $derived<'live' | 'waiting' | 'missing' | NoticeGoneReason>(
    live ? 'live' : gone ? gone.reason : ref && notices.listed(ref.hostKey) ? 'missing' : 'waiting'
  );
  const bodyHtml = $derived(shown?.body && markdownRenderer.renderSurface ? markdownRenderer.renderSurface(shown.body) : null);

  let error = $state<string | null>(null);
  /** The HTML page fetched to show here, for the notice version it was fetched for. */
  let page = $state<{ key: string; html: string } | null>(null);
  const pageKey = $derived(shown ? `${shown.hostKey}\u0000${shown.id}\u0000${shown.updatedAt}` : '');
  const pageHtml = $derived(page && page.key === pageKey ? page.html : null);

  $effect(() => {
    if (shown?.body) void markdownRenderer.ensure();
  });

  // A different notice is a fresh start: an error about the last one is not about this one.
  let errorFor = '';
  $effect(() => {
    const id = ref ? `${ref.hostKey}\u0000${ref.noticeId}` : '';
    if (id !== errorFor) {
      errorFor = id;
      error = null;
    }
  });

  let stopDrag: (() => void) | null = null;
  let resizing = $state(false);

  onMount(() => {
    noticeColumn.loadWidth();
    // A drag in flight when this unmounts would strand two window listeners.
    return () => stopDrag?.();
  });

  function report(refused: string | null) {
    error = refused;
  }

  function close() {
    noticeColumn.close(desktopId);
  }

  async function dismiss() {
    if (!live) return;
    const refused = await notices.dismiss([live]);
    if (refused) error = refused;
    else close();
  }

  async function openPage() {
    if (!live) return;
    if (!live.readAt) void notices.markRead([live]).then(report);
    const key = pageKey;
    const got = await openNoticePage(live, overlays);
    if (!got) error = 'That page could not be loaded.';
    else if ('html' in got) page = { key, html: got.html };
  }

  function startResize(e: MouseEvent) {
    e.preventDefault();
    resizing = true;
    const startX = e.clientX;
    const startWidth = noticeColumn.width;
    // Docked on the right: dragging the left edge leftwards widens it.
    const move = (ev: MouseEvent) => noticeColumn.setWidth(startWidth - (ev.clientX - startX), false);
    const finish = () => {
      resizing = false;
      stopDrag = null;
      window.removeEventListener('mousemove', move);
      window.removeEventListener('mouseup', finish);
      noticeColumn.setWidth(noticeColumn.width);
    };
    stopDrag = finish;
    window.addEventListener('mousemove', move);
    window.addEventListener('mouseup', finish);
  }

  function resizeKey(e: KeyboardEvent) {
    const step = e.shiftKey ? 64 : 16;
    if (e.key === 'ArrowLeft') noticeColumn.setWidth(noticeColumn.width + step);
    else if (e.key === 'ArrowRight') noticeColumn.setWidth(noticeColumn.width - step);
    else if (e.key === 'Home') noticeColumn.setWidth(NOTICE_COLUMN_MAX_WIDTH);
    else if (e.key === 'End') noticeColumn.setWidth(NOTICE_COLUMN_MIN_WIDTH);
    else return;
    e.preventDefault();
  }
</script>

{#if ref}
  <aside
    class="notice-column"
    class:resizing
    style:width="{noticeColumn.width}px"
    aria-label={shown ? `Notice: ${noticeHeadline(shown)}` : 'Notice'}
    data-testid="notice-column"
    data-notice-id={ref.noticeId}
    data-status={status}
  >
    <!-- The ARIA window-splitter pattern, as the split panes' handles are. -->
    <!-- svelte-ignore a11y_no_noninteractive_tabindex, a11y_no_noninteractive_element_interactions -->
    <div
      class="resize-handle"
      role="separator"
      aria-orientation="vertical"
      aria-label="Resize notice column"
      aria-valuemin={NOTICE_COLUMN_MIN_WIDTH}
      aria-valuemax={NOTICE_COLUMN_MAX_WIDTH}
      aria-valuenow={noticeColumn.width}
      tabindex="0"
      onmousedown={startResize}
      onkeydown={resizeKey}
      ondblclick={() => noticeColumn.setWidth(NOTICE_COLUMN_DEFAULT_WIDTH)}
    ></div>
    <header>
      {#if shown}
        <span class="kind" class:warn={shown.kind === 'action' || shown.severity !== 'info'}>{KIND_WORD[shown.kind]}</span>
        <span class="project" title={shown.projectName}>{shown.projectName}</span>
      {:else}
        <span class="kind">Notice</span>
      {/if}
      <span class="grow"></span>
      {#if shown && ref.windowKey}
        <button type="button" class="link" title="Show the project's notices in the rail" onclick={() => notices.openPanel(ref.windowKey, ref.noticeId)}>In rail</button>
      {/if}
      <button type="button" class="close" aria-label="Close notice column" data-testid="notice-column-close" onclick={close}>{'×'}</button>
    </header>

    {#if status !== 'live' && status !== 'waiting'}
      <p class="gone" role="status" data-testid="notice-column-gone">{status === 'missing' ? `This notice is no longer posted on ${hostLabelOf(ref.hostKey)}.` : GONE_WORD[status]}</p>
    {:else if status === 'waiting'}
      <p class="gone" role="status" data-testid="notice-column-waiting">Waiting for {hostLabelOf(ref.hostKey)} to list its notices…</p>
    {/if}
    {#if error}<p class="err" role="alert">{error}</p>{/if}

    {#if shown}
      <div class="scroll" class:stale={status !== 'live'}>
        <article class="doc">
          <h2 class="title" class:unread={!shown.readAt && status === 'live'}>{noticeHeadline(shown)}</h2>
          <p class="meta">
            {shown.from.name ?? shown.from.agent ?? 'a terminal'}{#if shown.category} · {shown.category}{/if}
            · {ago(shown.updatedAt, railClock.now)}{#if shown.updatedAt !== shown.createdAt} (updated){/if}{#if noticeStateWord(shown)} · {noticeStateWord(shown)}{/if}
          </p>
          {#if shown.summary && shown.title}<p class="summary" data-testid="notice-column-summary">{shown.summary}</p>{/if}
          {#if shown.body}
            {#if bodyHtml}
              <!-- Sanitized by renderSurfaceMarkdown: raw HTML escaped, forms, frames and images removed. -->
              <!-- svelte-ignore a11y_click_events_have_key_events, a11y_no_static_element_interactions -->
              <div class="md" data-testid="notice-column-body" onclick={(e) => handleMarkdownClick(e)}>{@html bodyHtml}</div>
            {:else}
              <pre class="plain" data-testid="notice-column-body">{shown.body}</pre>
            {/if}
          {/if}
        </article>
        {#if pageHtml}
          <iframe class="page" title={noticeHeadline(shown)} sandbox="allow-scripts" referrerpolicy="no-referrer" srcdoc={frameDocument(pageHtml)}></iframe>
        {/if}
      </div>
      {#if live}
        <div class="acts">
          {#if live.hasHtml && !pageHtml}
            <button type="button" onclick={() => void openPage()}>Open page</button>
          {/if}
          {#each live.actions as a (a.id)}
            <button
              type="button"
              class:pressed={live.pressed?.actionId === a.id}
              title={a.effect === 'event' ? undefined : a.effect}
              onclick={() => void pressNoticeAction(live, a.id, a.effect, overlays).then(report)}
            >{a.label}</button>
          {/each}
          <span class="grow"></span>
          {#if !live.readAt}
            <button type="button" class="link" onclick={() => void notices.markRead([live]).then(report)}>Mark read</button>
          {/if}
          <button type="button" class="link" onclick={() => void dismiss()}>Dismiss</button>
        </div>
      {/if}
    {/if}
  </aside>
{/if}

<style>
  .notice-column {
    position: relative;
    flex-shrink: 0;
    max-width: 70%;
    min-width: 0;
    height: 100%;
    display: flex;
    flex-direction: column;
    border-left: 1px solid var(--border);
    background: var(--surface-base);
    font-size: var(--fs-meta);
  }
  .resize-handle {
    position: absolute;
    left: -3px;
    top: 0;
    bottom: 0;
    width: 6px;
    cursor: col-resize;
    z-index: 2;
  }
  .resize-handle:hover,
  .resize-handle:focus-visible,
  .resizing .resize-handle {
    background: var(--accent-blue);
    opacity: 0.6;
    outline: none;
  }
  header {
    display: flex;
    align-items: baseline;
    gap: 8px;
    padding: 6px 10px;
    border-bottom: 1px solid var(--border);
    min-width: 0;
  }
  .kind {
    flex: none;
    color: var(--text-muted);
  }
  .kind.warn {
    color: var(--accent-yellow);
  }
  .project {
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    color: var(--text-primary);
    font-weight: 600;
  }
  .grow {
    flex: 1;
  }
  .gone,
  .err {
    margin: 0;
    padding: 6px 10px;
    border-bottom: 1px solid var(--border);
  }
  .gone {
    color: var(--text-muted);
    background: var(--bg-secondary);
  }
  .err {
    color: var(--accent-red);
  }
  .scroll {
    flex: 1;
    min-height: 0;
    overflow: auto;
    padding: 10px 14px;
    display: flex;
    flex-direction: column;
    gap: 10px;
  }
  .scroll.stale {
    opacity: 0.75;
  }
  .doc {
    max-width: 72ch;
    font-size: 13px;
    line-height: 1.5;
    color: var(--text-primary);
  }
  .title {
    margin: 0 0 2px;
    font-size: 1.15em;
    font-weight: 500;
  }
  .title.unread {
    font-weight: 700;
  }
  .summary {
    margin: 0 0 10px;
    color: var(--text-primary);
    font-style: italic;
  }
  .meta {
    margin: 0 0 10px;
    color: var(--text-muted);
    font-size: var(--fs-meta);
  }
  .md :global(p) {
    margin: 0 0 8px;
  }
  .md :global(pre) {
    overflow-x: auto;
  }
  .plain {
    white-space: pre-wrap;
    margin: 0;
    font: inherit;
  }
  .page {
    flex: 1;
    min-height: 320px;
    width: 100%;
    border: 1px solid var(--border);
    border-radius: 4px;
    background: var(--bg-primary);
  }
  .acts {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 6px;
    padding: 6px 10px;
    border-top: 1px solid var(--border);
  }
  .acts button:not(.link) {
    padding: 2px 10px;
    border: 1px solid var(--border);
    border-radius: 4px;
    background: var(--bg-primary);
    color: var(--text-primary);
    font: inherit;
    cursor: pointer;
  }
  .acts button.pressed {
    border-color: var(--accent-blue);
  }
  .link,
  .close {
    border: none;
    background: transparent;
    color: var(--accent-blue);
    font: inherit;
    cursor: pointer;
    padding: 0 2px;
  }
  .close {
    color: var(--text-muted);
    font-size: 15px;
  }
</style>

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
   *
   * The post itself is the one card (PostCard): a question is answered here, in place, and the answer
   * goes to the agent that asked. A post that asked and was closed (answered, dismissed, withdrawn) stays
   * on screen as the record of how it ended.
   */
  import { onMount, untrack } from 'svelte';
  import { notices, inQueue, type NoticeGoneReason } from '$lib/stores/posts.svelte';
  import PostCard from '$lib/components/posts/PostCard.svelte';
  import { noticeColumn, NOTICE_COLUMN_MIN_WIDTH, NOTICE_COLUMN_MAX_WIDTH, NOTICE_COLUMN_DEFAULT_WIDTH } from '$lib/stores/notice-column.svelte';
  import { getOverlayManager } from '$lib/stores/overlay-manager.svelte';
  import { hostLabelOf } from '$lib/utils/host-name';
  import { KIND_WORD, noticeHeadline } from '$lib/utils/notice-acts';
  import { questionKeys, questionTakingOver } from '$lib/utils/post-placement';

  interface Props {
    desktopId: string;
  }

  let { desktopId }: Props = $props();

  const overlays: ReturnType<typeof getOverlayManager> | undefined = (() => {
    try {
      return getOverlayManager();
    } catch {
      return undefined;
    }
  })();

  const GONE_WORD: Record<NoticeGoneReason, string> = {
    withdrawn: 'Withdrawn by the agent that posted it.',
    dismissed: 'Dismissed.',
    'over-cap': "Removed: its host's notice limit was reached.",
    removed: 'No longer posted on its host.'
  };

  const ref = $derived(noticeColumn.refOf(desktopId));
  const held = $derived(ref ? notices.find(ref.hostKey, ref.noticeId) : undefined);
  /** In the queue: a post that asked and was closed is still held (the record), but it left the queue. */
  const live = $derived(held && inQueue(held) ? held : undefined);
  const gone = $derived(ref && !held ? notices.gone(ref.hostKey, ref.noticeId) : undefined);
  const shown = $derived(held ?? gone?.notice);
  /** `live`, a reason it left, `missing` (its host listed without it) or `waiting` (host not heard yet). */
  const status = $derived<'live' | 'waiting' | 'missing' | NoticeGoneReason>(
    live ? 'live'
      : held ? (held.state === 'withdrawn' ? 'withdrawn' : 'dismissed')
      : gone ? gone.reason : ref && notices.listed(ref.hostKey) ? 'missing' : 'waiting'
  );

  // A new question takes over a column left on a finished one (a finished interview stayed on screen
  // while the next one waited only in the Inbox). Only one that arrives after the column last changed:
  // `known` is the questions there were then. Plain, not reactive: read by the effect that writes it.
  let known = new Set<string>();
  let knownFor: string | null = null;
  $effect(() => {
    const at = ref ? `${ref.hostKey}\u0000${ref.noticeId}` : null;
    const questions = notices.questions;
    const current = shown;
    untrack(() => {
      if (at !== knownFor) {
        knownFor = at;
        known = questionKeys(questions);
        return;
      }
      // A question that arrived while the shown one was still live is new to it too: it takes over
      // once the shown one finishes.
      const next = questionTakingOver(current, questions, known);
      if (next) noticeColumn.open(desktopId, next);
    });
  });

  let error = $state<string | null>(null);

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
      <PostCard post={shown} live={status === 'live'} {overlays} onError={report} onDismissed={close} />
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

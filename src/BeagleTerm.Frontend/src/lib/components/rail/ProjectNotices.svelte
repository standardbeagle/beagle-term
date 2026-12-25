<script lang="ts" module>
  // What a notice's controls do lives in notice-acts.ts, shared with the desktop's notice column.
  export { windowEffectOf, noticeHeadline, KIND_WORD, type WindowEffect } from '$lib/utils/notice-acts';
</script>

<script lang="ts">
  /**
   * One project's notices (spec §6.5), at the top of the Projects lens: the unread ones and those still needing
   * the user (`posts.listsFor`), newest first, with the read ones behind "Earlier"; each a
   * TL;DR row — kind, headline, the poster's summary, who and when. The rail is too narrow to read a
   * notice in, so it NEVER renders a body or a page: the row opens the notice in the desktop's notice
   * column (NoticeColumn), which is where it is read, its page opened and its actions pressed (an
   * action notice says "Act" for that reason). Mark all read / dismiss, one at a time or all, stay
   * here. The daemon of the posting terminal's host owns every notice; this only renders and sends
   * the user's acts.
   */
  import When from '$lib/components/When.svelte';
  import { tick, untrack } from 'svelte';
  import { notices, type Notice } from '$lib/stores/posts.svelte';
  import { noticeColumn } from '$lib/stores/notice-column.svelte';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { railClock } from '$lib/stores/rail.svelte';
  import { ago } from '$lib/utils/review-list';
  import { callsToAct, kindWord, noticeHeadline, noticeTldr } from '$lib/utils/notice-acts';

  interface Props {
    windowKey: string;
    /** The project's name, for the heading when it has no notices left. */
    name: string;
    /** The notice to bring into view. */
    focusId?: string | null;
  }

  let { windowKey, name, focusId = null }: Props = $props();

  const lists = $derived(notices.listsFor(windowKey));
  const list = $derived(lists.current);
  /** The read ones, behind one quiet line; closed each time the queue opens. */
  let showEarlier = $state(false);
  const unread = $derived(list.filter((n) => !n.readAt));
  /** The notice the active desktop's column shows, marked on its row. */
  const shownRef = $derived(desktopStore.activeDesktopId ? noticeColumn.refOf(desktopStore.activeDesktopId) : undefined);
  let error = $state<string | null>(null);
  let root: HTMLElement | undefined = $state();

  // Brought in from the Inbox: that notice is read, opened in the column and scrolled into view —
  // ONCE per open of the queue (ProjectsLens remounts this per `openPanel`). The effect waits on
  // `list` only because the notice may not have arrived yet; what it does is an act, not a
  // derivation, so it must not track what it writes (markRead's own write to the notice re-ran it
  // once, and the rail died with effect_update_depth_exceeded). The column is opened after the
  // effect, never inside it: opening flushes.
  let focused = false;
  $effect(() => {
    const id = focusId;
    if (!id || focused) return;
    const n = [...lists.current, ...lists.earlier].find((x) => x.id === id);
    if (!n) return;
    focused = true;
    untrack(() => {
      if (!n.readAt) void notices.markRead([n]).then(report);
    });
    void tick().then(() => {
      const desktopId = desktopStore.activeDesktopId;
      if (desktopId) noticeColumn.open(desktopId, n);
      root?.querySelector(`[data-notice="${CSS.escape(id)}"]`)?.scrollIntoView({ block: 'nearest' });
    });
  });

  function report(refused: string | null) {
    error = refused;
  }

  /** Reads the notice in the active desktop's column, at a readable width; opening another switches it. */
  function openBeside(n: Notice) {
    const desktopId = desktopStore.activeDesktopId;
    if (!desktopId) {
      error = 'No desktop is open to show it beside.';
      return;
    }
    noticeColumn.open(desktopId, n);
    if (!n.readAt) void notices.markRead([n]).then(report);
  }

  function fromOf(n: Notice): string {
    // A notice the daemon resolved (answered in its terminal, pressed, its poster gone) says so: seen is not handled.
    return [n.from.name ?? n.from.agent ?? 'a terminal', ...(n.category ? [n.category] : []), ...(n.resolved ? ['handled'] : [])].join(' · ');
  }
</script>

<section class="notices" aria-label={`Notices for ${name}`} data-testid="project-notices" bind:this={root}>
  <header>
    <span class="name">{name}</span>
    <span class="count">{unread.length ? `${unread.length} unread` : list.length || lists.earlier.length ? 'all read' : 'no notices'}</span>
    <span class="grow"></span>
    {#if list.some((n) => !n.cleared)}
      <button type="button" class="link" onclick={() => void notices.clear(list).then(report)}>Mark all read</button>
    {/if}
    {#if list.length}
      <button type="button" class="link" data-testid="notices-dismiss-all" onclick={() => void notices.dismiss(list).then(report)}>Dismiss all</button>
    {/if}
    <button data-panel-close type="button" class="close" aria-label="Close notices" onclick={() => notices.closePanel()}>{'×'}</button>
  </header>
  {#if error}<p class="err" role="alert">{error}</p>{/if}
  {#if list.length === 0 && lists.earlier.length > 0}
    <p class="empty" data-testid="notices-none-unread">Nothing unread.</p>
  {:else if list.length === 0}
    <p class="empty">Nothing posted for this project. Agents post here with <code>bctl notice post</code>.</p>
  {/if}
  {@render rows(list)}
  {#if lists.earlier.length > 0}
    <button type="button" class="link earlier" aria-expanded={showEarlier} data-testid="notices-earlier"
      onclick={() => { showEarlier = !showEarlier; }}>{showEarlier ? 'Hide earlier' : `Earlier (${lists.earlier.length})`}</button>
    {#if showEarlier}{@render rows(lists.earlier)}{/if}
  {/if}
</section>

{#snippet rows(items: readonly Notice[])}
  <ul>
    {#each items as n (n.id)}
      {@const headline = noticeHeadline(n)}
      {@const tldr = noticeTldr(n)}
      {@const verb = n.answerable ? 'Answer' : callsToAct(n) ? 'Act' : 'Read'}
      <li
        class="notice"
        class:unread={!n.readAt}
        class:action={callsToAct(n)}
        class:shown={shownRef?.hostKey === n.hostKey && shownRef?.noticeId === n.id}
        data-notice={n.id}
        data-testid="project-notice"
      >
        <button
          type="button"
          class="head"
          data-testid="notice-row"
          title={callsToAct(n) ? 'Open it beside the terminals to act on it' : 'Read it beside the terminals'}
          onclick={() => openBeside(n)}
        >
          <span class="top">
            <span class="dot" aria-hidden="true"></span>
            <span class="kind" class:warn={n.severity !== 'info' && !n.resolved}>{kindWord(n)}</span>
            <span class="grow"></span>
            <span class="when"><When at={n.updatedAt}>{ago(n.updatedAt, railClock.now)}</When></span>
          </span>
          <span class="t">{headline}</span>
          {#if tldr}<span class="tldr" data-testid="notice-tldr">{tldr}</span>{/if}
          <span class="from">{fromOf(n)}</span>
        </button>
        <div class="side">
          <button
            type="button"
            class="open"
            aria-label={`${verb}: open ${headline} beside the terminals`}
            data-testid="notice-open-beside"
            onclick={() => openBeside(n)}
          >{verb} {'⇥'}</button>
          <button
            type="button"
            class="dismiss"
            aria-label={`Dismiss ${headline}`}
            title="Dismiss"
            data-testid="notice-dismiss"
            onclick={() => void notices.dismiss([n]).then(report)}
          >{'×'}</button>
        </div>
      </li>
    {/each}
  </ul>
{/snippet}

<style>
  .notices {
    margin: 6px;
    padding: 6px;
    border: 1px solid var(--border);
    border-radius: 6px;
    background: var(--bg-secondary);
    font-size: var(--fs-meta);
  }
  header {
    display: flex;
    align-items: baseline;
    gap: 6px;
    min-width: 0;
    /* The list's filter button lies over its top right corner (DesktopSidebar, .filter-pin): with the card's own edge, 38px clear. */
    padding-right: 26px;
  }
  .name {
    font-weight: 600;
    color: var(--text-primary);
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }
  .count,
  .when,
  .from,
  .empty {
    color: var(--text-muted);
  }
  .grow {
    flex: 1;
  }
  ul {
    list-style: none;
    margin: 4px 0 0;
    padding: 0;
    display: flex;
    flex-direction: column;
    gap: 2px;
  }
  .notice {
    display: flex;
    align-items: flex-start;
    min-width: 0;
    border-radius: 4px;
  }
  .notice.shown {
    background: var(--bg-hover);
  }
  .head {
    display: flex;
    flex-direction: column;
    flex: 1;
    gap: 1px;
    min-width: 0;
    padding: 3px 4px;
    border: none;
    border-radius: 4px;
    background: transparent;
    color: var(--text-primary);
    font: inherit;
    text-align: left;
    cursor: pointer;
  }
  .head:hover,
  .head:focus-visible {
    background: var(--bg-hover);
  }
  .top {
    display: flex;
    align-items: center;
    gap: 6px;
    min-width: 0;
  }
  .dot {
    width: 6px;
    height: 6px;
    border-radius: 50%;
    flex: none;
    background: transparent;
  }
  .unread .dot {
    background: var(--accent-blue);
  }
  .unread.action .dot {
    background: var(--accent-yellow);
  }
  .kind {
    flex: none;
    color: var(--text-muted);
  }
  .action .kind,
  .kind.warn {
    color: var(--accent-yellow);
  }
  /* Two lines at most, then an ellipsis: a TL;DR, never the notice. */
  .t,
  .tldr {
    display: -webkit-box;
    -webkit-box-orient: vertical;
    -webkit-line-clamp: 2;
    line-clamp: 2;
    overflow: hidden;
    overflow-wrap: anywhere;
  }
  .unread .t {
    font-weight: 600;
  }
  .tldr {
    color: var(--text-muted);
  }
  .from {
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }
  .side {
    flex: none;
    display: flex;
    flex-direction: column;
    align-items: flex-end;
    gap: 2px;
    padding: 3px 0 0 2px;
  }
  .open {
    padding: 0 4px;
    border: 1px solid var(--border);
    border-radius: 4px;
    background: var(--bg-primary);
    color: var(--accent-blue);
    font: inherit;
    white-space: nowrap;
    cursor: pointer;
  }
  .action .open {
    color: var(--accent-yellow);
    border-color: var(--accent-yellow);
  }
  .open:hover,
  .open:focus-visible {
    background: var(--bg-hover);
  }
  .dismiss {
    padding: 0 4px;
    border: none;
    border-radius: 4px;
    background: transparent;
    color: var(--text-muted);
    font: inherit;
    cursor: pointer;
    opacity: 0;
  }
  .notice:hover .dismiss,
  .dismiss:focus-visible {
    opacity: 1;
  }
  .dismiss:hover {
    background: var(--bg-hover);
    color: var(--text-primary);
  }
  .link:focus-visible {
    outline: 2px solid var(--focus-ring);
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
  .link.earlier {
    margin-top: 4px;
    color: var(--text-muted);
  }
  .close {
    color: var(--text-muted);
    font-size: 14px;
  }
  .err {
    color: var(--accent-red);
    margin: 4px 0;
  }
</style>

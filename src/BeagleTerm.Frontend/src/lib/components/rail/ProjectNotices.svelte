<script lang="ts" module>
  // What a notice's controls do lives in notice-acts.ts, shared with the desktop's notice column.
  export { windowEffectOf, noticeHeadline, KIND_WORD, type WindowEffect } from '$lib/utils/notice-acts';
</script>

<script lang="ts">
  /**
   * One project's notice queue (spec §6.5), at the top of the Projects lens: newest first, each with
   * who posted it and when, its markdown body (sanitized as surfaces are), an HTML page opened in the
   * viewer, and its actions. Mark read / dismiss, one at a time or all. The daemon of the posting
   * terminal's host owns every notice; this only renders and sends the user's acts.
   */
  import { tick, untrack } from 'svelte';
  import { notices, type Notice } from '$lib/stores/notices.svelte';
  import { noticeColumn } from '$lib/stores/notice-column.svelte';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { getOverlayManager } from '$lib/stores/overlay-manager.svelte';
  import { railClock } from '$lib/stores/rail.svelte';
  import { markdownRenderer } from '$lib/utils/markdown-renderer.svelte';
  import { handleMarkdownClick } from '$lib/utils/markdown-actions';
  import { ago } from '$lib/utils/review-list';
  import { frameDocument } from '$lib/components/surfaces/SurfaceFrame.svelte';
  import { KIND_WORD, noticeHeadline, noticeStateWord, openNoticePage, pressNoticeAction } from '$lib/utils/notice-acts';

  interface Props {
    windowKey: string;
    /** The project's name, for the heading when it has no notices left. */
    name: string;
    /** The notice to bring into view. */
    focusId?: string | null;
  }

  let { windowKey, name, focusId = null }: Props = $props();

  let overlays: ReturnType<typeof getOverlayManager> | undefined;
  try {
    overlays = getOverlayManager();
  } catch {
    overlays = undefined;
  }

  const list = $derived(notices.forProject(windowKey));
  const unread = $derived(list.filter((n) => !n.readAt));
  let open = $state<Set<string>>(new Set());
  /** HTML pages fetched to show inline, for a notice whose terminal is not on an open desktop. */
  let pages = $state<Record<string, string>>({});
  let error = $state<string | null>(null);
  let root: HTMLElement | undefined = $state();

  $effect(() => {
    if (list.some((n) => n.body)) void markdownRenderer.ensure();
  });

  // Brought in from the Inbox: that notice opens, is read, and scrolls into view — ONCE per open of
  // the queue (ProjectsLens remounts this per `openPanel`). The effect waits on `list` only because
  // the notice may not have arrived yet; what it does is an act, not a derivation, so it must not
  // track what it writes. It used to read `open` while assigning it (a fresh Set every run, so it
  // re-ran itself), and markRead's own write to the notice re-ran it too: the rail died with
  // effect_update_depth_exceeded the moment a notice was opened from the Inbox.
  let focused = false;
  $effect(() => {
    const id = focusId;
    if (!id || focused) return;
    const n = list.find((x) => x.id === id);
    if (!n) return;
    focused = true;
    untrack(() => {
      open = new Set([...open, id]);
      void notices.markRead([n]).then(report);
    });
    void tick().then(() => root?.querySelector(`[data-notice="${CSS.escape(id)}"]`)?.scrollIntoView({ block: 'nearest' }));
  });

  function report(refused: string | null) {
    error = refused;
  }

  function toggle(n: Notice) {
    const next = new Set(open);
    if (next.has(n.id)) next.delete(n.id);
    else {
      next.add(n.id);
      if (!n.readAt) void notices.markRead([n]).then(report);
    }
    open = next;
  }

  async function openPage(n: Notice) {
    if (!n.readAt) void notices.markRead([n]).then(report);
    // No terminal of that host on screen: the page is shown here, sandboxed as a frame surface is.
    const got = await openNoticePage(n, overlays);
    if (!got) error = 'That page could not be loaded.';
    else if ('html' in got) {
      pages = { ...pages, [n.id]: got.html };
      open = new Set([...open, n.id]);
    }
  }

  async function press(n: Notice, actionId: string, effect: string) {
    error = await pressNoticeAction(n, actionId, effect, overlays);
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

  function bodyHtml(n: Notice): string | null {
    return n.body && markdownRenderer.renderSurface ? markdownRenderer.renderSurface(n.body) : null;
  }
</script>

<section class="notices" aria-label={`Notices for ${name}`} data-testid="project-notices" bind:this={root}>
  <header>
    <span class="name">{name}</span>
    <span class="count">{unread.length ? `${unread.length} unread` : list.length ? 'all read' : 'no notices'}</span>
    <span class="grow"></span>
    {#if unread.length}
      <button type="button" class="link" onclick={() => void notices.markRead(list).then(report)}>Mark all read</button>
    {/if}
    {#if list.length}
      <button type="button" class="link" data-testid="notices-dismiss-all" onclick={() => void notices.dismiss(list).then(report)}>Dismiss all</button>
    {/if}
    <button type="button" class="close" aria-label="Close notices" onclick={() => notices.closePanel()}>{'×'}</button>
  </header>
  {#if error}<p class="err" role="alert">{error}</p>{/if}
  {#if list.length === 0}
    <p class="empty">Nothing posted for this project. Agents post here with <code>beaglectl notice post</code>.</p>
  {/if}
  <ul>
    {#each list as n (n.id)}
      {@const expanded = open.has(n.id)}
      <li class="notice" class:unread={!n.readAt} class:action={n.kind === 'action'} data-notice={n.id} data-testid="project-notice">
        <div class="row">
          <button type="button" class="head" aria-expanded={expanded} onclick={() => toggle(n)}>
            <span class="dot" aria-hidden="true"></span>
            <span class="kind" class:warn={n.severity !== 'info'}>{KIND_WORD[n.kind]}</span>
            <span class="t">{noticeHeadline(n)}</span>
            <span class="when">{ago(n.updatedAt, railClock.now)}</span>
          </button>
          <button
            type="button"
            class="beside"
            aria-label={`Open ${noticeHeadline(n)} beside the terminals`}
            title="Open beside the terminals"
            data-testid="notice-open-beside"
            onclick={() => openBeside(n)}
          >{'⇥'}</button>
        </div>
        {#if expanded}
          <div class="detail">
            <p class="from">
              {n.from.name ?? n.from.agent ?? 'a terminal'}{#if n.category} · {n.category}{/if}{#if noticeStateWord(n)} · {noticeStateWord(n)}{/if}
            </p>
            {#if n.body}
              {@const html = bodyHtml(n)}
              {#if html}
                <!-- Sanitized by renderSurfaceMarkdown: raw HTML escaped, forms, frames and images removed. -->
                <!-- svelte-ignore a11y_click_events_have_key_events, a11y_no_static_element_interactions -->
                <div class="md" onclick={(e) => handleMarkdownClick(e)}>{@html html}</div>
              {:else}
                <pre class="plain">{n.body}</pre>
              {/if}
            {/if}
            {#if pages[n.id]}
              <iframe class="page" title={noticeHeadline(n)} sandbox="allow-scripts" referrerpolicy="no-referrer" srcdoc={frameDocument(pages[n.id])}></iframe>
            {/if}
            <div class="acts">
              <button type="button" data-testid="notice-open-column" onclick={() => openBeside(n)}>Open beside</button>
              {#if n.hasHtml && !pages[n.id]}
                <button type="button" onclick={() => void openPage(n)}>Open page</button>
              {/if}
              {#each n.actions as a (a.id)}
                <button
                  type="button"
                  class:pressed={n.pressed?.actionId === a.id}
                  title={a.effect === 'event' ? undefined : a.effect}
                  onclick={() => void press(n, a.id, a.effect)}
                >{a.label}</button>
              {/each}
              <span class="grow"></span>
              {#if !n.readAt}
                <button type="button" class="link" onclick={() => void notices.markRead([n]).then(report)}>Mark read</button>
              {/if}
              <button type="button" class="link" onclick={() => void notices.dismiss([n]).then(report)}>Dismiss</button>
            </div>
          </div>
        {/if}
      </li>
    {/each}
  </ul>
</section>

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
  .row {
    display: flex;
    align-items: center;
    min-width: 0;
  }
  .beside {
    flex: none;
    padding: 0 4px;
    border: none;
    border-radius: 4px;
    background: transparent;
    color: var(--text-muted);
    font: inherit;
    cursor: pointer;
    opacity: 0;
  }
  .row:hover .beside,
  .beside:focus-visible {
    opacity: 1;
  }
  .beside:hover {
    background: var(--bg-hover);
    color: var(--text-primary);
  }
  .head {
    display: flex;
    flex: 1;
    align-items: baseline;
    gap: 6px;
    width: 100%;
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
  .dot {
    width: 6px;
    height: 6px;
    border-radius: 50%;
    flex: none;
    align-self: center;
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
  .t {
    flex: 1;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }
  .unread .t {
    font-weight: 600;
  }
  .detail {
    padding: 2px 4px 6px 16px;
  }
  .from {
    margin: 0 0 4px;
  }
  .md :global(p) {
    margin: 0 0 4px;
  }
  .plain {
    white-space: pre-wrap;
    margin: 0;
    font: inherit;
  }
  .page {
    width: 100%;
    height: 240px;
    border: 1px solid var(--border);
    border-radius: 4px;
    background: var(--bg-primary);
  }
  .acts {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 4px;
    margin-top: 4px;
  }
  .acts button:not(.link) {
    padding: 2px 8px;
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
    font-size: 14px;
  }
  .err {
    color: var(--accent-red);
    margin: 4px 0;
  }
</style>

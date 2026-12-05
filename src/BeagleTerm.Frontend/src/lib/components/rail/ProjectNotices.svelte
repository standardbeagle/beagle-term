<script lang="ts" module>
  import type { Notice } from '$lib/stores/notices.svelte';

  /** What the window does itself when an action is pressed; the press is reported to the poster either way. */
  export type WindowEffect = { open: 'file'; path: string; line: number | null } | null;

  /**
   * `open-file:<path>[:<line>]` is the one effect the window performs (it opens the file in the viewer,
   * through the posting terminal's host). `command:` is never run by the window — the poster hears the
   * press and runs it — and `open-panel:` / `event` are reported only.
   */
  export function windowEffectOf(effect: string): WindowEffect {
    if (!effect.startsWith('open-file:')) return null;
    const rest = effect.slice('open-file:'.length);
    const m = /^(.*):(\d+)$/.exec(rest);
    // A Windows drive letter ("C:\x") is a path, not a line.
    if (m && m[1].length > 1) return { open: 'file', path: m[1], line: Number(m[2]) };
    return rest ? { open: 'file', path: rest, line: null } : null;
  }

  export function noticeHeadline(n: Notice): string {
    if (n.title) return n.title;
    const text = (n.body ?? '').replace(/\s+/g, ' ').trim();
    if (text) return text.length > 80 ? `${text.slice(0, 79)}…` : text;
    return n.hasHtml ? 'Page' : 'Notice';
  }

  export const KIND_WORD: Record<Notice['kind'], string> = { update: 'Update', answer: 'Answer', action: 'Action needed' };
</script>

<script lang="ts">
  /**
   * One project's notice queue (spec §6.5), at the top of the Projects lens: newest first, each with
   * who posted it and when, its markdown body (sanitized as surfaces are), an HTML page opened in the
   * viewer, and its actions. Mark read / dismiss, one at a time or all. The daemon of the posting
   * terminal's host owns every notice; this only renders and sends the user's acts.
   */
  import { tick, untrack } from 'svelte';
  import { notices } from '$lib/stores/notices.svelte';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { getOverlayManager } from '$lib/stores/overlay-manager.svelte';
  import { railClock } from '$lib/stores/rail.svelte';
  import { markdownRenderer } from '$lib/utils/markdown-renderer.svelte';
  import { handleMarkdownClick } from '$lib/utils/markdown-actions';
  import { ago } from '$lib/utils/review-list';
  import { frameDocument } from '$lib/components/surfaces/SurfaceFrame.svelte';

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

  /** The poster's terminal on an open desktop: where its host's files are opened from. */
  function ownerPane(n: Notice) {
    return n.from.processId ? desktopStore.locateDaemonProcessPane(n.from.processId) : undefined;
  }

  function openOnHost(n: Notice, path: string): boolean {
    const pane = ownerPane(n);
    if (!pane || !overlays) return false;
    overlays.openViewer(overlays.getOrCreateOverlay(pane.desktopId), path, { ownerProcessId: pane.processId });
    return true;
  }

  async function openPage(n: Notice) {
    if (!n.readAt) void notices.markRead([n]).then(report);
    if (n.htmlPath && openOnHost(n, n.htmlPath)) return;
    // No terminal of that host on screen: the page is shown here, sandboxed as a frame surface is.
    const got = await notices.get(n);
    if (got?.html) {
      pages = { ...pages, [n.id]: got.html };
      open = new Set([...open, n.id]);
    } else error = 'That page could not be loaded.';
  }

  async function press(n: Notice, actionId: string, effect: string) {
    const refused = await notices.press(n, actionId);
    if (refused) {
      error = refused;
      return;
    }
    const fx = windowEffectOf(effect);
    if (fx?.open === 'file' && !openOnHost(n, fx.path)) error = 'Its terminal is not on an open desktop, so the file cannot be opened here.';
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
        <button type="button" class="head" aria-expanded={expanded} onclick={() => toggle(n)}>
          <span class="dot" aria-hidden="true"></span>
          <span class="kind" class:warn={n.severity !== 'info'}>{KIND_WORD[n.kind]}</span>
          <span class="t">{noticeHeadline(n)}</span>
          <span class="when">{ago(n.updatedAt, railClock.now)}</span>
        </button>
        {#if expanded}
          <div class="detail">
            <p class="from">
              {n.from.name ?? n.from.agent ?? 'a terminal'}{#if n.category} · {n.category}{/if}{#if n.readAt} · read{/if}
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
  .head {
    display: flex;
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

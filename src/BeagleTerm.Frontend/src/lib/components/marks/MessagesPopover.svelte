<script lang="ts">
  /**
   * The unread messages of a terminal (or of a desktop's terminals), beside the mark that was pressed. Mounted once, by
   * the app shell. It asks the daemon what waits — which takes nothing from the agent — and asks again when the count
   * moves while it is open. Esc, the ×, or a press anywhere else closes it, and the focus goes back where it was.
   */
  import { tick, untrack } from 'svelte';
  import { portal } from '$lib/actions/portal';
  import { focusTrap } from '$lib/utils/focus-trap';
  import { captureFocusReturn, restoreFocusReturn, type FocusReturn } from '$lib/utils/focus-return';
  import { placeMenu } from '$lib/utils/menu-placement';
  import { messagesPopover } from '$lib/stores/messages-popover.svelte';
  import { processMessages } from '$lib/stores/process-messages.svelte';
  import { mergeShown, unreadWords, type ShownMessage } from '$lib/utils/unread-messages';
  import MessageList from './MessageList.svelte';

  const target = $derived(messagesPopover.target);
  const ids = $derived(target?.owners.map((o) => o.processId) ?? []);
  const unread = $derived(processMessages.unread(ids));

  let byOwner = $state.raw<Record<string, ShownMessage[]>>({});
  let loading = $state(false);
  let error = $state<string | null>(null);
  let el = $state<HTMLElement | null>(null);
  let placed = $state<{ left: number; top: number } | null>(null);
  let returnTo: FocusReturn | null = null;
  let openedAt = $state(0);

  const shown = $derived.by(() => {
    const several = (target?.owners.length ?? 0) > 1;
    return (target?.owners ?? [])
      .flatMap((o) => (byOwner[o.processId] ?? []).map((m) => ({ ...m, to: several ? o.name : null })))
      .sort((a, b) => (a.sentAt ?? 0) - (b.sentAt ?? 0));
  });

  async function load(t: NonNullable<typeof target>) {
    loading = true;
    const got = await Promise.all(t.owners.map(async (o) => [o.processId, await processMessages.load(o.processId)] as const));
    if (messagesPopover.target !== t) return;
    const next = { ...byOwner };
    error = null;
    for (const [id, r] of got) {
      if (r.ok) next[id] = mergeShown(next[id] ?? [], r.messages);
      else error = r.error;
    }
    byOwner = next;
    loading = false;
  }

  // Opened (or pointed at another terminal): a fresh list, and the focus.
  $effect(() => {
    const t = target;
    untrack(() => {
      byOwner = {};
      error = null;
      placed = null;
      if (!t) return;
      openedAt = Date.now();
      returnTo = captureFocusReturn(t.from);
      void tick().then(() => el?.focus({ preventScroll: true }));
    });
  });
  // What waits changed while it is open: read again. The first run is the opening's own read.
  $effect(() => {
    const t = target;
    void unread;
    if (t) untrack(() => void load(t));
  });
  // Placed once measured, and again as the messages land.
  $effect(() => {
    void shown.length;
    void loading;
    if (!target || !el) return;
    const r = el.getBoundingClientRect();
    placed = placeMenu({
      x: target.anchor.left, y: target.anchor.bottom + 4, width: r.width, height: r.height,
      viewportWidth: window.innerWidth, viewportHeight: window.innerHeight
    });
  });

  function close() {
    messagesPopover.close();
    restoreFocusReturn(returnTo);
    returnTo = null;
  }

  $effect(() => {
    if (!target) return;
    const onKey = (e: KeyboardEvent) => {
      if (e.key !== 'Escape') return;
      // Capture phase: a focused terminal behind must not take the Escape that closes this.
      e.preventDefault();
      e.stopPropagation();
      close();
    };
    // A press elsewhere is the user's: it closes this and keeps the focus it takes.
    const onDown = (e: PointerEvent) => {
      if (el && e.target instanceof Node && !el.contains(e.target)) messagesPopover.close();
    };
    window.addEventListener('keydown', onKey, { capture: true });
    window.addEventListener('pointerdown', onDown, { capture: true });
    return () => {
      window.removeEventListener('keydown', onKey, { capture: true });
      window.removeEventListener('pointerdown', onDown, { capture: true });
    };
  });
</script>

{#if target}
  <div use:portal class="messages-popover" role="dialog" aria-label={`Messages for ${target.title}`} tabindex="-1"
    data-testid="messages-popover" bind:this={el} use:focusTrap={{ fallback: () => { restoreFocusReturn(returnTo); } }}
    style:left="{placed?.left ?? target.anchor.left}px" style:top="{placed?.top ?? target.anchor.bottom}px"
    style:visibility={placed ? 'visible' : 'hidden'}>
    <header>
      <span class="title">{target.title}</span>
      <span class="count" aria-live="polite">{unread ? unreadWords(unread) : loading ? '' : 'all read'}</span>
      <button data-panel-close type="button" class="x" aria-label="Close" data-testid="messages-close" onclick={close}>×</button>
    </header>
    <div class="body">
      <MessageList messages={shown} now={openedAt} {loading} {error} />
    </div>
    <footer>Reading them here does not mark them read: the agent still gets them.</footer>
  </div>
{/if}

<style>
  .messages-popover {
    position: fixed;
    z-index: 10001;
    box-sizing: border-box;
    width: min(380px, calc(100vw - 16px));
    max-height: min(60vh, 520px);
    display: flex;
    flex-direction: column;
    border: 1px solid var(--border-strong);
    border-radius: 8px;
    background: var(--surface-overlay);
    color: var(--text-primary);
    box-shadow: 0 10px 32px -8px rgba(0, 0, 0, 0.5);
    font-family: var(--font-ui, inherit);
    font-size: calc(12 * var(--px));
    line-height: 1.45;
    outline: none;
  }
  header { display: flex; align-items: baseline; gap: 8px; padding: 8px 10px; border-bottom: 1px solid var(--border); }
  .title { font-weight: 600; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .count { flex: none; color: var(--text-muted); }
  .x { margin-left: auto; flex: none; min-width: 24px; border: none; background: none; color: var(--text-muted); font: inherit; font-size: calc(15 * var(--px)); line-height: 1; cursor: pointer; }
  .x:hover { color: var(--text-primary); }
  .x:focus-visible { outline: 2px solid var(--focus-ring); }
  .body { padding: 10px; overflow: auto; min-height: 0; }
  footer { padding: 6px 10px; border-top: 1px solid var(--border); color: var(--text-muted); font-size: calc(11 * var(--px)); }
</style>

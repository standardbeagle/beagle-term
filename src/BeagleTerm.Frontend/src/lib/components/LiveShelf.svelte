<script lang="ts">
  /**
   * The live shelf of one pane: a strip pinned above the pane's scroller with a one-line stub for
   * each live thing the pane owns that is out of view — a running block (inline terminals
   * included) that has scrolled away, or an agent chat of the pane's process that is working or
   * waiting on the user while its overlay is not showing it. A stub leaves when its block ends or
   * comes back into view. Nothing to show renders nothing, so an empty shelf takes no room.
   *
   * The decisions are in utils/live-shelf.ts; which blocks are in view is in
   * stores/live-shelf.svelte.ts. This component only reads the stores and draws.
   */
  import { untrack } from 'svelte';
  import StateRing from '$lib/components/StateRing.svelte';
  import { ACTIVITY_STATE_LABEL, type ActivityState } from '$lib/utils/activity-state';
  import { activityClock } from '$lib/stores/activity-clock.svelte';
  import { processActivity } from '$lib/stores/process-activity.svelte';
  import { processPreview } from '$lib/stores/process-preview.svelte';
  import { chatActivityState } from '$lib/stores/ai-chat.svelte';
  import { liveShelfVisibility } from '$lib/stores/live-shelf.svelte';
  import {
    AGENT_CHAT_KIND_NAME, agentChatLabel,
    type AgentChatSlot, type DesktopOverlayState
  } from '$lib/stores/desktop-overlay.svelte';
  import {
    executionShelfLine, executionShelfState, formatElapsed, liveChatsForPane,
    liveExecutionsOutOfView, neighbourIndex, orderShelfItems, splitOverflow, cleanLine, sessionManagerOf,
    SHELF_VISIBLE_MAX, type PaneExecution
  } from '$lib/utils/live-shelf';
  import type { Execution } from '$lib/types/terminal';

  interface Props {
    /** The desktop's rendered blocks; the shelf keeps only this pane's. */
    rendered: readonly PaneExecution[];
    pane: 'main' | 'split';
    /** The process this pane shows (null when unknown: no chats are attributed). */
    paneProcessId: string | null;
    foregroundProcessId: string | null;
    /** The pane's scroller, which a jump scrolls (read at jump time: it is bound after this mounts). */
    scroller: () => HTMLElement | undefined;
    /** The daemon process id of a block's live inline terminal, when it has one. */
    liveSessionOf: (executionId: string) => string | undefined;
    overlay?: Pick<DesktopOverlayState, 'allChats' | 'chatsOf' | 'isKindShown' | 'activeChat' | 'selectChat'>;
    /**
     * False while the terminal is not on screen: its desktop is a background one, or an editor,
     * viewer or chat covers it. The shelf then lists nothing, so it polls nothing and holds no clock.
     */
    active?: boolean;
    /** The shelf's rendered height changed (0 when it goes away); the host re-pins its scroller. */
    onHeightChange?: (height: number) => void;
    /** Where focus goes when the focused stub leaves and no stub or toggle is left: the pane. */
    focusFallback?: () => void;
  }

  let {
    rendered, pane, paneProcessId, foregroundProcessId, scroller, liveSessionOf, overlay,
    active = true, onHeightChange, focusFallback
  }: Props = $props();

  type Stub =
    | { kind: 'execution'; key: string; state: ActivityState; at: number; name: string; line: string; execution: Execution }
    | { kind: 'chat'; key: string; state: ActivityState; at: number; name: string; line: string; slot: AgentChatSlot };

  const now = $derived(activityClock.now);

  const executions = $derived(active ? liveExecutionsOutOfView(rendered, pane, liveShelfVisibility.isHidden) : []);

  const stubs = $derived.by((): Stub[] => {
    if (!active) return [];
    const out: Stub[] = [];
    for (const execution of executions) {
      const daemonId = liveSessionOf(execution.id);
      const daemon = processActivity.get(daemonId);
      const preview = processPreview.get(daemonId);
      out.push({
        kind: 'execution',
        key: `x:${execution.id}`,
        state: executionShelfState(execution, daemon, preview?.lastOutputAt, now),
        at: execution.startTime.getTime(),
        name: cleanLine(execution.command, 80) || 'command',
        line: executionShelfLine(execution.outputs, daemon, preview?.lines),
        execution
      });
    }
    if (overlay) {
      const candidates = overlay.allChats().map((slot) => ({
        slot,
        id: slot.id,
        ownerProcessId: slot.ownerProcessId,
        state: chatActivityState(slot.session, now),
        shown: overlay.isKindShown(slot.kind) && overlay.activeChat(slot.kind)?.id === slot.id
      }));
      for (const c of liveChatsForPane(candidates, paneProcessId, foregroundProcessId)) {
        const index = Math.max(0, overlay.chatsOf(c.slot.kind).findIndex((s) => s.id === c.slot.id));
        out.push({
          kind: 'chat',
          key: `c:${c.slot.id}`,
          state: c.state,
          at: c.slot.session.lastActivityAt,
          name: `${AGENT_CHAT_KIND_NAME[c.slot.kind]}: ${agentChatLabel(c.slot, index)}`,
          line: cleanLine(c.slot.session.lastResponse || c.slot.session.status || ''),
          slot: c.slot
        });
      }
    }
    return orderShelfItems(out);
  });

  // The count, as its own derived: `stubs` is re-derived on every clock tick, and an effect that
  // read it directly would re-run each second — and the clock effect below, whose acquire()
  // writes the clock, would then loop on its own write.
  const count = $derived(stubs.length);

  let expanded = $state(false);
  const view = $derived(splitOverflow(stubs, undefined, expanded));
  // Collapse again once the overflow is gone, so the next burst starts tidy.
  $effect(() => { if (count === 0 && expanded) expanded = false; });

  // Elapsed time and "gone quiet" both need the clock, only while there is something to show.
  $effect(() => {
    if (count === 0) return;
    return untrack(() => activityClock.acquire());
  });

  // An inline terminal's last line is the daemon's screen preview, polled only for a stub on
  // screen — the dock card's mechanism, released as soon as the stub goes.
  const watchedTerminals = $derived(
    view.shown.flatMap((s) => {
      if (s.kind !== 'execution') return [];
      const id = liveSessionOf(s.execution.id);
      return id ? [`${id}\u0000${sessionManagerOf(s.execution) ?? ''}`] : [];
    }).join('\n')
  );
  $effect(() => {
    if (!watchedTerminals) return;
    const releases = watchedTerminals.split('\n').map((entry) => {
      const [id, sm] = entry.split('\u0000');
      return processPreview.watch(id, sm || undefined);
    });
    return () => { for (const release of releases) release(); };
  });

  function elapsedOf(stub: Stub): string {
    return stub.kind === 'execution' ? formatElapsed(now - stub.execution.startTime.getTime()) : '';
  }

  // No elapsed time in the name: it changes every second, and a focused stub whose name changes is
  // re-announced every second. The visible text keeps it.
  function accessibleName(stub: Stub): string {
    const parts = [stub.name, ACTIVITY_STATE_LABEL[stub.state]];
    if (stub.line) parts.push(stub.line);
    return `Jump to ${parts.join(', ')}`;
  }

  function jump(stub: Stub) {
    if (stub.kind === 'chat') {
      overlay?.selectChat(stub.slot.kind, stub.slot.id);
      return;
    }
    const block = scroller()?.querySelector<HTMLElement>(`[data-execution-id="${stub.execution.id.replace(/["\\]/g, '\\$&')}"]`);
    if (!block) return;
    block.scrollIntoView({ block: 'nearest' });
    block.querySelector<HTMLElement>('[data-block-header]')?.focus({ preventScroll: true });
  }

  /** The keyboard's way in: jump to the first stub. False when the shelf is empty. */
  export function jumpFirst(): boolean {
    const first = stubs[0];
    if (!first) return false;
    jump(first);
    return true;
  }

  // The shelf takes its room from the scroller below it, and its height changes for more reasons
  // than its count (expanding, and stubs re-wrapping as their lines and times change), so the host
  // is told about every height change and re-pins a scroller that was following the bottom.
  function watchHeight(node: HTMLElement) {
    let last = -1;
    const report = () => {
      const h = node.offsetHeight;
      if (h === last) return;
      last = h;
      onHeightChange?.(h);
    };
    const Observer = globalThis.ResizeObserver;
    const observer = Observer ? new Observer(report) : null;
    observer?.observe(node);
    report();
    return {
      destroy() {
        observer?.disconnect();
        onHeightChange?.(0);
      }
    };
  }

  // Focus must not fall to <body> when the focused stub leaves (its block came into view, ended,
  // or the overflow collapsed): it moves to the stub now in its place, else the toggle, else the
  // pane. Which stub has focus is recorded as it happens (focusin), because by the time the list
  // has changed the element is gone; the record is dropped as soon as focus is seen elsewhere.
  let root: HTMLElement | undefined = $state();
  let focused: { key: string; index: number } | null = null;

  function onFocusIn(event: FocusEvent) {
    const el = event.target as HTMLElement | null;
    const key = el?.dataset?.stubKey;
    focused = key ? { key, index: Number(el!.dataset.stubIndex) } : null;
  }

  function onFocusOut(event: FocusEvent) {
    // Moving to something real is the user's doing; a null target may be the stub's removal.
    if (event.relatedTarget) focused = null;
  }

  $effect(() => {
    const shown = view.shown;
    void count;
    untrack(() => {
      const was = focused;
      if (!was) return;
      const el = document.activeElement as HTMLElement | null;
      const at = shown.findIndex((s) => s.key === was.key);
      if (at >= 0) {
        // Still listed: keep tracking it while it holds focus, forget it once focus is elsewhere.
        focused = root && el && root.contains(el) ? { key: was.key, index: at } : null;
        return;
      }
      focused = null;
      if (el && el !== document.body && document.body.contains(el)) return; // the user moved on
      // `root` can still name the strip just removed (bind:this clears it later), so it counts only
      // while it is in the page.
      const strip = root && document.body.contains(root) ? root : null;
      const buttons = strip ? Array.from(strip.querySelectorAll<HTMLElement>('[data-stub-index]')) : [];
      const i = neighbourIndex(was.index, buttons.length);
      if (i >= 0) { buttons[i].focus(); return; }
      const toggle = strip?.querySelector<HTMLElement>('[data-testid="live-shelf-more"]');
      if (toggle) { toggle.focus(); return; }
      if (active) focusFallback?.();
    });
  });
</script>

{#if count > 0}
  <div class="live-shelf" role="group" aria-label="Running out of view" data-testid="live-shelf"
    bind:this={root} use:watchHeight onfocusin={onFocusIn} onfocusout={onFocusOut}>
    {#each view.shown as stub, i (stub.key)}
      <button
        type="button"
        class="stub"
        data-testid="live-shelf-stub"
        data-stub-index={i}
        data-stub-key={stub.key}
        data-kind={stub.kind}
        data-state={stub.state}
        aria-label={accessibleName(stub)}
        title={stub.line ? `${stub.name}\n${stub.line}` : stub.name}
        onclick={() => jump(stub)}
      >
        <StateRing state={stub.state} announce={false} />
        <span class="name">{stub.name}</span>
        {#if stub.line}<span class="line">{stub.line}</span>{/if}
        {#if stub.kind === 'execution'}<span class="elapsed">{elapsedOf(stub)}</span>{/if}
      </button>
    {/each}
    <!-- One toggle for both directions, so activating it keeps focus where it is. -->
    {#if count > SHELF_VISIBLE_MAX}
      <button
        type="button"
        class="stub more"
        data-testid="live-shelf-more"
        aria-label={expanded ? 'Show fewer' : `Show ${view.overflow} more running out of view`}
        aria-expanded={expanded}
        onclick={() => { expanded = !expanded; }}
      >{expanded ? 'Less' : `+${view.overflow}`}</button>
    {/if}
  </div>
{/if}

<style>
  .live-shelf {
    flex: 0 0 auto;
    display: flex;
    flex-wrap: wrap;
    gap: 4px;
    padding: 4px var(--spacing-sm);
    background-color: var(--bg-secondary);
    border-bottom: 1px solid var(--border-color);
    min-width: 0;
  }

  .stub {
    /* StateRing is absolutely positioned over its host. */
    position: relative;
    display: flex;
    align-items: baseline;
    gap: 6px;
    flex: 0 1 auto;
    min-width: 0;
    max-width: 100%;
    padding: 2px 8px;
    background-color: var(--bg-primary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    color: var(--fg-primary);
    font-size: 11px;
    line-height: 16px;
    cursor: pointer;
    text-align: left;
  }

  .stub:hover {
    background-color: var(--bg-hover);
  }

  .stub:focus-visible {
    outline: 1px solid var(--accent-color);
    outline-offset: 1px;
  }

  .name {
    flex: 0 1 auto;
    max-width: 28ch;
    font-family: var(--font-mono);
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .line {
    flex: 1 1 auto;
    min-width: 0;
    max-width: 48ch;
    font-family: var(--font-mono);
    color: var(--fg-muted);
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .elapsed {
    flex: 0 0 auto;
    color: var(--fg-muted);
    font-variant-numeric: tabular-nums;
  }

  .stub[data-state='needs-input'] .name {
    color: var(--accent-yellow);
  }

  .more {
    flex: 0 0 auto;
    color: var(--fg-muted);
  }
</style>

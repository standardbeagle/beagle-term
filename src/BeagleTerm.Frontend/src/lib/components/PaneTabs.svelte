<script lang="ts">
  /**
   * A pane as a tab group (model `pane-tabs`, utils/pane-tabs.ts): the pane's CLI — its terminal, the console a
   * command's block runs in, an agent's chat — and each panel its program opened that is not a process of its
   * own (panel-views.svelte.ts). A panel newly posted takes the pane; the CLI is the tab beside it. With no
   * panel there is no bar at all: the pane is its CLI, as it always was.
   *
   * The CLI is never unmounted for a panel: it stays laid out, hidden behind the panel (`inert`), so its
   * terminal keeps its size and switching back is instant — no redraw, no SIGWINCH.
   *
   * Every tab can leave the pane: its ⇱ (or the tab dragged out, process-drag's stand-in; or its context menu)
   * peels it into its own panel — a pane, the dock, another desktop (pane-tab-peel.ts). The CLI's tab leaves
   * too, on a tile: the panel keeps the pane. A tab's × closes what it shows in one press and nothing else
   * (panel-close.ts): a panel's × closes the panel; the CLI's × closes the CLI's VIEW — the panel stays as its
   * own panel, the command runs on (on the dock, as any tile's × leaves running work). Put back is the peeled
   * panel's (PanelHost), or a drop on this bar while it is carried.
   *
   * Narrow (a phone, a slim pane): the bar is a plain segmented switch — no Move, no × (by design: the phone
   * switches views; it does not lay them out).
   */
  import { untrack, type Snippet } from 'svelte';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { paneTabs } from '$lib/stores/pane-tabs.svelte';
  import { panelsOfPane, closePanelView, opensBeside, type PanelView } from '$lib/stores/panel-views.svelte';
  import { cliCanLeave, closeCliTab, foldIntoTabs, foldRefusal, peelCli, peelTab, PEEL_TARGETS, putBack, type PeelTarget } from '$lib/stores/pane-tab-peel';
  import { paneHeaderSlots } from '$lib/stores/pane-header-slots.svelte';
  import { closeActFor } from '$lib/stores/process-close';
  import type { DesktopOverlayState } from '$lib/stores/desktop-overlay.svelte';
  import BrowserHost from './BrowserHost.svelte';
  import ViewerHost from './ViewerHost.svelte';
  import AgentHost from './AgentHost.svelte';
  import { processDrag } from '$lib/stores/process-drag-live';
  import { closePanel } from '$lib/utils/panel-close';
  import { notificationStore } from '$lib/stores/notifications.svelte';
  import { CLI_TAB } from '$lib/utils/pane-tabs';
  import { processHeaderName } from '$lib/stores/pane-header';
  import { consoleConnecting, isConsole } from '$lib/stores/console-identity';
  import { portal } from '$lib/actions/portal';
  import ConsoleIcon from './ConsoleIcon.svelte';
  import RailIcon from './rail/rail-icons.svelte';
  import SurfaceCard from './surfaces/SurfaceCard.svelte';
  import WidgetPanelView from './widgets/WidgetPanelView.svelte';
  import ContextMenu, { type ContextMenuItem } from './ContextMenu.svelte';

  interface Props {
    desktopId: string | null | undefined;
    /** The pane's process: its CLI. */
    hostId: string | null | undefined;
    /** The daemon process ids behind it, which are what surfaces are owned by. */
    owners?: readonly (string | null | undefined)[];
    /** A pane drawn small (a glance) shows no tabs; its CLI is drawn as it is. */
    enabled?: boolean;
    /** The desktop's chats, for an agent chat folded in as a tab (AgentHost). */
    overlay?: DesktopOverlayState;
    /** The CLI. */
    children: Snippet;
  }

  let { desktopId, hostId, owners = [], enabled = true, overlay, children }: Props = $props();

  const host = $derived(hostId ? desktopStore.desktops.flatMap((d) => d.processes).find((p) => p.id === hostId) : undefined);
  const panels = $derived<PanelView[]>(enabled && desktopId && hostId
    ? panelsOfPane(desktopId, hostId, owners, desktopStore.desktops) : []);
  const keys = $derived([CLI_TAB, ...panels.map((p) => p.key)]);
  const active = $derived(paneTabs.active(desktopId, hostId, keys));
  const shown = $derived(panels.find((p) => p.key === active) ?? null);
  const cliLeaves = $derived(!!hostId && cliCanLeave(hostId));
  // The name its own header gives it (pane-header processHeaderName), so the tab, the pane and the dock agree.
  const cliLabel = $derived(host ? processHeaderName(host) : 'Terminal');

  // One header per command: a tile's own header is its CLI tab (pane-header-slots). The slot is offered while the
  // pane has tabs; with nothing lent to it (an ended tile, a block not drawn yet) the tab says its name itself.
  let headerSlot = $state<HTMLElement | null>(null);
  $effect(() => {
    const el = headerSlot, h = hostId;
    if (!el || !h || !cliLeaves || host?.type !== 'pty') return;
    return paneHeaderSlots.offer(h, el);
  });
  const headerLent = $derived(paneHeaderSlots.isLent(headerSlot));

    // What the pane holds, reported to its record: a panel it has not seen before takes the front.
  $effect(() => {
    const k = keys;
    const d = desktopId, h = hostId;
    if (d && h && enabled) untrack(() => {
      const beside = panels.filter((p) => p.kind === 'surface' && opensBeside(p.surface) && !paneTabs.knows(d, h, p.key));
      paneTabs.see(d, h, k);
      // Its own pane at once, before the pane is drawn with the panel over the prompt it was made at.
      if (beside.length > 0 && roomBeside()) queueMicrotask(() => beside.forEach((p) => peelTab(d, h, p.key)));
    });
  });
  // The pane going away (or drawn for another process) takes what its row held with it: a page opened beside it
  // later is not folded into tabs nobody sees. A pane drawn small for a while still holds them.
  $effect(() => {
    const d = desktopId, h = hostId;
    if (d && h) return () => paneTabs.gone(d, h);
  });

  let rootEl = $state<HTMLElement | null>(null);
  /** Half of it still holds a prompt one can read; under this the panel is a tab, as every panel is. */
  const MIN_WIDTH_BESIDE = 640;
  const roomBeside = () => (rootEl?.offsetWidth || window.innerWidth) >= MIN_WIDTH_BESIDE;

  /** A tab's mark: a page, a file view, a chat, a widget, a posted panel. */
  function glyphOf(view: PanelView): string {
    if (view.kind === 'widget') return '◫';
    if (view.kind !== 'process') return '▦';
    return view.type === 'browser' ? '◎' : view.type === 'viewer' ? '▤' : '✦';
  }

  /** A click on the lent header's own controls (⋯, ×, a chip) is theirs, not a tab switch. */
  function fromHeaderControl(e: Event): boolean {
    const t = e.target as Element | null;
    return !!t?.closest?.('.header-slot :is(button, a, [role="button"], [role="menuitem"], input)');
  }

  function select(key: string) {
    if (desktopId && hostId) paneTabs.select(desktopId, hostId, key);
  }

  function closeTab(key: string) {
    if (!desktopId || !hostId) return;
    if (key === CLI_TAB) {
      closePanel({ close: () => closeCliTab(desktopId!, hostId!, panels.map((p) => p.key)) });
      return;
    }
    const view = panels.find((p) => p.key === key);
    if (view?.kind === 'process') {
      // A folded process closes as it would as a pane: its own Close (process-close) — running work goes to the dock.
      const d = desktopId;
      closePanel({ close: () => closeActFor(d, view.processId)?.run() });
      return;
    }
        // One press: the panel closes, nothing else does (its program is told, as a card's Dismiss tells it).
    // A host that refuses or does not answer keeps the panel: it stays a tab the pane has seen (so it never comes
    // back to the front), and the user is told why.
    const d = desktopId, h = hostId;
    closePanel({
      close: () => {
        void closePanelView(key, desktopStore.desktops.map((x) => x.id)).then((why) => {
          if (why) notificationStore.showToast('The panel is still open', why, 'warning');
          else paneTabs.forget(d, h, key);
        });
      }
    });
  }

  function peel(key: string, target: PeelTarget) {
    if (!desktopId || !hostId) return;
    if (key === CLI_TAB) {
      // The CLI leaves its panels: the one in front (else the first) keeps the pane.
      const stays = shown ?? panels[0];
      if (stays) peelCli(desktopId, hostId, stays.key, target);
      return;
    }
    peelTab(desktopId, hostId, key, target);
  }

  // ── The move-out menu: ⇱ on a tab, its context menu, or Shift+F10 on it. ──────────────
  let menu = $state<{ key: string; x: number; y: number } | null>(null);
  const menuItems = $derived.by((): ContextMenuItem[] => {
    const m = menu;
    if (!m) return [];
    const moves: ContextMenuItem[] = PEEL_TARGETS.map((t) => ({
      label: `${t.label} (${t.key})`, testId: `pane-tab-peel-${t.id}`, action: () => peel(m.key, t.id)
    }));
    const closable = m.key !== CLI_TAB || cliLeaves;
    return [
      ...moves,
      ...(closable ? [{ label: 'Close tab', testId: 'pane-tab-menu-close', action: () => closeTab(m.key) }] : [])
    ];
  });
  function openMenu(key: string, el: HTMLElement) {
    const r = el.getBoundingClientRect();
    menu = { key, x: r.left, y: r.bottom + 2 };
  }
  function onMenuKey(e: KeyboardEvent) {
    if (!menu) return;
    const t = PEEL_TARGETS.find((x) => x.key === e.key.toLowerCase());
    if (!t) return;
    e.preventDefault();
    const key = menu.key;
    menu = null;
    peel(key, t.id);
  }

  // ── Keyboard: the bar is a tablist (arrows move, Home/End, Enter/Space select, Delete closes). ──
  let tabEls = $state<Record<string, HTMLElement>>({});
  function onTabKey(e: KeyboardEvent, key: string) {
    // Keys on a control inside the tab (the lent header's ⋯ and ×) are that control's own.
    if (e.target !== e.currentTarget) return;
    const i = keys.indexOf(key);
    let to: string | null = null;
    if (e.key === 'ArrowRight') to = keys[(i + 1) % keys.length];
    else if (e.key === 'ArrowLeft') to = keys[(i - 1 + keys.length) % keys.length];
    else if (e.key === 'Home') to = keys[0];
    else if (e.key === 'End') to = keys[keys.length - 1];
    else if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); select(key); return; }
    else if (e.key === 'Delete' && (key !== CLI_TAB || cliLeaves)) { e.preventDefault(); closeTab(key); return; }
    else if ((e.key === 'F10' && e.shiftKey) || e.key === 'ContextMenu') { e.preventDefault(); openMenu(key, e.currentTarget as HTMLElement); return; }
    if (!to) return;
    e.preventDefault();
    select(to);
    tabEls[to]?.focus();
  }

  // ── Drag a tab out: it becomes a panel process at the release (a stand-in until then). ─────────────
  function standIn(key: string): string {
    return `tab:${hostId}\u001f${key}`;
  }
  function pressTab(e: PointerEvent, view: PanelView | null) {
    // The CLI's tab leaves by its ⇱: dragged, it would be the pane itself, which the pane's title already carries.
    if (!desktopId || !hostId || !view || e.button !== 0) return;
    processDrag.press(e, desktopId, standIn(view.key), {
      el: e.currentTarget as HTMLElement,
      label: view.title,
      resolve: () => peelTab(desktopId!, hostId!, view.key)
    });
  }

  // ── Put back: a peeled panel of this pane, carried over the bar, drops back in as a tab. ───────────
  // A page, a viewer or a chat carried over any pane that can hold it is offered the same bar: drop it in as a tab.
  const carriedBack = $derived.by(() => {
    const d = processDrag.current;
    if (!d || !hostId || !desktopId || !enabled) return null;
    const p = desktopStore.desktops.flatMap((x) => x.processes).find((x) => x.id === d.processId);
    if (p?.type === 'panel') return p.panelHostProcessId === hostId ? p.id : null;
    return p && !foldRefusal(desktopId, p.id, hostId) ? p.id : null;
  });
  const carriedIsPanel = $derived(!!carriedBack && desktopStore.desktops.flatMap((x) => x.processes)
    .find((x) => x.id === carriedBack)?.type === 'panel');
  let dropEl = $state<HTMLElement | null>(null);
  $effect(() => {
    const el = dropEl;
    const id = hostId;
    if (!el || !id) return;
    return processDrag.registerZone({
      id: `tabs-back:${id}`,
      priority: 3,
      result: 'pane',
      contains: (x, y) => {
        const r = el.getBoundingClientRect();
        return x >= r.left && x <= r.right && y >= r.top && y <= r.bottom;
      },
      applies: (d) => d.processId === carriedBack,
      refusal: () => null,
      drop: (_d, processId) => {
        const p = desktopStore.desktops.flatMap((x) => x.processes).find((x) => x.id === processId);
        if (p?.type === 'panel') return putBack(processId);
        return !!desktopId && foldIntoTabs(desktopId, processId, id);
      }
    });
  });
</script>

<div bind:this={rootEl} class="pane-tabs" class:tabbed={panels.length > 0} data-testid="pane-tabs-root" data-host={hostId ?? ''}
  data-active-tab={active}>
  {#if panels.length > 0}
    <div class="tab-bar" role="tablist" aria-label="This pane's views" data-testid="pane-tabs">
      {#each [null, ...panels] as view (view?.key ?? CLI_TAB)}
        {@const key = view?.key ?? CLI_TAB}
        {@const on = key === active}
        <!-- svelte-ignore a11y_interactive_supports_focus -->
        <div class="tab" class:on class:cli={!view} class:lent={!view && headerLent} role="tab" aria-selected={on} tabindex={on ? 0 : -1}
          data-testid="pane-tab" data-tab-key={key} data-tab-kind={view?.kind ?? 'cli'}
          title={view ? `${view.title} — drag it out, or Move, to give it a pane of its own` : `${cliLabel} — the command line`}
          bind:this={tabEls[key]}
          onclick={(e) => { if (!fromHeaderControl(e)) select(key); }}
          onkeydown={(e) => onTabKey(e, key)}
          oncontextmenu={(e) => { e.preventDefault(); menu = { key, x: e.clientX, y: e.clientY }; }}
          onpointerdown={(e) => pressTab(e, view)}>
          <span class="glyph own" aria-hidden="true">{#if view}{glyphOf(view)}{:else if isConsole(host)}<ConsoleIcon connecting={!!host && consoleConnecting(host)} />{:else}<RailIcon name="tty" />{/if}</span>
          {#if !view && cliLeaves && host?.type === 'pty'}
            <!-- The tile's own header goes here (pane-header-slots): its state, its name, its ⋯. Its × stands aside for
                 the tab's, so every tab reads Move then ×. -->
            <div class="header-slot" data-testid="pane-header-slot" bind:this={headerSlot}></div>
          {/if}
          <!-- Lent the header, the tab draws no name of its own — except as a phone's segment, where the header is put away. -->
          <span class="label own">{view?.title ?? cliLabel}</span>
          {#if view?.kind === 'surface' && view.surface.state === 'closed'}<span class="state">ended</span>
          {:else if view?.kind === 'surface' && view.surface.state === 'stale'}<span class="state">stale</span>{/if}
          {#if view || cliLeaves}
            <button type="button" class="act peel" data-testid="pane-tab-peel" tabindex="-1"
              title="Move to its own panel: a pane, the dock or a desktop (or drag the tab)"
              aria-label={`Move ${view?.title ?? cliLabel} to its own panel`}
              onclick={(e) => { e.stopPropagation(); openMenu(key, e.currentTarget.closest('.tab') as HTMLElement); }}
              >⇱<span class="act-label">Move ▾</span></button>
          {/if}
          {#if view || cliLeaves}
            <button type="button" class="act close" data-panel-close data-testid="pane-tab-close" tabindex="-1"
              title={view ? `Close ${view.title}` : `Close this view: ${cliLabel} keeps running on the dock, the panel stays`}
              aria-label={view ? `Close ${view.title}` : `Close ${cliLabel}'s view`}
              onclick={(e) => { e.stopPropagation(); closeTab(key); }}>×</button>
          {/if}
        </div>
      {/each}
      {#if carriedBack}
        <div class="drop-back" bind:this={dropEl} data-testid="pane-tabs-drop"
          class:lit={processDrag.current?.zone?.id === `tabs-back:${hostId}`}>{carriedIsPanel ? 'Put back here' : 'Drop here as a tab'}</div>
      {/if}
    </div>
  {:else if carriedBack}
    <div class="tab-bar empty" data-testid="pane-tabs">
      <div class="drop-back" bind:this={dropEl} data-testid="pane-tabs-drop"
        class:lit={processDrag.current?.zone?.id === `tabs-back:${hostId}`}>Put back here, as a tab</div>
    </div>
  {/if}
  <div class="stage">
    <div class="cli-view" class:behind={!!shown} inert={!!shown} data-testid="pane-cli-view"
      role={panels.length > 0 ? 'tabpanel' : undefined} aria-hidden={shown ? 'true' : undefined}>
      {@render children()}
    </div>
    {#if shown}
      <div class="panel-view" role="tabpanel" aria-label={shown.title} data-testid="pane-panel-view" data-tab-key={shown.key}>
        {#key shown.key}
          {#if shown.kind === 'surface'}
            <SurfaceCard surface={shown.surface} fill />
          {:else if shown.kind === 'process'}
            {#if shown.type === 'browser'}<BrowserHost processId={shown.processId} desktopId={desktopId ?? undefined} />
            {:else if shown.type === 'viewer'}<ViewerHost processId={shown.processId} />
            {:else}<AgentHost processId={shown.processId} desktopId={desktopId ?? undefined} {overlay} />{/if}
          {:else if desktopId && shown.kind === 'widget'}
            <WidgetPanelView desktopId={shown.desktopId} panel={shown.panel} fill
              onClosed={() => paneTabs.forget(desktopId!, hostId!, shown!.key)} />
          {/if}
        {/key}
      </div>
    {/if}
  </div>
</div>

{#if menu}
  <!-- svelte-ignore a11y_no_static_element_interactions -->
  <div use:portal data-testid="pane-tab-menu" onkeydown={onMenuKey}>
    <ContextMenu items={menuItems} x={menu.x} y={menu.y} label="Move this tab" onClose={() => (menu = null)} />
  </div>
{/if}

<style>
  .pane-tabs {
    flex: 1 1 auto;
    min-height: 0;
    min-width: 0;
    display: flex;
    flex-direction: column;
    container-type: inline-size;
  }
  /* No tabs, no group: the wrappers step out of the layout, so the CLI's own parts are the terminal's flex items as
     they were before tabs existed — its order rules (Settings → Command input position: top orders the output last)
     still reach the output, and a plain terminal is laid out exactly as without this component. */
  .pane-tabs:not(.tabbed),
  .pane-tabs:not(.tabbed) > .stage,
  .pane-tabs:not(.tabbed) > .stage > .cli-view {
    display: contents;
  }
  .stage {
    position: relative;
    flex: 1 1 auto;
    min-height: 0;
    min-width: 0;
    display: flex;
    flex-direction: column;
  }
  .cli-view {
    flex: 1 1 auto;
    min-height: 0;
    min-width: 0;
    display: flex;
    flex-direction: column;
  }
  /* Behind the panel, never unmounted or resized: its terminal keeps its rows. */
  .cli-view.behind {
    visibility: hidden;
  }
  .panel-view {
    position: absolute;
    inset: 0;
    display: flex;
    flex-direction: column;
    min-height: 0;
    background: var(--bg-primary);
    overflow: hidden;
  }

  .tab-bar {
    flex: 0 0 auto;
    display: flex;
    align-items: stretch;
    gap: 2px;
    padding: 2px var(--spacing-sm) 0;
    border-bottom: 1px solid var(--border-color);
    background: var(--bg-secondary);
    min-width: 0;
    overflow-x: auto;
    scrollbar-width: none;
  }
  .tab {
    display: flex;
    align-items: center;
    gap: 6px;
    min-width: 0;
    max-width: 260px;
    padding: 3px 4px 3px 10px;
    /* Every tab has its edge, so one behind reads as a tab and not as a label floating on the strip. */
    border: 1px solid var(--border-color);
    border-bottom: none;
    border-radius: 6px 6px 0 0;
    font-size: 12px;
    color: var(--fg-muted);
    cursor: pointer;
    user-select: none;
    touch-action: none;
    margin-bottom: -1px;
  }
  .tab:hover {
    color: var(--fg-primary);
    background: var(--bg-hover);
  }
  /* The CLI tab of a tile IS the tile's header (pane-header-slots): it takes the room its title needs. */
  .tab.lent {
    flex: 0 1 auto;
    width: fit-content;
    /* Room for the name whole beside ⋯, Move and ×. */
    min-width: 290px;
    max-width: min(46%, 460px);
    padding: 0 2px 0 4px;
    font-weight: 400;
  }
  .header-slot {
    display: flex;
    flex: 1 1 auto;
    min-width: 0;
  }
  .header-slot:empty {
    display: none;
  }
  .tab.lent > .label.own {
    display: none;
  }
  /* Like every tab: its controls (the header's ⋯, its split icons) only when it is in front or pointed at. */
  .tab.lent:not(.on):not(:hover):not(:focus-within) .header-slot :global(.th-controls) {
    visibility: hidden;
  }
  /* One line, as a tab is: the hover row (Stop, Fullscreen, Dock) stays in its ⋯ menu here. */
  .header-slot :global(.hover-row),
  .header-slot :global(.th-where),
  .header-slot :global([data-testid='pane-drag-handle']),
  .header-slot :global([data-testid='pane-close']),
  .header-slot :global([data-testid='panel-move']),
  .header-slot :global(.pane-controls button:not(.more)) {
    display: none;
  }
  /* The name takes the tab's room, so its ⋯ and × sit at the far edge, away from the middle a click lands on. */
  .header-slot :global(.th-left) {
    flex: 1 1 auto;
  }
  .header-slot :global(.th-left) {
    flex-wrap: nowrap;
    white-space: nowrap;
    min-width: 0;
    overflow: hidden;
  }
  /* Pieces after the name drop whole when the tab runs out of room (the header's own rule), never cut mid-word. */
  .header-slot :global(.th-rest) {
    height: 18px;
    overflow: hidden;
  }
  /* Behind, the command's name is no stronger than any other tab's: only the tab in front is bold. */
  .tab.lent:not(.on) .header-slot :global(.primary) {
    font-weight: 400;
  }
  .tab.lent:not(.on) .header-slot :global(.th-title) {
    color: var(--fg-muted);
  }
  /* Its header fills the tab: leave the tab-in-front's top edge showing. */
  .tab.lent {
    padding-top: 2px;
  }
  .header-slot > :global(.command-header) {
    flex: 1 1 auto;
    flex-wrap: nowrap;
    min-height: 0;
    min-width: 0;
    margin: 0;
    padding: 0 2px;
    border: 0;
    border-radius: 0;
    background: transparent !important;
  }
  .tab.on {
    color: var(--fg-primary);
    background: var(--bg-primary);
    border-color: var(--border-strong);
    /* The accent, not the focus grey: on a light strip a grey edge did not pick the front tab out. */
    box-shadow: inset 0 3px 0 var(--accent);
    font-weight: 600;
  }
  .tab:focus-visible {
    outline: 2px solid var(--border-focus);
    outline-offset: -2px;
  }
  .glyph {
    font-family: var(--font-mono);
    font-size: 13px;
    color: var(--fg-secondary);
  }
  .tab.on .glyph {
    color: var(--fg-primary);
  }
  .label {
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }
  .state {
    font-size: 10px;
    font-weight: 400;
    padding: 0 4px;
    border: 1px solid var(--border-color);
    border-radius: 3px;
  }
  .act {
    flex: none;
    width: 18px;
    height: 18px;
    display: inline-flex;
    align-items: center;
    justify-content: center;
    padding: 0;
    border: none;
    border-radius: 3px;
    background: transparent;
    color: var(--fg-muted);
    font-size: 12px;
    line-height: 1;
    cursor: pointer;
    opacity: 0;
  }
  .tab.on .act,
  .tab:hover .act,
  .tab .act:focus-visible,
  .tab:focus-within .act {
    opacity: 1;
  }
  /* ⇱ says what it does — Move (a menu: a pane, the dock, a desktop). Every tab keeps its room, so selecting
     one never shifts the next; only the selected or hovered one draws it. */
  .act.peel {
    width: auto;
    gap: 3px;
    padding: 0 5px;
    border: 1px solid var(--border-color);
  }
  .act-label {
    font-size: 11px;
    font-weight: 500;
  }
  .act:hover {
    background: var(--bg-hover);
    color: var(--fg-primary);
  }
  .drop-back {
    align-self: center;
    margin-left: auto;
    padding: 2px 10px;
    border: 1px dashed var(--border-focus);
    border-radius: 6px;
    font-size: 12px;
    color: var(--fg-muted);
  }
  .tab-bar.empty .drop-back {
    margin: 2px auto;
  }
  .drop-back.lit {
    background: var(--bg-hover);
    color: var(--fg-primary);
    border-style: solid;
  }

  /* Narrow — a phone, a slim pane: a segmented switch, nothing to peel or close from here. */
  @container (max-width: 420px) {
    .tab-bar {
      padding: 4px var(--spacing-sm);
      gap: 0;
      border-bottom: 1px solid var(--border-color);
    }
    .tab {
      flex: 1 1 0;
      max-width: none;
      justify-content: center;
      border: 1px solid var(--border-color);
      border-radius: 0;
      margin: 0 -1px 0 0;
      padding: 4px 8px;
    }
    .tab:first-child {
      border-radius: 6px 0 0 6px;
    }
    .tab:last-of-type {
      border-radius: 0 6px 6px 0;
    }
    .tab.on {
      background: var(--bg-primary);
      box-shadow: inset 0 -3px 0 var(--accent);
    }
    .act {
      display: none;
    }
    /* A segment says the command's name; its header (⋯, ×) is for a pane wide enough to hold it. */
    .tab.lent {
      flex: 1 1 0;
      width: auto;
      min-width: 0;
      max-width: none;
      padding: 4px 8px;
    }
    .tab.lent > .header-slot {
      display: none;
    }
    .tab.lent > .label.own {
      display: inline;
    }
  }
</style>

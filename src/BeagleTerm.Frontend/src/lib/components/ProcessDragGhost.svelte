<script lang="ts">
  /**
   * The chip that follows the pointer while a full-size process is carried toward the dock
   * (process-drag.svelte.ts): its name, and what a release does where it is. It follows the pointer
   * and nothing else moves — no animation (#83). A rail row lifts itself instead and draws none.
   *
   * Over a pane, the space the process will take there is drawn too, Windows-snap style: a
   * translucent accent rectangle over the half (or, for a swap, the whole) of the pane under the
   * pointer (utils/pane-drop.ts). It is drawn for a rail row's drag as well — the row lifts itself,
   * but the panes are not in the rail.
   */
  import { dropZoneHint } from '$lib/utils/pane-drop';
  import { processDrag } from '$lib/stores/process-drag-live';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { processTitle } from '$lib/stores/process-title';

  const drag = $derived(processDrag.current?.ghost ? processDrag.current : null);
  const pane = $derived(processDrag.current?.pane ?? null);
  const desktopName = $derived.by(() => {
    const id = drag?.desktop;
    return id ? desktopStore.desktops.find((d) => d.id === id)?.name ?? 'that desktop' : '';
  });
  /** What a release over an extra zone does (the console's drop bar and list). */
  const ZONE_HINTS: Record<string, string> = {
    'bar:pane-right': 'Release: a pane right of the console',
    'bar:pane-below': 'Release: a pane below the console',
    'bar:dock': 'Release to dock',
    'bar:new-desktop': 'Release: a new desktop holding just this',
    'console-list': 'Release: back into this console'
  };
  const hint = $derived(!drag ? '' : drag.zone ? (drag.zone.refused ?? ZONE_HINTS[drag.zone.id] ?? 'Release here')
    : drag.overDock ? 'Release to dock' : drag.pane ? dropZoneHint(drag.pane.zone)
    : drag.desktop ? `Release: move to ${desktopName}` : 'Drag to a pane, the dock or a desktop · Esc cancels');
  const name = $derived.by(() => {
    if (!drag) return '';
    if (drag.label) return drag.label;
    const proc = desktopStore.desktops.find((d) => d.id === drag.desktopId)?.processes.find((p) => p.id === drag.processId);
    return proc ? processTitle(proc) : '';
  });

  /** Between the pointer and the chip, and what the chip keeps free of the window's edges. */
  const OFF = 12;
  const EDGE = 4;
  let windowWidth = $state(0);
  let windowHeight = $state(0);
  let width = $state(0);
  let height = $state(0);
  /** Whole in the window: pushed in from the right, and above the pointer where there is no room below it. */
  const left = $derived(drag ? Math.max(EDGE, Math.min(drag.x + OFF, windowWidth - width - EDGE)) : 0);
  const top = $derived(!drag ? 0 : drag.y + OFF + height + EDGE <= windowHeight ? drag.y + OFF : Math.max(EDGE, drag.y - OFF - height));
</script>

<svelte:window bind:innerWidth={windowWidth} bind:innerHeight={windowHeight} />

{#if pane}
  <div class="pane-drop-preview" data-testid="pane-drop-preview" data-zone={pane.zone} data-target={pane.targetId}
    aria-hidden="true"
    style:left="{pane.preview.left + 3}px" style:top="{pane.preview.top + 3}px"
    style:width="{Math.max(0, pane.preview.width - 6)}px" style:height="{Math.max(0, pane.preview.height - 6)}px"></div>
{/if}
{#if drag}
  <div class="process-drag-ghost" class:over={drag.overDock || !!drag.pane || !!drag.desktop} data-testid="process-drag-ghost"
    aria-hidden="true" style:left="{left}px" style:top="{top}px"
    bind:offsetWidth={width} bind:offsetHeight={height}>
    <span class="name">{name}</span>
    <span class="hint">{hint}</span>
  </div>
{/if}

<style>
  .process-drag-ghost {
    position: fixed;
    z-index: 10000;
    pointer-events: none;
    display: flex;
    flex-direction: column;
    gap: 1px;
    width: max-content;
    max-width: 240px;
    padding: 4px 8px;
    border-radius: 4px;
    border: 1px solid var(--border-color);
    background: var(--bg-secondary);
    color: var(--text-primary);
    box-shadow: 0 4px 14px rgba(0, 0, 0, 0.3);
    font-size: calc(11 * var(--px));
  }

  .process-drag-ghost.over {
    border-color: var(--accent, #4a9eff);
  }

  /* The space the pane will take: the snap layout's translucent accent, inset so a half's edge reads
     against the pane border it shares. */
  .pane-drop-preview {
    position: fixed;
    z-index: 9999;
    pointer-events: none;
    box-sizing: border-box;
    border: 2px solid var(--accent, #4a9eff);
    border-radius: 6px;
    background: color-mix(in srgb, var(--accent, #4a9eff) 22%, transparent);
    box-shadow: inset 0 0 0 1px rgba(255, 255, 255, 0.12);
    transition: left 0.08s ease-out, top 0.08s ease-out, width 0.08s ease-out, height 0.08s ease-out;
  }

  @media (prefers-reduced-motion: reduce) {
    .pane-drop-preview { transition: none; }
  }

  .name {
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .hint {
    opacity: 0.7;
    font-size: calc(10 * var(--px));
  }
</style>

<script lang="ts" module>
  export type BarTarget = 'pane-right' | 'pane-below' | 'dock' | 'new-desktop';

  export const BAR_TARGETS: { id: BarTarget; label: string }[] = [
    { id: 'pane-right', label: 'Pane right' },
    { id: 'pane-below', label: 'Pane below' },
    { id: 'dock', label: 'Dock' },
    { id: 'new-desktop', label: 'New desktop' }
  ];
</script>

<script lang="ts">
  /**
   * The four big drop targets of a drag out of the console (docs/features/cli.md, Decision 4): `Pane right · Pane
   * below · Dock · New desktop`, each 120×44 px and labelled in text. With a mouse they are a bar on the console's
   * edge opposite the entry, so they never cover the entry or the strip; in touch mode a row beside the lifted
   * item's slot, where the finger already is (wrapping to 2×2 when narrow). Each is a process-drag zone checked
   * before the panes and the dock, so hovering one lights only it.
   */
  import { processDrag } from '$lib/stores/process-drag-live';

  interface Props {
    desktopId: string;
    /** Whether the drag in flight is one this bar is for (carried out of this console, or a tile of its desktop). */
    applies: (d: { desktopId: string; processId: string }) => boolean;
    onDrop: (target: BarTarget, processId: string) => boolean;
    placement: 'top' | 'bottom' | 'inline';
    /** Fixed placement (mouse): the console's box in viewport pixels. */
    rect?: { left: number; top: number; width: number; height: number } | null;
  }

  let { desktopId, applies, onDrop, placement, rect = null }: Props = $props();

  const els: Partial<Record<BarTarget, HTMLElement>> = $state({});
  const lit = $derived(processDrag.current?.zone?.id?.startsWith('bar:') ? processDrag.current.zone.id.slice(4) : null);

  $effect(() => {
    const unregister = BAR_TARGETS.map((t) => processDrag.registerZone({
      id: `bar:${t.id}`,
      priority: 2,
      result: t.id === 'dock' ? 'dock' : t.id === 'new-desktop' ? 'desktop' : 'pane',
      takesStandIn: true,
      contains: (x, y) => {
        const r = els[t.id]?.getBoundingClientRect();
        return !!r && x >= r.left && x <= r.right && y >= r.top && y <= r.bottom;
      },
      applies: (d) => d.desktopId === desktopId && applies(d),
      refusal: () => null,
      drop: (_d, processId) => onDrop(t.id, processId)
    }));
    return () => unregister.forEach((u) => u());
  });

  const fixedStyle = $derived(rect && placement !== 'inline'
    ? `left:${rect.left + rect.width / 2}px;${placement === 'top' ? `top:${rect.top + 8}px` : `top:${rect.top + rect.height - 52}px`}`
    : '');
</script>

<div class="drop-bar" class:inline={placement === 'inline'} style={fixedStyle || null}
  role="group" aria-label="Drop targets" data-testid="console-drop-bar" data-placement={placement}>
  {#each BAR_TARGETS as t (t.id)}
    <div class="target" class:lit={lit === t.id} bind:this={els[t.id]} data-testid={`drop-${t.id}`} data-target={t.id}>
      {t.label}
    </div>
  {/each}
</div>

<style>
  .drop-bar {
    position: fixed;
    transform: translateX(-50%);
    z-index: 60;
    display: flex;
    flex-wrap: wrap;
    justify-content: center;
    gap: 8px;
    padding: 0;
    pointer-events: none;
    max-width: 520px;
  }
  .drop-bar.inline {
    position: static;
    transform: none;
    margin: 4px auto;
    max-width: 100%;
  }
  .target {
    width: 120px;
    height: 44px;
    display: flex;
    align-items: center;
    justify-content: center;
    border: 1px dashed var(--border-focus, #5f6368);
    border-radius: 6px;
    background: var(--bg-elevated, #202124);
    color: var(--fg-secondary, #c4c7c5);
    font-size: calc(13 * var(--px));
    box-shadow: 0 2px 8px rgb(0 0 0 / 30%);
  }
  .target.lit {
    border-style: solid;
    border-color: var(--accent, #8ab4f8);
    color: var(--fg-primary, #e8eaed);
  }
  @media (prefers-reduced-motion: no-preference) {
    .target { transition: border-color 0.1s; }
  }
</style>

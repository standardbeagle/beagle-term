<script lang="ts">
  /**
   * "Arrange tabs": every rail tab in its order, a tick for the ones in the rail, and a step up or down. Each press
   * applies at once. Drawn outside the rail, which is a size container and would trap `position: fixed`. The X,
   * Escape, a press outside and the keyboard leaving it close it.
   */
  import { onMount, tick } from 'svelte';
  import RailIcon from './rail-icons.svelte';
  import type { RailLens } from './LensTabs.svelte';
  import { RAIL_HOME_TAB, type RailArrangement } from '$lib/utils/rail-arrange';

  interface Props {
    /** Every tab, in the user's order. */
    tabs: RailLens[];
    arrangement: RailArrangement;
    anchorRect: DOMRect;
    onHide: (id: string, hidden: boolean) => void;
    onMove: (id: string, step: 1 | -1) => void;
    onReset: () => void;
    onClose: (returnFocus: boolean) => void;
  }

  let { tabs, arrangement, anchorRect, onHide, onMove, onReset, onClose }: Props = $props();
  let el: HTMLDivElement | undefined = $state();

  onMount(() => { el?.querySelector<HTMLElement>('input:not(:disabled)')?.focus(); });

  function onKeydown(e: KeyboardEvent) {
    if (e.key !== 'Escape') return;
    e.preventDefault();
    e.stopPropagation();
    onClose(true);
  }

  /** The row moves under the focus, and at an end its button is disabled: the keyboard stays with the row. */
  async function move(id: string, step: 1 | -1) {
    onMove(id, step);
    await tick();
    const row = el?.querySelector<HTMLElement>(`[data-arrange="${CSS.escape(id)}"]`);
    const same = row?.querySelector<HTMLButtonElement>(`[data-step="${step}"]`);
    (same?.disabled ? row?.querySelector<HTMLButtonElement>(`[data-step="${-step}"]`) : same)?.focus();
  }

  // The saved arrangement can arrive under an open panel and disable the button that has the keyboard: nothing would
  // hear Escape then.
  $effect(() => {
    void tabs;
    const at = document.activeElement;
    if (at === document.body || (el?.contains(at) && at instanceof HTMLButtonElement && at.disabled)) el?.focus();
  });

  function onOutside(e: PointerEvent) {
    if (el && e.target instanceof Node && !el.contains(e.target)) onClose(false);
  }
  /** Tabbed out of it: a panel left open would no longer hear Escape. No target is a control that went away. */
  function onFocusOut(e: FocusEvent) {
    if (el && e.relatedTarget instanceof Node && !el.contains(e.relatedTarget)) onClose(false);
  }
</script>

<svelte:window onpointerdown={onOutside} />

<!-- svelte-ignore a11y_no_noninteractive_element_interactions (Escape, from any control in it) -->
<div
  bind:this={el}
  class="arrange"
  role="dialog"
  aria-label="Arrange tabs"
  tabindex="-1"
  data-testid="rail-arrange"
  style:--at-x="{anchorRect.left}px"
  style:--at-y="{anchorRect.bottom + 4}px"
  onkeydown={onKeydown}
  onfocusout={onFocusOut}
>
  <div class="head">
    <strong>Arrange tabs</strong>
    <button type="button" class="ib" aria-label="Close" data-panel-close onclick={() => onClose(true)}><RailIcon name="x" /></button>
  </div>
  <ul>
    {#each tabs as tab, i (tab.id)}
      <li data-arrange={tab.id}>
        <label title={tab.id === RAIL_HOME_TAB ? 'The Desktops tab always stays in the sidebar.' : tab.tip}>
          <input
            type="checkbox"
            checked={!arrangement.hidden.includes(tab.id)}
            disabled={tab.id === RAIL_HOME_TAB}
            onchange={(e) => onHide(tab.id, !e.currentTarget.checked)}
          />
          <RailIcon name={tab.icon} />
          <span>{tab.label}</span>
        </label>
        <button type="button" class="ib" data-step="-1" disabled={i === 0} aria-label="Move {tab.label} up" onclick={() => void move(tab.id, -1)}><RailIcon name="up" /></button>
        <button type="button" class="ib" data-step="1" disabled={i === tabs.length - 1} aria-label="Move {tab.label} down" onclick={() => void move(tab.id, 1)}><RailIcon name="down" /></button>
      </li>
    {/each}
  </ul>
  <p>Unchecked tabs appear under More unless they’re open. Inbox also appears when something needs your attention.</p>
  <button type="button" class="reset" onclick={onReset}>Reset</button>
</div>

<style>
  .arrange {
    position: fixed;
    z-index: 9000;
    --w: min(260px, 100vw - 8px);
    left: max(4px, min(var(--at-x), 100vw - var(--w) - 4px));
    top: var(--at-y);
    width: var(--w);
    max-height: calc(100vh - var(--at-y) - 4px);
    overflow-y: auto;
    padding: 8px;
    box-sizing: border-box;
    border: 1px solid var(--border-strong);
    border-radius: 6px;
    background: var(--surface-overlay);
    box-shadow: 0 8px 28px rgb(0 0 0 / 0.3);
    color: var(--text-primary);
    font-family: var(--font-ui);
    font-size: var(--fs-title);
  }

  .head,
  li,
  label {
    display: flex;
    align-items: center;
    gap: 6px;
  }

  .head {
    justify-content: space-between;
    padding-left: 4px;
  }

  ul {
    margin: 4px 0;
    padding: 0;
    list-style: none;
  }

  label {
    flex: 1;
    min-width: 0;
    min-height: 28px;
    padding-left: 4px;
    cursor: pointer;
  }

  p {
    margin: 4px;
    color: var(--text-muted);
    font-size: var(--fs-meta);
    line-height: 1.4;
  }

  .ib,
  .reset {
    border: 0;
    border-radius: 4px;
    background: transparent;
    color: var(--text-muted);
    font: inherit;
    cursor: pointer;
  }

  .ib {
    display: grid;
    place-items: center;
    width: 26px;
    height: 26px;
    padding: 0;
  }

  .ib:disabled {
    opacity: 0.35;
    cursor: default;
  }

  .reset {
    height: 26px;
    padding: 0 8px;
    border: 1px solid var(--border-strong);
    color: var(--text-primary);
  }

  .ib:hover:not(:disabled),
  .reset:hover {
    color: var(--text-primary);
    background: var(--surface-hover);
  }

  .ib:focus-visible,
  .reset:focus-visible,
  input:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: 1px;
  }
</style>

<script lang="ts" module>
  import type { RailIconName } from './rail-icons.svelte';

  export interface RailLens {
    id: string;
    label: string;
    icon: RailIconName;
    /** The tooltip: what the lens holds, in a sentence (§2.2). */
    tip: string;
    /** A count beside the label (the Inbox's eligible items, §3.8); hidden at 0. */
    count?: number;
  }

  /**
   * Labels or icons, decided by measurement (spec v11 §7.7): icons as soon as the labels, with their counts and
   * padding, are together wider than the bar. Each tab is as wide as its own word needs, so a long word takes the
   * room a short one leaves. Pure, so the rule is tested without a layout engine.
   */
  export function lensesNeedIcons(tabs: { labelWidth: number; countWidth: number }[], barWidth: number, padding = 16, gap = 4): boolean {
    return tabs.reduce((sum, t) => sum + t.labelWidth + (t.countWidth ? gap + t.countWidth : 0) + padding, 0) > barWidth;
  }

  /**
   * A label's natural width, shown or hidden. Shown, it is an inline span (its scrollWidth is 0);
   * hidden in icon mode it is a zero-width clipped box (its offsetWidth is 0) whose scrollWidth is
   * still the text's. Hidden at full width it stuck out of its overflow:hidden tab, which made the
   * tab a scroll container wider than itself (scrollWidth 53 in a 41px tab at a 180px rail).
   */
  export function labelWidth(el: { offsetWidth: number; scrollWidth: number } | null | undefined): number {
    return el ? Math.max(el.offsetWidth, el.scrollWidth) : 0;
  }
</script>

<script lang="ts">
  /**
   * The rail's lens switcher: `role=tablist aria-label="Sidebar view"`, which holds lens tabs and
   * never a desktop row (§5.3). Phase 1b ships one lens, Desktops (id `sessions`); Inbox (2a) and Projects (3) join
   * this list. The tabs never carry the class `tab` — `.tab-bar .tab` means desktops to the E2E suite.
   *
   * The header switches to icon tabs by MEASURING its labels with a ResizeObserver, not by a
   * breakpoint: a larger UI font or a narrower rail flips it on its own. A hidden label stays in
   * layout-free measurement (absolutely positioned, invisible), so the decision is stable — showing
   * icons does not change the width it was made at.
   */
  import { onMount } from 'svelte';
  import RailIcon from './rail-icons.svelte';
  import { needsYouCountText } from '$lib/utils/needs-you';

  interface Props {
    lenses: RailLens[];
    selected: string;
    /** Forces icons (the collapsed rail has no room for words). */
    iconsOnly?: boolean;
    onSelect: (id: string) => void;
    /** id prefix for tab/panel wiring; the panel is `${idPrefix}-panel-${lens.id}`. */
    idPrefix?: string;
  }

  let { lenses, selected, iconsOnly = false, onSelect, idPrefix = 'rail' }: Props = $props();

  /** The bar's own left and right padding (`.lens`). */
  const BAR_PADDING = 4;
  let listEl = $state<HTMLDivElement | undefined>();
  let measuredIcons = $state(false);
  const icons = $derived(iconsOnly || measuredIcons);

  function measure() {
    if (!listEl) return;
    const tabs = [...listEl.querySelectorAll<HTMLButtonElement>('button[role="tab"]')].map((b) => ({
      labelWidth: labelWidth(b.querySelector<HTMLElement>('.lbl')),
      countWidth: b.querySelector<HTMLElement>('.cnt')?.offsetWidth ?? 0
    }));
    measuredIcons = lensesNeedIcons(tabs, listEl.clientWidth - BAR_PADDING);
  }

  onMount(() => {
    let destroyed = false;
    let frame = 0;
    const observer = new ResizeObserver(() => {
      if (destroyed) return;
      cancelAnimationFrame(frame);
      frame = requestAnimationFrame(() => { if (!destroyed) measure(); });
    });
    if (listEl) {
      observer.observe(listEl);
      // A font change resizes the labels without resizing the list.
      for (const l of listEl.querySelectorAll('.lbl')) observer.observe(l);
    }
    measure();
    return () => {
      destroyed = true;
      cancelAnimationFrame(frame);
      observer.disconnect();
    };
  });

  // A count that comes, goes or gets another digit changes what fits, and resizes neither the bar nor a label.
  $effect(() => {
    void lenses.map((l) => l.count);
    measure();
  });

  function handleKeydown(e: KeyboardEvent) {
    if (lenses.length < 2) return;
    const at = lenses.findIndex((l) => l.id === selected);
    const step = e.key === 'ArrowRight' ? 1 : e.key === 'ArrowLeft' ? -1 : 0;
    if (!step) return;
    e.preventDefault();
    onSelect(lenses[(at + step + lenses.length) % lenses.length].id);
  }
</script>

<div
  bind:this={listEl}
  class="lens"
  class:icons
  role="tablist"
  aria-label="Sidebar view"
  tabindex="-1"
  style:grid-template-columns={lenses.map((l) => !icons ? 'auto' : l.count ? 'minmax(min-content, 1fr)' : '1fr').join(' ')}
  onkeydown={handleKeydown}
  data-testid="rail-lenses"
>
  {#each lenses as lens (lens.id)}
    <button
      type="button"
      role="tab"
      class="lens-tab"
      id="{idPrefix}-tab-{lens.id}"
      aria-selected={lens.id === selected}
      aria-controls="{idPrefix}-panel-{lens.id}"
      aria-label={icons || lens.count ? `${lens.label}${lens.count ? `, ${needsYouCountText(lens.count)}` : ''}` : undefined}
      tabindex={lens.id === selected ? 0 : -1}
      data-lens={lens.id}
      title={lens.count ? `${lens.tip} (${needsYouCountText(lens.count)})` : lens.tip}
      onclick={() => onSelect(lens.id)}
    >
      <RailIcon name={lens.icon} class="lens-ic" />
      <span class="lbl">{lens.label}</span>
      {#if lens.count}<span class="cnt" data-testid="lens-count">{lens.count}</span>{/if}
    </button>
  {/each}
</div>

<style>
  .lens {
    container: lens / inline-size;
    flex: 1;
    min-width: 0;
    display: grid;
    padding: 2px;
    border-radius: 6px;
    background: var(--surface-base);
    border: 1px solid var(--border);
  }

  .lens-tab {
    position: relative;
    height: 24px;
    min-width: 0;
    display: flex;
    align-items: center;
    justify-content: center;
    gap: 4px;
    padding: 0 8px;
    border: 0;
    border-radius: 4px;
    background: none;
    color: var(--text-muted);
    font-family: var(--font-ui);
    font-size: var(--fs-meta);
    white-space: nowrap;
    cursor: pointer;
    overflow: hidden;
  }

  .lens-tab[aria-selected='true'] {
    background: var(--surface-overlay);
    color: var(--text-primary);
    font-weight: 600;
  }

  .lens-tab:hover {
    color: var(--text-primary);
  }

  .lens-tab:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: -2px;
  }

  .lens-tab :global(.lens-ic) {
    display: none;
  }

  .lens.icons .lens-tab :global(.lens-ic) {
    display: block;
  }

  /* An icon is centred in its segment and needs no padding; with it, five were wider than a narrow rail gives them. */
  .lens.icons .lens-tab {
    padding: 0;
    gap: 2px;
  }

  .cnt {
    flex: none;
    min-width: 14px;
    padding: 0 4px;
    border-radius: 7px;
    background: var(--st-needs);
    color: var(--text-on-accent);
    /* The tab and its icon keep their size at a larger interface text, so the count stops growing with it. With words
       too: measure() reads this width in both modes, and one that changed with the mode would flip it back and forth. */
    font-size: min(0.85em, 12px);
    font-weight: 600;
    line-height: 14px;
    font-variant-numeric: tabular-nums;
  }

  /* The tab that has a count is as wide as both need. Below the room for that and the four other icons (4 × 16 px, and
     48 px for an icon with three digits), the count is a dot on its icon's corner, and the number is in the hover. */
  @container lens (max-width: 112px) {
    .lens.icons .cnt {
      position: absolute;
      top: 2px;
      right: 0;
      width: 7px;
      height: 7px;
      min-width: 0;
      padding: 0;
      border-radius: 50%;
      box-shadow: 0 0 0 1.5px var(--surface-base);
      font-size: 0;
    }
  }

  /* Kept measurable while hidden: out of flow, invisible and ZERO-WIDTH with its overflow clipped,
     never display:none — measure() reads its scrollWidth (labelWidth). At its natural width, even
     pinned to the tab's left edge, it stuck out past the right edge and made the tab a scroll
     container wider than itself (scrollWidth 53 in a 41px tab at a 180px rail with three lenses),
     which a focus could scroll the icon out of. */
  .lens.icons .lbl {
    position: absolute;
    left: 0;
    top: 0;
    width: 0;
    overflow: hidden;
    visibility: hidden;
    pointer-events: none;
  }
</style>

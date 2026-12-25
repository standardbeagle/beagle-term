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
   * Where the words go: beside the header's buttons, on a line of their own under them, or nowhere (icons). Decided
   * from the header's width and never from the bar's, which the answer changes. The second line is for a bar the user
   * put tabs away from (`ownLine`): with all of them in it, the header stays as it always was.
   */
  export function tabLayout(
    tabs: { labelWidth: number; countWidth: number }[], beside: number, line: number, ownLine: boolean
  ): 'beside' | 'line' | 'icons' {
    if (!lensesNeedIcons(tabs, beside)) return 'beside';
    return !ownLine || lensesNeedIcons(tabs, line) ? 'icons' : 'line';
  }

  /**
   * A count beside its icon, or a dot on the icon's corner: a dot only where the number does not fit beside the other
   * icons (16 px each and 2 px between them). The number is taken at its largest, 7 px a digit in 8 px of padding, and
   * never measured: a dot shown would measure as room for the number.
   */
  export function countIsDot(count: number, tabs: number, barWidth: number): boolean {
    return barWidth < tabs * (16 + 2) + 8 + 7 * String(count).length;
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
  import { onMount, tick } from 'svelte';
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
    /** Opens the list of the tabs that are not in the bar; the More button is there only while there are any. */
    onMore?: (button: HTMLButtonElement) => void;
    /** That list is open. */
    moreOpen?: boolean;
    /** Right-click or the Menu key on a tab. */
    onTabMenu?: (e: MouseEvent, id: string) => void;
  }

  let { lenses, selected, iconsOnly = false, onSelect, idPrefix = 'rail', onMore, moreOpen = false, onTabMenu }: Props = $props();

  /** The bar's own padding and border, left and right (`.lens-bar`). */
  const BAR_PADDING = 6;
  let listEl = $state<HTMLDivElement | undefined>();
  let wrapEl = $state<HTMLDivElement | undefined>();
  let layout = $state<'beside' | 'line' | 'icons'>('beside');
  let barWidth = $state(Infinity);
  const icons = $derived(iconsOnly || layout === 'icons');

  function measure() {
    if (!listEl || !wrapEl) return;
    const tabs = [...listEl.querySelectorAll<HTMLButtonElement>('button[role="tab"]')].map((b) => ({
      labelWidth: labelWidth(b.querySelector<HTMLElement>('.lbl')),
      countWidth: b.querySelector<HTMLElement>('.cnt')?.offsetWidth ?? 0
    }));
    barWidth = listEl.clientWidth;
    const more = wrapEl.querySelector<HTMLElement>('.more-tab');
    if (more) tabs.push({ labelWidth: labelWidth(more.querySelector<HTMLElement>('.lbl')), countWidth: 0 });
    const header = wrapEl.parentElement;
    if (!header) return;
    const style = getComputedStyle(header);
    const gap = parseFloat(style.columnGap) || 0;
    const line = header.clientWidth - (parseFloat(style.paddingLeft) || 0) - (parseFloat(style.paddingRight) || 0) - BAR_PADDING;
    const beside = [...header.children].reduce(
      (left, el) => (el === wrapEl ? left : left - (el as HTMLElement).offsetWidth - gap), line);
    layout = tabLayout(tabs, beside, line, !!more);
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
      if (wrapEl?.parentElement) observer.observe(wrapEl.parentElement);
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

  // A count that comes, goes or gets another digit changes what fits, and resizes neither the bar nor a label. So do
  // a tab and the More button.
  $effect(() => {
    void lenses.map((l) => [l.id, l.count]);
    void onMore;
    measure();
  });

  // The More button goes when its last tab comes back by itself (an Inbox that needs the user): the keyboard, if it
  // was there, goes to the open tab.
  let moreEl = $state<HTMLButtonElement | undefined>();
  $effect.pre(() => {
    if (onMore || !moreEl || document.activeElement !== moreEl) return;
    void tick().then(() => listEl?.querySelector<HTMLElement>('[aria-selected="true"]')?.focus());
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

<div class="lens-bar" class:own-line={layout === 'line' && !iconsOnly} class:icons bind:this={wrapEl}>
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
      oncontextmenu={onTabMenu ? (e) => onTabMenu(e, lens.id) : undefined}
    >
      <RailIcon name={lens.icon} class="lens-ic" />
      <span class="lbl">{lens.label}</span>
      {#if lens.count}<span class="cnt" class:dot={icons && countIsDot(lens.count, lenses.length, barWidth)} data-testid="lens-count">{lens.count}</span>{/if}
    </button>
  {/each}
</div>
{#if onMore}
  <button
    bind:this={moreEl}
    type="button"
    class="lens-tab more-tab"
    aria-haspopup="menu"
    aria-expanded={moreOpen}
    aria-label="More tabs"
    title="More tabs"
    data-testid="rail-more"
    onclick={(e) => onMore(e.currentTarget)}
  >
    <RailIcon name="more" class="lens-ic" />
    <span class="lbl">More</span>
  </button>
{/if}
</div>

<style>
  .lens-bar {
    flex: 1;
    min-width: 0;
    display: flex;
    padding: 2px;
    border-radius: 6px;
    background: var(--surface-base);
    border: 1px solid var(--border);
  }

  /* Under the menu and New, across the rail: the header wraps (DesktopSidebar). */
  .lens-bar.own-line {
    order: 9;
    flex: 1 0 100%;
    box-sizing: border-box;
  }

  .lens {
    flex: 1;
    min-width: 0;
    display: grid;
  }

  .more-tab {
    flex: none;
  }

  .lens-bar.icons .more-tab {
    width: 20px;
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

  .lens-bar.icons .lens-tab :global(.lens-ic) {
    display: block;
  }

  /* An icon is centred in its segment and needs no padding; with it, five were wider than a narrow rail gives them. */
  .lens-bar.icons .lens-tab {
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

  /* Above the icon's lines, not over them; the number is in the hover. */
  .cnt.dot {
    position: absolute;
    top: 0;
    right: 1px;
    width: 6px;
    height: 6px;
    min-width: 0;
    padding: 0;
    border-radius: 50%;
    font-size: 0;
  }

  /* Kept measurable while hidden: out of flow, invisible and ZERO-WIDTH with its overflow clipped,
     never display:none — measure() reads its scrollWidth (labelWidth). At its natural width, even
     pinned to the tab's left edge, it stuck out past the right edge and made the tab a scroll
     container wider than itself (scrollWidth 53 in a 41px tab at a 180px rail with three lenses),
     which a focus could scroll the icon out of. */
  .lens-bar.icons .lbl {
    position: absolute;
    left: 0;
    top: 0;
    width: 0;
    overflow: hidden;
    visibility: hidden;
    pointer-events: none;
  }
</style>

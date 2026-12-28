<script lang="ts">
  /**
   * A terminal's directory in one slot (tile header, rail row): the path with its middle elided to the room it has
   * (`formatPlacePath`, measured against its own width), a faint `—` or `location unknown` when the place is not
   * known — the slot never vanishes, so it is always where the eye expects it. Hover (fine pointer) or tap (touch)
   * opens the place card; a click with a mouse copies the path; Enter opens the card.
   */
  import { onMount } from 'svelte';
  import type { PlaceView } from '$lib/stores/process-identity';
  import { cwdSlot } from '$lib/utils/place-display';
  import { createHoverCard } from '$lib/utils/hover-card.svelte';
  import { copyText } from '$lib/utils/terminal-copy';
  import { notificationStore } from '$lib/stores/notifications.svelte';
  import PlaceCard from './PlaceCard.svelte';

  interface Props {
    place: PlaceView;
    /** The desktop and process a folder panel opens on and reads through (the terminal's own host). */
    desktopId?: string | null;
    ownerProcessId?: string | null;
    /** The terminal's own host, for the card's machine line. */
    hostLine?: string | null;
    testId?: string;
    /**
     * Text in place of the path (a tile title's project or folder piece, which carries the place card when the title
     * shows no directory): a click then opens the card instead of copying a path nobody sees.
     */
    label?: string;
    /** Say it as a phrase — "in ~/work/core/agnt" — where a launch's header says where it runs. */
    inWords?: boolean;
  }

  let { place, desktopId = null, ownerProcessId = null, hostLine = null, testId = 'pty-cwd', label, inWords = false }: Props = $props();

  let el: HTMLElement | undefined = $state();
  /** The room the slot has (it takes what the row leaves); only the text itself is the press target. */
  let slotEl: HTMLElement | undefined = $state();
  let maxCh = $state<number | undefined>(undefined);
  /** Opened by a tap, Enter or a menu: stays until dismissed (a hover card closes when the pointer leaves). */
  let pinned = $state(false);
  const hover = createHoverCard(() => el, 'place-card');
  const slot = $derived(cwdSlot(place, maxCh, { inWords }));
  const open = $derived(pinned || hover.open);

  onMount(() => {
    if (!slotEl || typeof ResizeObserver === 'undefined') return;
    const measure = () => {
      if (!slotEl || !el) return;
      const font = parseFloat(getComputedStyle(el).fontSize) || 12;
      // A monospace cell is ~0.6 em; the room the slot has decides how much of the path fits.
      const ch = Math.floor(slotEl.clientWidth / (font * 0.6));
      maxCh = ch > 0 ? ch : undefined;
    };
    const ro = new ResizeObserver(measure);
    ro.observe(slotEl);
    measure();
    return () => ro.disconnect();
  });

  async function copy() {
    if (!place.cwd) return;
    const ok = await copyText(place.cwd);
    notificationStore.showToast(ok ? 'Copied path' : 'Could not copy the path', ok ? place.cwd : '', ok ? 'info' : 'warning');
  }

  function onpointerdown(e: PointerEvent) {
    // A press on the path is the path's, never the header's drag.
    e.stopPropagation();
    if (e.pointerType === 'touch') {
      hover.cancel();
      pinned = !pinned;
    }
  }

  function onclick(e: MouseEvent) {
    e.stopPropagation();
    // A tap opened the card (pointerdown); only a fine pointer's click copies — a tap never copies blind.
    if ((e as PointerEvent).pointerType === 'touch') return;
    if (label !== undefined) { pinned = !pinned; return; }
    if (!slot.hasPath) return;
    void copy();
  }

  function onkeydown(e: KeyboardEvent) {
    if (e.key === 'Enter' || e.key === ' ') {
      e.preventDefault();
      e.stopPropagation();
      pinned = !pinned;
    } else if (e.key === 'Escape' && open) {
      e.stopPropagation();
      pinned = false;
      hover.cancel();
    }
  }

  /** Opens the card from elsewhere (`⋯ → Location…`). */
  export function showCard() {
    pinned = true;
  }
</script>

<!-- The slot takes the room the row leaves and is measured; only the path's own text is pressable, so the rest of
     the slot stays the header's (its drag, its double-click). -->
<span class="place-slot" class:labelled={label !== undefined} bind:this={slotEl}><span
  bind:this={el}
  class="place-cwd"
  class:labelled={label !== undefined}
  class:faint={slot.faint && label === undefined}
  data-testid={testId}
  data-source={place.source ?? undefined}
  role="button"
  tabindex="0"
  aria-haspopup="dialog"
  aria-expanded={open}
  aria-describedby={open ? hover.id : undefined}
  data-path={place.cwd ?? undefined}
  aria-label={label !== undefined ? `${label}${place.cwd ? `, directory ${place.cwd}` : ''}` : slot.hasPath ? `Directory ${place.cwd}` : slot.title}
  title={label !== undefined || slot.hasPath ? undefined : slot.title}
  onpointerenter={(e) => hover.pointerEnter(e)}
  onpointerleave={() => hover.leave('anchor')}
  {onpointerdown}
  {onclick}
  {onkeydown}
><bdi>{label ?? slot.text}</bdi></span></span>
{#if open && el}
  <PlaceCard {place} anchor={el} id={hover.id} {hostLine} {desktopId} {ownerProcessId}
    onCopy={copy}
    onEnter={() => hover.enter('card')}
    onLeave={() => hover.leave('card')}
    onClose={() => { pinned = false; hover.cancel(); el?.focus(); }} />
{/if}

<style>
  .place-slot {
    flex: 1 1 0;
    min-width: 14ch;
    display: flex;
    justify-content: flex-end;
    overflow: hidden;
  }
  .place-cwd {
    flex: 0 1 auto;
    min-width: var(--tap);
    overflow: hidden;
    white-space: nowrap;
    font-family: var(--font-mono);
    font-size: calc(12 * var(--px));
    color: var(--fg-muted);
    cursor: pointer;
    text-align: left;
    border-radius: 3px;
  }
  .place-slot.labelled { flex: 0 1 auto; min-width: 0; }
  .place-cwd.labelled { font: inherit; color: inherit; text-overflow: ellipsis; }
  .place-cwd.faint { color: var(--fg-faint, var(--text-subtle)); opacity: 0.8; }
  .place-cwd:hover { color: var(--fg-primary); }
  .place-cwd:focus-visible { outline: 1px solid var(--border-focus, #6e7681); outline-offset: 1px; }
</style>

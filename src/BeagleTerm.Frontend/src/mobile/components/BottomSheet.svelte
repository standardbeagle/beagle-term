<script lang="ts">
  /**
   * A bottom sheet for details (a project, a terminal's facts): slides up over the list, a drag handle at the top
   * pulls it down to close, as do the scrim, Esc and the ✕. It is a modal dialog while open (focus moves into it,
   * the page behind is inert to taps through the scrim).
   *
   * Styles go through the CSSOM (the web host's CSP refuses style attributes from markup).
   */
  import type { Snippet } from 'svelte';
  import { onMount } from 'svelte';

  interface Props {
    title: string;
    onclose: () => void;
    children: Snippet;
    testid?: string;
    /** As tall as its content (a few actions), rather than nearly the whole screen. */
    compact?: boolean;
    /** Its contents keep the title's margins; a sheet whose list goes from edge to edge sets its own. */
    padded?: boolean;
  }

  let { title, onclose, children, testid = 'mobile-sheet', compact = false, padded = false }: Props = $props();

  /** How far down the handle must be dragged to close. */
  const CLOSE_PX = 96;
  let sheet = $state<HTMLElement | null>(null);
  let startY: number | null = null;
  let dy = 0;

  const begin = (e: TouchEvent) => {
    if (e.touches.length === 1) startY = e.touches[0].clientY;
  };
  const move = (e: TouchEvent) => {
    if (startY === null || !sheet) return;
    dy = Math.max(0, e.touches[0].clientY - startY);
    sheet.style.transform = `translateY(${dy}px)`;
  };
  const end = () => {
    if (startY === null) return;
    startY = null;
    if (sheet) sheet.style.transform = '';
    if (dy >= CLOSE_PX) onclose();
    dy = 0;
  };

  onMount(() => {
    sheet?.focus();
    const onKey = (e: KeyboardEvent) => {
      if (e.key === 'Escape') onclose();
    };
    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  });
</script>

<!-- svelte-ignore a11y_click_events_have_key_events (Esc and the ✕ close it from a keyboard) -->
<div class="scrim" role="presentation" onclick={onclose} data-testid="{testid}-scrim"></div>
<div class="sheet" class:compact bind:this={sheet} role="dialog" aria-modal="true" aria-label={title} tabindex="-1" data-testid={testid}>
  <!-- svelte-ignore a11y_no_static_element_interactions (a touch handle; the ✕ is the accessible close) -->
  <div class="grab" ontouchstart={begin} ontouchmove={move} ontouchend={end} ontouchcancel={end}
    aria-hidden="true" data-testid="{testid}-handle">
    <span class="bar"></span>
  </div>
  <header class="head">
    <h2>{title}</h2>
    <button data-panel-close type="button" class="close" onclick={onclose} aria-label="Close" data-testid="{testid}-close">✕</button>
  </header>
  <div class="body" class:padded>
    {@render children()}
  </div>
</div>

<style>
  .scrim {
    position: fixed;
    inset: 0;
    z-index: 24;
    background: rgb(0 0 0 / 40%);
  }

  .sheet {
    position: fixed;
    left: 0;
    right: 0;
    bottom: 0;
    z-index: 25;
    max-height: 92%;
    height: 92%;
    display: flex;
    flex-direction: column;
    border-radius: 16px 16px 0 0;
    background: var(--surface-base);
    color: var(--text-primary);
    box-shadow: 0 -8px 30px rgb(0 0 0 / 30%);
    padding-bottom: env(safe-area-inset-bottom);
    transition: transform 0.18s ease-out;
    outline: none;
  }

  .sheet.compact {
    height: auto;
  }

  @media (prefers-reduced-motion: reduce) {
    .sheet {
      transition: none;
    }
  }

  .grab {
    display: grid;
    place-items: center;
    height: 28px;
    touch-action: none;
    flex: none;
  }

  .bar {
    width: 40px;
    height: 5px;
    border-radius: 3px;
    background: var(--border);
  }

  .head {
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 0 calc(12px + env(safe-area-inset-right)) 8px calc(16px + env(safe-area-inset-left));
    flex: none;
  }

  h2 {
    flex: 1;
    min-width: 0;
    font-size: 18px;
    font-weight: 650;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .close {
    width: 44px;
    height: 44px;
    border: none;
    border-radius: 10px;
    background: transparent;
    color: var(--text-primary);
    font-size: 18px;
  }

  .body {
    flex: 1;
    min-height: 0;
    display: flex;
    flex-direction: column;
  }

  .body.padded {
    padding: 0 calc(16px + env(safe-area-inset-right)) 16px calc(16px + env(safe-area-inset-left));
    overflow-y: auto;
    overscroll-behavior: contain;
  }
</style>

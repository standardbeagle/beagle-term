<script lang="ts">
  /**
   * The place card: one hover or tap from a terminal's directory. The full path (selectable), which fact said it and
   * when, where it was started when that differs, the machine, and Copy path / Open folder in panel. A non-modal
   * dialog: Escape closes it and returns focus to the path.
   */
  import { onMount } from 'svelte';
  import type { PlaceView } from '$lib/stores/process-identity';
  import { OSC7_SNIPPET, placeSourceLine, startedInLine } from '$lib/utils/place-display';
  import { activityClock } from '$lib/stores/activity-clock.svelte';
  import { viewerPanels } from '$lib/stores/viewer-panels';

  interface Props {
    place: PlaceView;
    anchor: HTMLElement;
    id: string;
    hostLine?: string | null;
    desktopId?: string | null;
    ownerProcessId?: string | null;
    onCopy: () => void;
    onEnter: () => void;
    onLeave: () => void;
    onClose: () => void;
  }

  let { place, anchor, id, hostLine = null, desktopId = null, ownerProcessId = null, onCopy, onEnter, onLeave, onClose }: Props = $props();

  let cardEl: HTMLElement | undefined = $state();
  let pos = $state({ top: 0, left: 0 });
  const now = $derived(Math.max(activityClock.now, Date.now()));
  const started = $derived(startedInLine(place));
  const machine = $derived(place.remoteHost ? `${place.remoteHost}${hostLine ? ` (reached from ${hostLine})` : ''}` : hostLine);
  const canOpen = $derived(!!place.cwd && !!desktopId && place.source !== 'remote');

  onMount(() => {
    const r = anchor.getBoundingClientRect();
    const width = cardEl?.offsetWidth ?? 320;
    const height = cardEl?.offsetHeight ?? 140;
    const left = Math.max(8, Math.min(r.left, window.innerWidth - width - 8));
    const below = r.bottom + 4;
    const top = below + height > window.innerHeight - 8 ? Math.max(8, r.top - height - 4) : below;
    pos = { top, left };
    const onKey = (e: KeyboardEvent) => { if (e.key === 'Escape' && !e.defaultPrevented) onClose(); };
    const onDown = (e: PointerEvent) => {
      const t = e.target as Node;
      if (!cardEl?.contains(t) && !anchor.contains(t)) onClose();
    };
    window.addEventListener('keydown', onKey);
    window.addEventListener('pointerdown', onDown, true);
    return () => {
      window.removeEventListener('keydown', onKey);
      window.removeEventListener('pointerdown', onDown, true);
    };
  });

  function openFolder() {
    if (!place.cwd || !desktopId) return;
    viewerPanels.open(desktopId, place.cwd, { owner: ownerProcessId ?? null });
    onClose();
  }
</script>

<div
  bind:this={cardEl}
  {id}
  class="place-card"
  role="dialog"
  tabindex="-1"
  aria-label="Where this terminal is working"
  data-testid="place-card"
  style:top="{pos.top}px"
  style:left="{pos.left}px"
  onpointerenter={onEnter}
  onpointerleave={onLeave}
>
  {#if place.cwd}
    <div class="path" data-testid="place-card-path">{place.cwd}</div>
  {/if}
  <div class="line" data-testid="place-card-source">{placeSourceLine(place, now)}</div>
  {#if !place.cwd && (place.source === 'unknown' || place.source === 'pending')}
    <div class="line hint">To have it report, add to the remote shell's rc file:</div>
    <code class="snippet">{OSC7_SNIPPET}</code>
  {/if}
  {#if started}<div class="line" data-testid="place-card-started">{started}</div>{/if}
  {#if machine}<div class="line">{machine}</div>{/if}
  {#if place.cwd}
    <div class="actions">
      <button type="button" class="btn" data-testid="place-card-copy" onclick={() => { onCopy(); onClose(); }}>Copy path</button>
      {#if canOpen}
        <button type="button" class="btn" data-testid="place-card-open" onclick={openFolder}>Open folder in panel</button>
      {/if}
    </div>
  {/if}
</div>

<style>
  .place-card {
    position: fixed;
    z-index: 1000;
    max-width: min(520px, calc(100vw - 16px));
    padding: 8px 10px;
    background: var(--surface-overlay);
    border: 1px solid var(--border-strong);
    border-radius: 6px;
    box-shadow: 0 6px 24px rgba(0, 0, 0, 0.45);
    font-size: calc(12 * var(--px));
    color: var(--fg-secondary);
    display: flex;
    flex-direction: column;
    gap: 3px;
    cursor: auto;
  }
  .path {
    font-family: var(--font-mono);
    color: var(--fg-primary);
    user-select: text;
    -webkit-user-select: text;
    word-break: break-all;
  }
  .snippet {
    font-family: var(--font-mono);
    font-size: calc(11 * var(--px));
    user-select: text;
    -webkit-user-select: text;
    word-break: break-all;
    color: var(--fg-primary);
  }
  .actions { display: flex; gap: 8px; margin-top: 6px; }
  .btn {
    font: inherit;
    padding: 3px 10px;
    border: 1px solid var(--border-strong);
    border-radius: 4px;
    background: transparent;
    color: var(--fg-primary);
    cursor: pointer;
  }
  .btn:hover { background: var(--surface-hover); }
  :global([data-input-mode='touch']) .btn { min-height: 40px; }
</style>

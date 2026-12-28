<script lang="ts">
  /**
   * An interview's button, where the questions used to be drawn: above an agent's terminal, above a
   * /claude chat's transcript, on its dock card. It says where the interview is ("round 2 · 3 to
   * answer", "Sent — waiting for the agent") and opens it in the window's panel. It never takes
   * focus or opens anything by itself: a new round only changes what it says, in the needs-you
   * accent, beside the tab's light and the Inbox row the daemon's needs-input already raises.
   */
  import { untrack } from 'svelte';
  import { surfaceKey, type Surface } from '$lib/stores/surfaces.svelte';
  import { interviewChip } from '$lib/stores/interview-popup.svelte';
  import { noticeColumn, surfaceItemKey } from '$lib/stores/notice-column.svelte';
  import { openSurfaceInPanel } from '$lib/utils/post-open';
  import { readInterview } from './interview-model';
  import { interviewState } from './interview-state.svelte';

  interface Props {
    surface: Surface;
    /** The dock card's narrower form. */
    compact?: boolean;
  }

  let { surface, compact = false }: Props = $props();

  const key = $derived(surfaceKey(surface.sessionManagerId, surface.ownerProcessId, surface.id));
  const data = $derived(readInterview(surface.data));

  // The same round bookkeeping the interview itself does, so the button knows a new round (and
  // that a sent one is no longer awaited) even while the panel is closed. A state write: an effect.
  $effect.pre(() => {
    const k = key;
    const d = data;
    untrack(() => interviewState.prepare(k, d));
  });

  const view = $derived(interviewChip(surface, interviewState.get(key)));
  const open = $derived(noticeColumn.otherKey === surfaceItemKey(surface));
  const title = $derived(data.title || surface.title || 'Questions');

  function activate(e: Event) {
    e.stopPropagation();
    openSurfaceInPanel(surface, { from: e.currentTarget as HTMLElement });
  }
</script>

<!-- Enter/Space stay the button's: a dock card treats them as "activate the card" and would cancel the click. -->
<button
  type="button"
  class="iv-chip"
  class:compact
  data-tone={view.tone}
  data-status={view.status}
  data-testid="interview-chip"
  data-surface-id={surface.id}
  data-focus-key={`interview:${surface.ownerProcessId}:${surface.id}`}
  aria-expanded={open}
  title={`${title} — open the questions`}
  onclick={activate}
  ondblclick={(e) => e.stopPropagation()}
  onpointerdown={(e) => e.stopPropagation()}
  onkeydown={(e) => {
    if (e.key === 'Enter' || e.key === ' ') e.stopPropagation();
  }}
>
  <span class="dot" aria-hidden="true"></span>
  <span class="text">{view.text}</span>
  {#if !compact}<span class="open">Open</span>{/if}
</button>

<style>
  .iv-chip {
    display: inline-flex;
    align-items: center;
    gap: 6px;
    max-width: 100%;
    min-width: 0;
    align-self: flex-start;
    padding: 2px 8px;
    border: 1px solid var(--border-color);
    border-radius: 12px;
    background: var(--bg-primary);
    color: var(--fg-primary);
    font: inherit;
    font-size: calc(12 * var(--px));
    cursor: pointer;
    touch-action: manipulation;
  }
  .iv-chip:hover {
    background: var(--bg-hover);
  }
  .iv-chip:focus-visible {
    outline: 2px solid var(--accent);
    outline-offset: 1px;
  }
  .iv-chip[data-tone='needs'] {
    border-color: var(--accent-yellow, var(--accent));
    box-shadow: inset 3px 0 0 var(--accent-yellow, var(--accent));
  }
  .dot {
    flex: 0 0 auto;
    width: 7px;
    height: 7px;
    border-radius: 50%;
    background: var(--fg-muted);
  }
  .iv-chip[data-tone='needs'] .dot {
    background: var(--accent-yellow, var(--accent));
  }
  .iv-chip[data-tone='waiting'] .dot {
    background: var(--accent);
    animation: pulse 1.2s ease-in-out infinite;
  }
  @keyframes pulse {
    50% {
      opacity: 0.3;
    }
  }
  @media (prefers-reduced-motion: reduce) {
    .iv-chip[data-tone='waiting'] .dot {
      animation: none;
    }
  }
  .text {
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }
  .open {
    color: var(--accent);
    font-weight: 600;
  }
  .compact {
    font-size: calc(11 * var(--px));
    padding: 1px 6px;
  }
</style>

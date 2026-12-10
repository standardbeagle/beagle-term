<script lang="ts">
  /**
   * A ring around a panel showing its {@link ActivityState}. Shared by every long-running
   * surface — the three agent chats today, widget panels and any future communication widget.
   *
   * Drawn as an absolutely-positioned overlay rather than a border or outline on the panel
   * itself, for three reasons: it costs the host no layout (a border would reflow the content
   * inside it, an outline would be clipped by any scrolling ancestor), it can animate without
   * touching the host's own paint, and a host adopts it by adding one element instead of
   * restructuring its box model. The host only needs `position: relative`.
   *
   * Colour carries the same meaning everywhere it appears: orange is "you need to do something"
   * and is deliberately the same accent the desktop tab flashes with, so the tab and the panel
   * are visibly the same alarm rather than two unrelated ones.
   */
  import type { ActivityState } from '$lib/utils/activity-state';
  import { ACTIVITY_STATE_LABEL } from '$lib/utils/activity-state';

  interface Props {
    state: ActivityState;
    /**
     * Announce the state to assistive tech. On by default: for a screen-reader user the ring is
     * the ONLY indicator, since colour and motion convey nothing. Turn it off when the host
     * already announces the same state some other way, so it is not read out twice.
     */
    announce?: boolean;
    /** Overrides the tooltip/announcement text when the host has a more specific reason. */
    label?: string;
    /**
     * A native tooltip with the state's words. Off where the host has its own hover card that
     * already says it (the dock's cards): two hover surfaces drawn over each other.
     */
    tooltip?: boolean;
    /**
     * The user is in this panel already: a needs-input ring is not lit (question-placement.ts
     * `highlightsQuestion`). The state is unchanged — it is still announced and still counted —
     * only the alarm around the place they are typing goes quiet.
     */
    seen?: boolean;
  }

  let { state, announce = true, label, tooltip = true, seen = false }: Props = $props();

  const text = $derived(label ?? ACTIVITY_STATE_LABEL[state]);
</script>

<div class="state-ring" data-state={state} data-seen={seen && state === 'needs-input' ? '' : undefined} title={tooltip ? text : undefined} aria-hidden="true"></div>
{#if announce}
  <span class="sr-only" role="status">{text}</span>
{/if}

<style>
  .state-ring {
    position: absolute;
    inset: 0;
    pointer-events: none;
    border-radius: inherit;
    /* Inset so the ring never adds to the host's size, and never needs the host to make room. */
    box-shadow: inset 0 0 0 2px var(--ring-color, transparent);
    transition: box-shadow 0.2s ease;
    z-index: 5;
  }

  /* Ready is intentionally the quietest state: it is where a healthy panel spends most of its
     life, and a bright ring on the resting state is indistinguishable from decoration. */
  .state-ring[data-state='ready'] {
    --ring-color: color-mix(in srgb, var(--accent-green) 30%, transparent);
  }

  .state-ring[data-state='working'] {
    --ring-color: color-mix(in srgb, var(--accent-blue) 55%, transparent);
    animation: ring-working 2s ease-in-out infinite;
  }

  /* Amber, not red: silence is a symptom, not a diagnosis. The thing may be thinking hard. */
  .state-ring[data-state='stalled'] {
    --ring-color: color-mix(in srgb, var(--accent-yellow, var(--accent-orange)) 65%, transparent);
  }

  /* The one state that demands the user — same accent as the flashing desktop tab, on purpose. */
  .state-ring[data-state='needs-input'] {
    --ring-color: var(--accent-orange);
    animation: ring-attention 1.4s ease-in-out infinite;
  }

  /* Seen: the user is in the panel, so the question's alarm is off (it is answered from here). */
  .state-ring[data-state='needs-input'][data-seen] {
    --ring-color: transparent;
    animation: none;
  }

  .state-ring[data-state='disconnected'] {
    --ring-color: color-mix(in srgb, var(--fg-muted) 45%, transparent);
  }

  @keyframes ring-working {
    0%, 100% { box-shadow: inset 0 0 0 2px color-mix(in srgb, var(--accent-blue) 30%, transparent); }
    50%      { box-shadow: inset 0 0 0 2px color-mix(in srgb, var(--accent-blue) 75%, transparent); }
  }

  @keyframes ring-attention {
    0%, 100% { box-shadow: inset 0 0 0 2px color-mix(in srgb, var(--accent-orange) 45%, transparent); }
    50%      { box-shadow: inset 0 0 0 3px var(--accent-orange); }
  }

  /* Reduced motion keeps the signal and drops the movement — holding the loud end of each
     animation, never removing the ring, which would leave these users with no indicator. */
  @media (prefers-reduced-motion: reduce) {
    .state-ring[data-state='working'],
    .state-ring[data-state='needs-input'] {
      animation: none;
    }
    .state-ring[data-state='needs-input']:not([data-seen]) {
      box-shadow: inset 0 0 0 3px var(--accent-orange);
    }
  }

  .sr-only {
    position: absolute;
    width: 1px;
    height: 1px;
    padding: 0;
    margin: -1px;
    overflow: hidden;
    clip-path: inset(50%);
    white-space: nowrap;
    border: 0;
  }
</style>

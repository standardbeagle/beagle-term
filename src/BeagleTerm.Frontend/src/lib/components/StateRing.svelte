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
   *
   * Motion has one meaning each, too: a light running around the border is "working" (business as
   * usual), and a THROB is only ever "look at me". Work used to throb as well, so a dock of busy
   * agents all pulsed and the one that needed the user could not be told from the rest.
   *
   * When the light stops, the ring becomes a solid border in the new state's colour, at once: the arc
   * is removed (never frozen mid-turn, never faded), and nothing animates afterwards. On an icon or a
   * card the resting states draw that border at full strength; a pane-sized host (`still`) keeps
   * them quiet, since the border there runs round a whole terminal.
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
    /**
     * Working is a steady ring with no running light: for a host the size of a pane, where the light
     * repaints a large area every frame next to the very output that already shows it is working.
     */
    still?: boolean;
    /**
     * Something here wants the user's eyes whatever the state: `hold` throbs until it is dealt with
     * (an unanswered question), `brief` three times and then rests (it failed, or was lost).
     */
    alert?: 'hold' | 'brief';
  }

  let { state, announce = true, label, tooltip = true, seen = false, still = false, alert }: Props = $props();

  const text = $derived(label ?? ACTIVITY_STATE_LABEL[state]);
</script>

<div class="state-ring" data-state={state} data-still={still || undefined} data-alert={alert} data-seen={seen && state === 'needs-input' ? '' : undefined} title={tooltip ? text : undefined} aria-hidden="true"></div>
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
    /* No transition: a state change is immediate, and a fade would keep repainting after the arc stops. */
    z-index: 5;
  }

  /* Ready is intentionally the quietest state: it is where a healthy panel spends most of its
     life, and a bright ring on the resting state is indistinguishable from decoration. */
  .state-ring[data-state='ready'][data-still]:not([data-alert]) {
    --ring-color: color-mix(in srgb, var(--accent-green) 30%, transparent);
  }

  /* On an icon or card the spinner stopping must leave something to see: a solid border in the
     state's colour, not a 30% tint that reads as the indicator having vanished. */
  .state-ring[data-state='ready']:not([data-still]):not([data-alert]) {
    --ring-color: var(--accent-green);
  }

  .state-ring[data-state='working'] {
    --ring-color: color-mix(in srgb, var(--accent-blue) 30%, transparent);
  }

  .state-ring[data-state='working'][data-still] {
    --ring-color: color-mix(in srgb, var(--accent-blue) 55%, transparent);
  }

  /* The running light: a conic arc on a square twice the ring's width, turned with a transform and cut to
     the 2px edge by the ring's own mask, so it follows a wide card as well as a square icon. A transform is
     the compositor's to animate: the arc used to turn by animating a @property angle inside the gradient,
     which re-rastered every working ring on the main thread 60 times a second for as long as any agent
     worked. */
  .state-ring[data-state='working']:not([data-still]) {
    padding: 2px;
    overflow: hidden;
    mask: linear-gradient(#000 0 0) content-box exclude, linear-gradient(#000 0 0);
  }

  .state-ring[data-state='working']:not([data-still])::before {
    content: '';
    position: absolute;
    left: 50%;
    top: 50%;
    width: 200%;
    aspect-ratio: 1;
    background: conic-gradient(transparent 0 55%, var(--accent-blue) 92%, transparent);
    transform: translate(-50%, -50%);
    animation: ring-spin 1.6s linear infinite;
  }

  /* Amber, not red: silence is a symptom, not a diagnosis. The thing may be thinking hard. */
  .state-ring[data-state='stalled'] {
    --ring-color: color-mix(in srgb, var(--accent-yellow, var(--accent-orange)) 65%, transparent);
  }

  .state-ring[data-state='stalled']:not([data-still]):not([data-alert]) {
    --ring-color: var(--accent-yellow, var(--accent-orange));
  }

  /* The one state that demands the user — same accent as the flashing desktop tab, on purpose. */
  /* It pulses long enough to be noticed, then holds the loud end: a question left for an hour must not
     repaint the ring every frame for that hour. The tab and the inbox keep saying it. */
  .state-ring[data-state='needs-input'] {
    --ring-color: var(--accent-orange);
    box-shadow: inset 0 0 0 3px var(--accent-orange);
    animation: ring-attention 1.4s ease-in-out 6;
  }

  /* Seen: the user is in the panel, so the question's alarm is off (it is answered from here). */
  .state-ring[data-state='needs-input'][data-seen] {
    --ring-color: transparent;
    box-shadow: inset 0 0 0 2px var(--ring-color);
    animation: none;
  }

  .state-ring[data-alert] {
    --ring-color: var(--accent-orange);
    box-shadow: inset 0 0 0 3px var(--accent-orange);
    animation: ring-attention 1.4s ease-in-out 6;
  }

  .state-ring[data-alert='brief'] {
    --ring-color: color-mix(in srgb, var(--accent-orange) 45%, transparent);
    box-shadow: inset 0 0 0 2px var(--ring-color);
    animation-iteration-count: 3;
  }

  /* One message at a time: an alert is not also spinning. */
  .state-ring[data-alert]::before {
    display: none;
  }

  .state-ring[data-state='disconnected']:not([data-alert]) {
    --ring-color: color-mix(in srgb, var(--fg-muted) 45%, transparent);
  }

  @keyframes ring-spin {
    to { transform: translate(-50%, -50%) rotate(360deg); }
  }

  @keyframes ring-attention {
    0%, 100% { box-shadow: inset 0 0 0 2px color-mix(in srgb, var(--accent-orange) 45%, transparent); }
    50%      { box-shadow: inset 0 0 0 3px var(--accent-orange); }
  }

  /* Reduced motion keeps the signal and drops the movement — holding the loud end of each
     animation, never removing the ring, which would leave these users with no indicator. */
  @media (prefers-reduced-motion: reduce) {
    /* No light to run, so no arc either: a still arc is a spinner frozen mid-turn. Working is the solid
       working-colour border a stopped spinner leaves everywhere else. */
    .state-ring[data-state='working']::before {
      display: none;
    }
    .state-ring[data-state='working']:not([data-still]):not([data-alert]) {
      padding: 0;
      mask: none;
      --ring-color: var(--accent-blue);
    }
    .state-ring[data-alert],
    .state-ring[data-state='needs-input'] {
      animation: none;
    }
    .state-ring[data-alert='hold'],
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

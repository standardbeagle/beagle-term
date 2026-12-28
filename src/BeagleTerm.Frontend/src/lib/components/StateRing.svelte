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
   * When the state changes, the ring becomes a solid border in the new state's colour, at once: the arc
   * is removed (never faded), and nothing animates afterwards. On an icon or a card the resting states
   * draw that border at full strength; a pane-sized host (`still`) keeps them quiet, since the border
   * there runs round a whole terminal.
   *
   * Within working, the light turns for as long as the turn is open: an agent thinking between outputs is
   * working, and silence past its threshold is the `stalled` state, which has its own look. An agent whose turn
   * is over and that waits on work it started (`background`) is still working: its light turns slowly and
   * dimmed, never still and never the live turn's. How much may move at all is the motion tier's
   * (motion.svelte.ts: calm holds the light where it is, static draws still icons), never this component's.
   *
   * How the light is drawn is the cost: a host with an opaque body
   * (`body`) gets the arc BEHIND its content, covered by a copy of its own background inset 2 px, so only
   * the rim shows — clipped by a rounded `overflow: hidden`, which Chromium does in the shader. A host
   * without one keeps the arc cut to the rim by a CSS mask, which makes Chromium draw that ring offscreen
   * every frame it turns (measured: 20 masked rings ~100% of a core, 20 unmasked ~15%, at 30 fps ~9%).
   */
  import type { ActivityState } from '$lib/utils/activity-state';
  import { ACTIVITY_STATE_LABEL } from '$lib/utils/activity-state';
  import { motion } from '$lib/stores/motion.svelte';
  import { turnInView } from '$lib/utils/turn-in-view';
  import StateOrb, { type OrbState } from './rail/StateOrb.svelte';

  /** The still icon each state wears in the static tier: told apart by shape, colour confirming it. */
  const GLYPH: Record<ActivityState, OrbState> = {
    working: 'working',
    'needs-input': 'needs',
    stalled: 'stalled',
    ready: 'done',
    disconnected: 'off'
  };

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
     * (an unanswered question), `seen` is that question once the user has opened it (lit, and still), `brief` three times and then rests (it failed, or was lost).
     */
    alert?: 'hold' | 'seen' | 'brief';
    /**
     * The working light turns while true and holds still, lit where it stopped, while false. Callers pass true for a
     * working terminal (processRingFlow); undefined turns it too.
     */
    flow?: boolean;
    /**
     * Working only for the work its agent's finished turn left running (the daemon's `phase: 'background'`): the light
     * turns at a third of the speed, dimmed — work, but plainly not the live turn beside it.
     */
    background?: boolean;
    /**
     * The host has an opaque body: its background colour is `--ring-body` (kept in step with its hover and state
     * colours) and it is its own stacking context (`isolation: isolate`). The working light is then drawn behind the
     * host's content with no mask (see above).
     */
    body?: boolean;
    /**
     * In the static tier (motion.svelte.ts) the ring wears a still state icon in its corner — filling it when the host
     * is a dot — so the state reads by shape, not colour alone. Off where the host already shows that icon (the dock
     * icon's badge) and for a pane-sized ring (`still`), whose header has its own.
     */
    glyph?: boolean;
  }

  let { state, announce = true, label, tooltip = true, seen = false, still = false, alert, flow, background = false, body = false, glyph = true }: Props = $props();
  const showGlyph = $derived(glyph && !still && motion.isStatic);

  const text = $derived(label ?? ACTIVITY_STATE_LABEL[state]);
  /** The turning light, in the unmasked build: working, on a card or icon with an opaque body. */
  const light = $derived(body && state === 'working' && !still && !alert);
  /** The masked build of the same light: the ring's own ::before turns. */
  const turning = $derived(!light && state === 'working' && !still && !alert);
  const flowAttr = $derived(flow === undefined ? undefined : flow ? 'on' : 'off');
  const phase = $derived(background && state === 'working' ? 'background' : undefined);
</script>

{#if light}
  <div class="ring-light" data-flow={flowAttr} data-phase={phase} aria-hidden="true" {@attach turnInView}></div>
{/if}
<div class="state-ring" data-state={state} data-still={still || undefined} data-alert={alert} data-lit={light || undefined} data-flow={light ? undefined : flowAttr} data-phase={light ? undefined : phase} data-seen={seen && state === 'needs-input' ? '' : undefined} title={tooltip ? text : undefined} aria-hidden="true" {@attach turning && turnInView}></div>
{#if showGlyph}
  <span class="ring-glyph" data-state={state} aria-hidden="true"><StateOrb state={GLYPH[state]} flow={state === 'working'} size={12} /></span>
{/if}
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

  /* The running light, unmasked: the same conic arc on a square twice the ring's width, turned with a transform,
     drawn BEHIND the host's content (z-index -1 in the host's own stacking context) and covered by the ::after —
     a copy of the host's background, painted into the content box, so it is inset 2 px with the inner corner
     radius — leaving only the rim. The layer's own background is the working tint the ring's box-shadow draws
     elsewhere, under the arc as before. No mask, so no offscreen pass per ring per frame. */
  .ring-light {
    position: absolute;
    inset: 0;
    pointer-events: none;
    border-radius: inherit;
    overflow: hidden;
    z-index: -1;
    background: color-mix(in srgb, var(--accent-blue) 30%, transparent);
  }

  .ring-light::before {
    content: '';
    position: absolute;
    left: 50%;
    top: 50%;
    width: 200%;
    aspect-ratio: 1;
    background: conic-gradient(transparent 0 55%, var(--accent-blue) 92%, transparent);
    transform: translate(-50%, -50%);
    /* 30 frames a second on Chromium (steps), smooth elsewhere: global.css --ring-turn-timing. */
    animation: ring-spin 1.6s var(--ring-turn-timing, linear) infinite;
  }

  .ring-light::after {
    content: '';
    position: absolute;
    inset: 0;
    box-sizing: border-box;
    border-radius: inherit;
    padding: 2px;
    background-color: var(--ring-body, var(--bg-primary));
    background-clip: content-box;
  }

  /* Background work: the same light at a third of the speed, dimmed, over a fainter tint. */
  .ring-light[data-phase='background'] {
    background: color-mix(in srgb, var(--accent-blue) 18%, transparent);
  }
  .ring-light[data-phase='background']::before,
  .state-ring[data-phase='background']::before {
    animation-duration: 4.8s;
    opacity: 0.55;
  }

  /* Lit by the light: the ring's own working tint would be drawn twice. */
  .state-ring[data-lit] {
    box-shadow: none;
  }

  /* Not flowing: the light holds where it is, lit. A paused animation draws no frames; flowing again turns it on
     from that angle, never from the start. */
  .ring-light[data-flow='off']::before,
  .state-ring[data-flow='off']::before {
    animation-play-state: paused;
  }

  /* The running light where the host has no opaque body: the arc cut to the 2px edge by the ring's own mask, so it
     follows a wide card as well as a square icon. It costs an offscreen pass per ring per frame (see the script), so
     it is for hosts that cannot give a body. A transform is the compositor's to animate: the arc used to turn by
     animating a @property angle inside the gradient, which re-rastered every working ring on the main thread 60
     times a second for as long as any agent worked. */
  .state-ring[data-state='working']:not([data-still]):not([data-lit]) {
    padding: 2px;
    overflow: hidden;
    mask: linear-gradient(#000 0 0) content-box exclude, linear-gradient(#000 0 0);
  }

  .state-ring[data-state='working']:not([data-still]):not([data-lit])::before {
    content: '';
    position: absolute;
    left: 50%;
    top: 50%;
    width: 200%;
    aspect-ratio: 1;
    background: conic-gradient(transparent 0 55%, var(--accent-blue) 92%, transparent);
    transform: translate(-50%, -50%);
    animation: ring-spin 1.6s var(--ring-turn-timing, linear) infinite;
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

  .state-ring[data-alert='seen'] {
    animation: none;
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
    .state-ring[data-state='working']::before,
    .ring-light {
      display: none;
    }
    .state-ring[data-state='working']:not([data-still]):not([data-alert]) {
      padding: 0;
      mask: none;
      --ring-color: var(--accent-blue);
      box-shadow: inset 0 0 0 2px var(--ring-color);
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

  /* ── Motion tiers (motion.svelte.ts; decided by the host, MotionTierDecider.cs) ─────────────────────────────────
     Calm: everything lit, nothing moving — the working light holds where it is (a paused animation draws no frames).
     Static: no animation at all — no light, working is the solid border a stopped light leaves, an alert holds its loud
     end, and the ring wears a still state icon. */
  :global(:root[data-motion='calm']) .ring-light::before,
  :global(:root[data-motion='calm']) .state-ring::before {
    animation-play-state: paused;
  }

  :global(:root[data-motion='static']) .ring-light,
  :global(:root[data-motion='static']) .state-ring[data-state='working']::before {
    display: none;
  }

  :global(:root[data-motion='static']) .state-ring[data-state='working']:not([data-still]):not([data-alert]) {
    padding: 0;
    mask: none;
    --ring-color: var(--accent-blue);
    box-shadow: inset 0 0 0 2px var(--ring-color);
  }

  :global(:root[data-motion='static']) .state-ring[data-alert],
  :global(:root[data-motion='static']) .state-ring[data-state='needs-input'] {
    animation: none;
  }

  :global(:root[data-motion='static']) .state-ring[data-alert='hold'],
  :global(:root[data-motion='static']) .state-ring[data-state='needs-input']:not([data-seen]) {
    box-shadow: inset 0 0 0 3px var(--accent-orange);
  }

  /* In the corner of a card or icon, 3 px in; filling a dot too small to hold it beside anything. */
  .ring-glyph {
    position: absolute;
    top: clamp(0px, calc((100% - 12px) / 2), 3px);
    right: clamp(0px, calc((100% - 12px) / 2), 3px);
    width: min(12px, 100%);
    height: min(12px, 100%);
    display: grid;
    place-items: center;
    pointer-events: none;
    z-index: 6;
  }

  .ring-glyph :global(svg) {
    width: 100%;
    height: 100%;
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

<script lang="ts" module>
  /**
   * The rail's state shapes (spec v11 §7.5). Told apart by SHAPE first, colour second, so the
   * greyscale strip in the mockup reads the same as the colour one.
   *
   *   needs    filled disc with "!"        working  270° arc turning over a faint track for as long as the
   *                                            turn is open (silence past its threshold is `stalled`)
   *   stalled  dashed ring + dot           off      ring + slash
   *   unv      ring + "?"                  fail     filled rounded square with "×"
   *   exit     hollow rounded square       done     check
   *   background  the working arc, dimmed, turning slowly (an agent whose turn is over, waiting on the work it
   *            started: still work, never drawn as idle or as a live turn)
   *   running  ring + breathing dot (alive, but the daemon cannot say it is busy: a dev server, htop)
   *   unseen   solid accent dot (a tile badge only: the same mark as a To-review row's dot)
   *   idle     a small closed faint ring (an agent at its prompt: nothing owed either way)
   *   shell    a boxed prompt (a shell at its prompt; the bare prompt sign is the console's, ConsoleIcon)
   *   pending  a 4 px dot (nothing reported yet)
   */
  export type OrbState = 'needs' | 'working' | 'background' | 'running' | 'stalled' | 'off' | 'unv' | 'fail' | 'exit' | 'done' | 'unseen'
    | 'idle' | 'shell' | 'pending';
</script>

<script lang="ts">
  import { turnInView } from '$lib/utils/turn-in-view';

  interface Props {
    state: OrbState;
    /**
     * The working arc turns. Off, a working mark is a solid ring in the working colour — never a still
     * partial arc, which read as a spinner frozen mid-turn. Every caller with a live working turn passes
     * it: a turn that is open moves until its silence makes it `stalled`, which has its own mark.
     */
    flow?: boolean;
    /** The needs halo. A tree leaf only (§7.5): static on tiles and Inbox cards. */
    halo?: boolean;
    size?: number;
  }

  let { state, flow = false, halo = false, size = 12 }: Props = $props();
  const turning = $derived((flow && state === 'working') || state === 'background');
</script>

<!--
  Inline, never a <use> of a sprite: the marks drawn ON a fill ("!" and "×") take
  --on-attention, which an external symbol's inner shapes could not be given (v2's failed orb
  rendered as a blank square). The working arc's start angle stays an attribute of the inner
  circle and the whole svg turns, so the arc stays concentric with its track (§7.5).
-->
<svg
  class="orb"
  class:flow={flow && state === 'working'}
  class:halo
  data-s={state}
  width={size}
  height={size}
  viewBox="0 0 12 12"
  aria-hidden="true"
  focusable="false"
  {@attach turning && turnInView}
>
  {#if state === 'needs'}
    <circle cx="6" cy="6" r="5.75" fill="currentColor" />
    <rect class="on-fill" x="5.15" y="2.4" width="1.7" height="4.6" rx=".85" />
    <circle class="on-fill" cx="6" cy="9.05" r="1" />
  {:else if state === 'working' && flow}
    <circle cx="6" cy="6" r="4.6" fill="none" stroke="currentColor" stroke-width="1.5" opacity=".28" />
    <g class="spin">
      <circle
        cx="6" cy="6" r="4.6" fill="none" stroke="currentColor" stroke-width="1.9"
        stroke-linecap="round" stroke-dasharray="20.2 8.7" transform="rotate(-60 6 6)"
      />
    </g>
    <!-- Reduced motion: the arc stops turning and gains a centre dot, so working and idle still differ by shape. -->
    <circle class="still-dot" cx="6" cy="6" r="1.5" fill="currentColor" />
  {:else if state === 'background'}
    <!-- Its own agents still work for it: the same arc, dimmed and slow, so it reads as work and never as a live turn. -->
    <circle cx="6" cy="6" r="4.6" fill="none" stroke="currentColor" stroke-width="1.5" opacity=".2" />
    <g class="spin slow">
      <circle
        cx="6" cy="6" r="4.6" fill="none" stroke="currentColor" stroke-width="1.6" opacity=".6"
        stroke-linecap="round" stroke-dasharray="20.2 8.7" transform="rotate(-60 6 6)"
      />
    </g>
    <circle class="still-dot" cx="6" cy="6" r="1.2" fill="currentColor" opacity=".6" />
  {:else if state === 'working'}
    <circle class="solid" cx="6" cy="6" r="4.6" fill="none" stroke="currentColor" stroke-width="1.9" />
  {:else if state === 'running'}
    <circle cx="6" cy="6" r="4.6" fill="none" stroke="currentColor" stroke-width="1.5" opacity=".55" />
    <circle class="breathe" cx="6" cy="6" r="2" fill="currentColor" />
  {:else if state === 'stalled'}
    <circle cx="6" cy="6" r="4.6" fill="none" stroke="currentColor" stroke-width="1.6" stroke-dasharray="2.9 1.92" />
    <circle cx="6" cy="6" r="1.7" fill="currentColor" />
  {:else if state === 'off'}
    <circle cx="6" cy="6" r="4.6" fill="none" stroke="currentColor" stroke-width="1.5" />
    <path d="M2.4 9.6 9.6 2.4" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" />
  {:else if state === 'unv'}
    <circle cx="6" cy="6" r="4.6" fill="none" stroke="currentColor" stroke-width="1.5" />
    <path d="M4.6 4.9a1.5 1.5 0 1 1 2 1.4c-.4.2-.6.5-.6.9" fill="none" stroke="currentColor" stroke-width="1.3" stroke-linecap="round" />
    <circle cx="6" cy="8.9" r=".8" fill="currentColor" />
  {:else if state === 'fail'}
    <rect x=".75" y=".75" width="10.5" height="10.5" rx="2.75" fill="currentColor" />
    <path class="on-stroke" d="M3.9 3.9l4.2 4.2M8.1 3.9 3.9 8.1" fill="none" stroke-width="1.7" stroke-linecap="round" />
  {:else if state === 'exit'}
    <rect x="1.5" y="1.5" width="9" height="9" rx="2.5" fill="none" stroke="currentColor" stroke-width="1.5" />
  {:else if state === 'idle'}
    <circle cx="6" cy="6" r="4" fill="none" stroke="currentColor" stroke-width="1" />
  {:else if state === 'shell'}
    <rect x="1" y="1.75" width="10" height="8.5" rx="1.75" fill="none" stroke="currentColor" stroke-width="1.2" />
    <path d="M3.6 4.4 5.4 6 3.6 7.6" fill="none" stroke="currentColor" stroke-width="1.2" stroke-linecap="round" stroke-linejoin="round" />
  {:else if state === 'pending'}
    <circle cx="6" cy="6" r="2" fill="currentColor" />
  {:else if state === 'done'}
    <path d="M2.25 6.5 4.9 9.1 9.9 3.3" fill="none" stroke="currentColor" stroke-width="1.9" stroke-linecap="round" stroke-linejoin="round" />
  {:else}
    <circle cx="6" cy="6" r="3.4" fill="currentColor" />
  {/if}
</svg>

<style>
  .orb {
    flex: none;
    overflow: visible;
  }

  .orb[data-s='needs'] { color: var(--st-needs); }
  .orb[data-s='working'],
  .orb[data-s='background'],
  .orb[data-s='running'] { color: var(--st-working); }
  .orb[data-s='stalled'] { color: var(--st-stalled); }
  /* Disconnected is its own muted red-grey; an ended terminal with no verdict, and "can't verify", are muted. */
  .orb[data-s='off'] { color: var(--state-off); }
  .orb[data-s='exit'],
  .orb[data-s='unv'] { color: var(--st-off); }
  .orb[data-s='fail'] { color: var(--st-error); }
  .orb[data-s='done'] { color: var(--st-done); }
  /* Green is done and nothing else: an unseen mark is information, not success. */
  .orb[data-s='unseen'] { color: var(--intent-info); }
  .orb[data-s='idle'],
  .orb[data-s='shell'],
  .orb[data-s='pending'] { color: var(--fg-faint, var(--text-subtle)); }

  .still-dot { display: none; }
  .on-fill { fill: var(--on-attention); }
  .on-stroke { stroke: var(--on-attention); }

  /* The whole <svg> turns, not the arc's group inside it: the svg is a box the compositor can turn on its own, while a
     transform on an element INSIDE an svg is repainted on the main thread — measured in the E2E perf spec, one turning
     orb was ~30 style recalcs and layouts a second (~45 ms of main-thread work a second) for as long as it turned. The
     track is a full circle and the arc is concentric with it, so turning the box looks the same. */
  .orb.flow,
  .orb[data-s='background'] {
    transform-origin: center;
  }

  .orb.flow {
    animation: orb-spin 1.1s var(--orb-turn-timing, linear) infinite;
  }

  /* Background work turns at a third of the speed: alive, and plainly not the live turn beside it. */
  .orb[data-s='background'] {
    animation: orb-spin 3.3s var(--orb-slow-turn-timing, linear) infinite;
  }

  .breathe {
    transform-box: fill-box;
    transform-origin: center;
  }

  /* Running breathes whether or not output flows: it is the "still alive" mark, not a busy one. It breathes a few
     times when it appears and then rests at its full size: an SVG transform is repainted, not composited, and a
     rail of long-running terminals breathing forever kept the window drawing at idle. */
  .orb[data-s='running'] .breathe {
    animation: orb-breathe 2.4s ease-in-out 3;
  }

  /* Needs-you pulses long enough to be seen, then holds a still halo (a box-shadow repaints every frame). */
  .orb.halo {
    border-radius: 50%;
    box-shadow: 0 0 0 3px color-mix(in srgb, var(--st-needs) 30%, transparent);
    animation: orb-halo 1.8s ease-in-out 5;
  }

  @keyframes orb-spin {
    to { transform: rotate(360deg); }
  }

  @keyframes orb-breathe {
    0%, 100% { transform: scale(.7); opacity: .55; }
    50% { transform: scale(1.15); opacity: 1; }
  }

  @keyframes orb-halo {
    0%, 100% { box-shadow: 0 0 0 2px color-mix(in srgb, var(--st-needs) 32%, transparent); }
    50% { box-shadow: 0 0 0 5px color-mix(in srgb, var(--st-needs) 6%, transparent); }
  }

  /* One rule set stops the loops (§7.6): reduced motion and a page nobody can see. */
  @media (prefers-reduced-motion: reduce) {
    .orb.flow, .orb[data-s='background'], .orb.halo, .orb[data-s='running'] .breathe { animation: none; }
    .orb.halo { box-shadow: 0 0 0 3px color-mix(in srgb, var(--st-needs) 30%, transparent); }
    /* The arc stays (a still arc, not a closed ring) and the centre dot says "working, not moving" (Decision 4). */
    .orb.flow .still-dot, .orb[data-s='background'] .still-dot { display: inline; }
  }

  /* Motion tiers (motion.svelte.ts): calm holds the working arc where it is; static stops everything, as reduced motion
     does — the arc still, with its centre dot, so working and idle differ by shape. */
  :global(:root[data-motion='calm']) .orb.flow,
  :global(:root[data-motion='calm']) .orb[data-s='background'] { animation-play-state: paused; }
  :global(:root[data-motion='static']) .orb.flow,
  :global(:root[data-motion='static']) .orb[data-s='background'],
  :global(:root[data-motion='static']) .orb.halo,
  :global(:root[data-motion='static']) .orb[data-s='running'] .breathe { animation: none; }
  :global(:root[data-motion='static']) .orb.flow .still-dot,
  :global(:root[data-motion='static']) .orb[data-s='background'] .still-dot { display: inline; }

  :global(:root[data-dormant]) .orb.flow,
  :global(:root[data-dormant]) .orb[data-s='background'],
  :global(:root[data-dormant]) .orb.halo,
  :global(:root[data-dormant]) .orb[data-s='running'] .breathe {
    animation: none;
  }
</style>

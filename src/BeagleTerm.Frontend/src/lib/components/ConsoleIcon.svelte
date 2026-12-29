<script lang="ts">
  /**
   * The desktop's console (docs/features/cli.md), wherever it is listed or headed: a prompt sign on a tile of its own.
   * No other program wears it: a shell is a boxed prompt (WorkGlyph `terminal`, RailIcon `tty`). What the console is
   * doing is a small badge on the corner that never takes the sign's place, and nothing here moves.
   */
  import StateOrb, { type OrbState } from './rail/StateOrb.svelte';
  import type { ShellStatus } from '$lib/stores/console.svelte';
  import { consoleBadge } from '$lib/utils/console-face';

  interface Props {
    /** What it is doing, as the surface around it reads it. At rest there is no badge. */
    state?: OrbState | null;
    /** Whether the machine it points at is connected. */
    link?: ShellStatus;
    /** The tile's side: a CSS length. */
    size?: string;
  }

  let { state = null, link = 'ready', size = '16px' }: Props = $props();
  const badge = $derived(consoleBadge(state, link));
</script>

<span class="console-icon" data-testid="console-icon" data-badge={badge} style:--side={size} aria-hidden="true">
  <svg viewBox="0 0 16 16" focusable="false"><path d="M4 4.75 7.25 8 4 11.25M8.5 11.75H12" /></svg>
  {#if badge}<span class="state"><StateOrb state={badge} size={10} /></span>{/if}
</span>

<style>
  .console-icon {
    position: relative;
    flex: none;
    display: inline-grid;
    place-items: center;
    width: var(--side);
    height: var(--side);
    box-sizing: border-box;
    border-radius: 25%;
    /* The theme's own text on its own background, turned round: it stands out in both themes with no colour of its own. */
    background: var(--text-primary);
    color: var(--bg-primary);
  }

  svg {
    width: 100%;
    height: 100%;
    fill: none;
    stroke: currentColor;
    stroke-width: 1.9;
    stroke-linecap: round;
    stroke-linejoin: round;
  }

  .state {
    position: absolute;
    right: -5px;
    bottom: -5px;
    display: grid;
    padding: 1px;
    border-radius: 50%;
    background: var(--bg-secondary);
  }
</style>

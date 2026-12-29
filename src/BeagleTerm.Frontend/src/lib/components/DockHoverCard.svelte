<script lang="ts">
  /**
   * The details behind a dock card, shown on hover or keyboard focus (DockCard owns when). It is a
   * tooltip, not a dialog: nothing in it takes focus, so opening it never moves the keyboard and
   * never interrupts a drag. It is moved to `document.body` so the rail's scroll box cannot clip it,
   * and placed beside the card on the side with room (the dock is the right rail, so normally left).
   *
   * Pointer-over keeps it open (`onEnter` / `onLeave`), so the pointer can travel onto it to read a
   * long path without it vanishing under the cursor.
   */
  import ConsoleIcon from './ConsoleIcon.svelte';
  import { portal } from '$lib/actions/portal';
  import type { HoverRow } from '$lib/utils/dock-hover';
  import type { DockIdentity } from '$lib/utils/dock-identity';
  import type { ActivityState } from '$lib/utils/activity-state';
  import { whyText, whyAgeAlarming, type ActivityWhy } from '$lib/utils/activity-why';
  import { humanClock } from '$lib/stores/human-clock.svelte';

  interface Props {
    id: string;
    identity: DockIdentity;
    activity: ActivityState;
    rows: HoverRow[];
    /** The card's box in viewport coordinates, measured when the card opened. */
    anchor: { top: number; left: number; right: number; bottom: number };
    onEnter?: () => void;
    onLeave?: () => void;
    /** The daemon's answer to "is it stuck, and on what?" (ActivityWhy): the card's first line. */
    why?: ActivityWhy;
    /** The whole card is due; false while it is the brief glance (only the why-line). */
    full?: boolean;
  }

  let { id, identity, activity, rows, anchor, onEnter, onLeave, why, full = true }: Props = $props();

  // The why-line's age moves on the shared human-scale tick while the card is up.
  $effect(() => (why?.ageFrom !== undefined ? humanClock.acquire() : undefined));
  const whyLine = $derived(why ? whyText(why, humanClock.now) : null);
  const whyAlarm = $derived(whyAgeAlarming(why, humanClock.now));

  const GAP = 8;
  const WIDTH = 300;
  let height = $state(0);

  const viewW = typeof window !== 'undefined' ? window.innerWidth : 1024;
  const viewH = typeof window !== 'undefined' ? window.innerHeight : 768;

  const placement = $derived.by(() => {
    const roomLeft = anchor.left - GAP;
    const roomRight = viewW - anchor.right - GAP;
    const side: 'left' | 'right' = roomLeft >= WIDTH || roomLeft >= roomRight ? 'left' : 'right';
    const width = Math.max(200, Math.min(WIDTH, (side === 'left' ? roomLeft : roomRight) - GAP));
    const left = side === 'left' ? Math.max(GAP, anchor.left - GAP - width) : anchor.right + GAP;
    const top = Math.max(GAP, Math.min(anchor.top, viewH - height - GAP));
    return { side, width, left, top };
  });
</script>

<div
  use:portal
  {id}
  class="dock-hover"
  role="tooltip"
  data-testid="dock-hover"
  data-side={placement.side}
  data-state={activity}
  style:left="{placement.left}px"
  style:top="{placement.top}px"
  style:width="{placement.width}px"
  style:--agent-color={identity.color}
  class:agent={identity.color !== null}
  bind:offsetHeight={height}
  onpointerenter={() => onEnter?.()}
  onpointerleave={() => onLeave?.()}
>
  <div class="head">
    {#if identity.console}<ConsoleIcon size="22px" />{:else}<span class="mark" aria-hidden="true">{identity.mark}</span>{/if}
    <span class="head-text">
      <span class="lead" data-testid="dock-hover-lead">{identity.lead}</span>
      <span class="who" data-testid="dock-hover-who">{identity.who}</span>
    </span>
  </div>
  {#if whyLine}
    <p class="why" data-testid="dock-hover-why" data-level={why?.level} class:alarm={whyAlarm}>{whyLine}</p>
  {/if}
  {#if full || !whyLine}
  <dl class="rows">
    {#each rows as row (row.key)}
      <div class="row" class:attention={row.attention} data-row={row.key}>
        <dt>{row.label}</dt>
        <dd>
          <span class="value">{row.value}</span>
          {#if row.items}
            <ul>
              {#each row.items as item, i (i)}<li>{item}</li>{/each}
            </ul>
          {/if}
        </dd>
      </div>
    {/each}
  </dl>
  {/if}
</div>

<style>
  .dock-hover {
    position: fixed;
    z-index: 10000;
    box-sizing: border-box;
    padding: 8px 10px 9px;
    border-radius: 6px;
    border: 1px solid var(--border-strong, var(--border-color));
    background: var(--surface-overlay, var(--bg-secondary));
    color: var(--text-primary, inherit);
    box-shadow: 0 6px 24px -6px rgba(0, 0, 0, 0.45);
    font-size: 11px;
    line-height: 1.35;
    pointer-events: auto;
    animation: dock-hover-in 0.12s ease-out;
  }

  .dock-hover.agent {
    border-top: 3px solid var(--agent-color);
  }

  @keyframes dock-hover-in {
    from { opacity: 0; transform: translateY(2px); }
    to { opacity: 1; transform: none; }
  }

  @media (prefers-reduced-motion: reduce) {
    .dock-hover { animation: none; }
  }

  .head {
    display: flex;
    align-items: center;
    gap: 8px;
    margin-bottom: 6px;
  }

  .mark {
    flex: none;
    width: 26px;
    height: 26px;
    border-radius: 6px;
    display: grid;
    place-items: center;
    font-weight: 700;
    font-size: 12px;
    border: 1px solid var(--border-strong, var(--border-color));
    background: var(--bg-primary);
  }

  .agent .mark {
    border-color: color-mix(in srgb, var(--agent-color) 65%, transparent);
    background: color-mix(in srgb, var(--agent-color) 24%, var(--bg-primary));
  }

  .head-text {
    display: flex;
    flex-direction: column;
    min-width: 0;
  }

  .lead {
    font-size: 12px;
    font-weight: 600;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .who {
    font-size: 10px;
    color: var(--text-muted, inherit);
  }

  .why {
    margin: 0 0 6px;
    font-size: 11px;
    overflow-wrap: anywhere;
  }

  .why[data-level='needs-you'],
  .why.alarm {
    color: var(--accent-yellow, var(--accent-orange, inherit));
  }

  .rows {
    margin: 0;
    display: grid;
    gap: 3px;
  }

  .row {
    display: grid;
    grid-template-columns: 64px 1fr;
    gap: 8px;
  }

  dt {
    color: var(--text-muted, inherit);
    font-size: 10px;
    padding-top: 1px;
  }

  dd {
    margin: 0;
    min-width: 0;
    overflow-wrap: anywhere;
  }

  .row[data-row='cwd'] dd,
  .row[data-row='last'] dd,
  .row[data-row='waiting'] dd {
    font-family: var(--font-mono, monospace);
    font-size: 10px;
  }

  .row.attention .value {
    color: var(--accent-yellow, var(--accent-orange, inherit));
  }

  ul {
    margin: 2px 0 0;
    padding-left: 14px;
  }
</style>

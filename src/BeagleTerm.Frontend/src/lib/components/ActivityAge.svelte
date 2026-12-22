<script lang="ts">
  /**
   * How long since the terminal last showed a sign of life ("now", "40s", "3m", "1h 5m") — the cheap "is it alive?"
   * cue on a card or a row, instead of motion. The daemon decides what counts as activity and when the silence
   * means it may be stuck (`ActivityWhy`: `ageFrom`, `quietAfterMs`); this formats the age on the one shared
   * human-scale tick and turns amber past the daemon's threshold. Nothing is shown without a time to measure from.
   */
  import { humanClock } from '$lib/stores/human-clock.svelte';
  import { whyAge, whyAgeAlarming, whyText, type ActivityWhy } from '$lib/utils/activity-why';

  interface Props {
    why: ActivityWhy | undefined;
    /** Give the full why-line as the native tooltip too (a row with no hover card of its own). */
    titled?: boolean;
  }

  let { why, titled = false }: Props = $props();

  $effect(() => (why?.ageFrom !== undefined ? humanClock.acquire() : undefined));
  // "now" while the daemon says it is active (no time is sent then); else the age from the daemon's time.
  const age = $derived(whyAge(why, humanClock.now) ?? null);
  const alarm = $derived(whyAgeAlarming(why, humanClock.now));
</script>

{#if age !== null}
  <span
    class="activity-age"
    class:alarm
    data-testid="activity-age"
    data-alarm={alarm ? '' : undefined}
    title={titled && why ? whyText(why, humanClock.now) : undefined}
  >{age}</span>
{/if}

<style>
  .activity-age {
    flex: none;
    font-size: calc(10 * var(--px));
    font-variant-numeric: tabular-nums;
    color: var(--fg-muted, var(--text-muted, inherit));
    white-space: nowrap;
  }

  .activity-age.alarm {
    color: var(--accent-yellow, var(--accent-orange, inherit));
  }
</style>

<script lang="ts">
  /**
   * What a move of the backlog would do, before it is made: the item's place, then its own time, what gets later, and what gets
   * earlier, each with its project. Nothing has changed while this shows.
   */
  import { MAY_NOT_MOVE, NOT_ASKED, planAccess } from '$lib/stores/plan-access.svelte';
  import { count } from '$lib/utils/formats.svelte';
  import { placeChange, type MoveEffect } from '$lib/utils/plan-days';
  import type { GoalMoveLine } from '$lib/utils/plan-goals';
  import { shownOf } from '$lib/utils/plan-overview';

  interface Props {
    /** The item's title, known before the daemon has answered. */
    title: string;
    /** Null while the daemon works it out. */
    effect: MoveEffect | null;
    /** What it does to the days of the user's goals. */
    goals?: GoalMoveLine[];
    /** The effect is that of the place asked for last, and the move is not on its way yet. */
    ready: boolean;
    applying: boolean;
    /** False: this device may look at a move and not make it. */
    mayMove: boolean;
    onApply: () => void;
    onCancel: () => void;
  }
  let { title, effect, goals = [], ready, applying, mayMove, onApply, onCancel }: Props = $props();

  const MOST = 5;
  let all = $state(false);
  const rows = $derived(shownOf(effect?.rows ?? [], all, MOST));
</script>

<section class="effect" aria-label="What this move changes" data-testid="move-effect">
  <div class="head">
    <p class="what" role="status">
      <b>{title}</b>{effect ? `: ${placeChange(effect)}. ` : '. '}<span class="summary">{effect ? effect.summary : 'Working out what this changes'}</span>
    </p>
    <div class="acts">
      {#if mayMove}<button type="button" class="plan-btn primary" aria-disabled={!ready} data-testid="move-apply" onclick={() => { if (ready) onApply(); }}>{applying ? 'Moving' : 'Use this order'}</button>
      {:else}<p class="elsewhere" data-testid="move-elsewhere">{planAccess.isRefused ? MAY_NOT_MOVE : NOT_ASKED}</p>{/if}
      <button type="button" class="plan-btn" data-testid="move-cancel" onclick={onCancel}>Cancel</button>
    </div>
  </div>
  {#if effect}
    {#if goals.length > 0}<ul class="goals" aria-label="What it does to your goals" data-testid="move-goals">{#each goals as g (g.id)}<li data-tone={g.tone === 'trouble' ? 'trouble' : undefined}>{g.text}</li>{/each}</ul>{/if}
    <table>
      <thead><tr><th scope="col">What changes</th><th scope="col">Done before</th><th scope="col">Done after</th><th scope="col">Change</th></tr></thead>
      <tbody>
        {#each rows.shown as r (r.id)}
          <tr class:moved={r.moved} data-effect={r.effect}>
            <th scope="row"><b>{r.project}</b> {r.title}</th><td>{r.before}</td><td>{r.after}</td><td data-tone={r.effect === 'later' ? 'trouble' : undefined}>{r.change}</td>
          </tr>
        {/each}
      </tbody>
    </table>
    {#if rows.hidden.length > 0}<button type="button" class="plan-link" onclick={() => { all = true; }}>Show the {count(rows.hidden.length)} other changes</button>{/if}
    <p class="kept">Running work and reserved starts stay where they are.{mayMove ? ' You can undo this afterwards.' : ''}</p>
  {/if}
</section>

<style>
  /* Stays in sight with the row it is about, wherever in the line that is. */
  .effect {
    position: sticky; top: -14px; z-index: 4; max-height: 46vh; overflow: auto; margin: 0 0 14px; padding: 10px 12px;
    border: 1px solid var(--accent); border-radius: 8px; background: var(--surface-raised);
    /* A gap in the page's colour: a row scrolled half under it ran into its last line. */
    box-shadow: 0 10px 0 var(--surface-base);
  }
  .head { display: flex; flex-wrap: wrap; align-items: flex-start; justify-content: space-between; gap: 8px 14px; }
  .what { flex: 1 1 22em; margin: 0; min-width: 0; line-height: 1.45; overflow-wrap: anywhere; }
  .acts { display: flex; flex-wrap: wrap; align-items: center; gap: 8px; }
  .elsewhere { margin: 0; line-height: 1.35; }
  .acts [aria-disabled='true'] { background: var(--surface-hover); border-color: var(--border-strong); color: var(--text-muted); cursor: default; }
  .goals { display: grid; gap: 3px; margin: 8px 0 0; padding: 0; list-style: none; line-height: 1.4; overflow-wrap: anywhere; }
  table { width: 100%; margin-top: 8px; border-collapse: collapse; font-size: 0.9em; }
  th, td { padding: 4px 10px 4px 0; border-top: 1px solid var(--border); text-align: left; vertical-align: top; font-weight: 400; overflow-wrap: anywhere; }
  thead th { border-top: 0; color: var(--text-muted); font-size: 0.92em; }
  tbody th { width: 40%; }
  .moved th, .moved td { background: var(--surface-selected); }
  .kept { margin: 8px 0 0; font-size: 0.86em; color: var(--text-muted); }

  @container plan-page (max-width: 53em) {
    /* The line above says it; a table of four columns has no room. */
    thead { position: absolute; width: 1px; height: 1px; overflow: hidden; clip-path: inset(50%); }
    tr { display: flex; flex-wrap: wrap; gap: 0 10px; padding: 4px 6px; border-top: 1px solid var(--border); }
    .moved { background: var(--surface-selected); }
    th, td { padding: 0; border: 0; }
    tbody th { width: 100%; }
    td:nth-child(2) { display: none; }
  }
</style>

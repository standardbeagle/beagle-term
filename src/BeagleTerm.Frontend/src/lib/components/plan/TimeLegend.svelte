<script lang="ts">
  /** What the bars of a page mean. Name the kinds the page can draw. */
  import type { BarKind } from '$lib/utils/plan-time';
  import TimeBar from './TimeBar.svelte';

  interface Props { kinds?: readonly BarKind[] }
  let { kinds = ['running', 'planned', 'could', 'you'] }: Props = $props();

  const WORDS: Record<BarKind, string> = {
    running: 'Running', planned: 'Planned', could: 'Could take until here (8 of 10 earlier pieces were done by then)', you: 'Waiting for you',
    reserved: 'Reserved start', away: 'Machine or account away', before: 'Before the change'
  };
</script>

<ul>
  {#each kinds as kind (kind)}<li><TimeBar {kind} />{WORDS[kind]}</li>{/each}
</ul>

<style>
  ul { display: flex; flex-wrap: wrap; gap: 0 16px; margin: 0 0 8px; padding: 0; list-style: none; font-size: 0.82em; color: var(--text-muted); }
  li { display: inline-flex; align-items: center; gap: 6px; }
</style>

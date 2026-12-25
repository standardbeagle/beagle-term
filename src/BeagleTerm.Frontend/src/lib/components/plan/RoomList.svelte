<script lang="ts">
  /** How much is free on each machine, or left in each account: a bar, and the same in words. */
  import type { RoomWords } from '$lib/utils/plan-overview';

  interface Props { /** `machineRoom` or `accountRoom`. */ rows: RoomWords[]; label: string }
  let { rows, label }: Props = $props();
</script>

<ul aria-label={label}>
  {#each rows as r, i (`${r.name} ${i}`)}
    <li class:old={r.old}>
      <span class="name" title={r.name}>{r.name}</span>
      {#if r.pct === null}
        <span class="words wide">{r.text}</span>
      {:else}
        <span class="bar" aria-hidden="true"><i class:short={r.warn !== null} style:width={`${r.pct}%`}></i></span>
        <span class="words">{r.text}</span>
        {#if r.warn}<b class="warn" data-tone="trouble">{r.warn}</b>{/if}
      {/if}
    </li>
  {/each}
</ul>

<style>
  ul { margin: 0; padding: 0; list-style: none; font-size: 0.88em; }
  li { display: grid; grid-template-columns: 8em minmax(3em, 1fr); align-items: center; gap: 0 9px; min-height: 25px; padding: 2px 0; }
  .name { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .bar { height: 8px; border-radius: 2px; background: var(--surface-hover); overflow: hidden; }
  .bar i { display: block; height: 100%; border-radius: 2px; background: var(--intent-success); }
  .bar i.short { background: var(--plan-trouble); }
  .old .bar { opacity: 0.55; }
  .words, .warn { grid-column: 2; color: var(--text-muted); line-height: 1.3; overflow-wrap: anywhere; }
  .words.wide { grid-row: 1; }
  .warn { color: var(--tx-trouble); font-weight: 650; }
</style>

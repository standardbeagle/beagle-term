<script lang="ts">
  /** The mark of an item of the backlog: a full circle runs, a square is ready to run, a hollow circle is entered. */
  import type { WorkPart } from '$lib/utils/work-list';
  interface Props { part: WorkPart }
  let { part }: Props = $props();
</script>

<i data-part={part} aria-hidden="true"></i>

<style>
  i { flex: none; display: inline-block; box-sizing: border-box; width: 10px; height: 10px; border: 1.5px solid var(--text-muted); border-radius: 50%; }
  [data-part='running'] { background: var(--plan-work); border-color: var(--plan-work); }
  [data-part='ready'] { background: var(--intent-success); border-color: var(--intent-success); border-radius: 2px; }
  [data-part='finished'] { background: var(--text-muted); }
  [data-part='failed'] { border-color: var(--plan-trouble); background: var(--plan-trouble); border-radius: 1px; transform: rotate(45deg); }
</style>

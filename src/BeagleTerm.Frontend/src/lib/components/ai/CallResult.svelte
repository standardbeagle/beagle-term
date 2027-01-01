<script lang="ts">
  /** What stands under the row of an agent's call: what its command printed, the lines its edit changed, the plan it handed over. */
  import { showControls } from '$lib/utils/control-marks';
  import { stripAnsi } from '$lib/utils/claude-pty';
  import { count } from '$lib/utils/formats.svelte';
  import { changeBetween } from '$lib/utils/proposed-change';
  import { linesOf } from '$lib/utils/tool-call';
  import type { AcpCallResult } from '$lib/stores/acp-call-results.svelte';
  import LongText from './LongText.svelte';
  import PlanCard from './PlanCard.svelte';
  import ProposedChange from './ProposedChange.svelte';

  let { result }: { result: AcpCallResult } = $props();

  const output = $derived(result.output === undefined ? [] : linesOf(stripAnsi(result.output.replace(/\r\n/g, '\n'))).map(showControls));
</script>

<div class="call-result" data-testid="call-result">
  {#if result.plan}
    <PlanCard plan={result.plan.text} />
    {#if result.plan.cut}<p class="note">The plan goes on: this is its beginning.</p>{/if}
  {/if}
  {#each result.changes as { path, before, after, cut }, i (i)}
    <div class="path">{showControls(path)}</div>
    <!-- Its host kept the lines around the change, so their numbers are not known. -->
    <ProposedChange change={changeBetween(before, after, before === null ? 'New file' : '', false)} />
    {#if cut}<p class="note">The change goes on: this is its beginning.</p>{/if}
  {/each}
  {#if output.length > 0}
    <LongText lines={output} label="Output" />
    {#if result.omitted > 0}<p class="note">{count(result.omitted)} characters left out of the middle.</p>{/if}
  {/if}
</div>

<style>
  .call-result { display: grid; gap: 0.3rem; min-width: 0; padding: 0.2rem 0; }
  .path { font-family: var(--font-mono); overflow-wrap: anywhere; }
  .note { margin: 0; color: var(--text-muted); font-style: italic; }
</style>

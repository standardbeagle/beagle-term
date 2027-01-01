<script lang="ts">
  /**
   * A plan an agent hands over, whole and as the formatted text it is: on the card that asks about it, and in the chat
   * afterwards. Where formatting would leave some of it out, it is shown as it was written. One that came after the user asked for a change says what is different.
   */
  import { showControls } from '$lib/utils/control-marks';
  // marked + KaTeX load on first use, not at app start; until then the plan is there as plain text.
  import { markdownRenderer } from '$lib/utils/markdown-renderer.svelte';
  import { changeBetween } from '$lib/utils/proposed-change';
  import ProposedChange from './ProposedChange.svelte';

  /** `before`: the version it replaces. */
  let { plan, before }: { plan: string; before?: string } = $props();

  const text = $derived(showControls(plan));
  const change = $derived(before !== undefined && before !== plan ? changeBetween(before, plan) : null);

  const formatted = $derived(markdownRenderer.renderPlan?.(text) ?? null);

  void markdownRenderer.ensure();
</script>

<div class="plan" data-testid="plan">
  {#if change}
    <details open data-testid="plan-change">
      <summary>What changed since the last version</summary>
      <ProposedChange {change} />
    </details>
  {:else if before !== undefined}
    <p class="same">The same as the last version.</p>
  {/if}
  {#if !plan.trim()}
    <p class="same" data-testid="plan-missing">The agent handed over no text of its plan.</p>
  {:else if formatted !== null}
    <!-- The strict renderer: no HTML of the agent's own, and nothing loaded from elsewhere. -->
    <div class="text">{@html formatted}</div>
  {:else}
    <div class="text as-written" data-testid="plan-as-written">{text}</div>
  {/if}
</div>

<style>
  .plan { min-width: 0; font-size: 0.95em; line-height: 1.5; color: var(--text-primary); overflow-wrap: anywhere; }
  .as-written { white-space: pre-wrap; }
  .text :global(:first-child) { margin-top: 0; }
  .text :global(pre) { overflow-x: auto; }
  /* The app's reset leaves no room for the numbers, and the card would cut them off. */
  .text :global(:is(ol, ul)) { padding-left: 1.8em; }
  details { margin-bottom: 0.8rem; }
  summary { cursor: pointer; font-size: 0.9em; color: var(--text-muted); }
  .same { margin: 0 0 0.6rem; font-size: 0.9em; color: var(--text-muted); }
</style>

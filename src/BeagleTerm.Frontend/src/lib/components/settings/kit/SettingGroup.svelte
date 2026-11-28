<!--
  A titled group of settings rows. Groups are the page's outline: a heading per group, so a screen
  reader's heading list and a sighted scan find the same structure.
-->
<script lang="ts">
  import type { Snippet } from 'svelte';

  interface Props {
    title: string;
    description?: string | Snippet;
    /** Group-wide actions (e.g. "Reset all"), shown beside the heading. */
    actions?: Snippet;
    children: Snippet;
  }

  let { title, description, actions, children }: Props = $props();
  const id = $props.id();
</script>

<section class="group" aria-labelledby="{id}-title">
  <header class="group-head">
    <h3 id="{id}-title">{title}</h3>
    {#if actions}<div class="group-actions">{@render actions()}</div>{/if}
  </header>
  {#if description}
    <div class="group-desc">
      {#if typeof description === 'string'}{description}{:else}{@render description()}{/if}
    </div>
  {/if}
  <div class="group-body">{@render children()}</div>
</section>

<style>
  .group { margin-bottom: 28px; }
  .group-head {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: 12px;
    padding-bottom: 6px;
    border-bottom: 1px solid var(--border);
    margin-bottom: 4px;
  }
  h3 {
    margin: 0;
    font-size: 0.8em;
    font-weight: 600;
    text-transform: uppercase;
    letter-spacing: 0.05em;
    color: var(--text-subtle);
  }
  .group-actions { display: flex; gap: 6px; }
  .group-desc {
    font-size: 0.85em;
    color: var(--text-subtle);
    line-height: 1.45;
    margin: 8px 0 4px;
  }
</style>

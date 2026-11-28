<!--
  A choice whose options each need a sentence of explanation: native radios stacked, each with
  its hint. Native inputs already give the arrow-key radio behaviour and screen-reader semantics.
-->
<script module lang="ts">
import type { Snippet } from 'svelte';
export interface RadioOption<V> {
  value: V;
  label: string | Snippet;
  hint?: string | Snippet;
}


</script>

<script lang="ts" generics="V extends string">

  interface Props {
    options: readonly RadioOption<V>[];
    value: V;
    onChange: (value: V) => void;
    labelledBy?: string;
    describedBy?: string;
    label?: string;
  }

  let { options, value, onChange, labelledBy, describedBy, label }: Props = $props();
  const name = $props.id();
</script>

<div class="radio-list" role="radiogroup" aria-labelledby={labelledBy} aria-describedby={describedBy}
  aria-label={labelledBy ? undefined : label}>
  {#each options as o (o.value)}
    <label class="option" class:selected={o.value === value}>
      <input type="radio" {name} value={o.value} checked={o.value === value} onchange={() => onChange(o.value)} />
      <span class="text">
        <span class="opt-label">{#if typeof o.label === 'string'}{o.label}{:else}{@render o.label()}{/if}</span>
        {#if o.hint}
          <span class="hint">{#if typeof o.hint === 'string'}{o.hint}{:else}{@render o.hint()}{/if}</span>
        {/if}
      </span>
    </label>
  {/each}
</div>

<style>
  .radio-list { display: flex; flex-direction: column; gap: 4px; }
  .option {
    display: flex;
    align-items: flex-start;
    gap: 10px;
    padding: 6px 8px;
    border-radius: 5px;
    cursor: pointer;
    font-size: 0.9em;
    color: var(--text-primary);
  }
  .option:hover { background-color: var(--bg-hover); }
  .option input { accent-color: var(--accent); margin-top: 3px; flex-shrink: 0; }
  .text { display: flex; flex-direction: column; gap: 2px; }
  .hint { font-size: 0.86em; color: var(--text-subtle); line-height: 1.4; }
</style>

<!--
  One field in an item editor: a visible label above the input (never a placeholder standing in
  for one), an optional hint, and the error in place of the hint when there is one. The ids are
  handed to the input snippet, so `aria-describedby` / `aria-invalid` are never forgotten.
-->
<script module lang="ts">
export interface FieldIds {
  id: string;
  describedBy: string | undefined;
  invalid: boolean;
}


</script>

<script lang="ts">
  import type { Snippet } from 'svelte';

  interface Props {
    label: string;
    hint?: string | Snippet;
    error?: string | null;
    /** A non-blocking note ("You have not connected to this host"). */
    warning?: string | null;
    optional?: boolean;
    /** Render the label as a group legend (for checkbox / radio sets) instead of a <label for>. */
    group?: boolean;
    children: Snippet<[FieldIds]>;
  }

  let { label, hint, error = null, warning = null, optional = false, group = false, children }: Props = $props();
  const id = $props.id();
  const ids: FieldIds = $derived({
    id: `${id}-input`,
    describedBy: error || warning || hint ? `${id}-note` : undefined,
    invalid: !!error,
  });
</script>

{#if group}
  <fieldset class="field" aria-describedby={ids.describedBy}>
    <legend class="field-label">{label}{#if optional}<span class="optional">{' '}(optional)</span>{/if}</legend>
    {@render children(ids)}
    {@render note()}
  </fieldset>
{:else}
  <div class="field">
    <label class="field-label" for={ids.id}>{label}{#if optional}<span class="optional">{' '}(optional)</span>{/if}</label>
    {@render children(ids)}
    {@render note()}
  </div>
{/if}

{#snippet note()}
  {#if error}
    <div class="sk-error" id={ids.describedBy} role="alert">{error}</div>
  {:else if warning}
    <div class="sk-warn" id={ids.describedBy}>{warning}</div>
  {:else if hint}
    <div class="sk-hint" id={ids.describedBy}>{#if typeof hint === 'string'}{hint}{:else}{@render hint()}{/if}</div>
  {/if}
{/snippet}

<style>
  .field {
    display: flex;
    flex-direction: column;
    gap: 4px;
    margin: 0 0 14px;
    padding: 0;
    border: none;
    min-width: 0;
  }
  .field-label { font-size: 0.86em; font-weight: 600; color: var(--text-primary); padding: 0; }
  .optional { font-weight: 400; color: var(--text-subtle); }
</style>

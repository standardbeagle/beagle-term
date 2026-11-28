<!--
  One setting: what it is on the left, its control on the right, the same on every page.

  - The label names the control (`aria-labelledby`) and the description describes it
    (`aria-describedby`), handed to the control snippet so no page wires ids by hand.
  - A setting changed from its default carries the marker rule and a reset button, wherever it
    lives — built-in or contributed — so "what did I change?" has one answer across the screen.
  - `stacked` puts a wide control (a list, a text area, a preview) under the text instead.
-->
<script module lang="ts">
export interface RowIds {
  /** Id of the label element: pass as `aria-labelledby`. */
  labelId: string;
  /** Id of the description element (or undefined when there is none): `aria-describedby`. */
  describedBy: string | undefined;
  /** A fresh id for the control itself, for a `<label for>`. */
  controlId: string;
}


</script>

<script lang="ts">
  import type { Snippet } from 'svelte';

  interface Props {
    label: string;
    description?: string | Snippet;
    /** Changed from the default: shows the marker and, with `onReset`, the reset button. */
    modified?: boolean;
    onReset?: () => void;
    /** What reset goes back to, for its tooltip ("Bottom"). */
    defaultText?: string;
    stacked?: boolean;
    /** An identifier shown small beside the label (a contributed setting's id). */
    tag?: string;
    control: Snippet<[RowIds]>;
    /** Extra content under the control: a validation message, a per-value explanation. */
    footer?: Snippet;
  }

  let { label, description, modified = false, onReset, defaultText, stacked = false, tag, control, footer }: Props = $props();
  const id = $props.id();
  const ids: RowIds = $derived({
    labelId: `${id}-label`,
    describedBy: description ? `${id}-desc` : undefined,
    controlId: `${id}-control`,
  });
</script>

<div class="row" class:stacked class:modified>
  <div class="text">
    <div class="label-line">
      <span class="label" id={ids.labelId}>{label}</span>
      {#if tag}<code class="tag">{tag}</code>{/if}
      {#if modified && onReset}
        <button
          type="button"
          class="reset"
          onclick={onReset}
          title={defaultText ? `Reset to default (${defaultText})` : 'Reset to default'}
          aria-label="Reset {label} to default{defaultText ? ` (${defaultText})` : ''}"
        >↺ <span>Reset</span></button>
      {/if}
    </div>
    {#if description}
      <div class="desc" id={ids.describedBy}>
        {#if typeof description === 'string'}{description}{:else}{@render description()}{/if}
      </div>
    {/if}
  </div>
  <div class="control">
    {@render control(ids)}
    {#if footer}<div class="footer">{@render footer()}</div>{/if}
  </div>
</div>

<style>
  /* The left rule is present on every row so changing a value never shifts the layout; it is
     coloured only when the value differs from the default (VS Code's modified marker). */
  .row {
    display: grid;
    grid-template-columns: minmax(0, 1fr) minmax(0, auto);
    gap: 6px 24px;
    align-items: start;
    padding: 12px 0 12px 12px;
    border-left: 2px solid transparent;
    border-bottom: 1px solid color-mix(in srgb, var(--border) 50%, transparent);
  }
  .row:last-child { border-bottom: none; }
  .row.modified { border-left-color: var(--accent); }
  .row.stacked { grid-template-columns: minmax(0, 1fr); }
  .control { display: flex; flex-direction: column; align-items: flex-end; gap: 6px; min-width: 0; }
  .row.stacked .control { align-items: stretch; }
  /* Narrow dialog: one column, control under the text, left-aligned. */
  @container settings-body (max-width: 560px) {
    .row { grid-template-columns: minmax(0, 1fr); }
    .control { align-items: flex-start; }
  }
  .label-line { display: flex; align-items: baseline; flex-wrap: wrap; gap: 8px; }
  .label { font-size: 0.95em; font-weight: 600; color: var(--text-primary); }
  .tag { font-size: 0.72em; color: var(--text-subtle); }
  .desc { margin-top: 3px; font-size: 0.85em; color: var(--text-subtle); line-height: 1.45; }
  .reset {
    background: transparent;
    border: 1px solid transparent;
    border-radius: 4px;
    color: var(--accent);
    font-size: 0.78em;
    cursor: pointer;
    padding: 0 5px;
  }
  .reset:hover, .reset:focus-visible { border-color: var(--border); }
  .footer { font-size: 0.85em; max-width: 24rem; text-align: left; }
</style>

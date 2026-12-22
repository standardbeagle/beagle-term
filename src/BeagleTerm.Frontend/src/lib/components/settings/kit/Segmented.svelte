<!--
  A short single choice (2–5 options) as one row of buttons, following the WAI-ARIA radio group
  pattern: one tab stop for the group, arrow keys move AND select, Home/End jump. The old
  segmented buttons were a tab stop each and ignored the arrow keys.
  Past five options use a <select>: a row that wraps stops reading as one choice.
-->
<script module lang="ts">
export interface SegmentOption<V> {
  value: V;
  label: string;
  /** Shown as the option's tooltip. */
  description?: string;
}


</script>

<script lang="ts" generics="V extends string">
  interface Props {
    options: readonly SegmentOption<V>[];
    value: V;
    onChange: (value: V) => void;
    labelledBy?: string;
    describedBy?: string;
    /** Used when there is no visible label to point at. */
    label?: string;
  }

  let { options, value, onChange, labelledBy, describedBy, label }: Props = $props();
  let groupEl: HTMLDivElement | undefined = $state();

  function move(event: KeyboardEvent) {
    const at = Math.max(0, options.findIndex((o) => o.value === value));
    const last = options.length - 1;
    const next =
      event.key === 'ArrowRight' || event.key === 'ArrowDown' ? (at === last ? 0 : at + 1)
      : event.key === 'ArrowLeft' || event.key === 'ArrowUp' ? (at === 0 ? last : at - 1)
      : event.key === 'Home' ? 0
      : event.key === 'End' ? last
      : -1;
    if (next < 0) return;
    event.preventDefault();
    onChange(options[next].value);
    groupEl?.querySelectorAll<HTMLButtonElement>('button')[next]?.focus();
  }
</script>

<div
  class="segmented"
  role="radiogroup"
  aria-labelledby={labelledBy}
  aria-describedby={describedBy}
  aria-label={labelledBy ? undefined : label}
  bind:this={groupEl}
  onkeydown={move}
  tabindex="-1"
>
  {#each options as o (o.value)}
    {@const selected = o.value === value}
    <button
      type="button"
      role="radio"
      aria-checked={selected}
      class:selected
      tabindex={selected || (!options.some((x) => x.value === value) && o === options[0]) ? 0 : -1}
      title={o.description}
      onclick={() => onChange(o.value)}
    >{o.label}</button>
  {/each}
</div>

<style>
  .segmented {
    display: inline-flex;
    flex-wrap: wrap;
    max-width: 100%;
    border: 1px solid var(--border);
    border-radius: 6px;
    overflow: hidden;
  }
  .segmented:focus { outline: none; }
  button {
    padding: 5px 14px;
    background: transparent;
    border: none;
    color: var(--text-primary);
    font: inherit;
    font-size: 0.88em;
    cursor: pointer;
  }
  button + button { border-left: 1px solid var(--border); }
  button:hover { background-color: var(--bg-hover); }
  button:focus-visible { outline: 2px solid var(--accent); outline-offset: -2px; }
  button.selected { background-color: var(--accent); color: var(--text-on-accent); }
</style>

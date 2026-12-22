<!--
  An on/off setting. A switch, not an "Off | On" segmented pair: a pair reads as two equal
  choices and makes the user work out which half is lit; a switch is one thing with a state.
  Takes effect immediately, like every built-in setting (no Save for scalar settings).
-->
<script lang="ts">
  interface Props {
    checked: boolean;
    onChange: (checked: boolean) => void;
    labelledBy?: string;
    describedBy?: string;
    label?: string;
    /** The state is said beside it already: the switch alone. */
    bare?: boolean;
  }

  let { checked, onChange, labelledBy, describedBy, label, bare = false }: Props = $props();
</script>

<button
  type="button"
  role="switch"
  class="switch"
  aria-checked={checked}
  aria-labelledby={labelledBy}
  aria-describedby={describedBy}
  aria-label={labelledBy ? undefined : label}
  onclick={() => onChange(!checked)}
>
  <span class="track" aria-hidden="true"><span class="thumb"></span></span>
  {#if !bare}<span class="state" aria-hidden="true">{checked ? 'On' : 'Off'}</span>{/if}
</button>

<style>
  .switch {
    display: inline-flex;
    align-items: center;
    gap: 8px;
    background: transparent;
    border: none;
    padding: 2px;
    cursor: pointer;
    color: var(--text-muted);
    font: inherit;
    font-size: 0.85em;
    flex-shrink: 0;
  }
  .switch:focus-visible { outline: 2px solid var(--accent); outline-offset: 2px; border-radius: 999px; }
  .track {
    position: relative;
    width: 34px;
    height: 18px;
    border-radius: 999px;
    background-color: var(--surface-base);
    border: 1px solid var(--border-strong, var(--border));
    transition: background-color 120ms;
  }
  .thumb {
    position: absolute;
    top: 2px;
    left: 2px;
    width: 12px;
    height: 12px;
    border-radius: 50%;
    background-color: var(--text-muted);
    transition: transform 120ms;
  }
  .switch[aria-checked='true'] .track { background-color: var(--accent); border-color: var(--accent); }
  .switch[aria-checked='true'] .thumb { transform: translateX(16px); background-color: var(--text-on-accent); }
  .switch[aria-checked='true'] .state { color: var(--text-primary); }
  .state { min-width: 2em; text-align: left; }
  @media (prefers-reduced-motion: reduce) { .track, .thumb { transition: none; } }
</style>

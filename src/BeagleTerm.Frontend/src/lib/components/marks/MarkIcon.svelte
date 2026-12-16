<script lang="ts" module>
  /** What a terminal's small marks are about: one shape per kind, the same in every view. */
  export type MarkKind = 'question' | 'message' | 'cpu' | 'memory';
</script>

<script lang="ts">
  /**
   * The icons of a terminal's marks, drawn on a 12-unit grid with solid shapes so they read at 11–12px: a question in a
   * speech bubble, an envelope, a chip with its pins, a memory module. `currentColor`; `--mark-cut` is what shows
   * through (the surface the mark sits on).
   */
  interface Props {
    kind: MarkKind;
    size?: number;
  }
  let { kind, size = 12 }: Props = $props();
</script>

<svg width={size} height={size} viewBox="0 0 12 12" aria-hidden="true" focusable="false" data-mark-icon={kind}>
  {#if kind === 'question'}
    <path d="M2 .75h8A1.25 1.25 0 0 1 11.25 2v6A1.25 1.25 0 0 1 10 9.25H6.5L3.75 11.5V9.25H2A1.25 1.25 0 0 1 .75 8V2A1.25 1.25 0 0 1 2 .75z" fill="currentColor" />
    <path d="M4.4 3.6a1.65 1.65 0 1 1 2.4 1.5c-.55.3-.8.55-.8 1.05" fill="none" class="cut" stroke-width="1.3" stroke-linecap="round" />
    <circle cx="6" cy="7.75" r=".75" class="cut-fill" />
  {:else if kind === 'message'}
    <rect x=".5" y="2" width="11" height="8" rx="1.25" fill="currentColor" />
    <path d="M1.75 3.5 6 6.75l4.25-3.25" fill="none" class="cut" stroke-width="1.2" stroke-linecap="round" stroke-linejoin="round" />
  {:else if kind === 'cpu'}
    <path d="M4 .75v2M6 .75v2M8 .75v2M4 9.25v2M6 9.25v2M8 9.25v2M.75 4h2M.75 6h2M.75 8h2M9.25 4h2M9.25 6h2M9.25 8h2" stroke="currentColor" stroke-width="1" />
    <rect x="2.5" y="2.5" width="7" height="7" rx="1" fill="currentColor" />
    <rect x="4.5" y="4.5" width="3" height="3" class="cut-fill" />
  {:else}
    <path d="M.75 3h10.5v5H.75z" fill="currentColor" />
    <path d="M2.5 8v2M4.5 8v2M7.5 8v2M9.5 8v2" stroke="currentColor" stroke-width="1" />
    <path d="M2.5 4.5v2M4.8 4.5v2M7.2 4.5v2M9.5 4.5v2" class="cut" stroke-width="1" />
  {/if}
</svg>

<style>
  svg { flex: none; display: block; }
  .cut { stroke: var(--mark-cut, var(--surface-overlay)); }
  .cut-fill { fill: var(--mark-cut, var(--surface-overlay)); }
</style>

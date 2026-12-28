<script lang="ts">
  /** The look of one stretch of time, for a lane (placed by `left` / `width`) and for the legend. */
  import type { BarKind } from '$lib/utils/plan-time';
  interface Props { kind: BarKind; left?: number; width?: number; goesOn?: boolean; label?: string }
  let { kind, left, width, goesOn = false, label }: Props = $props();
</script>

<span class="hit" class:sample={left === undefined} style:left={left === undefined ? undefined : `${left}%`} style:width={width === undefined ? undefined : `${width}%`} title={label}>
  <i data-kind={kind} class:goes-on={goesOn}></i>
</span>

<style>
  /* As high as the lane, so the pointer finds a thin bar. */
  .hit { position: absolute; top: 0; bottom: 0; min-width: 3px; }
  .hit.sample { position: relative; display: inline-block; flex: none; width: 20px; height: 22px; }
  i { position: absolute; left: 0; right: 0; top: 5px; height: 12px; border-radius: 2px; }
  [data-kind='running'] { background: var(--plan-work); }
  [data-kind='planned'] { background: color-mix(in srgb, var(--plan-work) 30%, var(--surface-base)); box-shadow: inset 0 0 0 1.5px var(--plan-work); }
  [data-kind='could'] { top: 8px; height: 6px; background: repeating-linear-gradient(90deg, var(--plan-work) 0 2px, transparent 2px 5px); }
  [data-kind='you'] { background: repeating-linear-gradient(135deg, var(--plan-need) 0 3px, transparent 3px 6px); box-shadow: inset 0 0 0 1px var(--plan-need); }
  [data-kind='reserved'] { background: repeating-linear-gradient(135deg, var(--plan-reserved) 0 2px, transparent 2px 6px); box-shadow: inset 0 0 0 1.5px var(--plan-reserved); }
  [data-kind='away'] { background: repeating-linear-gradient(135deg, var(--plan-off) 0 2px, transparent 2px 6px); box-shadow: inset 0 0 0 1.5px var(--plan-off); }
  [data-kind='before'] { top: 3px; height: 16px; border: 1.5px dashed var(--text-muted); }
  /* It ends after the axis does. */
  .goes-on { border-top-right-radius: 0; border-bottom-right-radius: 0; }
  .goes-on::after {
    content: ''; position: absolute; right: 0; top: 50%; width: 7px; height: 14px; transform: translateY(-50%);
    background: var(--text-primary); clip-path: polygon(0 0, 100% 50%, 0 100%); box-shadow: none;
  }
</style>

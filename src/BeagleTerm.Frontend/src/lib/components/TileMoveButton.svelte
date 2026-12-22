<script lang="ts">
  /**
   * The Move of a tile that shares a command with its panels (pane-tabs): the peeled panel's bar and the command's
   * own header, so both leave for the dock or another desktop the way a tab does.
   */
  import { moveTargets, moveTo } from '$lib/stores/pane-tab-peel';
  import { portal } from '$lib/actions/portal';
  import ContextMenu, { type ContextMenuItem } from './ContextMenu.svelte';

  let { processId }: { processId: string } = $props();

  let menu = $state<{ x: number; y: number } | null>(null);
  const moves = $derived<ContextMenuItem[]>(menu
    ? moveTargets(processId).map((t) => ({ label: t.label, testId: `panel-move-${t.id.split(':')[0]}`, action: () => moveTo(processId, t.id) }))
    : []);
</script>

<button type="button" class="tile-move" data-testid="panel-move" title="Move to the dock or another desktop"
  onpointerdown={(e) => e.stopPropagation()}
  onclick={(e) => { e.stopPropagation(); const r = e.currentTarget.getBoundingClientRect(); menu = { x: r.left, y: r.bottom + 2 }; }}
  >⇱ Move ▾</button>
{#if menu}
  <div use:portal data-testid="panel-move-menu">
    <ContextMenu items={moves} x={menu.x} y={menu.y} label="Move" onClose={() => (menu = null)} />
  </div>
{/if}

<style>
  .tile-move {
    flex: none;
    background: var(--bg-secondary);
    color: var(--fg-primary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    padding: 1px 8px;
    font: inherit;
    font-size: calc(11 * var(--px));
    line-height: 16px;
    cursor: pointer;
  }
</style>

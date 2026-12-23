<script lang="ts">
  /** One tip on an empty desktop: a different one each time a desktop is empty, never more than a line. */
  import { tipAt, TIPS } from './assist-model';
  import { settingsDialog } from '$lib/stores/settings-dialog.svelte';

  let index = $state(Math.floor(Math.random() * TIPS.length));
</script>

<div class="empty-tip" data-testid="empty-tip">
  <span class="label">Tip</span>
  <span class="text">{tipAt(index)}</span>
  <span class="actions">
    <button type="button" class="more" title="Another tip" onclick={() => (index += 1)}>Next</button>
    <button type="button" class="more" title="Switch tips off" onclick={() => settingsDialog.open({ query: 'Help & assist' })}>Hide tips…</button>
  </span>
</div>

<style>
  .empty-tip { display: flex; flex-wrap: wrap; gap: 4px 8px; align-items: baseline; margin: 16px 12px; padding: 8px 10px; font-size: calc(12 * var(--px)); opacity: 0.75;
    border: 1px dashed var(--border-color, #444); border-radius: 6px; }
  .label { font-weight: 600; color: var(--accent, #6af); }
  /* Its two buttons go below it before the sentence is squeezed into a column of single words. */
  .text { flex: 1 1 16em; min-width: 0; }
  .actions { display: flex; gap: 8px; }
  .more { background: none; border: none; color: inherit; opacity: 0.7; cursor: pointer; font: inherit; text-decoration: underline; padding: 0; }
</style>

<!-- One row's download, under the row: starting, progress with Cancel, or how it ended. -->
<script lang="ts">
  import { transferStore, formatBytes, calculateSpeed, formatSpeed } from '$lib/stores/transfer.svelte';
  import type { TransferEntry } from '$lib/stores/transfer.svelte';

  interface Props {
    transfer: TransferEntry | undefined;
    pending: boolean;
  }

  let { transfer, pending }: Props = $props();
</script>

{#if pending}
  <div class="transfer-row-progress">
    <span class="transfer-row-spinner">&#x21BB;</span>
    <span class="transfer-row-label">Starting download...</span>
  </div>
{:else if transfer && transfer.status === 'active'}
  {@const percent = transfer.totalBytes > 0 ? Math.round((transfer.bytesTransferred / transfer.totalBytes) * 100) : 0}
  {@const speed = calculateSpeed(transfer.speedSamples)}
  <div class="transfer-row-progress">
    <div class="transfer-row-bar" role="progressbar" aria-valuemin="0" aria-valuemax="100" aria-valuenow={percent}>
      <div class="transfer-row-fill" style="width: {percent}%"></div>
    </div>
    <span class="transfer-row-stats">
      {formatBytes(transfer.bytesTransferred)} / {formatBytes(transfer.totalBytes)}
      {#if speed > 0} &middot; {formatSpeed(speed)}{/if}
    </span>
    <!-- A download whose host stops answering must not hold the row for good: Cancel ends it here
         at once (transferStore.cancel), whatever the host does with the request. -->
    <button
      type="button"
      class="transfer-row-cancel"
      data-testid="transfer-row-cancel"
      title="Cancel download"
      onclick={(e) => { e.stopPropagation(); transferStore.cancel(transfer.transferId); }}
    >&#x2715;</button>
  </div>
{:else if transfer && transfer.status === 'cancelled'}
  <div class="transfer-row-progress transfer-row-error">
    <span class="transfer-row-x">&#x25A0;</span>
    <span class="transfer-row-label">Download cancelled</span>
  </div>
{:else if transfer && transfer.status === 'complete'}
  <div class="transfer-row-progress transfer-row-done">
    <span class="transfer-row-check">&#x2713;</span>
    <span class="transfer-row-label">Downloaded</span>
  </div>
{:else if transfer && transfer.status === 'error'}
  <div class="transfer-row-progress transfer-row-error">
    <span class="transfer-row-x">&#x2717;</span>
    <span class="transfer-row-label">{transfer.error ?? 'Download failed'}</span>
  </div>
{/if}

<style>
  .transfer-row-progress {
    grid-column: 1 / -1;
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 1px var(--spacing-sm) 3px var(--fl-indent, calc(var(--spacing-sm) + 32px));
    font-size: 0.8em;
    color: var(--fg-muted);
    font-family: var(--font-mono);
  }
  .transfer-row-bar {
    flex: 1;
    max-width: 200px;
    height: 4px;
    background-color: var(--bg-tertiary);
    border-radius: 2px;
    overflow: hidden;
  }
  .transfer-row-fill {
    height: 100%;
    background-color: var(--accent);
    border-radius: 2px;
    transition: width 0.3s ease;
  }
  .transfer-row-stats, .transfer-row-label { white-space: nowrap; }
  .transfer-row-cancel {
    background: none;
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: var(--fg-muted);
    cursor: pointer;
    font: inherit;
    line-height: 1;
    padding: 1px 5px;
  }
  .transfer-row-cancel:hover { color: var(--intent-error); border-color: var(--intent-error); }
  .transfer-row-spinner { animation: transfer-spin 0.8s linear infinite; display: inline-block; }
  .transfer-row-done { color: var(--intent-success); }
  .transfer-row-error { color: var(--intent-error); }
  .transfer-row-check, .transfer-row-x { font-weight: 700; }
  @keyframes transfer-spin { to { transform: rotate(360deg); } }
</style>

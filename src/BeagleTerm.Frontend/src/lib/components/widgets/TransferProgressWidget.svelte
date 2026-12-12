<script lang="ts">
  import { transferStore, calculateSpeed, formatBytes, formatSpeed, formatEta, formatDuration } from '$lib/stores/transfer.svelte';
  import { calculatePercent } from '$lib/utils/progress';
  import { onMount } from 'svelte';

  interface Props {
    data: Record<string, unknown>;
  }

  let { data }: Props = $props();

  const transferId = $derived(data.transferId as string ?? '');
  const entry = $derived(transferStore.get(transferId));

  // No entry: either the transfer is a moment from its `transfer:started`, or this page never saw
  // it at all (it ran before a reload). After a short grace its status is UNKNOWN, not active —
  // defaulting to active drew a 0 B / 0 B bar that nothing would ever move.
  const STARTING_GRACE_MS = 5_000;
  let graceOver = $state(false);
  onMount(() => {
    const timer = setTimeout(() => { graceOver = true; }, STARTING_GRACE_MS);
    return () => clearTimeout(timer);
  });
  const status = $derived(entry?.status ?? (graceOver ? 'unknown' : 'starting'));
  const filename = $derived(entry?.filename ?? (data.filename as string ?? ''));
  const bytesTransferred = $derived(entry?.bytesTransferred ?? 0);
  const totalBytes = $derived(entry?.totalBytes ?? 0);
  const percent = $derived(calculatePercent(bytesTransferred, totalBytes));
  const speed = $derived(entry ? calculateSpeed(entry.speedSamples) : 0);
  const remaining = $derived(totalBytes - bytesTransferred);
  const eta = $derived(formatEta(remaining, speed));
  const duration = $derived(
    entry?.completedAt && entry?.startedAt
      ? formatDuration(entry.completedAt - entry.startedAt)
      : undefined
  );

  function handleRetry() {
    if (transferId) transferStore.retry(transferId);
  }

  function handleCancel() {
    if (transferId) transferStore.cancel(transferId);
  }

  let openError = $state<string | null>(null);
  async function handleOpenFolder() {
    if (!transferId) return;
    const result = await transferStore.openFolder(transferId);
    openError = result.ok ? null : result.error;
  }

  const SKIP_REASONS: Record<string, string> = {
    symlink: 'symbolic links (not created on this computer)',
    'link-unsupported': 'links this computer would not create',
    hardlink: 'hard links to files outside the folder',
    special: 'devices or pipes',
    name: 'names this computer cannot store'
  };
  /** "2 symbolic links (not created on this computer), 1 name this computer cannot store". */
  const skippedSummary = $derived.by(() => {
    const skipped = entry?.skipped ?? [];
    if (skipped.length === 0) return '';
    const counts = new Map<string, number>();
    for (const s of skipped) counts.set(s.reason, (counts.get(s.reason) ?? 0) + 1);
    const parts = [...counts].map(([reason, n]) => `${n} ${SKIP_REASONS[reason] ?? reason}`);
    const more = (entry?.skippedCount ?? skipped.length) - skipped.length;
    return `Not copied: ${parts.join(', ')}${more > 0 ? ` and ${more} more` : ''}.`;
  });
</script>

{#if status === 'complete' && entry?.folder}
  <div class="widget transfer-complete transfer-folder" data-testid="transfer-folder-complete">
    <div class="transfer-folder-line">
      <span class="transfer-icon">&#x2713;</span>
      <span class="transfer-summary" title={entry.localPath}>
        {filename}/ ({entry.files ?? 0} file{entry.files === 1 ? '' : 's'}, {formatBytes(bytesTransferred)}{#if duration}, {duration}{/if})
      </span>
      {#if entry.direction === 'download' && entry.localPath}
        <button class="transfer-retry" data-testid="transfer-open-folder" onclick={handleOpenFolder}>Open folder</button>
      {/if}
    </div>
    {#if skippedSummary}<div class="transfer-note" data-testid="transfer-skipped">{skippedSummary}</div>{/if}
    {#if openError}<div class="transfer-note transfer-note-error">{openError}</div>{/if}
  </div>
{:else if status === 'complete'}
  <div class="widget transfer-complete">
    <span class="transfer-icon">&#x2713;</span>
    <span class="transfer-summary">
      {filename} ({formatBytes(bytesTransferred)}{#if duration}, {duration}{/if})
    </span>
  </div>
{:else if status === 'error'}
  <div class="widget transfer-error">
    <div class="transfer-header">
      <span class="transfer-icon error-icon">&#x2717;</span>
      <span class="transfer-filename">{filename}</span>
    </div>
    <div class="transfer-error-message">
      {entry?.error ?? 'Transfer failed'}
    </div>
    <button class="transfer-retry" onclick={handleRetry}>Retry</button>
  </div>
{:else if status === 'cancelled'}
  <div class="widget transfer-ended" data-testid="transfer-cancelled">
    <span class="transfer-icon ended-icon">&#x25A0;</span>
    <span class="transfer-summary">{filename} — cancelled at {formatBytes(bytesTransferred)}</span>
    {#if entry?.retry}<button class="transfer-retry" onclick={handleRetry}>Retry</button>{/if}
  </div>
{:else if status === 'starting'}
  <div class="widget transfer-ended" data-testid="transfer-starting">
    <span class="transfer-icon ended-icon">&#x21BB;</span>
    <span class="transfer-summary">{filename || 'Transfer'} — starting…</span>
  </div>
{:else if status === 'unknown'}
  <div class="widget transfer-ended" data-testid="transfer-unknown">
    <span class="transfer-icon ended-icon">?</span>
    <span class="transfer-summary">
      {filename || 'Transfer'} — started before this page loaded; its outcome is not known here.
    </span>
  </div>
{:else}
  <div class="widget transfer-active">
    <div class="transfer-header">
      <span class="transfer-filename">{filename}{entry?.folder ? '/' : ''}</span>
      <span class="transfer-stats">
        {#if entry?.folder && typeof entry.files === 'number'}{entry.files} file{entry.files === 1 ? '' : 's'} · {/if}{formatBytes(bytesTransferred)} / {formatBytes(totalBytes)}
      </span>
    </div>
    <div class="transfer-bar">
      <div class="transfer-fill" style="width: {percent}%"></div>
    </div>
    <div class="transfer-footer">
      <span class="transfer-speed">{formatSpeed(speed)}</span>
      <span class="transfer-eta">ETA: {eta}</span>
      <button class="transfer-cancel" onclick={handleCancel}>Cancel</button>
    </div>
  </div>
{/if}

<style>
  .transfer-folder {
    flex-direction: column;
    align-items: stretch;
  }

  .transfer-folder-line {
    display: flex;
    align-items: center;
    gap: 8px;
  }

  .transfer-folder-line .transfer-summary {
    flex: 1;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .transfer-note {
    color: var(--fg-secondary);
    font-size: 0.9em;
    margin-top: 4px;
  }

  .transfer-note-error {
    color: var(--intent-error);
  }

  .transfer-complete {
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 6px 12px;
    border: 1px solid var(--intent-success);
    border-radius: 6px;
    background-color: color-mix(in srgb, var(--intent-success) 8%, var(--bg-primary));
    font-size: 0.85em;
  }

  .transfer-icon {
    color: var(--intent-success);
    font-weight: 700;
  }

  .error-icon {
    color: var(--intent-error);
  }

  .transfer-summary {
    color: var(--fg-secondary);
    font-family: var(--font-mono);
  }

  .transfer-error {
    padding: 8px 12px;
    border: 1px solid var(--intent-error);
    border-radius: 6px;
    background-color: color-mix(in srgb, var(--intent-error) 8%, var(--bg-primary));
    font-size: 0.85em;
  }

  .transfer-header {
    display: flex;
    align-items: center;
    gap: 8px;
    margin-bottom: 4px;
  }

  .transfer-filename {
    color: var(--fg-primary);
    font-weight: 500;
    font-family: var(--font-mono);
    flex: 1;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .transfer-stats {
    color: var(--fg-muted);
    font-family: var(--font-mono);
    font-size: 0.9em;
    white-space: nowrap;
  }

  .transfer-error-message {
    color: var(--intent-error);
    font-size: 0.9em;
    margin-bottom: 6px;
  }

  .transfer-retry {
    padding: 3px 10px;
    background-color: var(--bg-tertiary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: var(--fg-secondary);
    font-size: 0.85em;
    cursor: pointer;
    transition: all 0.15s;
  }

  .transfer-retry:hover {
    background-color: var(--bg-hover);
    color: var(--fg-primary);
    border-color: var(--fg-muted);
  }

  .transfer-ended {
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 6px 12px;
    border: 1px solid var(--border-color);
    border-radius: 6px;
    background-color: var(--bg-secondary);
    font-size: 0.85em;
  }

  .ended-icon {
    color: var(--fg-muted);
  }

  .transfer-active {
    padding: 8px 12px;
    border: 1px solid var(--border-color);
    border-radius: 6px;
    background-color: var(--bg-secondary);
    font-size: 0.85em;
  }

  .transfer-bar {
    height: 8px;
    background-color: var(--bg-tertiary);
    border-radius: 4px;
    overflow: hidden;
    margin-bottom: 4px;
  }

  .transfer-fill {
    height: 100%;
    background-color: var(--accent);
    border-radius: 4px;
    transition: width 0.3s ease;
  }

  .transfer-footer {
    display: flex;
    align-items: center;
    gap: 8px;
    font-size: 0.9em;
  }

  .transfer-speed {
    color: var(--fg-muted);
    font-family: var(--font-mono);
  }

  .transfer-eta {
    color: var(--fg-muted);
    font-family: var(--font-mono);
    flex: 1;
  }

  .transfer-cancel {
    padding: 2px 8px;
    background: none;
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: var(--fg-muted);
    font-size: 0.85em;
    cursor: pointer;
    transition: all 0.15s;
  }

  .transfer-cancel:hover {
    background-color: var(--bg-hover);
    color: var(--intent-error);
    border-color: var(--intent-error);
  }
</style>

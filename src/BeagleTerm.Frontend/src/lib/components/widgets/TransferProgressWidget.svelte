<script lang="ts">
  import { transferStore, calculateSpeed, formatBytes, formatSpeed, formatEta, formatDuration } from '$lib/stores/transfer.svelte';
  import { calculatePercent } from '$lib/utils/progress';
  import { grewNote } from '$lib/utils/transfer-note';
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
    // Copied, unlike the rest, so said on its own.
    const changed = counts.get('changed') ?? 0;
    counts.delete('changed');
    const note = changed ? `${changed} ${changed === 1 ? 'file' : 'files'} changed while being copied, so the copy may be mixed.` : '';
    // The changed ones are listed first, so a list of nothing else may only be its start.
    if (counts.size === 0) return (entry?.skippedCount ?? 0) > skipped.length ? `At least ${note}` : note;
    const parts = [...counts].map(([reason, n]) => `${n} ${SKIP_REASONS[reason] ?? reason}`);
    const more = (entry?.skippedCount ?? skipped.length) - skipped.length;
    return `Not copied: ${parts.join(', ')}${more > 0 ? ` and ${more} more` : ''}. ${note}`.trim();
  });
</script>

<!--
  Every state is one row of the same three parts: the name (the only part that gives way — it
  truncates with an ellipsis, its full text in a tooltip), what happened to it (never truncated),
  and the actions (their own non-shrinking container, so a button never sits on the text). The
  tray beside the status bar sizes itself to these rows; one long summary span with the button
  squeezed after it is what drew "Open folder" over the text.
-->
{#if status === 'complete' && entry?.folder}
  <div class="widget transfer-complete transfer-folder" data-testid="transfer-folder-complete">
    <div class="transfer-row">
      <span class="transfer-icon">&#x2713;</span>
      <span class="transfer-name" data-testid="transfer-name" title="{filename}/">{filename}/</span>
      <span class="transfer-detail">({entry.files ?? 0} file{entry.files === 1 ? '' : 's'}, {formatBytes(bytesTransferred)}{#if duration}, {duration}{/if})</span>
      {#if entry.direction === 'download' && entry.localPath}
        <span class="transfer-actions" data-testid="transfer-actions">
          <button class="transfer-retry" data-testid="transfer-open-folder" title={entry.localPath} onclick={handleOpenFolder}>Open folder</button>
        </span>
      {/if}
    </div>
    {#if skippedSummary}<div class="transfer-note" data-testid="transfer-skipped">{skippedSummary}</div>{/if}
    {#if openError}<div class="transfer-note transfer-note-error">{openError}</div>{/if}
  </div>
{:else if status === 'complete'}
  <div class="widget transfer-complete">
    <div class="transfer-row">
      <span class="transfer-icon">&#x2713;</span>
      <span class="transfer-name" data-testid="transfer-name" title={filename}>{filename}</span>
      <span class="transfer-detail">({formatBytes(bytesTransferred)}{#if duration}, {duration}{/if})</span>
    </div>
    {#if entry?.asOf}<div class="transfer-note" data-testid="transfer-grew">{grewNote(entry.asOf)}</div>{/if}
  </div>
{:else if status === 'error'}
  <div class="widget transfer-error">
    <div class="transfer-row">
      <span class="transfer-icon error-icon">&#x2717;</span>
      <span class="transfer-name" data-testid="transfer-name" title={filename}>{filename}</span>
      <span class="transfer-actions" data-testid="transfer-actions">
        <button class="transfer-retry" onclick={handleRetry}>Retry</button>
      </span>
    </div>
    <div class="transfer-error-message">
      {entry?.error ?? 'Transfer failed'}
    </div>
  </div>
{:else if status === 'cancelled'}
  <div class="widget transfer-ended" data-testid="transfer-cancelled">
    <div class="transfer-row">
      <span class="transfer-icon ended-icon">&#x25A0;</span>
      <span class="transfer-name" data-testid="transfer-name" title={filename}>{filename}</span>
      <span class="transfer-detail">— cancelled at {formatBytes(bytesTransferred)}</span>
      {#if entry?.retry}
        <span class="transfer-actions" data-testid="transfer-actions">
          <button class="transfer-retry" onclick={handleRetry}>Retry</button>
        </span>
      {/if}
    </div>
    {#if entry?.error}<div class="transfer-note" data-testid="transfer-cancel-note">{entry.error}</div>{/if}
  </div>
{:else if status === 'starting'}
  <div class="widget transfer-ended" data-testid="transfer-starting">
    <div class="transfer-row">
      <span class="transfer-icon ended-icon">&#x21BB;</span>
      <span class="transfer-name" data-testid="transfer-name" title={filename || 'Transfer'}>{filename || 'Transfer'}</span>
      <span class="transfer-detail">— starting…</span>
    </div>
  </div>
{:else if status === 'unknown'}
  <div class="widget transfer-ended" data-testid="transfer-unknown">
    <div class="transfer-row">
      <span class="transfer-icon ended-icon">?</span>
      <span class="transfer-name" data-testid="transfer-name" title={filename || 'Transfer'}>{filename || 'Transfer'}</span>
    </div>
    <div class="transfer-note">Started before this page loaded; its outcome is not known here.</div>
  </div>
{:else}
  <div class="widget transfer-active">
    <div class="transfer-row transfer-header">
      <span class="transfer-name transfer-filename" data-testid="transfer-name" title="{filename}{entry?.folder ? '/' : ''}">{filename}{entry?.folder ? '/' : ''}</span>
      <span class="transfer-detail transfer-stats">
        {#if entry?.folder && typeof entry.files === 'number'}{entry.files} file{entry.files === 1 ? '' : 's'} ·{' '}{/if}{formatBytes(bytesTransferred)} / {formatBytes(totalBytes)}
      </span>
    </div>
    <div class="transfer-bar">
      <div class="transfer-fill" style="width: {percent}%"></div>
    </div>
    <div class="transfer-footer">
      <span class="transfer-speed">{formatSpeed(speed)}</span>
      <span class="transfer-eta">ETA: {eta}</span>
      <span class="transfer-actions" data-testid="transfer-actions">
        <button class="transfer-cancel" onclick={handleCancel}>Cancel</button>
      </span>
    </div>
  </div>
{/if}

<style>
  .transfer-row {
    display: flex;
    align-items: center;
    gap: 8px;
    min-width: 0;
  }

  /* The one part that gives way. */
  .transfer-name {
    flex: 0 1 auto;
    min-width: 3ch;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    color: var(--fg-primary);
    font-family: var(--font-mono);
  }

  .transfer-detail {
    flex: 0 0 auto;
    white-space: nowrap;
    color: var(--fg-secondary);
    font-family: var(--font-mono);
  }

  .transfer-actions {
    flex: 0 0 auto;
    display: inline-flex;
    gap: 6px;
    margin-left: auto;
  }

  .transfer-actions button {
    white-space: nowrap;
  }

  .transfer-note {
    overflow-wrap: anywhere;
    color: var(--fg-secondary);
    font-size: 0.9em;
    margin-top: 4px;
  }

  .transfer-note-error {
    color: var(--intent-error);
  }

  .transfer-complete {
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

  .transfer-error {
    padding: 8px 12px;
    border: 1px solid var(--intent-error);
    border-radius: 6px;
    background-color: color-mix(in srgb, var(--intent-error) 8%, var(--bg-primary));
    font-size: 0.85em;
  }

  .transfer-header {
    margin-bottom: 4px;
  }

  .transfer-filename {
    font-weight: 500;
  }

  .transfer-stats {
    margin-left: auto;
    color: var(--fg-muted);
    font-family: var(--font-mono);
    font-size: 0.9em;
    white-space: nowrap;
  }

  .transfer-error-message {
    color: var(--intent-error);
    font-size: 0.9em;
    margin-top: 4px;
    overflow-wrap: anywhere;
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

<script lang="ts">
  /**
   * What a viewer panel (`viewer` desktop process) shows: its file or folder, read through the
   * session its binding resolves to NOW (viewer-owner.ts), or a quiet "waiting" while there is none.
   *
   * The row's binding is the owner's process id and the file's host, never a session-manager id:
   * those are minted per connect, so after a reload, a daemon handover or a host reconnect the
   * session is resolved again from the live state. The viewer is keyed on that session as well as
   * on its path, so a rebound session remounts it and it asks for its file again — a viewer that
   * asked once through a dead id used to keep "Session '…' is not registered." for good.
   *
   * The modal viewer overlay is drawn through this too (`overlay`), so it rebinds by the same rule
   * while it is open: its owner's session reconnecting under a new id, or the file's host coming
   * back, remounts it against the live session. It keeps its own extras — the folder cache, the
   * binding generation, "Open in panel" — and its waiting state offers Close, since it covers the
   * terminal.
   */
  import ViewerOverlay from './ViewerOverlay.svelte';
  import { viewerOwnerState, type ViewerHostLookup } from '$lib/utils/viewer-owner';
  import type { DesktopProcess } from '$lib/types/desktop';
  import type { ViewerCache } from '$lib/stores/desktop-overlay.svelte';

  interface Props {
    process: Pick<DesktopProcess, 'id' | 'command' | 'viewerOwnerProcessId' | 'viewerHost'>;
    /** Every desktop's processes: the owner terminal may have moved to another desktop. */
    processes: readonly Pick<DesktopProcess, 'id' | 'type' | 'name' | 'sessionManagerId'>[];
    lookup: ViewerHostLookup;
    onClose: () => void;
    onResolvedPath?: (path: string) => void;
    onOpenUrl?: (url: string) => void;
    onOpenFile?: (path: string) => void;
    onOpenFromFolder?: (path: string) => void;
    onEdit?: (path: string) => void;
    /** Drawn as the modal overlay instead of a panel. */
    overlay?: boolean;
    /** The overlay's: its binding generation and folder cache (ViewerOverlay). */
    binding?: number;
    cache?: ViewerCache | null;
    onCacheChange?: (cache: ViewerCache | null, binding: number) => void;
    topmost?: boolean;
    /** The overlay's "Open in panel". */
    onPanel?: (path: string) => void;
    /** Show an HTML page as a served page in a browser panel (ViewerOverlay). */
    onServeHtml?: (path: string, sessionManagerId: string) => Promise<{ ok: true } | { ok: false; reason: string }>;
  }

  let {
    process, processes, lookup, onClose, onResolvedPath, onOpenUrl, onOpenFile, onOpenFromFolder, onEdit,
    overlay = false, binding = 0, cache = null, onCacheChange = () => {}, topmost = true, onPanel, onServeHtml
  }: Props = $props();

  const owner = $derived(viewerOwnerState(processes, process.viewerOwnerProcessId, lookup, process.viewerHost));
</script>

{#if owner.kind === 'waiting'}
  <div class="viewer-panel-waiting" role="status" data-testid="viewer-waiting">
    <span>Waiting for {owner.ownerName} to connect…</span>
    {#if overlay}<button data-panel-close type="button" class="waiting-close" onclick={onClose}>Close</button>{/if}
  </div>
{:else}
  {#key `${process.viewerOwnerProcessId ?? ''}:${owner.sessionId ?? ''}:${process.command}`}
    <ViewerOverlay
      panel={!overlay}
      filePath={process.command}
      sessionId={owner.sessionId}
      host={process.viewerHost ?? null}
      {binding}
      {cache}
      {onCacheChange}
      {topmost}
      {onPanel}
      {onServeHtml}
      {onClose}
      {onResolvedPath}
      {onOpenUrl}
      {onOpenFile}
      {onOpenFromFolder}
      {onEdit}
    />
  {/key}
{/if}

<style>
  .viewer-panel-waiting {
    flex: 1;
    display: flex;
    align-items: center;
    justify-content: center;
    gap: var(--spacing-sm, 8px);
    background-color: var(--bg-primary);
    color: var(--fg-secondary);
    font-family: var(--font-mono);
    font-size: 0.9em;
  }
  .waiting-close {
    padding: 4px 10px;
    border: 1px solid var(--border-color);
    border-radius: 4px;
    font: inherit;
    cursor: pointer;
    background: var(--bg-secondary);
    color: var(--fg-secondary);
  }
</style>

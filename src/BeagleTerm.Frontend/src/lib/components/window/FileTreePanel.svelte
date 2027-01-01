<script lang="ts">
  /** One desktop's file tree: the folder of the session in front on it. */
  import { panelFolder, panelSession } from '$lib/stores/panel-place';
  import FileTree from '$lib/components/FileTree.svelte';
  import { environmentStore } from '$lib/stores/environment.svelte';
  import type { DesktopProcess } from '$lib/types/desktop';

  interface Props {
    /** The process in front on the desktop. */
    process: DesktopProcess | undefined;
    /** Another side panel is open: in a narrow window one of them reaches over this one. */
    amongPanels: boolean;
    layer: number;
    onClose: () => void;
  }
  let { process: front, amongPanels, layer, onClose }: Props = $props();

  const sessionManagerId = $derived(panelSession(front));
  // No fallback to another session's folder: until this one's arrives, the placeholder shows.
  const waits = $derived(!!front && front.type === 'powershell');
  const rootPath = $derived(panelFolder(front));
</script>

<div class="filetree-panel" class:among-panels={amongPanels} style:--layer={layer}>
  <!-- Over every state of the tree, waiting and unavailable ones too. -->
  <button data-panel-close type="button" class="filetree-close" data-testid="filetree-close"
    title="Close the file tree" aria-label="Close the file tree" onclick={onClose}>×</button>
  {#if sessionManagerId && rootPath}
    <!-- Keyed remount: FileTree treats (sessionManagerId, rootPath) as its identity;
         a foreground switch or cd re-roots the tree via a clean unwatch/rewatch. -->
    {#key `${sessionManagerId}\u0000${rootPath}`}
      <FileTree {sessionManagerId} {rootPath} />
    {/key}
  {:else}
    <!-- Same .filetree/.status shape as the real tree so E2E/openFileTree can wait on
         one selector across the session-still-connecting window. -->
    <div class="filetree">
      <div class="status">{waits || !front ? 'Waiting for session…' : 'What is in front has no folder to show. Bring the console or a terminal to the front.'}</div>
      <!-- The session exists but its environment (the tree's root) never arrived: ask
           for it again rather than wait on a report that may not come. A session that
           is still connecting is governed by its tab's own connect deadline. -->
      {#if waits && front?.sessionId}
        <button type="button" class="filetree-ask-again" data-testid="filetree-ask-again"
          onclick={() => environmentStore.refresh(front?.sessionId)}>Ask again</button>
      {/if}
    </div>
  {/if}
</div>

<style>
  .filetree-panel {
    width: 280px;
    flex-shrink: 0;
    overflow: hidden;
    display: flex;
    flex-direction: column;
    border-right: 1px solid var(--border);
    background: var(--surface-base);
    position: relative;
  }

  .filetree-close {
    position: absolute;
    top: 3px;
    right: 4px;
    z-index: 1;
    width: 26px;
    height: 26px;
    border: none;
    border-radius: 4px;
    background: transparent;
    color: var(--text-muted);
    font-size: calc(var(--font-size) * 1.15);
    line-height: 1;
    cursor: pointer;
  }
  .filetree-close:hover { background: var(--surface-hover); color: var(--text-primary); }
  :global([data-input-mode='touch']) .filetree-close { width: 40px; height: 32px; top: 0; }
  /* The path in the tree's own header ends before the ×. */
  .filetree-panel :global(.filetree > .header) { padding-right: 34px; }
  :global([data-input-mode='touch']) .filetree-panel :global(.filetree > .header) { padding-right: 48px; }

  .filetree-ask-again {
    margin: 0 12px;
    align-self: flex-start;
    padding: 2px 10px;
    background: none;
    border: 1px solid var(--border);
    border-radius: 3px;
    color: var(--text-muted);
    cursor: pointer;
    font-size: 0.85em;
  }

  /* Placeholder shown while the desktop's session/cwd is still resolving; mirrors the
     .filetree/.status classes FileTree.svelte renders so selectors stay uniform. */
  .filetree-panel .filetree {
    height: 100%;
    overflow: auto;
  }

  .filetree-panel .filetree .status {
    padding: 6px 10px;
    color: var(--text-muted);
    font-size: 12px;
  }

  /* A window too narrow for the panel beside the work: it lies over the work's edge, as the opened rail does
     (DesktopSidebar .overlaid), and the work keeps its width, so its terminals are not resized. Beside it, a 450 px
     panel left a 960 px window under 250 px of work, and pushed half of itself out of a 683 px one. Its × puts it away. */
  @media (max-width: 1400px) {
    /* Beside the work, but in the panels' order: with a wide rail and the dock out, one of them reaches over it. */
    .filetree-panel.among-panels { z-index: calc(35 + var(--layer)); }
  }
  /* The file tree likewise, on the other edge, from the width where the rail, the tree and the dock leave the work
     under about 200 px: beside it, half a 1920 px screen had a 76 px console. */
  @media (max-width: 1100px) {
    .filetree-panel {
      position: absolute;
      top: 0;
      left: 0;
      bottom: 0;
      z-index: calc(35 + var(--layer)); /* four panels: under the opened rail (40) */
      max-width: max(calc(100% - 48px), min(100%, 300px)); /* a strip of the work beside it, where there is room for one */
      box-shadow: 0 0 24px var(--scrim-overlay);
    }
  }
</style>

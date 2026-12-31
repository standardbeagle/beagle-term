<script lang="ts">
  /**
   * Where an agent chat works (§6.3): "project · branch ●3 ↑2 ↓1", or the folder outside a repository, with a
   * worktree or detached badge. Every fact is the daemon's (`ChatPlaces`); this only draws it. An unknown git state is
   * "–", never a clean mark. With actions it opens a small menu — terminal here, git panel, open folder, refresh — and
   * offers only the ones its host passed.
   */
  import { formatChatPlace, type ChatPlace } from '$lib/utils/chat-place';

  interface Props {
    place: ChatPlace;
    /** One line, no menu: a dock card or a rail row. */
    compact?: boolean;
    onTerminalHere?: (cwd: string) => void;
    onGitPanel?: (root: string) => void;
    onOpenFolder?: (path: string) => void;
    onRefresh?: () => void;
  }

  let { place, compact = false, onTerminalHere, onGitPanel, onOpenFolder, onRefresh }: Props = $props();

  const view = $derived(formatChatPlace(place));
  const hasMenu = $derived(!compact && !!(onTerminalHere || (onGitPanel && place.root) || onOpenFolder || onRefresh));
  let open = $state(false);
  let rootEl: HTMLElement | undefined = $state();

  function choose(action: () => void) {
    open = false;
    action();
  }

  function onWindowPointerDown(e: PointerEvent) {
    if (open && rootEl && e.target instanceof Node && !rootEl.contains(e.target)) open = false;
  }

  function onKeydown(e: KeyboardEvent) {
    if (open && e.key === 'Escape') {
      e.stopPropagation();
      open = false;
    }
  }
</script>

<svelte:window onpointerdown={onWindowPointerDown} />

<span class="chat-place" class:compact bind:this={rootEl} data-testid="chat-place" onkeydown={onKeydown} role="presentation">
  {#snippet body()}
    <span class="place-name" data-testid="chat-place-name">{view.name}</span>
    {#if view.branch}
      <span class="place-sep" aria-hidden="true">·</span>
      <span class="place-branch" data-testid="chat-place-branch">{view.branch}</span>
    {/if}
    {#if place.isLinkedWorktree}
      <span class="place-badge" data-testid="chat-place-worktree" title="A linked worktree">worktree</span>
    {/if}
    {#if place.detached}
      <span class="place-badge warn" data-testid="chat-place-detached" title="HEAD is detached">detached</span>
    {/if}
    {#if view.inRepo}
      <span class="place-git" data-testid="chat-place-git">
        {#if view.state}
          <span class="git-state" class:unknown={view.state === '–'}>{view.state}</span>
        {/if}
        {#each view.marks as mark (mark)}
          <span class="git-mark" class:dirty={mark.startsWith('●')} class:untracked={mark.startsWith('+')}>{mark}</span>
        {/each}
      </span>
    {/if}
  {/snippet}

  {#if hasMenu}
    <button
      type="button"
      class="place-button"
      title={view.title}
      aria-label={`Where this agent works: ${view.title}`}
      aria-haspopup="menu"
      aria-expanded={open}
      data-testid="chat-place-button"
      onclick={() => (open = !open)}
    >{@render body()}</button>
    {#if open}
      <div class="place-menu" role="menu" data-testid="chat-place-menu">
        {#if onTerminalHere}
          <button type="button" role="menuitem" data-testid="chat-place-terminal" onclick={() => choose(() => onTerminalHere(place.cwd))}>Terminal here</button>
        {/if}
        {#if onGitPanel && place.root}
          <button type="button" role="menuitem" data-testid="chat-place-git-panel" onclick={() => choose(() => onGitPanel(place.root!))}>Git panel</button>
        {/if}
        {#if onOpenFolder}
          <button type="button" role="menuitem" data-testid="chat-place-open-folder" onclick={() => choose(() => onOpenFolder(place.cwd))}>Open folder</button>
        {/if}
        {#if onRefresh}
          <button type="button" role="menuitem" data-testid="chat-place-refresh" onclick={() => choose(onRefresh)}>Refresh git state</button>
        {/if}
      </div>
    {/if}
  {:else}
    <span class="place-static" title={view.title}>{@render body()}</span>
  {/if}
</span>

<style>
  .chat-place {
    position: relative;
    display: inline-flex;
    min-width: 0;
    font-size: 0.8em;
  }

  .place-button,
  .place-static {
    display: inline-flex;
    align-items: center;
    gap: 4px;
    min-width: 0;
    max-width: 100%;
    padding: 2px 8px;
    border-radius: 10px;
    border: 1px solid var(--border);
    background: var(--surface-raised);
    color: var(--text-primary);
    font: inherit;
    white-space: nowrap;
    overflow: hidden;
  }

  .compact .place-static {
    padding: 0;
    border: none;
    background: none;
    color: var(--text-muted);
  }

  .place-button {
    cursor: pointer;
  }

  .place-button:hover,
  .place-button[aria-expanded='true'] {
    background: var(--surface-hover);
  }

  .place-name {
    font-weight: 600;
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .place-sep {
    color: var(--text-subtle);
  }

  .place-branch {
    font-family: var(--font-mono, monospace);
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .place-badge {
    padding: 0 4px;
    border-radius: 4px;
    background: var(--intent-info-bg);
    color: var(--tx-info);
    font-size: 0.9em;
  }

  .place-badge.warn {
    background: var(--intent-warning-bg);
    color: var(--tx-warn);
  }

  .place-git {
    display: inline-flex;
    gap: 3px;
    font-family: var(--font-mono, monospace);
    color: var(--text-muted);
  }

  .git-state.unknown {
    color: var(--text-subtle);
  }

  .git-mark.dirty {
    color: color-mix(in srgb, var(--git-modified) 55%, var(--text-primary));
  }

  .git-mark.untracked {
    color: var(--text-muted);
  }

  .place-menu {
    position: absolute;
    top: calc(100% + 4px);
    left: 0;
    z-index: 20;
    display: flex;
    flex-direction: column;
    min-width: 160px;
    padding: 4px;
    border: 1px solid var(--border-strong);
    border-radius: 6px;
    background: var(--surface-overlay);
    box-shadow: 0 4px 12px var(--scrim-overlay);
  }

  .place-menu button {
    padding: 6px 10px;
    border: none;
    border-radius: 4px;
    background: none;
    color: var(--text-primary);
    font: inherit;
    text-align: left;
    cursor: pointer;
  }

  .place-menu button:hover,
  .place-menu button:focus-visible {
    background: var(--surface-hover);
  }
</style>

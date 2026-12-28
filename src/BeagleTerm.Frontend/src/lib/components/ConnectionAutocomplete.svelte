<script lang="ts">
  import { onMount } from 'svelte';
  import StartPage from './StartPage.svelte';
  import type { StartEntry } from '$lib/utils/start-found';
  import { tryRequest } from '$lib/stores/rpc';
  import { kindIcon, filterConnections, type ConnectionEntry } from '$lib/utils/connection-autocomplete';
  import { focusTrap } from '$lib/utils/focus-trap';
  import { shellRows, withShells, type ShellHost, type ShellListing } from '$lib/utils/windows-shells';
  import { tabArrival, type TabArrival } from '$lib/utils/tab-arrival';
  import { isConnectable, looksLikeHost, resolutionTarget, tabName, type HostResolution } from '$lib/utils/host-box';

  type Connection = ConnectionEntry;

  interface Props {
    mode: 'empty-desktop' | 'popup';
    onSelectConnection: (connection: Connection) => void;
    onRunCommand: (command: string) => void;
    onClose: () => void;
    /** Connected hosts to ask for Windows shells (windows-shells.ts); read once, when the picker opens. */
    shellHosts?: ShellHost[];
  }

  let { mode, onSelectConnection, onRunCommand, onClose, shellHosts = [] }: Props = $props();

  let connections = $state<Connection[]>([]);
  let filter = $state('');
  let selectedIndex = $state(0);
  let inputRef = $state<HTMLInputElement>();
  /** Set when the list request failed or went silent; shown in place of the list with a Retry. */
  let listError = $state<string | null>(null);
  /** Why no WSL distro is listed when WSL is unusable ("WSL isn't responding — …"); null when it is fine. */
  let wslNotice = $state<string | null>(null);
  let listAbort: AbortController | null = null;
  /** Each host's Windows shells, in the order the hosts were given; they arrive as each host answers. */
  let shells = $state<Record<string, Connection[]>>({});
  let shellNotices = $state<Record<string, string>>({});
  const shellsAbort = new AbortController();

  async function loadShells(host: ShellHost) {
    const outcome = await tryRequest<ShellListing>('shell:list', { sessionManagerId: host.sessionManagerId },
      { signal: shellsAbort.signal });
    // A host that cannot say (an older session server, a dropped link) offers none; its own row says it is down.
    if (shellsAbort.signal.aborted || !outcome.ok) return;
    const { rows, notice } = shellRows(host, outcome.value);
    if (rows.length > 0) shells[host.uri] = rows;
    if (notice) shellNotices[host.uri] = notice;
  }

  function choose(item: Connection) {
    if (!item.disabled) onSelectConnection(item);
  }
  let wslRetry: ReturnType<typeof setTimeout> | null = null;
  /**
   * The backend answers without WSL when WSL is slow to answer (`wslPending`), so a hung WSL never holds up the
   * SSH hosts. Its probe goes on; asking again once it has had its budget picks the distros (or the reason) up.
   */
  const WSL_RECHECK_MS = 6000;

  /**
   * One correlated `connections:list` request. It used to be a bare send plus a listener on the
   * `:result` broadcast with no deadline, so a lost reply left the picker empty for as long as it
   * stayed open — and any other picker's answer was taken as this one's.
   */
  async function loadConnections() {
    listAbort?.abort();
    const abort = (listAbort = new AbortController());
    listError = null;
    const outcome = await tryRequest<{
      connections: Connection[];
      wslPending?: boolean;
      wsl?: { state: string; message?: string | null };
    }>('connections:list', {}, {
      signal: abort.signal
    });
    if (abort.signal.aborted) return;
    listAbort = null;
    if (!outcome.ok) {
      listError = 'Could not load connections.';
      return;
    }
    wslNotice = outcome.value.wsl?.message ?? null;
    if (outcome.value.wslPending && wslRetry === null) {
      wslRetry = setTimeout(() => void loadConnections(), WSL_RECHECK_MS);
    }
    // Deduplicate by URI to handle SSH configs with multiple patterns for the same host
    const seen = new Set<string>();
    connections = (outcome.value.connections ?? []).filter((c) => {
      const key = c.uri ?? `${c.kind}:${c.name}`;
      return seen.size !== seen.add(key).size;
    });
  }

  onMount(() => {
    void loadConnections();
    for (const host of shellHosts) void loadShells(host);
    // Destroyed with the request still out: stop waiting for it (and tell the backend).
    return () => {
      listAbort?.abort();
      listAbort = null;
      shellsAbort.abort();
      if (wslRetry !== null) clearTimeout(wslRetry);
    };
  });

  /**
   * Text that is plainly a host — `beagle@10.0.0.7`, `10.0.0.7`, `box.lan:2222` — gets a first row
   * that connects to it, read by the backend exactly as the picker's Host box reads it. Without it
   * such text ran as a PowerShell command and failed as one. A bare word is left to the command
   * line: it could be either, and a ~/.ssh/config alias is already listed below.
   */
  let typedHost = $state<(HostResolution & { uri: string }) | null>(null);
  let resolveAbort: AbortController | null = null;
  let resolveTimer: ReturnType<typeof setTimeout> | null = null;

  $effect(() => {
    const text = filter.trim();
    if (resolveTimer !== null) clearTimeout(resolveTimer);
    resolveTimer = null;
    resolveAbort?.abort();
    typedHost = null;
    if (!looksLikeHost(text)) return;
    resolveTimer = setTimeout(async () => {
      resolveTimer = null;
      const abort = (resolveAbort = new AbortController());
      const outcome = await tryRequest<HostResolution>('connections:resolve', { input: text }, {
      signal: abort.signal,
      // `error` is the answer here (why the text cannot be connected to), not a failed request.
      errorField: false
    });
      if (abort.signal.aborted || !outcome.ok || filter.trim() !== text) return;
      typedHost = isConnectable(outcome.value) ? outcome.value : null;
    }, 120);
  });

  $effect(() => () => {
    resolveAbort?.abort();
    if (resolveTimer !== null) clearTimeout(resolveTimer);
  });

  /** The typed host's row; its label says what Enter does, its name is the tab's name. */
  const hostItem = $derived<Connection | null>(typedHost
    ? { kind: typedHost.kind ?? 'workspace', name: tabName(typedHost), uri: typedHost.uri }
    : null);

  const filteredItems = $derived.by(() => {
    const listed = filterConnections(withShells(connections, shells), filter);
    if (!hostItem) return listed;
    return [hostItem, ...listed.filter((c) => c.uri !== hostItem.uri)];
  });

  function itemLabel(item: Connection): string {
    return item === hostItem && typedHost ? `Connect to ${resolutionTarget(typedHost)}` : item.name;
  }

  $effect(() => {
    filter;
    selectedIndex = 0;
  });

  $effect(() => { inputRef?.focus(); });

  // --- An empty desktop: the start page, with this input as its command bar (docs/features/start-page.md) ---
  let startPage = $state<{ enter: () => boolean }>();
  const tab: TabArrival = { arrived: false };
  /** The connection list, asked for with an arrow or its button. Typing brings it too; untouched, the page is alone. */
  let listAsked = $state(false);
  const listOpen = $derived(listAsked || filter.trim() !== '');

  function take(entry: StartEntry) {
    if (entry.uri) onSelectConnection({ kind: entry.uri.split('://')[0], name: entry.name, uri: entry.uri });
    else if (entry.command) onRunCommand(entry.command);
  }

  /** The keys that differ from the popup's. True: handled. */
  function emptyDesktopKey(event: KeyboardEvent): boolean {
    if (listOpen) {
      if (event.key !== 'Escape') return false;
      listAsked = false;
      filter = '';
      return true;
    }
    if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
      listAsked = true;
      return true;
    }
    if (event.key === 'Tab' && !event.shiftKey && !tab.arrived) return startPage?.enter() ?? false;
    if (event.key === 'Tab') return false;
    // Nothing typed and nothing chosen: Enter takes nothing.
    return event.key === 'Enter';
  }

  function handleKeydown(event: KeyboardEvent) {
    if (mode === 'empty-desktop' && emptyDesktopKey(event)) {
      event.preventDefault();
      return;
    }
    switch (event.key) {
      case 'ArrowUp':
        event.preventDefault();
        selectedIndex = Math.max(0, selectedIndex - 1);
        break;
      case 'ArrowDown':
        event.preventDefault();
        selectedIndex = Math.min(filteredItems.length - 1, selectedIndex + 1);
        break;
      case 'Enter':
        event.preventDefault();
        if (filteredItems.length > 0 && selectedIndex < filteredItems.length) {
          choose(filteredItems[selectedIndex]);
        } else if (filter.trim()) {
          onRunCommand(filter.trim());
        }
        break;
      case 'Escape':
        event.preventDefault();
        onClose();
        break;
    }
  }
</script>

{#snippet list(headed: boolean)}
  <div class="autocomplete-list">
    {#if filteredItems.length > 0}
      {#if headed}<div class="autocomplete-section">Connections</div>{/if}
      {#each filteredItems as item, i (item.uri ?? item.kind + ':' + (item.shell ? item.shell.host.uri + item.shell.command : item.name))}
        <button
          class="autocomplete-item"
          class:selected={i === selectedIndex}
          aria-disabled={item.disabled || undefined}
          class:unavailable={item.disabled}
          data-shell={item.shell?.command}
          onclick={() => choose(item)}
        >
          <span class="item-kind">{kindIcon(item.kind)}</span>
          <span class="item-name">{itemLabel(item)}</span>
          {#if item.detail}
            <span class="item-uri">{item.detail}</span>
          {:else if item.uri}
            <span class="item-uri">{item.uri}</span>
          {/if}
        </button>
      {/each}
    {:else if filter.trim()}
      <div class="autocomplete-hint">Press Enter to run: {filter}</div>
    {/if}
    {#if wslNotice}
      <div class="autocomplete-wsl-notice" data-testid="wsl-notice">{wslNotice}</div>
    {/if}
    {#each Object.values(shellNotices) as notice (notice)}
      <div class="autocomplete-wsl-notice" data-testid="windows-shells-notice">{notice}</div>
    {/each}
    {#if listError}
      <div class="autocomplete-error" role="alert">
        {listError}
        <button class="autocomplete-retry" onclick={() => void loadConnections()}>Retry</button>
      </div>
    {/if}
  </div>
{/snippet}

{#if mode === 'empty-desktop'}
<div class="empty-desktop">
  <div class="empty-page">
    <StartPage noTerminal bind:this={startPage} onTake={take} onLeave={() => inputRef?.focus()} />
  </div>
  <!-- The command bar's place. Its list lies over the page, as the bar's completions do, so nothing moves. -->
  <div class="empty-bar">
    {#if listOpen}<div class="empty-list">{@render list(true)}</div>{/if}
    <input
      class="autocomplete-input"
      bind:this={inputRef}
      bind:value={filter}
      use:tabArrival={tab}
      onkeydown={handleKeydown}
      aria-label="Type a command"
      placeholder="Type a command"
    />
    <button type="button" class="empty-connections" aria-label="Connections" title="Connections (Down arrow)" aria-expanded={listOpen}
      onclick={() => { listAsked = !listAsked; inputRef?.focus(); }}>▾</button>
  </div>
</div>
{:else}
<div class="popup-backdrop" onclick={onClose} onkeydown={(e) => { if (e.key === 'Escape') onClose(); }} role="presentation">
  <div class="popup-container" onclick={(e) => e.stopPropagation()} onkeydown={(e) => { e.stopPropagation(); if (e.key === 'Escape') onClose(); }} role="dialog" aria-modal="true" aria-label="Connection picker" tabindex="-1" use:focusTrap>
    <input
      class="autocomplete-input"
      bind:this={inputRef}
      bind:value={filter}
      onkeydown={handleKeydown}
      placeholder="Type a command or filter..."
    />
    {@render list(false)}
  </div>
</div>
{/if}

<style>
  .autocomplete-wsl-notice {
    padding: 6px 10px;
    font-size: 0.85em;
    color: var(--warning, #d97706);
  }

  .empty-desktop {
    display: flex;
    flex-direction: column;
    height: 100%;
  }

  .empty-page {
    flex: 1;
    min-height: 0;
    overflow-y: auto;
    padding: 0 var(--spacing-md);
  }

  .empty-bar {
    position: relative;
    display: flex;
    gap: var(--spacing-sm);
    margin: var(--spacing-xs) var(--spacing-sm) var(--spacing-sm);
  }

  .empty-list {
    position: absolute;
    bottom: 100%;
    left: 0;
    width: min(560px, 100%);
    margin-bottom: 4px;
    z-index: 5;
  }

  .empty-connections {
    flex: none;
    width: 44px;
    background-color: var(--bg-secondary);
    border: 1px solid var(--border-color);
    border-radius: 6px;
    color: var(--text-muted);
    cursor: pointer;
  }

  .empty-connections:hover {
    background-color: var(--bg-tertiary);
  }

  .autocomplete-input {
    width: 100%;
    padding: 10px 14px;
    font-size: calc(14 * var(--px));
    background-color: var(--bg-secondary);
    border: 1px solid var(--border-color);
    border-radius: 8px;
    color: var(--text-primary);
    outline: none;
    box-sizing: border-box;
  }

  .autocomplete-input:focus {
    border-color: var(--accent);
  }

  .autocomplete-list {
    margin-top: 4px;
    background-color: var(--bg-secondary);
    border: 1px solid var(--border-color);
    border-radius: 8px;
    max-height: 300px;
    overflow-y: auto;
  }

  .autocomplete-section {
    padding: 8px 14px 4px;
    font-size: calc(11 * var(--px));
    font-weight: 600;
    color: var(--text-subtle);
    text-transform: uppercase;
    letter-spacing: 0.05em;
  }

  .autocomplete-item {
    display: flex;
    align-items: center;
    gap: 10px;
    padding: 8px 14px;
    width: 100%;
    border: none;
    background: none;
    cursor: pointer;
    font-size: calc(13 * var(--px));
    color: var(--text-muted);
    text-align: left;
  }

  .autocomplete-item:hover {
    background-color: var(--bg-tertiary);
  }

  .autocomplete-item.selected {
    background-color: var(--bg-tertiary);
    color: var(--text-primary);
  }

  /* A shell's name says everything; the host beside it, already the row above, gives way. */
  .autocomplete-item[data-shell]:not(.unavailable) .item-name {
    flex: 0 1 auto;
  }

  .autocomplete-item[data-shell]:not(.unavailable) .item-uri {
    flex: 1 1 0;
    min-width: 0;
    text-align: right;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .autocomplete-item.unavailable {
    opacity: 0.6;
    cursor: default;
  }

  .item-kind {
    font-size: calc(10 * var(--px));
    font-weight: 700;
    color: var(--text-subtle);
    min-width: 28px;
  }

  .item-name {
    flex: 1;
    font-weight: 500;
  }

  .item-uri {
    color: var(--text-subtle);
    font-size: calc(12 * var(--px));
  }

  .autocomplete-hint {
    padding: 12px 14px;
    font-size: calc(13 * var(--px));
    color: var(--text-subtle);
    font-style: italic;
  }

  .autocomplete-error {
    display: flex;
    align-items: center;
    gap: 10px;
    padding: 10px 14px;
    font-size: calc(13 * var(--px));
    color: var(--intent-error);
  }

  .autocomplete-retry {
    padding: 2px 10px;
    font-size: calc(12 * var(--px));
    background: none;
    border: 1px solid var(--border-color);
    border-radius: 4px;
    color: var(--text-muted);
    cursor: pointer;
  }

  .autocomplete-retry:hover {
    background-color: var(--bg-tertiary);
  }

  .popup-backdrop {
    position: fixed;
    inset: 0;
    z-index: 100;
    display: flex;
    align-items: flex-end;
    justify-content: center;
    padding-bottom: 60px;
    background-color: var(--scrim-overlay);
  }

  .popup-container {
    width: 400px;
    max-width: 90vw;
    box-shadow: 0 8px 32px var(--scrim-overlay);
  }
</style>

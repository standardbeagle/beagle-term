<script lang="ts">
  /**
   * The connections popover (spec v11 §4.2, §9.2): every host this window knows, one row each —
   * what is open on it, what is not open here, and what can be done about it: a new desktop
   * there, Reconnect or Cancel when it is down or on its way back. "Manage connections…" ends it.
   *
   * Opened from the footer strip and anchored to it. Rendered outside the rail (the rail is a size
   * container, which traps `position: fixed`). Escape and a click outside close it; focus goes
   * back to the strip.
   */
  import { onMount, tick } from 'svelte';
  import type { HostActName } from '$lib/utils/connection-summary';
  import type { HostRow } from '$lib/utils/host-rows';
  import StateOrb, { type OrbState } from './StateOrb.svelte';
  import RailIcon from './rail-icons.svelte';
  import { hostNames, hostRename, MAX_HOST_NAME } from '$lib/stores/host-names.svelte';
  import { hostTitleOf } from '$lib/utils/host-name';

  interface Props {
    rows: HostRow[];
    anchorRect: DOMRect;
    collapsed: boolean;
    onClose: (returnFocus: boolean) => void;
    onNewDesktop: (row: HostRow) => void;
    onAct: (row: HostRow, act: HostActName) => void;
    onManage: () => void;
  }

  let { rows, anchorRect, collapsed, onClose, onNewDesktop, onAct, onManage }: Props = $props();

  let popEl: HTMLDivElement | undefined = $state();

  function orbOf(row: HostRow): OrbState {
    if (row.state === 'disconnected' || row.state === 'failed') return 'off';
    if (row.state === 'connecting' || row.state === 'reconnecting') return 'stalled';
    return 'done';
  }

  // Above the strip on a wide rail; beside it on a collapsed one.
  const style = $derived(
    collapsed
      ? `left: ${anchorRect.right + 6}px; bottom: ${Math.max(8, window.innerHeight - anchorRect.bottom)}px;`
      : `left: ${anchorRect.left}px; bottom: ${window.innerHeight - anchorRect.top + 6}px; min-width: ${Math.max(240, anchorRect.width)}px;`
  );

  function onKeydown(e: KeyboardEvent) {
    if (e.key === 'Escape') {
      e.preventDefault();
      e.stopPropagation();
      onClose(true);
    }
  }

  /**
   * An act changes its own row: Disconnect becomes Reconnect, Reconnect becomes Cancel. The button
   * that had focus is then gone, focus falls to the document, and Escape (handled here) stops
   * closing the popover. Focus stays on the row the person acted on, else the popover.
   */
  let actedKey: string | null = null;
  function act(row: HostRow, name: HostActName) {
    actedKey = row.key;
    onAct(row, name);
  }
  $effect(() => {
    void rows;
    void tick().then(() => {
      if (!popEl || popEl.contains(document.activeElement)) return;
      if (document.activeElement && document.activeElement !== document.body) return;
      const row = actedKey
        ? [...popEl.querySelectorAll<HTMLElement>('[data-testid="host-row"]')].find((r) => r.dataset.connectionKey === actedKey)
        : undefined;
      (row?.querySelector<HTMLElement>('button:not([disabled])') ?? popEl).focus();
    });
  });

  /**
   * Renaming a host: the user's own name for it, kept across restarts and used everywhere the
   * host is named (`hostNames`). A blank name gives the host back its own name.
   */
  let renamingKey = $state<string | null>(null);
  let draft = $state('');
  function startRename(row: HostRow) {
    renamingKey = row.key;
    draft = hostRename(row.key) ?? row.label;
    void tick().then(() => {
      const input = popEl?.querySelector<HTMLInputElement>('[data-testid="host-rename-input"]');
      input?.focus();
      input?.select();
    });
  }
  function commitRename() {
    if (renamingKey === null) return;
    const key = renamingKey;
    renamingKey = null;
    hostNames.rename(key, draft);
    actedKey = key;
  }
  function onRenameKeydown(e: KeyboardEvent) {
    if (e.key === 'Enter') {
      e.preventDefault();
      commitRename();
    } else if (e.key === 'Escape') {
      // Cancels the rename, not the popover.
      e.preventDefault();
      e.stopPropagation();
      actedKey = renamingKey;
      renamingKey = null;
    }
  }

  onMount(() => {
    void tick().then(() => popEl?.querySelector<HTMLElement>('button:not([disabled])')?.focus());
    const outside = (e: PointerEvent) => {
      if (popEl && !popEl.contains(e.target as Node)) onClose(false);
    };
    // Registered after this click's own pointerdown has gone by.
    const timer = setTimeout(() => window.addEventListener('pointerdown', outside, true), 0);
    return () => {
      clearTimeout(timer);
      window.removeEventListener('pointerdown', outside, true);
    };
  });
</script>

<!-- svelte-ignore a11y_no_noninteractive_element_interactions -->
<div
  bind:this={popEl}
  class="pop"
  role="dialog"
  aria-label="Connections"
  tabindex="-1"
  data-testid="connections-popover"
  {style}
  onkeydown={onKeydown}
>
  {#each rows as row (row.key)}
    <div class="hrow" data-testid="host-row" data-connection-key={row.key} data-state={row.state} data-pinned={row.pinned || undefined} data-idle={row.idle || undefined}>
      <span class="lead"><StateOrb state={orbOf(row)} /></span>
      <span class="tx">
        {#if renamingKey === row.key}
          <input
            class="rename"
            data-testid="host-rename-input"
            aria-label={`Name for ${row.key}`}
            placeholder="Its own name"
            maxlength={MAX_HOST_NAME}
            bind:value={draft}
            onkeydown={onRenameKeydown}
            onblur={commitRename}
          />
        {:else}
          <!-- svelte-ignore a11y_no_static_element_interactions -->
          <span class="t" title={hostTitleOf(row.key, row.label)} ondblclick={() => startRename(row)}>{row.label}</span>
        {/if}
        <span class="mm">
          {#each row.phrases as p, i (i)}<span class="ph">{p}</span>{/each}
          {#if row.status}<span class="ph" data-testid="host-status">{row.status}</span>{/if}
        </span>
      </span>
      <button
        type="button"
        class="add"
        data-testid="host-rename"
        aria-label={`Rename ${row.label}`}
        title={hostRename(row.key) ? `Rename ${row.label} (clear the name to go back to ${row.key})` : `Rename ${row.label}`}
        onclick={() => startRename(row)}
      ><RailIcon name="pencil" size={12} /></button>
      {#each row.acts as a (a.act)}
        <button
          type="button"
          class="act"
          class:q={a.act === 'cancel' || a.act === 'disconnect'}
          disabled={a.disabled}
          data-act={a.act}
          aria-label={`${a.label.replace(/…$/, '')} ${row.label}`}
          onclick={() => act(row, a.act)}
        >{a.label}</button>
      {/each}
      <button
        type="button"
        class="add"
        disabled={!row.canCreate}
        aria-label={`New desktop on ${row.label}`}
        title={`New desktop on ${row.label}`}
        onclick={() => onNewDesktop(row)}
      ><RailIcon name="plus" size={12} /></button>
    </div>
  {/each}
  <div class="msep" role="separator"></div>
  <button type="button" class="mi" onclick={onManage}>Manage connections…</button>
</div>

<style>
  .rename {
    width: 100%;
    font: inherit;
    font-weight: 600;
    color: inherit;
    background: var(--bg-primary, transparent);
    border: 1px solid var(--accent, currentColor);
    border-radius: 3px;
    padding: 0 4px;
    box-sizing: border-box;
  }

  .pop {
    position: fixed;
    z-index: 10000;
    max-width: min(360px, calc(100vw - 16px));
    max-height: 60vh;
    overflow-y: auto;
    background: var(--surface-raised);
    border: 1px solid var(--border-strong);
    border-radius: 8px;
    box-shadow: 0 6px 20px rgb(0 0 0 / 0.25);
    padding: 5px;
    font-family: var(--font-ui);
    font-size: var(--fs-meta);
    color: var(--text-primary);
  }

  .hrow {
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 6px 8px;
    border-radius: 4px;
  }

  .hrow:hover {
    background: var(--rail-hover);
  }

  .lead {
    flex: none;
    display: grid;
    place-items: center;
    width: 14px;
  }

  .hrow[data-state='connected'] .lead {
    color: var(--st-done);
  }

  .hrow[data-state='disconnected'] .lead,
  .hrow[data-state='failed'] .lead {
    color: var(--st-off);
  }

  .hrow[data-state='connecting'] .lead,
  .hrow[data-state='reconnecting'] .lead {
    color: var(--st-stalled);
  }

  .tx {
    flex: 1;
    min-width: 0;
    display: flex;
    flex-direction: column;
    gap: 1px;
  }

  .t {
    color: var(--text-primary);
    overflow: hidden;
    white-space: nowrap;
    text-overflow: ellipsis;
  }

  .mm {
    color: var(--text-muted);
    display: flex;
    flex-wrap: wrap;
  }

  .ph {
    white-space: nowrap;
  }

  .ph + .ph::before {
    content: '·';
    margin: 0 5px;
  }

  .act {
    flex: none;
    height: 24px;
    padding: 0 9px;
    border-radius: 4px;
    border: 1px solid var(--border-strong);
    background: var(--surface-base);
    color: var(--text-primary);
    font: inherit;
    cursor: pointer;
    white-space: nowrap;
  }

  .act.q {
    border-color: transparent;
    background: transparent;
    color: var(--text-muted);
  }

  .act:hover:not(:disabled) {
    background: var(--surface-hover);
    color: var(--text-primary);
  }

  .act:disabled {
    opacity: 0.6;
    cursor: default;
  }

  .add {
    flex: none;
    display: grid;
    place-items: center;
    width: 24px;
    height: 24px;
    border: none;
    border-radius: 4px;
    background: transparent;
    color: var(--text-muted);
    cursor: pointer;
  }

  .add:hover:not(:disabled) {
    background: var(--surface-hover);
    color: var(--text-primary);
  }

  .add:disabled {
    opacity: 0.4;
    cursor: default;
  }

  .msep {
    height: 1px;
    margin: 4px 6px;
    background: var(--border);
  }

  .mi {
    display: flex;
    align-items: center;
    width: 100%;
    min-height: 26px;
    padding: 0 8px;
    border: none;
    border-radius: 4px;
    background: transparent;
    color: var(--text-primary);
    font: inherit;
    text-align: left;
    cursor: pointer;
  }

  .mi:hover {
    background: var(--rail-hover);
  }

  .act:focus-visible,
  .add:focus-visible,
  .mi:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: 1px;
  }
</style>

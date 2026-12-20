<script lang="ts">
  /**
   * The status bar is for the window and the hosts, never the focused tile (core-state UI, Decision 6): the tile's
   * header already says where it is, a few centimetres away, and the bar that described the foreground named the
   * wrong machine. Three zones:
   *  - left: health, only when something is wrong — the backend link, a host down with its Reconnect, a host coming
   *    back with its Cancel; several hosts down fold into `⊘ N hosts down` with a menu;
   *  - middle: the user's own status items (StatusItems), tone as a dot;
   *  - right: the global summary (`! N need you · N working`), the build, and `⋯` (the caller's `rightSlot`).
   * What it used to show for the foreground — its host, its name and process count, `PTY: cmd [pid]`, `Running` — is
   * gone; Switch process (Ctrl+Shift+P), the ports, the rail lenses and New session are in `⋯`.
   */
  import type { Snippet } from 'svelte';
  import { connectionStore } from '$lib/stores/connection.svelte';
  import { hostReconnect, performHostAct } from '$lib/utils/connection-summary';
  import { appHostFacts, buildHostRows } from '$lib/utils/host-rows';
  import { healthItems } from '$lib/utils/status-health';
  import { portal } from '$lib/actions/portal';
  import ContextMenu, { type ContextMenuItem } from './ContextMenu.svelte';
  import StatusItems from './StatusItems.svelte';
  import ConnectionMark from './ConnectionMark.svelte';

  interface Props {
    rightSlot?: Snippet;
    /** Items the bar shows among the user's status items (a port waiting to be forwarded). */
    middleSlot?: Snippet;
  }

  let { rightSlot, middleSlot }: Props = $props();

  // GUI↔backend transport link: whether the GUI can still reach the backend at all.
  const bridgeStatus = $derived(connectionStore.bridgeStatus);
  const bridgeDown = $derived(bridgeStatus !== 'connected');

  const hostActs = hostReconnect();
  const health = $derived(healthItems(buildHostRows(appHostFacts((key) => hostActs.view(key)))));

  let foldButton: HTMLButtonElement | undefined = $state();
  let foldMenu = $state<{ x: number; y: number } | null>(null);
  const foldItems = $derived.by((): ContextMenuItem[] => (health.folded ?? []).flatMap((h) => {
    const act = h.acts.find((a) => a.act === 'reconnect' || a.act === 'reconnect-now' || a.act === 'connect');
    return act ? [{ label: `${act.label} ${h.label}`, testId: 'status-health-host', disabled: act.disabled,
      action: () => performHostAct(act.act, h.key, { label: h.label }) }] : [];
  }));

  function openFold() {
    const r = foldButton?.getBoundingClientRect();
    if (r) foldMenu = { x: r.left, y: r.top - 4 };
  }
  function closeFold() {
    foldButton?.focus({ preventScroll: true });
    foldMenu = null;
  }
</script>

<footer class="status-bar">
  <div class="left" data-testid="status-health">
    {#if bridgeDown}
      <span
        class="item bridge-status"
        class:reconnecting={bridgeStatus === 'connecting'}
        role="status"
        title={bridgeStatus === 'connecting'
          ? 'Reconnecting to the BeagleTerm backend — commands cannot run until the link is restored.'
          : 'Disconnected from the BeagleTerm backend — commands cannot run until the link is restored.'}
      >
        <ConnectionMark kind={bridgeStatus === 'connecting' ? 'reconnecting' : 'down'} />
        {bridgeStatus === 'connecting' ? 'Backend reconnecting…' : 'Backend disconnected'}
      </span>
    {/if}
    {#each health.items as item (item.key)}
      {#if item.key === '*'}
        <button type="button" class="item health" class:down={true} data-testid="status-health-fold" bind:this={foldButton}
          aria-haspopup="menu" aria-expanded={foldMenu !== null} onclick={() => (foldMenu ? closeFold() : openFold())}>
          <ConnectionMark kind="down" /> {item.text}
        </button>
      {:else}
        <span class="item health" class:down={item.glyph === '⊘'} data-testid="status-health-host" data-key={item.key}>
          <ConnectionMark kind={item.glyph === '⊘' ? 'down' : 'reconnecting'} /> {item.text}
        </span>
        {#if item.act}
          {@const act = item.act}
          <button type="button" class="item health-act" data-testid={`status-health-${act.act}`} disabled={act.disabled}
            onclick={() => performHostAct(act.act, item.key)}>{act.label}</button>
        {/if}
      {/if}
    {/each}
  </div>

  <!-- The user's own items: pushed by terminals (bctl status set) and configured in Settings → Status bar. -->
  <div class="middle">
    {@render middleSlot?.()}
    <StatusItems />
  </div>

  <div class="right">
    {#if rightSlot}
      {@render rightSlot()}
    {/if}
  </div>
</footer>

{#if foldMenu}
  <div use:portal data-testid="status-health-menu">
    <ContextMenu items={foldItems} x={foldMenu.x} y={foldMenu.y} label="Hosts down" onClose={closeFold} />
  </div>
{/if}

<style>
  .status-bar {
    display: flex;
    justify-content: space-between;
    align-items: center;
    gap: var(--spacing-md);
    padding: var(--spacing-xs) var(--spacing-md);
    background-color: var(--bg-tertiary);
    border-top: 1px solid var(--border-color);
    font-size: 0.85em;
    color: var(--fg-secondary);
    min-height: 24px;
    /* A tablet's maximized window is narrower than everything the bar can hold. What does not fit
       is clipped here rather than overflowing the window, which made the whole page pannable. */
    min-width: 0;
    overflow-x: clip;
  }

  .left,
  .middle,
  .right {
    display: flex;
    align-items: center;
    gap: var(--spacing-sm);
    min-width: 0;
  }

  .left { flex: 0 1 auto; }
  .middle { flex: 1 1 auto; justify-content: flex-end; }
  .right { flex: 0 0 auto; }

  .item {
    display: inline-flex;
    align-items: center;
    gap: 4px;
    white-space: nowrap;
  }

  .bridge-status,
  .health.down { color: var(--state-off); }
  .bridge-status.reconnecting,
  .health:not(.down) { color: var(--fg-muted); }

  button.health,
  .health-act {
    background: none;
    border: none;
    padding: 0 2px;
    font: inherit;
    cursor: pointer;
  }
  .health-act { color: var(--intent-info); }
  .health-act:hover,
  button.health:hover { text-decoration: underline; }
  .health-act:disabled { opacity: 0.6; cursor: default; text-decoration: none; }
</style>

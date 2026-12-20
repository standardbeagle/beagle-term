<script lang="ts">
  /**
   * A surface's connection from this window, beside its tman state: the rail's host for the machine
   * (contributed through the pinned-hosts seam, so the same row the rail lists), whether the window is
   * connected to it, and the one click that opens it — Connect when nothing is, New desktop once it is.
   * Nothing here connects on its own.
   */
  import type { FleetMachine } from '$lib/types/fleet';
  import { pinnedHosts } from '$lib/stores/pinned-hosts.svelte';
  import { connectionStore } from '$lib/stores/connection.svelte';
  import { hostDesktopsStore } from '$lib/stores/host-desktops.svelte';
  import { performHostAct } from '$lib/utils/connection-summary';

  let { machine }: { machine: FleetMachine } = $props();

  const host = $derived(machine.ssh ? pinnedHosts.list().find((h) => h.configuredUri === `workspace://${machine.ssh}`) : undefined);
  const state = $derived(host ? connectionStore.getConnectionState(host.key)?.state : undefined);
  const away = $derived(host ? connectionStore.getConnectionState(host.key)?.away === true : false);
  const word = $derived(
    state === 'connected' ? 'connected'
      : away ? 'away'
      : state === 'connecting' || state === 'reconnecting' ? `${state}…`
        : state === 'failed' ? 'unreachable'
          : 'not connected'
  );
  const busy = $derived(!away && (state === 'connecting' || state === 'reconnecting'));
</script>

{#if host}
  <span class="conn" data-testid="fleet-surface-connection" data-connection-key={host.key} data-state={state ?? 'none'}>
    <span class="word">{word}</span>
    {#if state === 'connected'}
      <button
        type="button"
        data-act="new-desktop"
        aria-label={`New desktop on ${machine.name}`}
        onclick={() => performHostAct('new-desktop', host.key, { newDesktop: (uri) => hostDesktopsStore.createOn(uri) })}
      >New desktop</button>
    {:else}
      <button
        type="button"
        data-act="connect"
        aria-label={`Connect ${machine.name}`}
        disabled={busy}
        onclick={() => performHostAct('connect', host.key, { label: machine.name })}
      >Connect</button>
    {/if}
  </span>
{/if}

<style>
  .conn {
    display: inline-flex;
    align-items: center;
    gap: 6px;
    margin-left: auto;
    font-size: var(--fs-meta, 11px);
    color: var(--text-muted);
  }
  button {
    font: inherit;
    font-size: var(--fs-meta, 11px);
    padding: 1px 8px;
    border: 1px solid var(--border-color, currentColor);
    border-radius: 4px;
    background: transparent;
    color: var(--text-primary, inherit);
    cursor: pointer;
  }
  button:hover:not(:disabled) {
    background: var(--bg-hover, rgba(127, 127, 127, 0.12));
  }
  button:disabled {
    opacity: 0.5;
    cursor: default;
  }
</style>

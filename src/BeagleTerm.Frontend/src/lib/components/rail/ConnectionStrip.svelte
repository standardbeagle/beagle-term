<script lang="ts">
  /**
   * The footer's connection strip (spec v11 §4.2): one phrase with nothing wrong ("4 hosts
   * connected"), the worst host and its state otherwise ("prod-db · reconnecting"). Opens the
   * connections popover. On a collapsed rail it is the orb alone, named in full.
   */
  import { stripSummary } from '$lib/utils/connection-summary';
  import type { HostRow } from '$lib/utils/host-rows';
  import StateOrb, { type OrbState } from './StateOrb.svelte';
  import { hostRecovery } from '$lib/stores/host-recovery.svelte';
  import { connectionStore } from '$lib/stores/connection.svelte';

  interface Props {
    rows: HostRow[];
    open: boolean;
    collapsed: boolean;
    onToggle: () => void;
    el?: HTMLButtonElement;
  }

  let { rows, open, collapsed, onToggle, el = $bindable() }: Props = $props();

  /** Without the backend no host's state is known: no tick, no "connected". */
  const linkDown = $derived(connectionStore.bridgeStatus !== 'connected');
  const summary = $derived(stripSummary(rows.map((r) => ({
    key: r.key, label: r.label, state: r.state, failureReason: r.failureReason, away: r.away, recovering: hostRecovery.recoveringOn(r.key), idle: r.idle
  })), linkDown));
  const orb = $derived<OrbState>(
    linkDown ? 'stalled'
      : !summary.worst ? (summary.restoring ? 'working' : 'done')
      : summary.worst.state === 'disconnected' || summary.worst.state === 'failed' ? 'off'
      : 'stalled'
  );
  const name = $derived(`Connections: ${summary.phrases.join(', ')}`);
</script>

<button
  bind:this={el}
  type="button"
  class="conn"
  class:open
  class:bad={!!summary.worst}
  class:stale={linkDown}
  class:collapsed
  data-testid="connection-strip"
  data-state={linkDown ? 'link-down' : summary.worst?.state ?? (summary.restoring ? 'restoring' : 'connected')}
  aria-haspopup="dialog"
  aria-expanded={open}
  aria-label={name}
  title={name}
  onclick={onToggle}
>
  <StateOrb state={orb} />
  {#if !collapsed}
    <span class="w">{#each summary.phrases as p, i (i)}<span class="ph">{p}</span>{/each}</span>
  {/if}
</button>

<style>
  .conn {
    flex: 1;
    min-width: 0;
    display: flex;
    align-items: center;
    gap: 7px;
    height: 26px;
    padding: 0 6px;
    border: none;
    border-radius: 4px;
    background: transparent;
    font: inherit;
    font-size: var(--fs-meta);
    color: var(--text-muted);
    cursor: pointer;
    text-align: left;
  }

  .conn.collapsed {
    flex: none;
    justify-content: center;
    width: 26px;
    padding: 0;
  }

  .conn:hover,
  .conn.open {
    background: var(--rail-hover);
    color: var(--text-primary);
  }

  .conn.bad {
    color: var(--text-primary);
  }

  .conn.stale .w {
    opacity: 0.7;
  }

  .conn:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: 1px;
  }

  .w {
    min-width: 0;
    overflow: hidden;
    white-space: nowrap;
    text-overflow: ellipsis;
  }

  .ph + .ph::before {
    content: '·';
    margin: 0 5px;
    color: var(--text-muted);
  }
</style>

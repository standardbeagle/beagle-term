<script lang="ts" module>
  import type { SessionManagerState } from '$lib/types/session-models';

  /** The tag's border style, from the connection state (spec v11 §4.2). */
  export type HostTagCondition = 'ok' | 're' | 'down';

  export function hostTagCondition(state: SessionManagerState | undefined): HostTagCondition {
    if (state === 'disconnected' || state === 'failed') return 'down';
    if (state === 'reconnecting') return 're';
    return 'ok';
  }
</script>

<script lang="ts">
  /**
   * Where the work runs: a neutral tag, class `connection-badge` (§9.1). Never rendered for a
   * local desktop and never empty — the caller passes a label or does not render it.
   *
   * Solid when connected, dashed amber while (re)connecting, dashed red when the host is gone.
   * The dot takes the connection profile's colour, so two hosts read apart without a word.
   */
  import RailIcon from './rail-icons.svelte';

  interface Props {
    label: string;
    /** Full description for the tooltip, e.g. "ssh devbox · reconnecting". */
    title?: string;
    state?: SessionManagerState;
    color?: string;
  }

  let { label, title, state, color }: Props = $props();

  const condition = $derived(hostTagCondition(state));
</script>

<span class="host connection-badge" data-c={condition} title={title ?? label} style:--hc={color}>
  {#if condition === 'ok'}
    <i aria-hidden="true"></i>
  {:else}
    <RailIcon name="retry" size={10} />
  {/if}
  <b>{label}</b>
</span>

<style>
  .host {
    display: inline-flex;
    align-items: center;
    gap: 4px;
    height: 1.5em;
    padding: 0 5px;
    border-radius: 4px;
    border: 1px solid var(--border-strong);
    color: var(--text-muted);
    max-width: 100%;
    min-width: 0;
    vertical-align: middle;
    box-sizing: border-box;
  }

  /* A host name is cut only when it alone is wider than the rail; the tooltip has it whole. */
  .host b {
    min-width: 0;
    font-weight: 400;
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .host i {
    width: 6px;
    height: 6px;
    border-radius: 50%;
    background: var(--hc, var(--text-subtle));
    flex: none;
  }

  .host[data-c='re'] {
    border: 1px dashed var(--st-stalled);
    color: var(--text-primary);
  }

  .host[data-c='down'] {
    border: 1px dashed var(--st-error);
    color: var(--text-primary);
  }
</style>

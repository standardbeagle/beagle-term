<script lang="ts" module>
  /**
   * How a connection is, when it is not simply fine. Nothing is drawn for a healthy one: a host that works is the
   * normal case, and a mark on every row would teach the eye to skip the one that matters.
   *
   *   reconnecting  amber circular arrow, still — coming back; nothing for the user to do yet
   *   down          red broken link — gone; Reconnect is the user's
   *   upgrading     an arrow up out of a ring — its server is being replaced; it comes back by itself
   */
  export type ConnectionMarkKind = 'reconnecting' | 'down' | 'upgrading';
</script>

<script lang="ts">
  /**
   * A connection's condition as a STATIC mark on a process icon, a rail tag or the status bar (never a spinner or a
   * pulse: a connection that is coming back is not asking the user for anything, and motion on it read as "needs
   * you" beside the rings and orbs whose motion means exactly that). Shape says it without colour — a closed arrow, a
   * broken line, an arrow out of a ring — and colour confirms it. The reason is the host's tooltip, which the caller
   * gives on the element that holds the mark.
   */
  interface Props {
    kind: ConnectionMarkKind;
    size?: number;
  }

  let { kind, size = 12 }: Props = $props();
</script>

<svg class="connection-mark" data-kind={kind} width={size} height={size} viewBox="0 0 24 24" aria-hidden="true" focusable="false">
  {#if kind === 'reconnecting'}
    <path d="M20 12a8 8 0 1 1-2.3-5.7" fill="none" stroke="currentColor" stroke-width="2.6" stroke-linecap="round" />
    <path d="M20 3v5h-5" fill="none" stroke="currentColor" stroke-width="2.6" stroke-linecap="round" stroke-linejoin="round" />
  {:else if kind === 'down'}
    <path d="M3 12h5m8 0h5M9 8l6 8m0-8-6 8" fill="none" stroke="currentColor" stroke-width="2.6" stroke-linecap="round" />
  {:else}
    <circle cx="12" cy="12" r="9" fill="none" stroke="currentColor" stroke-width="2.2" opacity=".45" />
    <path d="M12 17V7m-4 4 4-4 4 4" fill="none" stroke="currentColor" stroke-width="2.6" stroke-linecap="round" stroke-linejoin="round" />
  {/if}
</svg>

<style>
  .connection-mark {
    flex: none;
    vertical-align: middle;
  }

  .connection-mark[data-kind='reconnecting'] { color: var(--intent-warning); }
  .connection-mark[data-kind='down'] { color: var(--state-off, var(--intent-error)); }
  .connection-mark[data-kind='upgrading'] { color: var(--text-subtle, var(--fg-muted)); }
</style>

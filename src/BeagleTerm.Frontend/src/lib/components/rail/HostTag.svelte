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
   * The dot takes the connection profile's colour, so two hosts read apart without a word. Nothing on it
   * moves (ConnectionMark): reconnecting, down and upgrading are still marks, and the tooltip says why.
   */
  import ConnectionMark from '../ConnectionMark.svelte';
  import { upgradeLabel, upgradeTooltip, type LiveUpgradeStatus } from '$lib/utils/live-upgrade';
  import { EARLY_BUILD_LABEL, earlyBuildTooltip, type EarlyBuild } from '$lib/utils/early-build';
  import UpgradeNow from './UpgradeNow.svelte';

  interface Props {
    label: string;
    /** Full description for the tooltip, e.g. "ssh devbox · reconnecting". */
    title?: string;
    state?: SessionManagerState;
    color?: string;
    /**
     * An automatic live upgrade of the host's server, running or just done (live-upgrade store): the tag says
     * "upgrading" / "upgraded" and its tooltip the version change. A status only — it replaces the reconnecting look
     * the upgrade's own reconnect would otherwise show.
     */
    upgrade?: LiveUpgradeStatus | null;
    /** The host keeps an early build of the session server for now: the tag says so, its tooltip which one and until when. */
    early?: EarlyBuild | null;
    /**
     * The name says nothing the row does not already (a desktop named after its host, this computer, a host known only
     * by its system name): while it is connected and not upgrading the tag is its status dot alone, the name in the
     * tooltip and for a screen reader. A host that is down or upgrading always shows its whole tag.
     */
    quiet?: boolean;
    /** The caller offers a pending upgrade's "Upgrade now" itself. */
    offered?: boolean;
  }

  let { label, title, state, color, upgrade = null, early = null, quiet = false, offered = false }: Props = $props();

  const condition = $derived(upgrade ? 'ok' : hostTagCondition(state));
  const hushed = $derived(quiet && condition === 'ok' && !upgrade && !early);
  const tip = $derived(upgrade ? `${title ?? label} · ${upgradeTooltip(upgrade)}` : early ? `${title ?? label} · ${earlyBuildTooltip(early)}` : (title ?? label));
</script>

<span class="host connection-badge" class:quiet={hushed} data-c={condition} data-upgrade={upgrade?.phase} data-quiet={hushed || undefined} title={tip} style:--hc={color}>
  {#if upgrade?.phase === 'upgrading'}
    <ConnectionMark kind="upgrading" size={10} />
  {:else if condition === 'ok'}
    <i aria-hidden="true"></i>
  {:else}
    <ConnectionMark kind={condition === 'down' ? 'down' : 'reconnecting'} size={10} />
  {/if}
  <b class:sr={hushed}>{label}</b>
  {#if upgrade}<em class="upgrade" data-testid="host-upgrade">{upgradeLabel(upgrade)}</em>
  {:else if early}<em class="upgrade" data-testid="host-early-build">{EARLY_BUILD_LABEL}</em>{/if}
  {#if upgrade?.phase === 'pending' && !offered}<UpgradeNow connectionKey={upgrade.connectionKey} />{/if}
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

  /* Quiet: the status dot alone; the name stays for assistive tech and the tooltip. */
  .host.quiet {
    border-color: transparent;
    padding: 0 2px;
  }

  .host b.sr {
    position: absolute;
    width: 1px;
    height: 1px;
    overflow: hidden;
    clip-path: inset(50%);
    white-space: nowrap;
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

  .upgrade {
    font-style: normal;
    color: var(--text-subtle);
    white-space: nowrap;
  }

  .host[data-upgrade='upgraded'] .upgrade {
    color: var(--st-done);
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

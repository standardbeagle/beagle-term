<script lang="ts">
  /**
   * A tab whose host needs something before it can connect: what, the exact command and where it
   * runs, what it opens up, and the ways on. Nothing runs without a press (host-install.ts asks first).
   */
  import type { HostSetup } from '$lib/stores/connection.svelte';
  import { installOnHost, openOverSsh } from '$lib/utils/host-install';

  interface Props {
    setup: HostSetup;
    host: string;
    onRetry: () => void;
  }

  let { setup, host, onRetry }: Props = $props();
</script>

<div class="setup" role="alert" data-testid="host-setup-card">
  <p class="what"><strong>{host} needs setup:</strong> {setup.reason}.</p>
  {#if setup.command}
    <p>Run this on {setup.runOn ?? host}:</p>
    <code>{setup.command}</code>
    {#if setup.opens}<p class="opens">What it does: {setup.opens}.</p>{/if}
  {:else if setup.advice}
    <p>{setup.advice}</p>
  {/if}
  <div class="acts">
    <button type="button" data-testid="host-setup-retry" onclick={onRetry}>Try again</button>
    {#if setup.sshUri}
      <button type="button" data-testid="host-setup-ssh" onclick={() => openOverSsh(host, setup.sshUri!)}>Connect over SSH</button>
    {/if}
    {#if setup.command}
      <button type="button" onclick={() => navigator.clipboard?.writeText(setup.command!)}>Copy command</button>
    {/if}
    {#if setup.command && setup.terminal?.length}
      <button type="button" onclick={() => installOnHost(host, setup.command, setup.terminal)}>Install it for me…</button>
    {/if}
  </div>
</div>

<style>
  .setup {
    margin: var(--spacing-xs);
    padding: var(--spacing-sm);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    background: var(--bg-secondary);
    color: var(--text-primary);
    font-size: 0.9em;
  }

  p {
    margin: 0 0 var(--spacing-xs);
  }

  code {
    display: block;
    max-height: 8em;
    overflow: auto;
    margin: 0 0 var(--spacing-xs);
    padding: var(--spacing-xs);
    background: var(--bg-tertiary);
    font-family: var(--font-mono, monospace);
    white-space: pre-wrap;
    overflow-wrap: anywhere;
    user-select: text;
  }

  .opens {
    color: var(--tx-warn);
  }

  .acts {
    display: flex;
    flex-wrap: wrap;
    gap: var(--spacing-xs);
  }
</style>

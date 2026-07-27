<script lang="ts">
  import { portForwardStore } from '$lib/stores/port-forward.svelte';

  const prompts = $derived(portForwardStore.prompts);

  function label(p: { serviceName?: string; processName?: string }): string {
    return p.serviceName ?? p.processName ?? 'A service';
  }
</script>

{#if prompts.length > 0}
  <div class="toast-stack" role="region" aria-label="Port forward prompts">
    {#each prompts as p (p.key)}
      <div class="toast" data-testid="forward-prompt" data-remote-port={p.remotePort}>
        <div class="toast-body">
          <span class="toast-title">{label(p)} is listening on <b>:{p.remotePort}</b></span>
          <span class="toast-sub">{p.host} — forward to <code>localhost:{p.remotePort}</code>?</span>
        </div>
        <div class="toast-actions">
          <button
            class="btn primary"
            data-testid="forward-accept"
            onclick={() => portForwardStore.startForward(p.sessionManagerId, p.remotePort)}
            title="Forward this port now">Forward</button>
          <button
            class="btn"
            onclick={() => portForwardStore.setPolicy(p.sessionManagerId, p.remotePort, 'always')}
            title="Always forward this port on this connection">Always</button>
          <button
            class="btn ghost"
            onclick={() => portForwardStore.dismissPrompt(p.key)}
            title="Dismiss (ask again next time)">Ignore</button>
          <button
            class="btn ghost"
            onclick={() => portForwardStore.setPolicy(p.sessionManagerId, p.remotePort, 'never')}
            title="Never forward this port on this connection">Never</button>
        </div>
      </div>
    {/each}
  </div>
{/if}

<style>
  .toast-stack {
    position: fixed;
    right: 12px;
    bottom: 12px;
    display: flex;
    flex-direction: column;
    gap: 8px;
    z-index: 10050;
    max-width: 360px;
  }

  .toast {
    background: var(--bg-secondary);
    border: 1px solid var(--border-color);
    border-left: 3px solid var(--accent-blue);
    border-radius: var(--border-radius);
    box-shadow: 0 4px 14px var(--scrim-overlay);
    padding: 10px 12px;
    font-family: var(--font-mono);
    font-size: calc(var(--font-size) * 0.82);
  }

  .toast-body {
    display: flex;
    flex-direction: column;
    gap: 2px;
    margin-bottom: 8px;
  }

  .toast-title {
    color: var(--fg-primary);
  }

  .toast-sub {
    color: var(--fg-muted);
    font-size: calc(var(--font-size) * 0.75);
  }

  .toast-sub code {
    color: var(--fg-primary);
  }

  .toast-actions {
    display: flex;
    gap: 6px;
    flex-wrap: wrap;
  }

  .btn {
    padding: 3px 10px;
    border: 1px solid var(--border-color);
    border-radius: var(--border-radius);
    background: transparent;
    color: var(--fg-primary);
    font-family: var(--font-mono);
    font-size: calc(var(--font-size) * 0.78);
    cursor: pointer;
  }

  .btn:hover {
    background: var(--bg-hover, var(--bg-tertiary));
  }

  .btn.primary {
    background: var(--accent-blue);
    border-color: var(--accent-blue);
    color: var(--bg-primary);
    font-weight: 600;
  }

  .btn.primary:hover {
    background: color-mix(in srgb, var(--accent-blue) 85%, white);
  }

  .btn.ghost {
    color: var(--fg-muted);
  }
</style>

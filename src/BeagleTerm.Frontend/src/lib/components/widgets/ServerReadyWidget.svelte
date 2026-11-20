<script lang="ts">
  import { openPage } from '$lib/stores/browser-open';

  interface Props {
    data: Record<string, unknown>;
  }

  let { data }: Props = $props();

  const url = $derived(data.url as string ?? '');
  const port = $derived(data.port as number | undefined);
  const framework = $derived(data.framework as string | undefined);

  /**
   * A plain widget is handed only its payload and never chooses a session (WidgetRenderer), so the
   * host is whatever the payload names; without one the address is taken as this machine's.
   */
  function openUrl() {
    if (!url) return;
    const str = (k: string) => (typeof data[k] === 'string' ? (data[k] as string) : undefined);
    void openPage({ url, sessionManagerId: str('sessionManagerId'), sessionId: str('sessionId'), processId: str('processId') });
  }
</script>

<div class="widget server-ready">
  <div class="widget-header">
    <span class="status-dot"></span>
    <span class="widget-title">Server Ready</span>
    {#if framework}
      <span class="framework-badge">{framework}</span>
    {/if}
  </div>
  <div class="widget-body">
    <button class="url-link" onclick={openUrl} title="Open in browser">
      {url}
    </button>
    {#if port}
      <span class="port-label">:{port}</span>
    {/if}
  </div>
</div>

<style>
  .server-ready {
    border: 1px solid var(--intent-success);
    border-radius: 6px;
    padding: 8px 12px;
    background-color: color-mix(in srgb, var(--intent-success) 8%, var(--bg-primary));
  }

  .widget-header {
    display: flex;
    align-items: center;
    gap: 8px;
    margin-bottom: 4px;
  }

  .status-dot {
    width: 8px;
    height: 8px;
    border-radius: 50%;
    background-color: var(--intent-success);
    animation: pulse 2s ease-in-out infinite;
  }

  @keyframes pulse {
    0%, 100% { opacity: 1; }
    50% { opacity: 0.4; }
  }

  .widget-title {
    font-weight: 600;
    font-size: 0.85em;
    color: var(--intent-success);
  }

  .framework-badge {
    font-size: 0.7em;
    padding: 1px 6px;
    border-radius: 3px;
    background-color: var(--bg-tertiary);
    color: var(--fg-muted);
  }

  .widget-body {
    display: flex;
    align-items: center;
    gap: 6px;
  }

  .url-link {
    background: none;
    border: none;
    color: var(--accent);
    font-family: var(--font-mono);
    font-size: 0.85em;
    cursor: pointer;
    text-decoration: underline;
    padding: 0;
  }

  .url-link:hover {
    color: var(--fg-primary);
  }

  .port-label {
    font-size: 0.8em;
    color: var(--fg-muted);
    font-family: var(--font-mono);
  }
</style>

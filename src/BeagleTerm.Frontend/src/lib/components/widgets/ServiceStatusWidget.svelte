<script lang="ts">
  import { extractServiceStatusData, isServiceHealthy } from '$lib/utils/service-status';

  interface Props {
    data: Record<string, unknown>;
  }

  let { data }: Props = $props();

  const serviceData = $derived(extractServiceStatusData(data));
  const name = $derived(serviceData.name);
  const status = $derived(serviceData.status);
  const port = $derived(serviceData.port);
  const health = $derived(serviceData.health);
  const uptime = $derived(serviceData.uptime);
  const isHealthy = $derived(isServiceHealthy(status));
</script>

<div class="widget service-status" class:healthy={isHealthy} class:unhealthy={!isHealthy}>
  <div class="service-row">
    <span class="status-dot" class:healthy={isHealthy} class:unhealthy={!isHealthy}></span>
    <span class="service-name">{name}</span>
    {#if port}
      <span class="port">:{port}</span>
    {/if}
    {#if health}
      <span class="health-badge" class:healthy={isHealthy} class:unhealthy={!isHealthy}>
        {health}
      </span>
    {/if}
    {#if uptime}
      <span class="uptime">{uptime}</span>
    {/if}
  </div>
</div>

<style>
  .service-status {
    border-radius: 6px;
    padding: 6px 12px;
    border: 1px solid var(--border-color);
    background-color: var(--bg-secondary);
  }

  .service-status.healthy {
    border-color: var(--intent-success);
  }

  .service-status.unhealthy {
    border-color: var(--intent-error);
  }

  .service-row {
    display: flex;
    align-items: center;
    gap: 8px;
    font-size: 0.85em;
  }

  .status-dot {
    width: 8px;
    height: 8px;
    border-radius: 50%;
    flex-shrink: 0;
  }

  .status-dot.healthy { background-color: var(--intent-success); }
  .status-dot.unhealthy { background-color: var(--intent-error); }

  .service-name {
    font-weight: 600;
    color: var(--fg-primary);
  }

  .port {
    font-family: var(--font-mono);
    color: var(--fg-muted);
    font-size: 0.9em;
  }

  .health-badge {
    font-size: 0.75em;
    padding: 1px 6px;
    border-radius: 3px;
  }

  .health-badge.healthy {
    background-color: color-mix(in srgb, var(--intent-success) 15%, var(--bg-tertiary));
    color: var(--intent-success);
  }

  .health-badge.unhealthy {
    background-color: color-mix(in srgb, var(--intent-error) 15%, var(--bg-tertiary));
    color: var(--intent-error);
  }

  .uptime {
    margin-left: auto;
    font-size: 0.8em;
    color: var(--fg-muted);
    font-family: var(--font-mono);
  }
</style>

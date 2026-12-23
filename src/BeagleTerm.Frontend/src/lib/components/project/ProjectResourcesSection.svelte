<script lang="ts">
  /**
   * What a project's terminals cost on their hosts: CPU (percent of one core, as `bctl top` shows it) and
   * resident memory of each terminal's whole process tree, the totals, and the ports they listen on. Measured
   * by each host's daemon from /proc; a host that cannot be read shows a dash, never a zero.
   */
  import { upTo } from '$lib/utils/formats.svelte';
  import type { ProjectView } from '$lib/types/project-summary';
  import { formatBytes } from '$lib/utils/format-bytes';

  interface Props {
    project: Pick<ProjectView, 'terminals' | 'resources'>;
  }

  let { project }: Props = $props();

  const r = $derived(project.resources);
  const cpu = (v: number | null) => (v === null ? '–' : `${upTo(v, 1)}%`);
  const mem = (v: number | null) => (v === null ? '–' : formatBytes(v));
</script>

<div data-testid="project-resources">
  {#if !r.measured}
    <p class="empty">The hosts could not read these processes (resources are read from /proc on Linux and WSL).</p>
  {:else}
    <p class="totals">
      <span><strong>{cpu(r.cpuPercent)}</strong> CPU</span>
      <span><strong>{mem(r.rssBytes)}</strong> memory</span>
      <span>{r.ports.length > 0 ? `ports ${r.ports.join(', ')}` : 'no listening ports'}</span>
    </p>
    <table class="per">
      <thead>
        <tr><th scope="col">Terminal</th><th scope="col" class="n">CPU</th><th scope="col" class="n">Memory</th>
          <th scope="col" class="n">Procs</th><th scope="col">Ports</th></tr>
      </thead>
      <tbody>
        {#each project.terminals as t (t.hostKey + '/' + t.processId)}
          <tr data-testid="project-resource-row">
            <td>{t.name}</td>
            <td class="n">{cpu(t.cpuPercent)}</td>
            <td class="n">{mem(t.rssBytes)}</td>
            <td class="n">{t.procs || '–'}</td>
            <td>{t.ports.join(', ')}</td>
          </tr>
        {/each}
      </tbody>
    </table>
  {/if}
</div>

<style>
  .empty {
    margin: 0;
    font-size: var(--fs-meta);
    color: var(--text-subtle);
  }

  .totals {
    display: flex;
    flex-wrap: wrap;
    gap: 4px 16px;
    margin: 0 0 6px;
    font-size: var(--fs-meta);
    font-variant-numeric: tabular-nums;
  }

  .per {
    width: 100%;
    border-collapse: collapse;
    font-size: var(--fs-meta);
  }

  th,
  td {
    text-align: left;
    padding: 2px 6px;
    border-bottom: 1px solid var(--border);
    overflow-wrap: anywhere;
  }

  th {
    color: var(--text-muted);
    font-weight: 600;
  }

  .n {
    text-align: right;
    font-variant-numeric: tabular-nums;
    white-space: nowrap;
  }
</style>

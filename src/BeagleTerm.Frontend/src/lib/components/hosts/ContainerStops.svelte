<script lang="ts">
  /**
   * The containers each connected host's session server stops when nobody uses them: the switch and the limit per host, what
   * a pass would do now and why each stays, and what was stopped, to start again. The daemon decides all of it.
   */
  import { onMount } from 'svelte';
  import { clock } from '$lib/utils/formats.svelte';
  import { containerStopsStore } from '$lib/stores/container-stops.svelte';
  import type { ContainerGroupRow, ContainerStopMode, ContainerStopsHost } from '$lib/types/container-stops';

  interface Props {
    now: number;
    /** Shows a refusal; null clears it. */
    onNotice: (text: string | null) => void;
  }
  let { now, onNotice }: Props = $props();

  const MODES: { value: ContainerStopMode; label: string }[] = [
    { value: 'off', label: 'Off' },
    { value: 'report', label: 'Only report' },
    { value: 'auto', label: 'Stop them' }
  ];
  const STATES: Record<ContainerGroupRow['state'], string> = {
    used: 'in use', idle: 'unused', due: 'would be stopped', stays: 'stays', unproven: "can't be told"
  };

  /** The hosts that have something to show: a runtime, or a reason why they can't say. */
  const hosts = $derived(containerStopsStore.hosts.filter((h) => h.error || (h.result?.supported && (h.result.installed || h.result.stops.length > 0))));
  let busy = $state<string | null>(null);
  let destroyed = false;

  onMount(() => {
    const stop = containerStopsStore.start();
    return () => {
      destroyed = true;
      stop();
    };
  });

  async function act(hostKey: string, what: () => Promise<string | null>) {
    busy = hostKey;
    onNotice(null);
    const refused = await what();
    if (destroyed) return;
    busy = null;
    onNotice(refused);
  }

  function setLimit(h: ContainerStopsHost, input: HTMLInputElement) {
    const limit = input.valueAsNumber;
    if (!Number.isInteger(limit) || limit < 1) {
      input.value = String(h.result!.limit);
      return;
    }
    void act(h.hostKey, () => containerStopsStore.set(h.hostKey, { limit }));
  }

  const nameOf = (group: string) => group.slice(group.indexOf(':') + 1);
</script>

{#if hosts.length > 0}
  <section aria-labelledby="container-stops-title" data-testid="container-stops">
    <h3 id="container-stops-title">Idle containers</h3>
    {#each hosts as h (h.hostKey)}
      <article class="host" data-testid="container-stops-host" data-host={h.hostKey} aria-label="Containers on {h.label}">
        {#if h.result}
          {@const r = h.result}
          {@const due = r.groups.filter((g) => g.state === 'due')}
          {@const open = r.stops.filter((s) => s.state === 'stopped' || s.state === 'planned')}
          <div class="head">
            <span class="name">{h.label}</span>
            <label>Unused for {r.idleMinutes} minutes
              <select data-testid="container-stops-mode" value={r.mode} disabled={r.pinned || busy === h.hostKey}
                title={r.pinned ? "Set by the server's BEAGLE_CONTAINER_STOP" : undefined}
                onchange={(e) => { const mode = e.currentTarget.value as ContainerStopMode; void act(h.hostKey, () => containerStopsStore.set(h.hostKey, { mode })); }}>
                {#each MODES as m (m.value)}<option value={m.value}>{m.label}</option>{/each}
              </select>
            </label>
            <label>at most
              <input type="number" min="1" max="50" data-testid="container-stops-limit" value={r.limit} disabled={busy === h.hostKey}
                onchange={(e) => setLimit(h, e.currentTarget)} />
              at a time
            </label>
            {#if due.length > 0}
              <button type="button" data-testid="container-stops-now" disabled={busy === h.hostKey}
                onclick={() => act(h.hostKey, () => containerStopsStore.stopIdle(h.hostKey))}>Stop {due.length} now</button>
            {/if}
          </div>
          {#if r.problem}<p class="problem" role="status">{r.problem}</p>{/if}
          {#each open as s (s.id)}
            <p class="stop" data-testid="container-stops-stopped">
              <span class="name">{nameOf(s.group)}</span>
              <span class="muted">{s.state === 'stopped' ? 'stopped' : 'being stopped since'} {clock(s.at, now)}{s.problem ? `; ${s.problem}` : ''}</span>
              <button type="button" disabled={busy === h.hostKey} aria-label="Start {nameOf(s.group)} again"
                onclick={() => act(h.hostKey, () => containerStopsStore.startAgain(h.hostKey, s.group))}>Start again</button>
            </p>
          {/each}
          {#if r.groups.length > 0}
            <details>
              <summary>{r.groups.length} running</summary>
              <ul>
                {#each r.groups as g (g.group)}
                  <li data-testid="container-stops-group" data-state={g.state}>
                    <span class="name" title={g.containers.join(', ')}>{nameOf(g.group)}</span>
                    <span class="muted">{STATES[g.state]}: {g.why}</span>
                  </li>
                {/each}
              </ul>
            </details>
          {/if}
        {:else}
          <p class="stop"><span class="name">{h.label}</span> <span class="muted">{h.error}</span></p>
        {/if}
      </article>
    {/each}
  </section>
{/if}

<style>
  h3 {
    margin: 0 0 6px;
    font-size: var(--fs-label);
    font-weight: 600;
    text-transform: uppercase;
    letter-spacing: 0.05em;
    color: var(--text-muted);
  }
  .host { padding: 4px 0; font-size: var(--fs-meta); }
  .head, .stop { display: flex; flex-wrap: wrap; align-items: center; gap: 2px 12px; margin: 0; padding: 2px 0; }
  .name { font-weight: 600; }
  .muted, summary, label { color: var(--text-muted); }
  .problem { margin: 0; color: var(--tx-warn); }
  ul { list-style: none; margin: 0; padding: 0 0 0 12px; }
  li { display: flex; flex-wrap: wrap; gap: 2px 10px; padding: 1px 0; }
  select, input, button {
    background: var(--surface-raised); border: 1px solid var(--border-strong); border-radius: 4px;
    color: var(--text-primary); font: inherit; padding: 1px 6px;
  }
  input { width: 4.5em; }
  button { background: none; cursor: pointer; }
  button:hover:not(:disabled) { background: var(--surface-hover); }
  button:disabled, select:disabled, input:disabled { opacity: 0.5; cursor: default; }
  select:focus-visible, input:focus-visible, button:focus-visible, summary:focus-visible {
    outline: 2px solid var(--focus-ring); outline-offset: 1px;
  }
</style>

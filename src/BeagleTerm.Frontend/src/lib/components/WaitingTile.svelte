<script lang="ts">
  /**
   * A terminal of a layout whose command waits for the user (docs/features/desktop-layouts.md): the command, where it would run,
   * and Start. Nothing runs, and no session is opened, before that.
   */
  import type { DesktopProcess } from '$lib/types/desktop';
  import { commandLine, desktopLayouts } from '$lib/stores/desktop-layouts.svelte';

  let { process }: { process: DesktopProcess } = $props();

  let starting = $state(false);
  let error = $state<string | null>(null);
  const host = $derived(process.source?.kind && process.source.kind !== 'local' ? process.source.uri : null);

  async function start() {
    if (starting) return;
    starting = true;
    error = await desktopLayouts.start(process.id, process.waiting ?? []);
    starting = false;
  }
</script>

<section class="waiting" aria-label={`${process.name} waits to be started`} data-testid="waiting-tile" data-process-id={process.id}>
  <p class="what">This terminal waits for you. It comes from a saved layout, and nothing has run yet.</p>
  <pre data-testid="waiting-command">{commandLine(process.waiting ?? [])}</pre>
  {#if process.startCwd || host}
    <p class="where">{process.startCwd ? `in ${process.startCwd}` : ''}{host ? ` on ${host}` : ''}</p>
  {/if}
  <button type="button" data-testid="waiting-start" disabled={starting} onclick={start}>{starting ? 'Starting…' : 'Start'}</button>
  {#if error}<p class="error" role="alert">{error}</p>{/if}
</section>

<style>
  .waiting {
    display: flex;
    flex-direction: column;
    align-items: flex-start;
    gap: 10px;
    padding: 20px 24px;
    overflow: auto;
  }

  p {
    margin: 0;
    font-size: 0.9em;
    color: var(--text-primary);
    overflow-wrap: anywhere;
  }

  .where {
    color: var(--text-muted);
  }

  pre {
    margin: 0;
    max-width: 100%;
    box-sizing: border-box;
    padding: 8px 12px;
    border: 1px solid var(--border);
    border-radius: 6px;
    background-color: var(--surface-raised);
    color: var(--text-primary);
    white-space: pre-wrap;
    overflow-wrap: anywhere;
  }

  button {
    padding: 6px 18px;
    border-radius: 4px;
    border: 1px solid var(--border);
    background-color: var(--surface-raised);
    color: var(--text-primary);
    cursor: pointer;
  }

  button:hover:not(:disabled) {
    background-color: var(--surface-hover);
  }

  .error {
    color: var(--tx-error);
  }
</style>

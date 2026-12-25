<script lang="ts">
  /**
   * The box of "Run a command" (`run-command.svelte.ts`, which holds the line and the run): in the Terminals tab for any
   * project, in a project's sheet for that one.
   */
  import { onDestroy, onMount } from 'svelte';
  import type { RunCommandStore, RunPlace } from '../run-command.svelte';
  import { recentCommands } from '../recent-commands.svelte';
  import RecentCommands from './RecentCommands.svelte';

  interface Props {
    store: { run: RunCommandStore };
    /** The projects to choose from: those on a computer that can be reached now. */
    places?: readonly RunPlace[];
    /** Runs in this one; nothing to choose. */
    only?: RunPlace | null;
    /** The device has Full terminal; null while that is not known. */
    canRun: boolean | null;
    /** Reads again whether it has. */
    onscopes?: () => void;
    /** The command's terminal opened. */
    onrun?: () => void;
  }

  let { store, places = [], only = null, canRun, onscopes, onrun }: Props = $props();
  const run = $derived(store.run);

  onMount(() => {
    onscopes?.();
    if (!only) run.choose(places);
  });
  let gone = false;
  onDestroy(() => (gone = true));

  /** Where it runs. The project it was chosen as, also when that one is not in the list any more. */
  const place = $derived(only ?? run.place);
  /** That project as it is listed now; none when its computer cannot be reached. */
  const target = $derived(only ?? places.find((p) => p.id === place?.id) ?? null);
  /** What is said of a run in another project than this box's names that project. */
  const elsewhere = (p: RunPlace | null): string => (!p || p.id === place?.id ? '' : `${p.label}: `);
  /** One run at a time: while it starts, or waits to be opened, the box takes no other. */
  const taken = $derived(run.starting || !!run.ready);

  async function go(): Promise<void> {
    if (target && (await run.go(target)) && !gone) onrun?.();
  }
</script>

{#if canRun === false}
  <p class="off" data-testid="mobile-run-off">
    Running commands needs “Full terminal” for this phone. Turn it on in Settings › Remote access on your computer.
  </p>
{:else if canRun === null}
  <p class="off">Looking…</p>
{:else}
  <form onsubmit={(e) => { e.preventDefault(); void go(); }} data-testid="mobile-run">
    {#if !only}
      <label>
        <span>In</span>
        <select value={place?.id} aria-label="Project" disabled={taken} data-testid="mobile-run-place"
          onchange={(e) => (run.place = places.find((p) => p.id === e.currentTarget.value) ?? run.place)}>
          {#if place && !target}<option value={place.id}>{place.label}</option>{/if}
          {#each places as p (p.id)}<option value={p.id}>{p.label}</option>{/each}
        </select>
      </label>
      {#if place && !target && !taken}
        <p class="problem" role="status" data-testid="mobile-run-away">{place.label} cannot be reached now. Wait for it, or choose another project.</p>
      {/if}
    {/if}
    <div class="row">
      <input type="text" bind:value={run.line} maxlength="4096" readonly={taken} placeholder="Run a command" aria-label="Command"
        autocapitalize="off" autocomplete="off" autocorrect="off" spellcheck="false" enterkeyhint="go" data-testid="mobile-run-line" />
      <button type="submit" disabled={taken || !run.line.trim() || !target} data-testid="mobile-run-go">{run.starting ? 'Starting…' : 'Run'}</button>
    </div>
    {#if run.starting && run.place && run.place.id !== place?.id}<p class="off" role="status" data-testid="mobile-run-elsewhere">Starting in {run.place.label}…</p>{/if}
    {#if run.problem}<p class="problem" role="alert" data-testid="mobile-run-problem">{elsewhere(run.problem.place)}{run.problem.text}</p>{/if}
    {#if run.ready}
      <p class="off" role="status">The terminal in {run.ready.place.label} is ready. Your command runs when you open it.</p>
      <button type="button" class="forget" onclick={() => { if (run.openReady()) onrun?.(); }} data-testid="mobile-run-ready">Open it</button>
      <button type="button" class="forget" onclick={() => run.dropReady()} data-testid="mobile-run-drop">Don’t run it</button>
    {/if}
    <RecentCommands limit={6} disabled={taken} onpick={(c) => (run.line = c)} />
    {#if recentCommands.list.length}
      <button type="button" class="forget" onclick={() => recentCommands.clear()} data-testid="mobile-run-forget">Forget these commands</button>
    {/if}
  </form>
{/if}

<style>
  form {
    display: flex;
    flex-direction: column;
    gap: 10px;
  }

  label {
    display: flex;
    align-items: center;
    gap: 8px;
    color: var(--text-muted);
  }

  select,
  input {
    flex: 1;
    min-width: 0;
    min-height: 48px;
    padding: 0 12px;
    border: 1px solid var(--border);
    border-radius: 12px;
    background: var(--surface-overlay);
    color: var(--text-primary);
    font: 16px var(--font-mono, monospace);
  }

  select {
    font-family: inherit;
  }

  .row {
    display: flex;
    gap: 8px;
  }

  .row button {
    min-width: 76px;
    min-height: 48px;
    border: none;
    border-radius: 12px;
    background: var(--accent);
    color: var(--text-on-accent);
    font: inherit;
    font-weight: 600;
  }

  .row button:disabled {
    opacity: 0.55;
  }

  .problem,
  .off {
    margin: 0;
    font-size: 14px;
  }

  .problem {
    color: var(--intent-error);
  }

  .off {
    color: var(--text-muted);
  }

  .forget {
    align-self: flex-start;
    min-height: 44px;
    padding: 0;
    border: none;
    background: none;
    color: var(--text-muted);
    font: inherit;
    font-size: 14px;
    text-decoration: underline;
  }
</style>

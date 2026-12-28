<script lang="ts">
  /** Keeps what is known about test runs true while the panel is open, and shows those that the section for tests does not. */
  import type { Tester } from './history-test.svelte';

  interface Props {
    tester: Tester;
    connected: boolean;
    branch: string | null;
    /** The section for tests is on screen, with the run of this branch. */
    shown: boolean;
  }

  let { tester, connected, branch, shown }: Props = $props();

  // An agent's run, while the user's own draft has an open question or a proposal is looked at; or one of a branch left since.
  const runs = $derived([...(!shown && tester.active ? [{ branch: branch ?? '', command: tester.run!.command }] : []), ...tester.others]);

  // Also when the commits change, and again while a run goes on.
  $effect(() => tester.recall());
  $effect(() => {
    void tester.trees;
    if (connected) void tester.read();
  });
  $effect(() => {
    if (!connected || !tester.busy) return;
    const timer = setInterval(() => tester.poll(), 1000);
    return () => clearInterval(timer);
  });
</script>

{#each runs as run (run.branch)}
  <div class="run">
    <span>Testing each commit of a history of {run.branch || 'this worktree'}: <code>{run.command}</code></span>
    <button type="button" disabled={!connected || tester.working || (run.branch === (branch ?? '') && tester.stopping)} onclick={() => void tester.stop(run.branch)}>Stop</button>
  </div>
{/each}
{#if !shown && tester.error}<p role="alert">{tester.error}</p>{/if}

<style>
  .run { display: flex; flex-wrap: wrap; align-items: center; gap: 6px 10px; margin-bottom: 10px; padding: 4px 8px; border: 1px solid var(--border); border-radius: 4px; }
  span { min-width: 0; overflow-wrap: anywhere; }
  code { font-family: var(--font-mono); }
  button { padding: 1px 8px; border: 1px solid var(--border); border-radius: 4px; background: var(--surface-raised); color: var(--text-primary); font: inherit; cursor: pointer; }
  button:disabled { opacity: 0.5; cursor: default; }
  button:focus-visible { outline: 2px solid var(--focus-ring); outline-offset: 1px; }
  p { margin: 0 0 10px; color: var(--intent-warning); }
</style>

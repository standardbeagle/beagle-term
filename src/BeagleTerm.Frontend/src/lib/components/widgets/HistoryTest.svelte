<script lang="ts">
  /** Runs a command on every commit the rebase would make, apart from the repository. It never blocks Apply. */
  import { count } from './git-history';
  import type { Tester } from './history-test.svelte';

  interface Props {
    tester: Tester;
    connected: boolean;
    /** The result on screen is not the one of the draft yet. */
    busy: boolean;
  }

  let { tester, connected, busy }: Props = $props();

  const id = `history-test-${crypto.randomUUID()}`;
  const tally = $derived(tester.tally);
  const can = $derived(connected && !busy && !tester.working && !tester.active && !!tester.command.trim());
  /** Some of them are known, and the rest is not. */
  const rest = $derived(tally.left > 0 && tally.left < tally.all);
  const all = $derived(tally.left === 0);
  const label = $derived(tester.active ? 'Stop' : all ? 'Test again' : rest ? 'Test the rest' : `Test ${count(tally.all, 'commit')}`);

  let open = $state(false);
  // Opened when there is something to see, and then the user's to close.
  const something = $derived(tester.active || tester.status !== null || tester.verdict !== null);
  $effect(() => { if (something) open = true; });

  // Also when the commits change, and again while a run goes on.
  $effect(() => tester.recall());
  $effect(() => {
    void tester.trees;
    if (connected) void tester.read();
  });
  $effect(() => {
    if (!connected || !tester.active) return;
    const timer = setInterval(() => tester.poll(), 1000);
    return () => clearInterval(timer);
  });

  function submit(event: SubmitEvent): void {
    event.preventDefault();
    if (can) void tester.start(all);
  }
</script>

<details class="test" bind:open>
  <summary>Test each commit</summary>
  <form onsubmit={submit}>
    <label for="{id}-command">Command</label>
    <input id="{id}-command" type="text" bind:value={tester.command} maxlength="4000" placeholder="npm test" spellcheck="false" autocomplete="off" aria-describedby="{id}-about" />
    <label for="{id}-first">Run once first</label>
    <input id="{id}-first" type="text" bind:value={tester.first} maxlength="4000" placeholder="npm ci (optional)" spellcheck="false" autocomplete="off" />
    <div class="actions">
      <!-- One button, so that it keeps the focus. Enter in a field never stops a run. -->
      <button
        type={tester.active ? 'button' : 'submit'}
        disabled={tester.active ? !connected || tester.working || tester.stopping : !can}
        onclick={() => tester.active && void tester.stop()}
      >{label}</button>
      <span role="status">{tester.status ?? ''}</span>
    </div>
  </form>
  {#if tester.said}<pre>{tester.said}</pre>{/if}
  {#if tester.error}<p class="error" role="alert">{tester.error}</p>{/if}
  <p id="{id}-about">
    Runs on every commit of the result, oldest first, in a folder of its own. Your files and branch are not touched.
    Submodules and ignored files such as <code>.env</code> are not there.
  </p>
</details>

<style>
  .test { margin-bottom: 10px; padding: 4px 8px; border: 1px solid var(--border); border-radius: 4px; }
  summary { cursor: pointer; }
  form { display: grid; grid-template-columns: auto minmax(0, 1fr); align-items: center; gap: 6px 8px; margin-top: 6px; }
  .actions { grid-column: 1 / -1; display: flex; flex-wrap: wrap; align-items: center; gap: 6px 10px; }
  p { margin: 6px 0 2px; color: var(--text-muted); }
  .error { color: var(--intent-warning); }
  pre { max-height: 180px; margin: 6px 0; overflow: auto; white-space: pre-wrap; overflow-wrap: anywhere; font-family: var(--font-mono); }
  input, button { min-width: 0; border: 1px solid var(--border); border-radius: 4px; color: var(--text-primary); font: inherit; }
  input { padding: 2px 6px; background: var(--surface-base); font-family: var(--font-mono); }
  button { padding: 1px 8px; background: var(--surface-raised); cursor: pointer; }
  button:disabled { opacity: 0.5; cursor: default; }
  summary:focus-visible, input:focus-visible, button:focus-visible { outline: 2px solid var(--focus-ring); outline-offset: 1px; }
</style>

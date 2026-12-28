<script lang="ts">
  /**
   * "Start again" on the note a terminal block ends with when its wait for an agent slot ended without
   * starting (docs/features/fleet-allocation.md, "Agent slot"), or on a tile whose start failed or a terminal whose program never ran, which
   * their block can ask for again itself. The daemon kept the spawn's request;
   * the note carries only its id, and the store starts a fresh block that hands it back
   * (desktopStore.startAgainAfterSlotWait) — an ordinary spawn, so it waits for a slot again. The note
   * lives on the execution in the store, so a desktop switch keeps the button.
   *
   * After the question whether a helper may be compiled on another computer it is the yes: "Allow and start".
   */
  import { desktopStore } from '$lib/stores/desktop.svelte';

  interface Props {
    executionId: string;
    remoteCompile?: boolean;
  }

  let { executionId, remoteCompile = false }: Props = $props();
  let busy = $state(false);
  let refusal = $state<string | null>(null);

  async function startAgain(): Promise<void> {
    if (busy) return;
    busy = true;
    refusal = null;
    const result = remoteCompile ? await desktopStore.allowRemoteCompileAndStart(executionId) : desktopStore.startAgainAfterSlotWait(executionId);
    // On success this block is gone; otherwise say why and allow another try.
    if (!result.ok) {
      busy = false;
      refusal = result.message ?? 'Not started.';
    }
  }
</script>

<button type="button" class="start-again" data-testid="pty-slot-start-again" disabled={busy} onclick={startAgain}
  title={remoteCompile ? 'BeagleTerm remembers this for that computer' : 'Start the same command again; an agent terminal waits for an agent slot'}
  >{remoteCompile ? 'Allow and start' : 'Start again'}</button>
{#if refusal}<span class="refusal" role="alert">{refusal}</span>{/if}

<style>
  .start-again {
    margin-left: 8px;
    padding: 0 8px;
    height: 18px;
    font-size: calc(11 * var(--px));
    color: var(--fg-primary);
    background: transparent;
    border: 1px solid var(--border-color);
    border-radius: 3px;
    cursor: pointer;
  }

  .start-again:hover:not(:disabled) { border-color: var(--accent); }
  .start-again:focus-visible { outline: 2px solid var(--focus-ring); outline-offset: 1px; }
  .start-again:disabled { opacity: 0.6; cursor: default; }
  .refusal { margin-left: 8px; color: var(--tx-error); }
</style>

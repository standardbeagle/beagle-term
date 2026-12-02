<script lang="ts">
  /**
   * "Waiting for an agent slot · 2nd in line on <host>" on a terminal whose program the daemon has not
   * started yet, because its host's tman `agents` queue is full (docs/features/fleet-allocation.md).
   * The wait is the daemon's and lives in slotWaitStore under the spawn's correlation id; this draws
   * it in the shared activity vocabulary (StateRing) and offers the one thing the user can do: Cancel,
   * which gives the place up through the daemon's own cancel path — the daemon then answers the spawn
   * `slot-cancelled` and nothing starts. When the spawn is answered either way the wait is gone and
   * so is this strip.
   */
  import { onMount } from 'svelte';
  import StateRing from './StateRing.svelte';
  import { slotWaitStore, slotWaitText, slotWaitActivity } from '$lib/stores/slot-waits.svelte';

  interface Props {
    /** The spawn's correlation id. */
    correlationId: string;
    /** The program waiting, for the Cancel button's tooltip. */
    program?: string;
  }

  let { correlationId, program = 'the program' }: Props = $props();

  let now = $state(Date.now());
  let cancelling = $state(false);
  let refusal = $state<string | null>(null);
  let destroyed = false;

  const wait = $derived(slotWaitStore.get(correlationId));
  const activity = $derived(wait ? slotWaitActivity(wait, now) : null);
  const text = $derived(wait ? slotWaitText(wait) : '');

  onMount(() => {
    // The ring turns `stalled` once the place has not moved for a while: measured against a clock.
    const tick = setInterval(() => { if (!destroyed) now = Date.now(); }, 5_000);
    return () => {
      destroyed = true;
      clearInterval(tick);
    };
  });

  async function cancel(): Promise<void> {
    if (cancelling) return;
    cancelling = true;
    refusal = null;
    const refused = await slotWaitStore.cancel(correlationId);
    if (destroyed) return;
    cancelling = false;
    refusal = refused;
  }
</script>

{#if wait && activity}
  <div class="slot-wait" data-testid="pty-slot-wait" data-state={activity} data-allocation-id={wait.allocationId}>
    <span class="ring" aria-hidden="true"><StateRing state={activity} announce={false} label={text} /></span>
    <span class="label" role="status" aria-live="polite" data-testid="pty-slot-wait-text">{text}</span>
    <button type="button" class="cancel" data-testid="pty-slot-cancel" disabled={cancelling} onclick={cancel}
      title="Give up its place in the queue; {program} will not start">Cancel</button>
    {#if refusal}<span class="refusal" role="alert">{refusal}</span>{/if}
  </div>
{/if}

<style>
  .slot-wait {
    display: flex;
    align-items: center;
    gap: 8px;
    height: 22px;
    padding: 0 8px;
    font-size: 11px;
    color: var(--fg-muted);
    overflow: hidden;
    white-space: nowrap;
  }

  .ring {
    position: relative;
    display: inline-block;
    width: 12px;
    height: 12px;
    border-radius: 50%;
    flex: none;
  }

  .label {
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .cancel {
    margin-left: auto;
    padding: 0 8px;
    height: 18px;
    font-size: 11px;
    color: var(--fg-primary);
    background: transparent;
    border: 1px solid var(--border-color);
    border-radius: 3px;
    cursor: pointer;
    flex: none;
  }

  .cancel:hover:not(:disabled) { border-color: var(--accent); }
  .cancel:focus-visible { outline: 2px solid var(--focus-ring); outline-offset: 1px; }
  .cancel:disabled { opacity: 0.6; cursor: default; }
  .refusal { color: var(--tx-error); }
</style>

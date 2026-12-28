<script lang="ts">
  /**
   * "Waiting for the server update on <host> — starts when 2 working terminals finish" on a terminal whose spawn is
   * HELD: its host's session server is being replaced once idle (Drain → Replace → Continue), and the daemon there
   * starts no new work while it drains. The hold is the backend's and lives in replaceFlows under the spawn's correlation
   * id; when the flow moves on the spawn goes out again — to the new server once it is up, to the current one if the
   * replace is cancelled — and this strip goes with the spawn's answer.
   *
   * Two things the user can do: "Start now on the current server" — this one terminal only, decided by the user — and
   * "Replace now", which asks first what that stops (the replace choice, with its "Replace now — stops N terminals").
   */
  import StateRing from './StateRing.svelte';
  import { replaceFlows } from '$lib/stores/replace-flows.svelte';
  import { replaceChoice } from '$lib/stores/replace-choice.svelte';
  import { hostLabelOf } from '$lib/utils/host-name';
  import { DRAIN_RULE, heldText } from '$lib/utils/replace-flow';

  interface Props {
    /** The spawn's correlation id. */
    correlationId: string;
    /** The program waiting, for the buttons' tooltips. */
    program?: string;
  }

  let { correlationId, program = 'this terminal' }: Props = $props();

  let starting = $state(false);
  let refusal = $state<string | null>(null);
  let destroyed = false;
  $effect(() => () => { destroyed = true; });

  const held = $derived(replaceFlows.heldFor(correlationId));
  const host = $derived(held ? hostLabelOf(held.connectionKey) : '');
  const text = $derived(held ? heldText(held, host, held.phase) : '');
  const draining = $derived(held?.phase === 'drain');

  async function startNow(): Promise<void> {
    if (starting) return;
    starting = true;
    refusal = null;
    const refused = await replaceFlows.startNow(correlationId);
    if (destroyed) return;
    starting = false;
    refusal = refused;
  }

  function replaceNow(): void {
    if (held) void replaceChoice.ask([held.connectionKey]);
  }
</script>

{#if held}
  <div class="drain-hold" data-testid="pty-drain-hold" data-phase={held.phase} data-held-id={held.heldId}>
    <span class="ring" aria-hidden="true"><StateRing state="working" announce={false} label={text} /></span>
    <span class="label" role="status" aria-live="polite" data-testid="pty-drain-hold-text" title={DRAIN_RULE}>{text}</span>
    {#if draining}
      <button type="button" class="act" data-testid="pty-drain-start-now" disabled={starting} onclick={startNow}
        title="Start {program} now on the server {host} runs today — just this one; the update still waits for it to finish">Start now on the current server</button>
      <button type="button" class="act" data-testid="pty-drain-replace-now" onclick={replaceNow}
        title="Replace the server on {host} now — shows what that stops first">Replace now</button>
    {/if}
    {#if refusal}<span class="refusal" role="alert">{refusal}</span>{/if}
  </div>
{/if}

<style>
  .drain-hold {
    display: flex;
    align-items: center;
    flex-wrap: wrap;
    gap: 2px 8px;
    min-height: calc(22 * var(--px));
    padding: 0 8px;
    font-size: calc(11 * var(--px));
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
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .act {
    padding: 0 8px;
    min-height: max(calc(18 * var(--px)), var(--tap));
    font-size: calc(11 * var(--px));
    color: var(--fg-primary);
    background: transparent;
    border: 1px solid var(--border-color);
    border-radius: 3px;
    cursor: pointer;
    flex: none;
  }

  .act:first-of-type { margin-left: auto; }
  .act:hover:not(:disabled) { border-color: var(--accent); }
  .act:focus-visible { outline: 2px solid var(--focus-ring); outline-offset: 1px; }
  .act:disabled { opacity: 0.6; cursor: default; }
  .refusal { color: var(--tx-error); }
</style>

<script lang="ts">
  /**
   * What to do about a machine the console could not connect to (stores/console-add.ts): Edit its address, Retry, or
   * go Back to a connected machine while the line still points at the failed one. Shown only while it is failed.
   */
  import { backToMachine, connectFailedActs, editConnect, firstInstallNow, plainInsteadOf, retryConnect, sendHelperTo } from '$lib/stores/console-add';
  import type { ConsoleRefusal } from '$lib/stores/console.svelte';
  import { centerFocus } from '$lib/stores/center-focus.svelte';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import type { ConnectFailed } from '$lib/types/terminal';
  import FirstInstallCard from './FirstInstallCard.svelte';

  let { failed }: { failed: ConnectFailed } = $props();

  const install = $derived(firstInstallNow(failed));
  const acts = $derived(install || failed.setup ? null : connectFailedActs(failed));
  let busy = $state(false);
  let refusal = $state<string | null>(null);

  /** The buttons go once the machine is no longer failed, so each act hands the keyboard to the command line. */
  async function act(run: () => Promise<ConsoleRefusal | null>): Promise<void> {
    if (busy) return;
    busy = true;
    try {
      refusal = (await run())?.message ?? null;
      const desktopId = desktopStore.activeDesktopId;
      if (!refusal && desktopId) centerFocus.request(desktopId);
    } finally {
      busy = false;
    }
  }
</script>

{#if install && 'asks' in install}
  <FirstInstallCard host={failed.other.label} setup={install.asks}
    onSend={() => void sendHelperTo(failed)} onPlain={() => void plainInsteadOf(failed)} />
{:else if install}
  <FirstInstallCard host={failed.other.label} progress={install.sending}
    onPlain={install.canSwitch ? () => void plainInsteadOf(failed) : undefined} />
{:else if acts}
  <div class="acts" data-testid="connect-failed-acts">
    {#if acts.edit}
      <button type="button" disabled={busy} onclick={() => act(() => editConnect(failed))}
        title="Puts {acts.edit} on the command line to correct">Edit</button>
    {/if}
    <button type="button" disabled={busy} onclick={() => act(() => retryConnect(failed))}>Retry</button>
    {#if acts.back}
      {@const back = acts.back}
      <button type="button" disabled={busy} onclick={() => act(() => backToMachine(failed, back.hostKey))}>Back to {back.label}</button>
    {/if}
  </div>
{/if}
{#if refusal}<div class="refusal" role="alert">{refusal}</div>{/if}

<style>
  .acts { display: flex; flex-wrap: wrap; gap: 6px; margin: 4px 0 4px 10px; }

  button {
    padding: 0 8px;
    min-height: max(22px, var(--tap));
    font-size: calc(11 * var(--px, 1px));
    color: var(--fg-primary);
    background: transparent;
    border: 1px solid var(--border-color);
    border-radius: 3px;
    cursor: pointer;
  }

  button:hover:not(:disabled) { border-color: var(--accent); }
  button:focus-visible { outline: 2px solid var(--focus-ring); outline-offset: 1px; }
  button:disabled { opacity: 0.6; cursor: default; }
  .refusal { margin-left: 10px; color: var(--tx-error); }
</style>

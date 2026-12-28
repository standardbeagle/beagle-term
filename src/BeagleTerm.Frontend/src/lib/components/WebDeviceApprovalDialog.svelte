<script lang="ts">
  /**
   * "Allow “Andy's iPhone” to use BeagleTerm?" (docs/design/web-client/W3-contract.md §2.2) — a device is
   * pairing through the web host and only this window can let it in. Self-mounting like the secret consent
   * dialog: it subscribes its own store and asks for questions raised before the page loaded.
   *
   * The fingerprint is the point of the card: the phone shows the same eight characters, and a card whose code
   * does not match the phone in your hand is someone else pairing with a code they saw. Escape and "Not now"
   * only hide the card; the question then times out and the pairing is declined. Allow is only ever the button.
   */
  import { untrack } from 'svelte';
  import { focusTrap } from '$lib/utils/focus-trap';
  import { centerFocus } from '$lib/stores/center-focus.svelte';
  import { webDeviceApprovals, type WebDeviceRequest } from '$lib/stores/web-device-approvals.svelte';
  import { hostLabelOf } from '$lib/utils/host-name';

  let denyRef: HTMLButtonElement | undefined = $state();
  let now = $state(Date.now());

  $effect(() => webDeviceApprovals.subscribe());

  const current = $derived(webDeviceApprovals.current);
  const more = $derived(Math.max(0, webDeviceApprovals.pending.length - 1));
  /** The card's Full terminal box: off for every new card, so one device's choice never carries to the next. */
  let fullTerminal = $state(false);
  /** The card's Approve box (consent cards from the phone, Face ID each time): off for every new card too. */
  let approve = $state(false);
  $effect(() => {
    void current?.id;
    fullTerminal = false;
    approve = false;
  });

  $effect(() => {
    if (!current) return;
    const tick = setInterval(() => (now = Date.now()), 1000);
    return () => clearInterval(tick);
  });

  // Focus Deny, never Allow: Enter on a card that appeared mid-typing must not let a device in.
  $effect(() => {
    const target = current ? denyRef : undefined;
    if (!target) return;
    untrack(() => centerFocus.claimDialog(target));
    return () => centerFocus.releaseDialog(target);
  });

  function secondsLeft(r: WebDeviceRequest): number | null {
    return r.deadline === null ? null : Math.max(0, Math.ceil((r.deadline - now) / 1000));
  }

  function handleKeyDown(event: KeyboardEvent) {
    if (event.key === 'Escape' && current) {
      event.preventDefault();
      webDeviceApprovals.hide(current.id);
    }
  }
</script>

{#if current}
  {@const r = current}
  {@const left = secondsLeft(r)}
  <!-- svelte-ignore a11y_no_static_element_interactions -->
  <div class="overlay" onkeydown={handleKeyDown} data-testid="web-device-approval">
    <div class="card" role="alertdialog" aria-modal="true" aria-labelledby="web-device-title"
      aria-describedby="web-device-body" use:focusTrap>
      <h2 id="web-device-title">Allow “{r.label}” to use BeagleTerm?</h2>
      {#if r.hostLabel}
        <p class="host" data-testid="web-device-host">On <strong>{hostLabelOf(r.connectionKey, r.hostLabel)}</strong></p>
      {/if}
      <p id="web-device-body" class="body">
        A device is pairing with {#if r.hostLabel}the web host on {hostLabelOf(r.connectionKey, r.hostLabel)}{:else}this computer{/if} through Remote access. Allowed, it can see what your agents need,
        watch their terminals, and answer them — type into an agent’s terminal, never a password prompt. It cannot
        read files or change settings.
      </p>
      <label class="scope">
        <input type="checkbox" bind:checked={fullTerminal} data-testid="web-device-full-terminal" />
        <span><strong>Full terminal</strong> — also type into plain shells. Leave off unless you need it.</span>
      </label>
      <label class="scope">
        <input type="checkbox" bind:checked={approve} data-testid="web-device-approve" />
        <span><strong>Approve</strong> — answer “allow another client” cards, with Face ID or a fingerprint on the device each time. It can also turn on Agent chats for itself, with Face ID once: from then on it reads your agent chats, sends prompts and answers permission requests.</span>
      </label>
      <p class="match">Only allow it if your device shows this code:</p>
      <p class="fingerprint" data-testid="web-device-fingerprint">{r.fingerprint}</p>
      <p class="note">
        Not answering declines it{#if left !== null}{' '}({left}s){/if}.
        {#if more > 0}{more} more {more === 1 ? 'device' : 'devices'} waiting.{/if}
      </p>
      <div class="actions">
        <button type="button" class="quiet" onclick={() => webDeviceApprovals.hide(r.id)}>Not now</button>
        <span class="spacer"></span>
        <button type="button" class="plain" bind:this={denyRef} onclick={() => webDeviceApprovals.answer(r.id, false)}
          data-testid="web-device-deny">Deny</button>
        <button type="button" class="primary" onclick={() => webDeviceApprovals.answer(r.id, true, fullTerminal, approve)}
          data-testid="web-device-allow">Allow</button>
      </div>
    </div>
  </div>
{/if}

<style>
  .overlay {
    position: fixed;
    inset: 0;
    z-index: 2000;
    display: flex;
    align-items: center;
    justify-content: center;
    background-color: var(--scrim-overlay);
  }
  .card {
    background-color: var(--surface-raised);
    border: 1px solid var(--border);
    border-radius: 8px;
    padding: 24px 32px;
    max-width: 480px;
    width: 90%;
    box-shadow: 0 8px 32px var(--scrim-overlay);
  }
  h2 {
    margin: 0 0 12px;
    font-size: 1.1em;
    font-weight: 600;
    color: var(--text-primary);
    overflow-wrap: anywhere;
  }
  .host {
    margin: -6px 0 10px;
    font-size: 0.85em;
    color: var(--text-muted);
    overflow-wrap: anywhere;
  }
  .body {
    margin: 0 0 12px;
    font-size: 0.85em;
    color: var(--text-primary);
    border-left: 3px solid var(--intent-warning);
    padding-left: 10px;
  }
  .scope {
    display: flex;
    gap: 8px;
    align-items: flex-start;
    margin: 0 0 12px;
    font-size: 0.85em;
    color: var(--text-primary);
  }
  .match {
    margin: 0 0 4px;
    font-size: 0.85em;
    color: var(--text-primary);
  }
  .fingerprint {
    margin: 0 0 12px;
    font-family: var(--font-mono, monospace);
    font-size: 1.8em;
    letter-spacing: 0.15em;
    text-align: center;
    color: var(--text-primary);
  }
  .note {
    margin: 0 0 12px;
    font-size: 0.75em;
    color: var(--text-muted);
    font-variant-numeric: tabular-nums;
  }
  .actions {
    display: flex;
    flex-wrap: wrap;
    gap: 8px;
  }
  .spacer {
    flex: 1;
  }
  button {
    padding: 6px 14px;
    border-radius: 4px;
    font-size: 0.9em;
    cursor: pointer;
    border: 1px solid var(--border);
    background: transparent;
    color: var(--text-primary);
  }
  button:hover {
    background-color: var(--surface-hover);
  }
  .quiet {
    border-color: transparent;
  }
  .primary {
    background-color: var(--accent);
    border-color: var(--accent);
    color: var(--text-on-accent);
    font-weight: 500;
  }
  .primary:hover {
    background-color: color-mix(in srgb, var(--accent) 85%, white);
  }
</style>

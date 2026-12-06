<script lang="ts">
  /**
   * "Approvals" in the phone's settings: set up Face ID / a fingerprint (a WebAuthn platform credential, registered
   * from this tap) so a consent card can be answered here, or remove it. Whether the device may approve at all is the
   * computer's to say (the approve scope, Settings › Remote access); this only says so, it cannot turn it on.
   */
  import { onMount } from 'svelte';
  import { APPROVAL_WORDS, type Approvals, type ApprovalStatus } from '../approvals';

  interface Props {
    approvals: Approvals;
  }

  let { approvals }: Props = $props();

  let status = $state<ApprovalStatus | null>(null);
  let busy = $state(false);
  let problem = $state<string | null>(null);

  const load = () =>
    approvals.status().then(
      (s) => (status = s),
      () => (status = null)
    );

  onMount(() => void load());

  // Called straight from the tap: the browser shows the Face ID sheet only then.
  async function setUp() {
    busy = true;
    problem = null;
    try {
      problem = await approvals.register();
      await load();
    } catch {
      problem = 'Could not set up Face ID. Try again.';
    } finally {
      busy = false;
    }
  }

  async function remove() {
    busy = true;
    problem = null;
    try {
      await approvals.forget();
      await load();
    } catch {
      problem = 'Could not remove it. Try again.';
    } finally {
      busy = false;
    }
  }
</script>

{#if status}
  <section class="approve" data-testid="mobile-approve" data-approve-state={status.state}>
    <h2>Approvals</h2>
    <p class="words">{APPROVAL_WORDS[status.state]}</p>
    {#if status.state === 'unregistered' || (status.state === 'not-allowed' && !status.registered)}
      <button type="button" class="primary" disabled={busy} onclick={setUp} data-testid="mobile-approve-setup">
        Set up Face ID
      </button>
    {:else if status.registered && status.state !== 'unsupported'}
      <button type="button" disabled={busy} onclick={remove} data-testid="mobile-approve-remove">Remove Face ID</button>
    {/if}
    {#if problem}<p class="problem" role="alert">{problem}</p>{/if}
  </section>
{/if}

<style>
  .approve {
    display: flex;
    flex-direction: column;
    gap: 8px;
    padding: 12px;
    border-radius: 12px;
    border: 1px solid var(--border);
    background: var(--surface-raised);
  }

  h2 {
    font-size: 13px;
    font-weight: 650;
    letter-spacing: 0.04em;
    text-transform: uppercase;
    color: var(--text-muted);
  }

  .words {
    font-size: 15px;
  }

  button {
    align-self: flex-start;
    min-height: 44px;
    padding: 0 16px;
    border-radius: 10px;
    border: 1px solid var(--border);
    background: var(--surface-overlay);
    color: var(--text-primary);
    font-size: 16px;
  }

  button.primary {
    background: var(--accent, var(--intent-info));
    border-color: transparent;
    color: var(--on-accent, #fff);
  }

  .problem {
    color: var(--intent-error);
    font-size: 14px;
  }
</style>

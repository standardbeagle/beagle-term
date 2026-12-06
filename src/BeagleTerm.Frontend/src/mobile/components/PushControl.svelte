<script lang="ts">
  /**
   * "Enable notifications" (W6): turns Web Push on or off for this device, and the opt-in to show the terminal's
   * name. The permission prompt is asked only from the button's tap. When the page cannot get push (iOS in a
   * browser tab, a browser without it), it says how to, instead of offering a button that cannot work.
   */
  import { onMount } from 'svelte';
  import { PUSH_WORDS, type PushClient, type PushStatus } from '../push-client';

  interface Props {
    client: PushClient;
  }

  let { client }: Props = $props();

  let status = $state<PushStatus | null>(null);
  let busy = $state(false);
  let problem = $state<string | null>(null);

  const on = $derived(status?.state === 'on' || status?.state === 'failing');

  onMount(() => {
    client.status().then(
      (s) => (status = s),
      () => (status = null)
    );
  });

  async function act(body: () => Promise<PushStatus>) {
    busy = true;
    problem = null;
    try {
      status = await body();
    } catch {
      problem = 'Could not change notifications. Try again.';
    } finally {
      busy = false;
    }
  }

  // Called straight from the tap: the browser asks for permission only then.
  const enable = () => act(() => client.enable(status?.includeName ?? false));
  const disable = () => act(() => client.disable());
  const setName = (v: boolean) => act(() => client.setIncludeName(v));
</script>

{#if status}
  <section class="push" data-testid="mobile-push" data-push-state={status.state}>
    <h2>Notifications</h2>
    <p class="words">{PUSH_WORDS[status.state]}</p>
    {#if status.state === 'off'}
      <button type="button" class="primary" disabled={busy} onclick={enable} data-testid="mobile-push-enable">
        Enable notifications
      </button>
    {:else if on}
      <label class="name">
        <input type="checkbox" checked={status.includeName} disabled={busy}
          onchange={(e) => setName(e.currentTarget.checked)} data-testid="mobile-push-name" />
        Show the terminal's name in notifications
      </label>
      <button type="button" disabled={busy} onclick={disable} data-testid="mobile-push-disable">Turn off</button>
    {/if}
    {#if problem}<p class="problem" role="alert">{problem}</p>{/if}
  </section>
{/if}

<style>
  .push {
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

  .name {
    display: flex;
    gap: 8px;
    align-items: center;
    font-size: 15px;
  }

  input[type='checkbox'] {
    width: 20px;
    height: 20px;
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

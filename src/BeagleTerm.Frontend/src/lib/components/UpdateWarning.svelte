<script lang="ts">
  /**
   * A deploy push is about to close this window: when, how long it can be held, and the user's three choices. A row of
   * the Action bar. See `update-notice.svelte.ts`.
   */
  import { updateNoticeStore } from '$lib/stores/update-notice.svelte';
  import { formatCountdown } from '$lib/utils/shutdown-alert';
  import { time } from '$lib/utils/formats.svelte';

  const notice = $derived(updateNoticeStore.notice);
  const up = $derived(notice !== null);

  let now = $state(Date.now());
  $effect(() => {
    if (!up) return;
    now = Date.now();
    const timer = setInterval(() => (now = Date.now()), 1000);
    return () => clearInterval(timer);
  });

  const left = $derived(notice ? Math.max(0, Math.ceil((notice.goesAt - now) / 1000)) : 0);
  const going = $derived(left === 0 || updateNoticeStore.sent === 'now');
  const locked = $derived(going || updateNoticeStore.sent !== null);
  const waiting = $derived(notice?.choice === 'wait');
  /** Nothing is left to delay by. */
  const atLimit = $derived(notice !== null && !waiting && notice.goesAt >= notice.limitAt);
</script>

{#if notice}
  <div class="update-warning" data-testid="update-warning" data-choice={notice.choice ?? ''}>
    <span class="icon" aria-hidden="true">!</span>
    <!-- The countdown is outside the alert: inside, a screen reader would say the whole line every second. -->
    <span class="summary">
      <span role="alert">{going ? 'BeagleTerm is updating. This window closes and opens again.'
        : waiting ? 'An update is waiting until you are done. This window then closes and opens again.'
        : 'BeagleTerm is about to update. This window closes and opens again.'}</span>
      {#if !going}
        <span class="countdown" role="timer" data-testid="update-countdown">{waiting ? 'At the latest in' : 'In'} {formatCountdown(left)}.</span>
        <span class="limit" data-testid="update-limit">You can hold it for up to 1 hour, until {time(notice.limitAt)}.</span>
      {/if}
    </span>
    <button type="button" class="primary" data-testid="update-now" disabled={locked}
      onclick={() => updateNoticeStore.choose('now')}>Update now</button>
    <button type="button" data-testid="update-delay" disabled={locked || atLimit}
      onclick={() => updateNoticeStore.choose('delay')}>Delay 15 minutes</button>
    <button type="button" data-testid="update-wait" aria-pressed={waiting} disabled={locked || waiting}
      onclick={() => updateNoticeStore.choose('wait')}>Wait until I'm done</button>
    {#if updateNoticeStore.notSaved}
      <span class="error" role="status" data-testid="update-not-saved">Your choice could not be saved. Try again.</span>
    {/if}
  </div>
{/if}

<style>
  .update-warning {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 8px;
    padding: 4px 10px;
    border-bottom: 1px solid var(--border);
    background: color-mix(in srgb, var(--intent-warning) 16%, var(--surface-raised));
    color: var(--text-primary);
    font-size: var(--fs-meta, 0.85em);
  }

  .icon {
    font-weight: 700;
    color: var(--intent-warning);
  }

  .summary {
    flex: 1 1 24em;
    min-width: 0;
  }

  .countdown {
    font-weight: 600;
    font-variant-numeric: tabular-nums;
  }

  .limit {
    color: var(--text-muted);
  }

  .error {
    color: var(--intent-error);
  }

  button {
    font: inherit;
    padding: 1px 10px;
    border-radius: 4px;
    border: 1px solid var(--border);
    background: var(--surface-raised);
    color: var(--text-primary);
    cursor: pointer;
  }

  button.primary {
    background: var(--accent);
    color: var(--on-accent);
    border-color: transparent;
  }

  button:disabled {
    cursor: default;
    opacity: 0.7;
  }

  button:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: 1px;
  }
</style>

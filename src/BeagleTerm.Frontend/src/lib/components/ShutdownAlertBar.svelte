<script lang="ts">
  /**
   * The host-level alert for a session server about to stop or be replaced.
   *
   * One line per affected host, above every desktop — never a toast, never one alert per terminal. The daemon
   * warned every terminal on the host and decides when it proceeds; this shows its deadline as a countdown, which
   * terminals are still working, and the user's three choices: Replace (Stop) now, Replace (Stop) when all idle,
   * Cancel. See `shutdown-alerts.svelte.ts`.
   *
   * The words and the buttons come from one value, the plan's phase (`alertPhase`): the choices while the daemon waits,
   * progress and nothing to press once the wait is over — including an until-idle replace with nothing left to wait for,
   * which proceeds on the daemon's next tick. In between the daemon may ask (`ask`): it could not save what some shells
   * show, names them, and ends nothing until the user goes on or the text is saved after all.
   */
  import { shutdownAlerts } from '$lib/stores/shutdown-alerts.svelte';
  import { hostLabelOf } from '$lib/utils/host-name';
  import { alertPhase, alertSummary, labelsFor, shownReason, terminalGroups, terminalLine, unsavedSummary } from '$lib/utils/shutdown-alert';

  // The countdown redraws once a second while anything is pending; nothing ticks otherwise.
  let now = $state(Date.now());
  const alerts = $derived(shutdownAlerts.alerts);
  $effect(() => {
    if (alerts.length === 0) return;
    now = Date.now();
    const timer = setInterval(() => (now = Date.now()), 1000);
    return () => clearInterval(timer);
  });
</script>

{#each alerts as alert (alert.hostKey)}
  {@const labels = labelsFor(alert.action, alert.terminals.length, alert.live)}
  {@const host = hostLabelOf(alert.hostKey)}
  {@const phase = alertPhase(alert)}
  {@const reason = shownReason(alert)}
  {@const waits = phase === 'ask' && alert.unsaved.every((t) => alert.waitsFor.includes(t.processId))}
  {@const listed = phase === 'ask' ? alert.unsaved : alert.terminals}
  <div
    class="shutdown-bar"
    role="alert"
    data-testid="shutdown-alert"
    data-host={alert.hostKey}
    data-state={alert.state}
    data-phase={phase}
  >
    <span class="icon" aria-hidden="true">!</span>
    <span class="summary" data-testid="shutdown-summary">{phase === 'ask' ? unsavedSummary(alert, host, waits) : alertSummary(alert, host, now)}</span>
    {#if phase === 'ask'}
      <button
        type="button"
        class:primary={!waits}
        data-testid="shutdown-go-on"
        disabled={alert.busy !== null}
        title="Shells reopen in the same folders. Only unsaved output is lost"
        onclick={() => shutdownAlerts.choose(alert.hostKey, 'goOn')}
      >{labels.verb} and lose output</button>
      {#if !waits}
        <button
          type="button"
          data-testid="shutdown-keep-trying"
          disabled={alert.busy !== null}
          title={`The server is ${labels.verb.toLowerCase()}d automatically once the output is saved`}
          onclick={() => shutdownAlerts.keepTrying(alert.hostKey)}
        >Keep trying</button>
      {/if}
      <button
        type="button"
        data-testid="shutdown-cancel"
        disabled={alert.busy !== null}
        title="Cancel: keep the session server and everything running on it"
        onclick={() => shutdownAlerts.choose(alert.hostKey, 'cancel')}
      >{labels.cancel}</button>
    {/if}
    {#if phase === 'choose'}
      <button
        type="button"
        class="primary"
        data-testid="shutdown-now"
        disabled={alert.busy !== null}
        title={alert.live
          ? 'Do not wait: upgrade the session server now. Its terminals keep running; only what is listed stops'
          : `Do not wait for the terminals: ${labels.verb.toLowerCase()} the session server now, ending every terminal on it`}
        onclick={() => shutdownAlerts.choose(alert.hostKey, 'now')}
      >{labels.now}</button>
      <button
        type="button"
        data-testid="shutdown-idle"
        aria-pressed={alert.untilIdle}
        disabled={alert.busy !== null || alert.untilIdle}
        title="No deadline: wait until no terminal is working or waiting for you"
        onclick={() => shutdownAlerts.choose(alert.hostKey, 'idle')}
      >{labels.whenIdle}</button>
      <button
        type="button"
        data-testid="shutdown-cancel"
        disabled={alert.busy !== null}
        title="Cancel: keep the session server and everything running on it"
        onclick={() => shutdownAlerts.choose(alert.hostKey, 'cancel')}
      >{labels.cancel}</button>
    {/if}
    {#if alert.error}
      <span class="error" role="status" data-testid="shutdown-error">{alert.error}</span>
    {/if}
    {#if reason}
      <span class="reason" title="Why">{reason}</span>
    {/if}
    {#if listed.length > 0}
      <details class="terminals" open={phase === 'ask' || alert.working > 0}>
        <summary aria-label="Show terminals">{phase === 'ask' ? 'Unsaved output' : 'Terminals'} ({listed.length})</summary>
        <ul>
          {#each terminalGroups(listed) as group (group.state)}
            {#each group.terminals as t (t.processId)}
              <li class="terminal {group.state}" data-testid="shutdown-terminal" data-state={t.state}>
                <span class="name" title={terminalLine(t)}>{t.name}{#if t.cwd}<span class="cwd">{` in ${t.cwd}`}</span>{/if}</span>
                <span class="state">{group.label}</span>
              </li>
            {/each}
          {/each}
        </ul>
      </details>
    {/if}
  </div>
{/each}

<style>
  .shutdown-bar {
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

  .shutdown-bar[data-phase='going'] {
    background: color-mix(in srgb, var(--intent-error) 12%, var(--surface-raised));
  }

  .icon {
    font-weight: 700;
    color: var(--intent-warning);
  }

  .summary {
    flex: 1;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    font-variant-numeric: tabular-nums;
  }

  /* The question is read whole before it is answered: it wraps, and in a narrow window the buttons go below it. */
  .shutdown-bar[data-phase='ask'] .summary {
    flex-basis: 24em;
    white-space: normal;
  }

  .cwd {
    color: var(--text-muted);
  }

  .reason {
    color: var(--text-muted);
    max-width: 40ch;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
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

  button:focus-visible,
  summary:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: 1px;
  }

  .terminals[open] {
    flex-basis: 100%;
  }

  .terminals summary {
    cursor: pointer;
    color: var(--text-muted);
    width: max-content;
  }

  .terminals ul {
    list-style: none;
    margin: 4px 0 2px;
    padding: 0;
    display: flex;
    flex-direction: column;
    gap: 2px;
  }

  .terminal {
    display: flex;
    gap: 8px;
  }

  .terminal .state {
    color: var(--text-muted);
  }

  .terminal.working .state {
    color: var(--intent-warning);
    font-weight: 600;
  }

  .terminal.needs-input .state {
    color: var(--accent);
  }
</style>

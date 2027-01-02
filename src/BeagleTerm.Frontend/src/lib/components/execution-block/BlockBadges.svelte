<script lang="ts">
  /** How a block ended and what it is: cancelled, its exit code, read back after a restart, read-only. */
  import { causeWords, outcomeTone } from '$lib/utils/run-outcome';
  import { readonlyTerminals } from '$lib/stores/readonly-terminals.svelte';
  import { FEED_ENDED_LABEL, READONLY_KEY_HINT, READONLY_LABEL } from '$lib/utils/readonly-terminal';
  import type { Execution } from '$lib/types';

  interface Props {
    execution: Execution;
    /** The daemon's id of the block's terminal, if it has one. */
    processId: string | undefined;
    /** Whether the exit code is shown; a tile's header says it in its state. */
    outcome?: boolean;
  }

  let { execution, processId, outcome = false }: Props = $props();

  /**
   * A read-only terminal (docs/features/readonly-terminals.md) says so in its header — `read-only`,
   * or `feed ended` once its feeder is done — and a refused key shows one brief hint here.
   */
  const readonlyState = $derived(readonlyTerminals.stateOf(processId));
  const readonlyHint = $derived(readonlyTerminals.hinting(processId));
</script>

{#if execution.dismissed || execution.abandoned || execution.cancelled || execution.backgrounded}
  {#if execution.dismissed === 'not-found'}
    <!-- The cancel was answered not-found: nothing on the server will ever complete it. -->
    <span
      class="badge dismissed"
      data-testid="execution-dismissed"
      data-reason="not-found"
      title="The session server no longer has this command (it restarted, or the session is gone)."
    >Ended — the server no longer has this command</span>
  {:else if execution.dismissed}
    <!-- Ended here by the user's Dismiss: the server never confirmed it stopped. -->
    <span
      class="badge dismissed"
      data-testid="execution-dismissed"
      data-reason="user"
      title="Dismissed here after the server did not confirm the stop. Anything it still sends is ignored."
    >Stopped — the server did not confirm</span>
  {:else if execution.abandoned}
    <!-- The daemon gave up waiting for it to honour the cancel; it is still running there. -->
    <span
      class="badge abandoned"
      data-testid="execution-abandoned"
      title="It ignored the cancel and is still running on the host. Later commands in this tab queue behind it until it ends or the session is stopped."
    >Abandoned — did not stop when cancelled; later commands queue behind it until it ends or the session is stopped</span>
  {:else if execution.cutOff}
    <span class="badge cut-off" data-testid="execution-cut-off"
      title="The session server restarted while this ran. Rerun starts it again.">cut off, not run again</span>
  {:else if execution.cancelled}
    <span class="badge cancelled">(cancelled)</span>
  {:else if execution.backgrounded}
    <span class="badge backgrounded">(backgrounded)</span>
  {/if}
{:else if outcome && execution.endTime && execution.exitCode !== undefined}
  {#if execution.exitCode === 0}
    <span class="badge success">✓</span>
  {:else if outcomeTone(execution.outcome) === 'alarm'}
    <!-- The machinery failed (the daemon's outcome): a missing program, a kill, a lost link. -->
    <span class="badge exit-code" data-testid="execution-exit" data-tone="alarm"
      title={causeWords(execution.outcome) ?? `exit ${execution.exitCode}`}>✗ {execution.exitCode}</span>
  {:else}
    <!-- It ran and gave its result (failing tests, a finding): a verdict to read, not an error of the terminal. -->
    <span class="badge exit-finding" data-testid="execution-exit" data-tone={outcomeTone(execution.outcome)}
      title={causeWords(execution.outcome) ?? `exit ${execution.exitCode}`}>exit {execution.exitCode}</span>
  {/if}
{:else if outcome && execution.endTime}
  <!-- Ended with no status to report (one the daemon could not learn — a terminal adopted in a
       live upgrade — or a block ended for it): no verdict, never a ✗. -->
  <span class="badge exit-unknown" data-testid="exit-unknown" title={causeWords(execution.outcome) ?? 'Ended — its exit status is not known'}>ended</span>
{/if}
{#if execution.recovered}
  <!--
    Read back from a transcript the previous session daemon persisted. Additive to the
    outcome badge: a recovered command still has its exit code, it just ran on a runspace
    that no longer exists.
  -->
  <span
    class="badge recovered"
    data-testid="recovered-execution"
    title="Ran before the background service restarted; this is the saved record."
  >before restart</span>
{/if}
{#if readonlyState}
  <span
    class="badge readonly"
    data-testid="readonly-badge"
    data-state={readonlyState}
    title={readonlyState === 'ended'
      ? 'Read-only terminal whose feed has ended: its last screen is kept. Close it when you are done.'
      : 'Read-only terminal: a program streams into it, and nothing you type is sent'}
  >{readonlyState === 'ended' ? FEED_ENDED_LABEL : READONLY_LABEL}</span>
{/if}
{#if readonlyHint}
  <span class="readonly-hint" role="status" data-testid="readonly-hint">{READONLY_KEY_HINT}</span>
{/if}

<style>
  .badge {
    user-select: none; /* not the command: a selection copies "$ command" and nothing else */
    font-size: 0.9em;
  }

  .badge.cancelled {
    color: var(--accent-yellow);
  }

  .badge.backgrounded {
    color: var(--accent-blue);
  }

  .badge.success {
    color: var(--accent-green);
  }

  .badge.exit-code {
    color: var(--stderr);
  }

  /* Muted: the server went, the command did not fail. */
  .badge.cut-off,
  .badge.exit-unknown {
    color: var(--fg-muted);
  }

  .badge.exit-finding {
    color: var(--fg-muted);
  }

  .badge.exit-finding[data-tone='finding'] {
    color: var(--intent-info);
  }

  .badge.dismissed {
    color: var(--accent-yellow);
    font-style: italic;
  }

  .badge.abandoned {
    color: var(--stderr);
    font-style: italic;
  }

  /* Muted, never a warning colour: nothing broke — this is history read back from the saved record. */
  .badge.recovered {
    color: var(--fg-muted);
    background: var(--bg-tertiary, transparent);
    font-size: 0.75em;
    padding: 0 0.4em;
    border: 1px solid var(--border-color, var(--fg-muted));
    border-radius: 3px;
    letter-spacing: 0.02em;
    white-space: nowrap;
  }

  .badge.readonly {
    color: var(--fg-muted);
    font-size: 0.75em;
    padding: 0 0.4em;
    border: 1px solid var(--fg-muted);
    border-radius: 3px;
    letter-spacing: 0.02em;
  }

  .badge.readonly[data-state='ended'] {
    border-style: dashed;
  }

  .readonly-hint {
    font-size: 0.75em;
    color: var(--intent-warning, #b58900);
  }
</style>

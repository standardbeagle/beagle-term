<script lang="ts">
  /**
   * The ACP agent's session-level view under the transcript: its plan, and — as a diagnostic —
   * how long it has said nothing while it owes a reply.
   *
   * Its tool calls are NOT here. The session daemon reduces a turn's calls into the turn's work
   * fold (TurnFold, design §4.6), rendered in the transcript by the shared chat shell.
   */
  import type { AcpActivity } from '$lib/stores/acp-activity.svelte';
  import { settingsStore } from '$lib/stores/settings.svelte';
  import { formatTurnDuration } from '$lib/stores/chat-turn-fold';

  interface Props {
    activity: AcpActivity;
    /** Whether a turn is in flight — silence only means something while the agent owes a reply. */
    processing?: boolean;
    /** The call the running turn's fold names as its latest, if any (the daemon's). */
    latestCall?: { title: string; status: string } | null;
  }
  let { activity, processing = false, latestCall = null }: Props = $props();

  /** Ticks only while it can matter: a turn running, not blocked on the user, diagnostics on. */
  let now = $state(Date.now());
  $effect(() => {
    if (!settingsStore.debugDiagnostics || activity.awaitingUser || !processing) return;
    const id = setInterval(() => (now = Date.now()), 1000);
    return () => clearInterval(id);
  });

  const sessionQuiet = $derived(processing && !activity.awaitingUser ? now - activity.lastEventAt : 0);
  const waitingOn = $derived(
    latestCall && (latestCall.status === 'in_progress' || latestCall.status === 'pending') ? latestCall.title : null
  );
</script>

<!--
  Silence reporting is a DIAGNOSTIC, shown only when the user has asked for diagnostics. It
  answers "is it thinking or wedged?" — a question worth answering when something looks wrong,
  and a clock ticking at you mid-conversation the rest of the time. Settings > General.
-->
{#if settingsStore.debugDiagnostics && processing && sessionQuiet > 20000}
  <div class="session-quiet" role="status">
    <span class="sq-dot"></span>
    No output from the agent for {formatTurnDuration(sessionQuiet)}
    {#if waitingOn}
      — waiting on {waitingOn}
    {:else}
      — it is between tool calls
    {/if}
  </div>
{/if}

{#if activity.plan.length > 0}
  <section class="plan" aria-label="Agent plan">
    <header>
      <span class="plan-title">Plan</span>
      <span class="plan-count">{activity.planDone}/{activity.plan.length}</span>
    </header>
    <ol>
      {#each activity.plan as entry, i (i)}
        <li class={'plan-' + entry.status} data-priority={entry.priority}>
          <span class="plan-mark">
            {#if entry.status === 'completed'}✓{:else if entry.status === 'in_progress'}▸{:else}○{/if}
          </span>
          <span class="plan-text">{entry.content}</span>
        </li>
      {/each}
    </ol>
  </section>
{/if}

<style>
  section { margin: 0.4rem 0; font-size: 0.78rem; }

  .session-quiet {
    display: flex;
    align-items: center;
    gap: 0.4rem;
    margin: 0.4rem 0;
    padding: 0.3rem 0.5rem;
    font-size: 0.76rem;
    border-radius: 4px;
    background: var(--surface-raised, #1e1e1e);
    color: var(--intent-warning, #d19a66);
  }
  .sq-dot {
    width: 0.5rem;
    height: 0.5rem;
    border-radius: 50%;
    background: currentColor;
    opacity: 0.8;
  }

  .plan { border: 1px solid var(--border, #3a3a3a); border-radius: 6px; padding: 0.35rem 0.5rem; }
  .plan header { display: flex; justify-content: space-between; align-items: baseline; }
  .plan-title { font-weight: 600; opacity: 0.8; }
  .plan-count { font-variant-numeric: tabular-nums; opacity: 0.6; }
  .plan ol { list-style: none; margin: 0.3rem 0 0; padding: 0; display: grid; gap: 0.15rem; }
  .plan li { display: grid; grid-template-columns: 1.2rem 1fr; align-items: baseline; }
  .plan-mark { opacity: 0.7; }
  .plan-completed .plan-text { opacity: 0.5; text-decoration: line-through; }
  .plan-in_progress .plan-text { font-weight: 600; }
</style>

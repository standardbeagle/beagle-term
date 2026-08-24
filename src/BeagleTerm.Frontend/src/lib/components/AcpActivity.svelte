<script lang="ts">
  /**
   * What the agent is doing right now: the plan, the tool calls, and — for a call that is still
   * running — how long it has been going and how long since it last produced anything.
   *
   * That last number is the point of this component. A spinner cannot distinguish "thinking hard"
   * from "wedged", so a long subagent read as broken even when it was working. Elapsed time turns
   * that into "running 4m 12s", and time-since-last-output turns it into "still producing" or
   * "silent for 2m" — which is the actual question.
   */
  import { KIND_ICON, type AcpActivity, type ToolCall } from '$lib/stores/acp-activity.svelte';

  interface Props {
    activity: AcpActivity;
    /** Whether a turn is in flight — silence only means something while the agent owes a reply. */
    processing?: boolean;
  }
  let { activity, processing = false }: Props = $props();

  /**
   * Ticks only while something is running, so an idle chat costs nothing — and not at all while
   * the agent is blocked on the user, since every number this drives is frozen then anyway.
   */
  let now = $state(Date.now());
  $effect(() => {
    if (activity.awaitingUser) return;
    const running = activity.toolCalls.some((c) => c.status === 'in_progress' || c.status === 'pending');
    if (!running && !processing) return;
    const id = setInterval(() => (now = Date.now()), 1000);
    return () => clearInterval(id);
  });

  /**
   * How long the agent has said nothing, while it still owes a reply.
   *
   * The per-call timer below cannot cover this: an agent that finishes a tool and then goes quiet
   * has NOTHING in progress, so there is no row to hang a clock on — and that is precisely when
   * the UI degenerates into a bare spinner. Reported at the session level so "thinking" and
   * "wedged" stop looking identical.
   */
  const sessionQuiet = $derived(processing && !activity.awaitingUser ? now - activity.lastEventAt : 0);

  function duration(ms: number): string {
    const total = Math.max(0, Math.round(ms / 1000));
    if (total < 60) return total + 's';
    const m = Math.floor(total / 60);
    const s = total % 60;
    return m + 'm ' + String(s).padStart(2, '0') + 's';
  }

  function elapsed(call: ToolCall): string {
    return duration((call.endedAt ?? now) - call.startedAt);
  }

  /**
   * Only meaningful while running: a finished call is not silent, it is done — and neither is one
   * whose agent is waiting on a permission prompt. The call that triggered the prompt is still
   * `in_progress`, so without the second test the user's own deliberation is displayed as that
   * tool call going quiet.
   */
  function silence(call: ToolCall): number {
    return call.status === 'in_progress' && !activity.awaitingUser ? now - call.updatedAt : 0;
  }

  function textOf(call: ToolCall): string {
    return call.content
      .map((c) => c.text ?? c.content?.text ?? (c.type === 'diff' ? c.path : '') ?? '')
      .filter(Boolean)
      .join('\n');
  }

  /** Expanded while running so detail is visible exactly when the outcome is uncertain. */
  let collapsed = $state<Record<string, boolean>>({});
  function isOpen(call: ToolCall): boolean {
    return collapsed[call.id] ?? call.status === 'in_progress';
  }
</script>

{#if processing && sessionQuiet > 20000}
  <div class="session-quiet" role="status">
    <span class="sq-dot"></span>
    No output from the agent for {duration(sessionQuiet)}
    {#if activity.activeCall}
      — waiting on {activity.activeCall.title}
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

{#if activity.toolCalls.length > 0}
  <section class="calls" aria-label="Tool activity">
    {#each activity.toolCalls as call (call.id)}
      {@const body = textOf(call)}
      {@const quiet = silence(call)}
      <article class={'call call-' + call.status}>
        <button
          type="button"
          class="call-head"
          onclick={() => (collapsed[call.id] = !isOpen(call))}
          aria-expanded={isOpen(call)}
        >
          <span class="call-kind" title={call.kind}>{KIND_ICON[call.kind] ?? KIND_ICON.other}</span>
          <span class="call-title">{call.title}</span>
          <span class="call-time">
            {#if call.status === 'in_progress'}
              {elapsed(call)}
              <!-- The honest signal: producing, or silent and for how long. -->
              {#if quiet > 15000}<span class="call-quiet">· quiet {duration(quiet)}</span>{/if}
            {:else if call.status === 'failed'}
              failed after {elapsed(call)}
            {:else if call.status === 'completed'}
              {elapsed(call)}
            {:else}
              queued
            {/if}
          </span>
        </button>

        {#if isOpen(call) && (body || call.locations.length > 0)}
          <div class="call-body">
            {#each call.locations as loc (loc.path)}
              <div class="call-loc">{loc.path}{#if loc.line}:{loc.line}{/if}</div>
            {/each}
            {#if body}<pre class="call-out">{body}</pre>{/if}
          </div>
        {/if}
      </article>
    {/each}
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
    background: var(--surface-2, #1e1e1e);
    color: var(--warn, #d19a66);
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

  .calls { display: grid; gap: 0.2rem; }
  .call { border-left: 2px solid var(--border, #3a3a3a); }
  .call-in_progress { border-left-color: var(--accent, #4a9eff); }
  .call-failed { border-left-color: var(--error, #e05561); }
  .call-completed { border-left-color: var(--ok, #4a9); }

  .call-head {
    display: grid;
    grid-template-columns: 1.4rem 1fr auto;
    gap: 0.4rem;
    align-items: baseline;
    width: 100%;
    background: none;
    border: 0;
    color: inherit;
    font: inherit;
    font-size: 0.78rem;
    text-align: left;
    padding: 0.2rem 0.4rem;
    cursor: pointer;
  }
  .call-head:hover { background: var(--surface-2, #1e1e1e); }
  .call-title { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .call-time { font-variant-numeric: tabular-nums; opacity: 0.65; white-space: nowrap; }
  .call-quiet { color: var(--warn, #d19a66); }

  .call-body { padding: 0 0.4rem 0.3rem 1.8rem; }
  .call-loc { opacity: 0.6; font-family: var(--mono, monospace); font-size: 0.72rem; }
  .call-out {
    margin: 0.2rem 0 0;
    padding: 0.3rem 0.4rem;
    max-height: 14rem;
    overflow: auto;
    background: var(--surface-2, #1e1e1e);
    border-radius: 4px;
    font-family: var(--mono, monospace);
    font-size: 0.72rem;
    white-space: pre-wrap;
    word-break: break-word;
  }
</style>

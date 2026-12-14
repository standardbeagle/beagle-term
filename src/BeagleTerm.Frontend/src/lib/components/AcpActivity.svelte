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
  import { settingsStore } from '$lib/stores/settings.svelte';
  import { terminalIdsOf, type AcpTerminals, type AcpTerminalState } from '$lib/stores/acp-terminals.svelte';
  import AcpTerminalBlock from './AcpTerminalBlock.svelte';

  interface Props {
    activity: AcpActivity;
    /** Whether a turn is in flight — silence only means something while the agent owes a reply. */
    processing?: boolean;
    /**
     * Render ONE batch of tool calls, inline in the transcript, instead of the whole activity
     * panel. A turn's tools belong beside the text they produced — collected at the bottom they
     * were detached from it, and a long turn's answer sat above a wall of unrelated rows.
     * Without this the component renders the session-level view: plan and the silence warning.
     */
    batchId?: string;
    /**
     * The agent terminals BeagleTerm runs for this chat (ACP client terminals). A call naming one in
     * its content shows it as a live terminal block; a terminal id this does not know is the agent's
     * own and is not one.
     */
    terminals?: AcpTerminals;
    /** The chat's session id and session manager: where a terminal block's Stop and attach go. */
    chatSessionId?: string | null;
    sessionManagerId?: string;
  }
  let { activity, processing = false, batchId, terminals, chatSessionId = null, sessionManagerId }: Props = $props();

  /** The terminals of ours a call names, in the order it named them. */
  function terminalsOf(call: ToolCall): AcpTerminalState[] {
    if (!terminals) return [];
    return terminalIdsOf(call.content)
      .map((id) => terminals.get(id))
      .filter((t): t is AcpTerminalState => !!t);
  }

  /** A call whose terminal still runs is live whatever the agent reports: the user may want to watch or stop it. */
  function hasRunningTerminal(call: ToolCall): boolean {
    return terminalsOf(call).some((t) => t.state === 'running');
  }

  /**
   * Ticks only while something is running, so an idle chat costs nothing — and not at all while
   * the agent is blocked on the user, since every number this drives is frozen then anyway.
   */
  let now = $state(Date.now());
  $effect(() => {
    if (activity.awaitingUser) return;
    // The elapsed/silence numbers are the only thing this drives, and with diagnostics off the
    // only remaining reader is the running-call elapsed time.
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
    if (!settingsStore.debugDiagnostics) return 0;
    return call.status === 'in_progress' && !activity.awaitingUser ? now - call.updatedAt : 0;
  }

  function textOf(call: ToolCall): string {
    return call.content
      .filter((c) => c.type !== 'terminal')
      .map((c) => c.text ?? c.content?.text ?? (c.type === 'diff' ? c.path : '') ?? '')
      .filter(Boolean)
      .join('\n');
  }

  /**
   * Finished vs still-running. A completed call has already told its story; what is still in
   * flight is the part with an uncertain outcome, and the reason this component exists.
   */
  const batchCalls = $derived(batchId ? activity.callsInBatch(batchId) : []);
  const isDone = (c: ToolCall) =>
    (c.status === 'completed' || c.status === 'failed' || c.status === 'interrupted') && !hasRunningTerminal(c);
  const doneCalls = $derived(batchCalls.filter(isDone));
  const liveCalls = $derived(batchCalls.filter((c) => !isDone(c)));

  const failedCount = $derived(doneCalls.filter((c) => c.status === 'failed').length);

  /** One icon per distinct kind, in first-seen order — a glance at what the turn did. */
  const doneKinds = $derived([...new Set(doneCalls.map((c) => c.kind))].slice(0, 6));

  /**
   * Wall-clock span of the finished work, not the sum of the calls: agents run tools
   * concurrently, and adding those up reports a turn as taking far longer than it did.
   */
  const doneTotalMs = $derived.by(() => {
    if (doneCalls.length === 0) return 0;
    const start = Math.min(...doneCalls.map((c) => c.startedAt));
    const end = Math.max(...doneCalls.map((c) => c.endedAt ?? c.updatedAt));
    return Math.max(0, end - start);
  });

  let showDone = $state(false);

  // A new turn re-collapses the bar: the previous turn's tools are history the moment the agent
  // starts producing again, and leaving it open re-creates the wall of rows this replaced.
  $effect(() => {
    if (processing) showDone = false;
  });

  /** Expanded while running so detail is visible exactly when the outcome is uncertain. */
  let collapsed = $state<Record<string, boolean>>({});
  function isOpen(call: ToolCall): boolean {
    return collapsed[call.id] ?? (call.status === 'in_progress' || hasRunningTerminal(call));
  }
</script>

<!--
  Silence reporting is a DIAGNOSTIC, shown only when the user has asked for diagnostics. It
  answers "is it thinking or wedged?" — a question worth answering when something looks wrong,
  and a clock ticking at you mid-conversation the rest of the time. Settings > General.
-->
{#if settingsStore.debugDiagnostics && !batchId && processing && sessionQuiet > 20000}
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

{#if !batchId && activity.plan.length > 0}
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

{#snippet callRow(call: ToolCall)}
  {@const body = textOf(call)}
  {@const quiet = silence(call)}
  {@const calledTerminals = terminalsOf(call)}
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
        {:else if call.status === 'interrupted'}
          <!-- Still open when its turn ended: over, with no outcome reported. The clock stops. -->
          interrupted after {elapsed(call)}
        {:else if call.status === 'completed'}
          {elapsed(call)}
        {:else}
          queued
        {/if}
      </span>
    </button>

    {#if isOpen(call) && (body || call.locations.length > 0 || calledTerminals.length > 0)}
      <div class="call-body">
        {#each call.locations as loc (loc.path)}
          <div class="call-loc">{loc.path}{#if loc.line}:{loc.line}{/if}</div>
        {/each}
        {#each calledTerminals as terminal (terminal.terminalId)}
          <AcpTerminalBlock {terminal} {chatSessionId} {sessionManagerId} />
        {/each}
        {#if body}<pre class="call-out">{body}</pre>{/if}
      </div>
    {/if}
  </article>
{/snippet}

{#if batchCalls.length > 0}
  <section class="calls" aria-label="Tool activity">
    <!--
      Finished calls collapse into one bar; running ones stay expanded.
      A completed call has already told its story, and a turn that used a dozen tools pushed the
      answer off the screen behind a wall of them. What is still RUNNING is the part with an
      uncertain outcome, so that is the part worth the space.
    -->
    {#if doneCalls.length > 0}
      <button
        type="button"
        class="done-bar"
        class:open={showDone}
        onclick={() => (showDone = !showDone)}
        aria-expanded={showDone}
      >
        <span class="done-caret">{showDone ? '▾' : '▸'}</span>
        <span class="done-count">
          {doneCalls.length} tool {doneCalls.length === 1 ? 'call' : 'calls'}
        </span>
        {#if failedCount > 0}
          <span class="done-failed">{failedCount} failed</span>
        {/if}
        <span class="done-kinds">
          {#each doneKinds as kind (kind)}<span class="done-kind" title={kind}>{KIND_ICON[kind] ?? KIND_ICON.other}</span>{/each}
        </span>
        <span class="done-time">{duration(doneTotalMs)}</span>
      </button>

      {#if showDone}
        <div class="done-list">
          {#each doneCalls as call (call.id)}{@render callRow(call)}{/each}
        </div>
      {/if}
    {/if}

    {#each liveCalls as call (call.id)}{@render callRow(call)}{/each}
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

  .calls { display: grid; gap: 0.2rem; }

  /*
   * The collapsed bar for finished work. Rendered directly beneath the transcript, so the rail
   * on its left reads as a continuation of the answer above rather than as a separate widget —
   * "these are the tools that produced what you just read".
   */
  .done-bar {
    display: flex;
    align-items: center;
    gap: 0.4rem;
    width: 100%;
    padding: 0.2rem 0.4rem;
    border: none;
    border-left: 2px solid var(--border-strong, var(--border));
    border-radius: 0 3px 3px 0;
    background: transparent;
    color: var(--text-muted);
    font: inherit;
    font-size: 0.72rem;
    text-align: left;
    cursor: pointer;
  }

  .done-bar:hover { background: var(--surface-hover, rgba(127, 127, 127, 0.08)); }
  .done-bar.open { border-left-color: var(--accent, var(--border-strong)); }

  .done-caret { width: 0.8em; flex-shrink: 0; }
  .done-count { flex-shrink: 0; }
  .done-failed { color: var(--intent-error); flex-shrink: 0; }

  /* Kind icons are the cheap part of the summary: what a turn DID, without opening it. */
  .done-kinds { display: inline-flex; gap: 0.15rem; overflow: hidden; flex: 1; min-width: 0; }
  .done-kind { opacity: 0.65; }
  .done-time { flex-shrink: 0; opacity: 0.8; font-variant-numeric: tabular-nums; }

  /* Indented under the bar so an expanded list still reads as belonging to it. */
  .done-list {
    display: grid;
    gap: 0.2rem;
    margin-left: 0.5rem;
    padding-left: 0.3rem;
    border-left: 1px solid var(--border);
  }
  .call { border-left: 2px solid var(--border, #3a3a3a); }
  .call-in_progress { border-left-color: var(--accent, #4a9eff); }
  .call-failed { border-left-color: var(--intent-error, #e05561); }
  .call-completed { border-left-color: var(--intent-success, #4a9); }
  .call-interrupted { border-left-color: var(--intent-warning, #d19a66); }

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
  .call-head:hover { background: var(--surface-raised, #1e1e1e); }
  .call-title { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .call-time { font-variant-numeric: tabular-nums; opacity: 0.65; white-space: nowrap; }
  .call-quiet { color: var(--intent-warning, #d19a66); }

  .call-body { padding: 0 0.4rem 0.3rem 1.8rem; }
  .call-loc { opacity: 0.6; font-family: var(--font-mono, monospace); font-size: 0.72rem; }
  .call-out {
    margin: 0.2rem 0 0;
    padding: 0.3rem 0.4rem;
    max-height: 14rem;
    overflow: auto;
    background: var(--surface-raised, #1e1e1e);
    border-radius: 4px;
    font-family: var(--font-mono, monospace);
    font-size: 0.72rem;
    white-space: pre-wrap;
    word-break: break-word;
  }
</style>

<script lang="ts">
  /**
   * A project sheet's Summary tab: the project view's six sections (#97) — Timing, Agents, Resources, Tests & Builds,
   * Features, Prompts — as one column of cards for a phone. The data is the host daemon's own summary of this one
   * project (`store.projectSummary`, `project:summary {hostKey, key}`), asked when the tab shows and every
   * `SUMMARY_POLL_MS` while it does and the page is visible; never while it is swiped away.
   *
   * Every figure and word is the daemon's or the window's (`$lib/utils/project-summary`); the cards only lay them out
   * for a thumb: whole rows are the targets (at least 44px), the time split and run history are drawn wide enough to
   * read, and an agent or a prompt's turn opens its terminal in one tap.
   */
  import { ASKS_UNKNOWN, askText } from '$lib/utils/ask-text';
  import When from '$lib/components/When.svelte';
  import { cardAgent } from '$lib/utils/card-identity';
  import { onDestroy, untrack } from 'svelte';
  import type { ProjectView, PromptChoice } from '$lib/types/project-summary';
  import type { PromptAnswerResult } from '$lib/utils/prompt-answer';
  import { hostLabelOf } from '$lib/utils/host-name';
  import { formatBytes } from '$lib/utils/format-bytes';
  import { ACTIVITY_STATE_LABEL } from '$lib/utils/activity-state';
  import {
    agoText, durationText, promptHeadline, runText, terminalActivityState, TREND_WORD, TURN_OUTCOME_WORD, waitingTerminals
  } from '$lib/utils/project-summary';
  import StateRing from '$lib/components/StateRing.svelte';
  import PromptChoices from '$lib/components/project/PromptChoices.svelte';
  import ProjectRunSparkline from '$lib/components/project/ProjectRunSparkline.svelte';
  import { SUMMARY_POLL_MS, timeSegments, type MobileSummary } from '../project-summary-model';

  interface Props {
    /** Asks the project's host (the inbox store's `projectSummary`). */
    load: (project: { hostKey: string; key: string }) => Promise<MobileSummary>;
    project: { hostKey: string; key: string };
    /** Whether the tab is the one showing: it asks only then. */
    active: boolean;
    /** Opens a terminal this phone lists; false when it lists no such terminal. */
    onjump: (processId: string) => boolean;
    /** Sends a pressed choice of a question; absent when this phone may only look. */
    onanswer?: (at: { hostKey: string; processId: string }, promptId: string, choice: PromptChoice) => Promise<PromptAnswerResult>;
    /** The ask cadence (tests shorten it). */
    pollMs?: number;
  }

  let { load, project, active, onjump, onanswer, pollMs = SUMMARY_POLL_MS }: Props = $props();

  let view = $state<ProjectView | null>(null);
  let error = $state<string | null>(null);
  let loaded = $state(false);
  let loading = $state(false);
  let answeredAt = $state<number | null>(null);
  let now = $state(Date.now());
  let open = $state<Record<string, boolean>>({});
  let notListed = $state<string | null>(null);
  let destroyed = false;

  async function ask(): Promise<void> {
    if (loading) return;
    loading = true;
    const answer = await load(project);
    if (destroyed) return;
    loading = false;
    loaded = true;
    // Could not ask is not "nothing to show": a failed ask keeps the last answer and says why.
    error = answer.error;
    if (!answer.error) {
      view = answer.view;
      answeredAt = Date.now();
    }
  }

  const visible = () => typeof document === 'undefined' || document.visibilityState === 'visible';

  // Tracks `active` only. `ask` reads and writes `loading` (and reads `project`): run tracked, every answer
  // would re-run this effect and ask again at once, a request loop instead of one every `pollMs`.
  $effect(() => {
    if (!active) return;
    untrack(() => void ask());
    const poll = setInterval(() => { if (visible()) void ask(); }, pollMs);
    const tick = setInterval(() => { now = Date.now(); }, 1_000);
    const onVisible = () => { if (visible()) void ask(); };
    document.addEventListener('visibilitychange', onVisible);
    return () => {
      clearInterval(poll);
      clearInterval(tick);
      document.removeEventListener('visibilitychange', onVisible);
    };
  });

  onDestroy(() => { destroyed = true; });

  function jump(processId: string, rowKey: string): void {
    notListed = onjump(processId) ? null : rowKey;
  }

  /** Whatever came of the press, the question on the screen is another one now or still this one: ask again at once. */
  async function answer(at: { hostKey: string; processId: string }, promptId: string, choice: PromptChoice): Promise<PromptAnswerResult> {
    const result = await onanswer!(at, promptId, choice);
    void ask();
    return result;
  }

  function toggle(id: string): void {
    open = { ...open, [id]: !open[id] };
  }

  const cpu = (v: number | null) => (v === null ? '–' : `${Math.round(v * 10) / 10}%`);
  const mem = (v: number | null) => (v === null ? '–' : formatBytes(v));
  const plural = (n: number, word: string) => `${n} ${word}${n === 1 ? '' : 's'}`;
  const segments = $derived(view ? timeSegments(view.timing) : []);
  /** What waits on the user, longest first: the question comes before every figure, as in the window's panel. */
  const waiting = $derived(view ? waitingTerminals(view) : []);
  const runsById = $derived(new Map((view?.checks.recent ?? []).map((r) => [r.id, r])));
</script>

<div class="summary" data-testid="mobile-project-summary">
  {#if error}
    <p class="notice" role="alert" data-testid="mobile-summary-error">{error}</p>
  {/if}

  {#if !view}
    {#if !loaded}
      <p class="muted" data-testid="mobile-summary-loading">Asking your computer…</p>
    {:else if !error}
      <p class="muted" data-testid="mobile-summary-empty">Nothing has happened in this project recently enough to summarize.</p>
    {/if}
  {:else}
    {@const t = view.timing}
    {@const c = view.counts}
    {#if waiting.length > 0}
      <section class="card" aria-labelledby="ms-waiting" data-testid="mobile-summary-waiting">
        <h3 id="ms-waiting" class="attention">Waiting on you{waiting.length > 1 ? ` · ${waiting.length}` : ''}</h3>
        {#each waiting as term (term.hostKey + '/' + term.processId)}
          {@const rowKey = `waiting:${term.hostKey}/${term.processId}`}
          {@const prompt = onanswer ? (term.prompt ?? null) : null}
          <button type="button" class="row" onclick={() => jump(term.processId, rowKey)}
            data-testid="mobile-summary-ask" data-process-id={term.processId}>
            <span class="ring" aria-hidden="true"><StateRing state="needs-input" announce={false} /></span>
            <span class="who">
              <span class="ask">{prompt?.question ?? askText(term.why?.detail) ?? ASKS_UNKNOWN}</span>
              <span class="muted small">
                {term.name}{term.agent ? ` · ${cardAgent(term.agent).label}` : ''}{term.stateSinceMs !== null ? ` · waiting ${durationText(now - term.stateSinceMs)}` : ''}
                {#if term.hostKey !== 'local'} · {hostLabelOf(term.hostKey, term.hostLabel)}{/if}
              </span>
              <span class="answer" class:quiet={prompt !== null}>Open its terminal</span>
            </span>
            <span class="go" aria-hidden="true">›</span>
          </button>
          {#if notListed === rowKey}<p class="muted small" role="status">This phone does not list that terminal right now.</p>{/if}
          {#if onanswer}
            <PromptChoices {prompt} agent={term.agent} onAnswer={(promptId, choice) => answer(term, promptId, choice)} />
          {/if}
        {/each}
      </section>
    {/if}
    <section class="card" aria-labelledby="ms-timing" data-testid="mobile-summary-timing">
      <h3 id="ms-timing">Timing</h3>
      <dl class="facts">
        <div><dt>Active</dt><dd>{t.activeSinceMs !== null ? durationText(now - t.activeSinceMs) : 'nothing open'}</dd></div>
        <div>
          <dt>Waiting on you</dt>
          <dd data-testid="mobile-summary-needs-input">
            {#if t.needsInputSinceMs !== null}
              <strong class="attention">now, for {durationText(now - t.needsInputSinceMs)}</strong>
            {:else if t.lastNeedsInputAtMs !== null}
              last <When at={t.lastNeedsInputAtMs}>{agoText(t.lastNeedsInputAtMs, now)}</When>
            {:else}
              not since the session server started
            {/if}
          </dd>
        </div>
      </dl>
      {#if segments.length > 0}
        <svg class="split" viewBox="0 0 100 10" preserveAspectRatio="none" role="img"
          aria-label="Agents' time: working {durationText(t.workingMs)}, waiting on you {durationText(t.needsInputMs)}, idle {durationText(t.idleMs)}">
          {#each segments as s (s.state)}<rect class="seg {s.state}" x={s.x} y="0" width={s.width} height="10" />{/each}
        </svg>
        <p class="legend">
          <span class="key working">working {durationText(t.workingMs)}</span>
          <span class="key needs-input">waiting {durationText(t.needsInputMs)}</span>
          <span class="key idle">idle {durationText(t.idleMs)}</span>
        </p>
      {:else}
        <p class="muted">{c.agents > 0 ? 'Agents’ time is not observed yet.' : 'No agents in this project.'}</p>
      {/if}
    </section>

    <section class="card" aria-labelledby="ms-agents" data-testid="mobile-summary-agents">
      <h3 id="ms-agents">Agents</h3>
      <p class="muted">
        {plural(c.agents, 'agent')}: {c.agentsWorking} working, {c.agentsNeedsInput} waiting on you, {c.agentsIdle} idle
        · {plural(c.terminals, 'terminal')}
      </p>
      {#each view.terminals as term (term.hostKey + '/' + term.processId)}
        {@const ring = terminalActivityState(term.state)}
        {@const rowKey = `agent:${term.hostKey}/${term.processId}`}
        <button type="button" class="row" onclick={() => jump(term.processId, rowKey)}
          aria-label="Open {term.name}'s terminal" data-testid="mobile-summary-terminal" data-process-id={term.processId}>
          <span class="ring" aria-hidden="true"><StateRing state={ring} announce={false} /></span>
          <span class="who">
            <span class="name">{term.name}{term.agent ? ` · ${cardAgent(term.agent).label}` : ''}</span>
            <span class="muted small">
              {ACTIVITY_STATE_LABEL[ring]}{term.stateSinceMs !== null ? ` for ${durationText(now - term.stateSinceMs)}` : ''}
              {#if term.branch} · <span class="mono">{term.branch}</span>{/if}
              {#if term.hostKey !== 'local'} · {hostLabelOf(term.hostKey, term.hostLabel)}{/if}
            </span>
            {#if term.agent}
              <span class="muted small">working {durationText(term.workingMs)} · waiting {durationText(term.needsInputMs)}</span>
            {/if}
          </span>
          <span class="go" aria-hidden="true">›</span>
        </button>
        {#if notListed === rowKey}<p class="muted small" role="status">This phone does not list that terminal right now.</p>{/if}
      {:else}
        <p class="muted">No terminal is open in this project.</p>
      {/each}
    </section>

    <section class="card" aria-labelledby="ms-resources" data-testid="mobile-summary-resources">
      <h3 id="ms-resources">Resources</h3>
      {#if !view.resources.measured}
        <p class="muted">The host could not read these processes (resources are read from /proc on Linux and WSL).</p>
      {:else}
        <div class="tiles">
          <div class="tile"><strong>{cpu(view.resources.cpuPercent)}</strong><span>CPU</span></div>
          <div class="tile"><strong>{mem(view.resources.rssBytes)}</strong><span>memory</span></div>
          <div class="tile"><strong>{view.resources.ports.length}</strong><span>{view.resources.ports.length === 1 ? 'port' : 'ports'}</span></div>
        </div>
        {#if view.resources.ports.length > 0}
          <p class="chips">{#each view.resources.ports as port (port)}<span class="chip mono">:{port}</span>{/each}</p>
        {/if}
        <ul class="plain">
          {#each view.terminals as term (term.hostKey + '/' + term.processId)}
            <li class="line" data-testid="mobile-summary-resource">
              <span class="name">{term.name}</span>
              <span class="muted small">{cpu(term.cpuPercent)} · {mem(term.rssBytes)} · {term.procs ? plural(term.procs, 'process') : '–'}</span>
            </li>
          {/each}
        </ul>
      {/if}
    </section>

    <section class="card" aria-labelledby="ms-checks" data-testid="mobile-summary-checks">
      <h3 id="ms-checks">Tests &amp; Builds</h3>
      {#if view.checks.recent.length === 0 && view.checks.trends.length === 0}
        <p class="muted">No build, test or lint run has been recorded for this project yet.</p>
      {:else}
        <div class="spark"><ProjectRunSparkline runs={view.checks.recent} width={300} height={48} /></div>
        <ul class="plain">
          {#each view.checks.trends as tr (tr.hostKey + '/' + tr.kind + '/' + tr.tool)}
            <li class="line" data-testid="mobile-summary-trend" data-direction={tr.direction}>
              <span class="name">{tr.kind}{tr.tool ? ` (${tr.tool})` : ''}</span>
              <span class="dots" aria-hidden="true">{#each tr.outcomes as o, i (i)}<span class="dot state-{o}"></span>{/each}</span>
              <span class="muted small">{tr.passedRuns}/{tr.runs} passed · median {durationText(tr.medianDurationMs)} · {TREND_WORD[tr.direction]}{tr.hostKey !== 'local' ? ` · ${hostLabelOf(tr.hostKey, tr.hostLabel)}` : ''}</span>
            </li>
          {/each}
        </ul>
        {#if view.checks.flaky.length > 0}
          <h4>Flaky suspects</h4>
          <ul class="plain">
            {#each view.checks.flaky as f (f.hostKey + '/' + f.tool + '/' + f.name)}
              <li class="line"><span class="mono name">{f.name}</span>
                <span class="muted small">failed {f.failures} of {f.runs} runs · last <When at={f.lastFailedAtMs}>{agoText(f.lastFailedAtMs, now)}</When>{f.hostKey !== 'local' ? ` · ${hostLabelOf(f.hostKey, f.hostLabel)}` : ''}</span></li>
            {/each}
          </ul>
        {/if}
        <h4>Recent runs</h4>
        <ul class="plain">
          {#each view.checks.recent.slice(0, 5) as r (r.hostKey + '/' + r.id)}
            <li class="line state-{r.state}" data-testid="mobile-summary-run">
              <span class="name">{runText(r)}</span><span class="muted small"><When at={r.startedAtMs}>{agoText(r.startedAtMs, now)}</When>{r.hostKey !== 'local' ? ` · ${hostLabelOf(r.hostKey, r.hostLabel)}` : ''}</span>
            </li>
          {/each}
        </ul>
      {/if}
    </section>

    <section class="card" aria-labelledby="ms-features" data-testid="mobile-summary-features">
      <h3 id="ms-features">Features</h3>
      {#each view.features as f (f.hostKey + '|' + f.root)}
        <div class="line" data-testid="mobile-summary-feature">
          <span class="name mono">{f.branch ?? '(detached)'}{#if f.isLinkedWorktree} <span class="tag">worktree</span>{/if}</span>
          <span class="muted small">{plural(f.agents, 'agent')}, {plural(f.terminals, 'terminal')}{f.hostKey !== 'local' ? ` · ${hostLabelOf(f.hostKey, f.hostLabel)}` : ''}</span>
          {#if f.lastCommit}
            <span class="small"><span class="mono">{f.lastCommit.sha.slice(0, 7)}</span> {f.lastCommit.subject}
              <span class="muted"><When at={f.lastCommit.atMs}>{agoText(f.lastCommit.atMs, now)}</When></span></span>
          {/if}
        </div>
      {:else}
        <p class="muted">No terminal is in a working tree of this project.</p>
      {/each}
    </section>

    <section class="card" aria-labelledby="ms-prompts" data-testid="mobile-summary-prompts">
      <h3 id="ms-prompts">Prompts</h3>
      {#if view.turns.length === 0}
        <p class="muted">No prompts recorded. Agents report them through the BeagleTerm agent plugin; they are kept for a week.</p>
      {:else}
        {#if view.promptsHeldBy.length > 0}
          <p class="muted" data-testid="mobile-summary-prompts-withheld">
            This project’s host did not send prompt text, so its turns are listed without it.
          </p>
        {/if}
        {#each view.turns as turn (turn.hostKey + '/' + turn.id)}
          {@const id = turn.hostKey + '/' + turn.id}
          {@const expanded = open[id] === true}
          <div class="turn outcome-{turn.outcome}" data-testid="mobile-summary-turn" data-turn-id={turn.id}>
            <button type="button" class="row" aria-expanded={expanded} onclick={() => toggle(id)}>
              <span class="who">
                <span class="name prompt">{promptHeadline(turn.prompt)}</span>
                <span class="muted small">{turn.agent ?? 'agent'} · <When at={turn.promptAtMs}>{agoText(turn.promptAtMs, now)}</When> · {TURN_OUTCOME_WORD[turn.outcome]}</span>
              </span>
              <span class="go" aria-hidden="true">{expanded ? '▾' : '▸'}</span>
            </button>
            {#if expanded}
              <div class="detail" data-testid="mobile-summary-turn-detail">
                {#if turn.prompt && turn.prompt.includes('\n')}<pre class="full">{turn.prompt}</pre>{/if}
                <p class="muted small">
                  {turn.endedAtMs !== null ? `took ${durationText(turn.endedAtMs - turn.promptAtMs)}` : `running for ${durationText(now - turn.promptAtMs)}`}
                </p>
                {#if turn.filesTotal > 0}
                  <h4>Files written ({turn.filesTotal})</h4>
                  <ul class="plain">
                    {#each turn.files as f (f)}<li class="mono small file">{f}</li>{/each}
                    {#if turn.filesTotal > turn.files.length}<li class="muted small">and {turn.filesTotal - turn.files.length} more</li>{/if}
                  </ul>
                {/if}
                {#if turn.checkIds.length > 0}
                  <h4>Checks started</h4>
                  <ul class="plain">
                    {#each turn.checkIds as cid (cid)}
                      {@const r = runsById.get(cid)}
                      <li class="small {r ? `state-${r.state}` : ''}">{r ? runText(r) : cid}</li>
                    {/each}
                  </ul>
                {/if}
                {#if turn.operationIds.length > 0}
                  <h4>Operations started</h4>
                  <ul class="plain">{#each turn.operationIds as oid (oid)}<li class="mono small">{oid}</li>{/each}</ul>
                {/if}
                {#if turn.filesTotal === 0 && turn.checkIds.length === 0 && turn.operationIds.length === 0}
                  <p class="muted small">The turn wrote no files and started no checks or operations.</p>
                {/if}
                {#if turn.live}
                  <button type="button" class="act" onclick={() => jump(turn.processId, `turn:${id}`)}
                    data-testid="mobile-summary-turn-jump">Open its terminal</button>
                  {#if notListed === `turn:${id}`}<p class="muted small" role="status">This phone does not list that terminal right now.</p>{/if}
                {/if}
              </div>
            {/if}
          </div>
        {/each}
      {/if}
    </section>

    {#if answeredAt !== null}<p class="muted small as-of">Updated <When at={answeredAt}>{agoText(answeredAt, now)}</When></p>{/if}
  {/if}
</div>

<style>
  .summary {
    display: flex;
    flex-direction: column;
    gap: 12px;
    padding-bottom: 16px;
  }

  .card {
    display: flex;
    flex-direction: column;
    gap: 8px;
    padding: 14px;
    border-radius: 14px;
    border: 1px solid var(--border);
    background: var(--surface-raised);
  }

  h3 {
    margin: 0;
    font-size: 16px;
    font-weight: 700;
  }

  h4 {
    margin: 6px 0 0;
    font-size: 13px;
    font-weight: 650;
    color: var(--text-muted);
  }

  p {
    margin: 0;
  }

  .muted {
    color: var(--text-muted);
  }

  .small {
    font-size: 13px;
  }

  .mono {
    font-family: var(--font-mono);
    overflow-wrap: anywhere;
  }

  .notice {
    padding: 10px 12px;
    border-radius: 12px;
    border: 1px solid var(--intent-error);
    color: var(--text-primary);
    font-size: 14px;
  }

  .attention {
    color: var(--accent-orange, var(--intent-warning));
  }

  .facts {
    display: grid;
    gap: 6px;
    margin: 0;
  }

  .facts div {
    display: flex;
    justify-content: space-between;
    gap: 12px;
  }

  .facts dt {
    color: var(--text-muted);
  }

  .facts dd {
    margin: 0;
    text-align: right;
  }

  .split {
    display: block;
    width: 100%;
    height: 14px;
    border-radius: 7px;
    overflow: hidden;
  }

  .seg.working {
    fill: var(--accent-blue);
  }

  .seg.needs-input {
    fill: var(--accent-orange, var(--intent-warning));
  }

  .seg.idle {
    fill: var(--text-subtle);
  }

  .legend {
    display: flex;
    flex-wrap: wrap;
    gap: 4px 12px;
    font-size: 13px;
    color: var(--text-muted);
  }

  .key::before {
    content: '';
    display: inline-block;
    width: 8px;
    height: 8px;
    margin-right: 5px;
    border-radius: 50%;
    background: var(--text-subtle);
  }

  .key.working::before {
    background: var(--accent-blue);
  }

  .key.needs-input::before {
    background: var(--accent-orange, var(--intent-warning));
  }

  .row {
    display: flex;
    align-items: center;
    gap: 10px;
    width: 100%;
    min-height: 56px;
    padding: 8px 4px;
    border: none;
    border-top: 1px solid var(--border);
    background: none;
    color: var(--text-primary);
    font: inherit;
    text-align: left;
    touch-action: manipulation;
    -webkit-tap-highlight-color: transparent;
  }

  .row:active {
    background: var(--surface-overlay);
  }

  /* StateRing draws over its nearest positioned ancestor: without this one it framed the whole sheet. */
  .ring {
    position: relative;
    flex: none;
    display: inline-flex;
    border-radius: 50%;
    width: 22px;
    height: 22px;
  }

  .who {
    flex: 1;
    min-width: 0;
    display: flex;
    flex-direction: column;
    gap: 2px;
  }

  .name {
    font-weight: 600;
    overflow-wrap: anywhere;
  }

  .ask {
    font-size: 1.1em;
    font-weight: 700;
    overflow-wrap: anywhere;
  }

  .answer {
    font-weight: 600;
    color: var(--accent-orange, var(--intent-warning));
  }

  .answer.quiet {
    font-weight: 500;
    color: var(--text-muted);
  }

  .prompt {
    font-weight: 500;
  }

  .go {
    flex: none;
    color: var(--text-muted);
    font-size: 20px;
  }

  .tiles {
    display: grid;
    grid-template-columns: repeat(3, 1fr);
    gap: 8px;
  }

  .tile {
    display: flex;
    flex-direction: column;
    align-items: center;
    padding: 10px 4px;
    border-radius: 12px;
    background: var(--surface-overlay);
  }

  .tile strong {
    font-size: 18px;
  }

  .tile span {
    font-size: 12px;
    color: var(--text-muted);
  }

  .chips {
    display: flex;
    flex-wrap: wrap;
    gap: 6px;
  }

  .chip {
    padding: 2px 8px;
    border-radius: 999px;
    border: 1px solid var(--border);
    font-size: 13px;
  }

  .plain {
    list-style: none;
    margin: 0;
    padding: 0;
  }

  .line {
    display: flex;
    flex-direction: column;
    gap: 2px;
    padding: 8px 0;
    border-top: 1px solid var(--border);
  }

  .spark :global(svg) {
    width: 100%;
    height: 48px;
  }

  .dots {
    display: flex;
    gap: 4px;
  }

  .dot {
    width: 10px;
    height: 10px;
    border-radius: 50%;
    background: var(--text-subtle);
  }

  .dot.state-passed {
    background: var(--accent-green);
  }

  .dot.state-failed {
    background: var(--intent-error);
  }

  .dot.state-running {
    background: var(--accent-blue);
  }

  .state-failed .name,
  li.state-failed {
    color: var(--intent-error);
  }

  .tag {
    padding: 0 6px;
    border-radius: 6px;
    border: 1px solid var(--border);
    font-family: inherit;
    font-size: 12px;
    font-weight: 500;
  }

  .turn .row[aria-expanded='true'] {
    background: var(--surface-overlay);
  }

  .outcome-running .go {
    color: var(--accent-blue);
  }

  .detail {
    display: flex;
    flex-direction: column;
    gap: 6px;
    padding: 4px 4px 12px;
  }

  .full {
    margin: 0;
    padding: 8px 10px;
    border-radius: 10px;
    background: var(--surface-overlay);
    white-space: pre-wrap;
    overflow-wrap: anywhere;
    font-family: var(--font-mono);
    font-size: 13px;
    max-height: 16em;
    overflow: auto;
  }

  .file {
    padding: 2px 0;
  }

  .act {
    min-height: 48px;
    margin-top: 4px;
    border-radius: 12px;
    border: 1px solid var(--border);
    background: var(--surface-overlay, transparent);
    color: var(--text-primary);
    font: inherit;
    font-weight: 600;
    touch-action: manipulation;
  }

  .as-of {
    text-align: center;
  }
</style>

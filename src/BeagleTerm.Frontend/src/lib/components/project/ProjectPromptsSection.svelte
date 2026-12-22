<script lang="ts">
  /**
   * The project's prompt timeline, newest first: each prompt an agent was given (reported by the agent
   * plugin's turn hooks), how its turn ended, and — expanded — its output summary: the files the turn wrote,
   * the checks and operations that started while it ran (linked by the daemon), and a button that brings the
   * agent's terminal forward. A prompt's text reaches only the user's window; elsewhere it reads "not shown".
   */
  import type { ProjectView } from '$lib/types/project-summary';
  import { hostLabelOf } from '$lib/utils/host-name';
  import { agoText, durationText, promptHeadline, runText, TURN_OUTCOME_WORD } from '$lib/utils/project-summary';

  interface Props {
    project: Pick<ProjectView, 'turns' | 'checks' | 'promptsShown'>;
    now: number;
    onFocusTerminal?: (processId: string, hostKey: string) => boolean;
  }

  let { project, now, onFocusTerminal }: Props = $props();

  let open = $state<Record<string, boolean>>({});
  let notShown = $state<string | null>(null);
  const runsById = $derived(new Map(project.checks.recent.map((r) => [r.id, r])));

  function toggle(id: string) {
    open = { ...open, [id]: !open[id] };
  }

  function focus(id: string, processId: string, hostKey: string) {
    notShown = onFocusTerminal?.(processId, hostKey) === false ? id : null;
  }
</script>

<div data-testid="project-prompts">
  {#if project.turns.length === 0}
    <p class="empty">
      No prompts recorded. Agents report them through the BeagleTerm agent plugin's hooks
      (<code>bctl turn hook</code>); turns are kept in memory for a week.
    </p>
  {:else}
    {#if !project.promptsShown}
      <p class="empty">Prompt text is shown only in the BeagleTerm window.</p>
    {/if}
    <ol class="turns">
      {#each project.turns as t (t.hostKey + '/' + t.id)}
        {@const expanded = open[t.hostKey + '/' + t.id] === true}
        <li class="turn outcome-{t.outcome}" data-testid="project-turn" data-turn-id={t.id} data-process-id={t.processId}>
          <button type="button" class="head" aria-expanded={expanded} onclick={() => toggle(t.hostKey + '/' + t.id)}>
            <span class="caret" aria-hidden="true">{expanded ? '▾' : '▸'}</span>
            <span class="prompt">{promptHeadline(t.prompt)}</span>
            <span class="muted">{t.agent ?? 'agent'} · {agoText(t.promptAtMs, now)} · {TURN_OUTCOME_WORD[t.outcome]}</span>
          </button>
          {#if expanded}
            <div class="body" data-testid="project-turn-detail">
              {#if t.prompt && t.prompt.includes('\n')}<pre class="full">{t.prompt}</pre>{/if}
              <p class="muted">
                {t.endedAtMs !== null ? `took ${durationText(t.endedAtMs - t.promptAtMs)}` : `running for ${durationText(now - t.promptAtMs)}`}
                {#if t.hostKey !== 'local'} · {hostLabelOf(t.hostKey, t.hostLabel)}{/if}
              </p>
              {#if t.filesTotal > 0}
                <p class="label">Files written ({t.filesTotal})</p>
                <ul class="files">
                  {#each t.files as f (f)}<li class="mono">{f}</li>{/each}
                  {#if t.filesTotal > t.files.length}<li class="muted">and {t.filesTotal - t.files.length} more</li>{/if}
                </ul>
              {/if}
              {#if t.checkIds.length > 0}
                <p class="label">Checks started</p>
                <ul>
                  {#each t.checkIds as id (id)}
                    {@const r = runsById.get(id)}
                    <li class={r ? `state-${r.state}` : ''}>{r ? runText(r) : id}</li>
                  {/each}
                </ul>
              {/if}
              {#if t.operationIds.length > 0}
                <p class="label">Operations started</p>
                <ul>{#each t.operationIds as id (id)}<li class="mono">{id}</li>{/each}</ul>
              {/if}
              {#if t.filesTotal === 0 && t.checkIds.length === 0 && t.operationIds.length === 0}
                <p class="muted">The turn wrote no files and started no checks or operations.</p>
              {/if}
              {#if onFocusTerminal && t.live}
                <button type="button" class="act" onclick={() => focus(t.id, t.processId, t.hostKey)}>Show terminal</button>
              {/if}
              {#if notShown === t.id}<span class="muted" role="status">not on a desktop in this window</span>{/if}
            </div>
          {/if}
        </li>
      {/each}
    </ol>
  {/if}
</div>

<style>
  .empty {
    margin: 0 0 4px;
    font-size: var(--fs-meta);
    color: var(--text-subtle);
  }

  ol,
  ul {
    list-style: none;
    margin: 0;
    padding: 0;
    font-size: var(--fs-meta);
  }

  .turn {
    border-bottom: 1px solid var(--border);
  }

  .head {
    display: flex;
    flex-wrap: wrap;
    align-items: baseline;
    gap: 2px 8px;
    width: 100%;
    padding: 3px 0;
    background: none;
    border: none;
    color: var(--text-primary);
    font: inherit;
    text-align: left;
    cursor: pointer;
  }

  .head:hover {
    background: var(--surface-hover);
  }

  .head:focus-visible,
  .act:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: -2px;
  }

  .prompt {
    flex: 1 1 16em;
    min-width: 0;
    overflow-wrap: anywhere;
  }

  .outcome-running .caret {
    color: var(--accent-blue);
  }

  .body {
    padding: 2px 0 6px 18px;
  }

  .body p {
    margin: 2px 0;
  }

  .full {
    margin: 2px 0;
    padding: 4px 6px;
    background: var(--surface-raised);
    border-radius: 4px;
    white-space: pre-wrap;
    font-family: var(--font-mono);
    font-size: var(--fs-meta);
    max-height: 12em;
    overflow: auto;
  }

  .label {
    font-weight: 600;
    color: var(--text-muted);
  }

  .state-failed {
    color: var(--tx-error);
  }

  .state-passed {
    color: var(--accent-green);
  }

  .mono {
    font-family: var(--font-mono);
    overflow-wrap: anywhere;
  }

  .muted {
    color: var(--text-subtle);
  }

  .act {
    margin-top: 4px;
    background: none;
    border: 1px solid var(--border-strong);
    border-radius: 4px;
    color: var(--text-primary);
    cursor: pointer;
    font: inherit;
    padding: 0 8px;
  }
</style>

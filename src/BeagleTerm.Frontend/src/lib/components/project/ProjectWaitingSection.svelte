<script lang="ts">
  /**
   * What is waiting on the user in this project, first in the panel: the question as the daemon read it
   * (`why.detail`, the one rule every view shows), who asks it and for how long, and one button that opens the
   * terminal at the question. The longest wait comes first and carries the one filled button.
   *
   * It never answers: the choices are the agent's own prompt, on its own screen.
   */
  import type { ProjectView } from '$lib/types/project-summary';
  import { hostLabelOf } from '$lib/utils/host-name';
  import { durationText } from '$lib/utils/project-summary';
  import { shownOn, wouldPlaceOn } from '$lib/stores/show-terminal';
  import StateRing from '../StateRing.svelte';
  import ShowTerminalButton from './ShowTerminalButton.svelte';

  interface Props {
    /** The terminals that wait on the user, longest first (`waitingTerminals`). */
    terminals: ProjectView['terminals'];
    now: number;
    onFocusTerminal?: (processId: string, hostKey: string) => boolean;
  }

  let { terminals, now, onFocusTerminal }: Props = $props();

  /** Where the press goes, when it is somewhere other than in front already. */
  function whereOf(processId: string): string | null {
    const on = shownOn(processId);
    if (on) return `It is on ${on}.`;
    const place = wouldPlaceOn(processId);
    return place ? `Opens on ${place}.` : null;
  }
</script>

<ul class="waiting" data-testid="project-waiting">
  {#each terminals as t, i (t.hostKey + '/' + t.processId)}
    {@const where = whereOf(t.processId)}
    <li class:first={i === 0} data-testid="project-waiting-row" data-process-id={t.processId}>
      <span class="ring-dot" aria-hidden="true"><StateRing state="needs-input" announce={false} /></span>
      <div class="what">
        <p class="ask" data-testid="project-ask">{t.why?.detail ?? 'It asks something in its terminal.'}</p>
        <p class="who">
          <span class="name">{t.name}</span>
          {#if t.agent && t.agent !== t.name}<span>{t.agent}</span>{/if}
          {#if t.branch}<span class="mono">{t.branch}</span>{/if}
          {#if t.hostKey !== 'local'}<span>on {hostLabelOf(t.hostKey, t.hostLabel)}</span>{/if}
          {#if t.stateSinceMs !== null}<span>waiting {durationText(now - t.stateSinceMs)}</span>{/if}
        </p>
        {#if t.root}<p class="where">Working in <span class="mono">{t.root}</span></p>{/if}
      </div>
      {#if onFocusTerminal}
        <div class="go">
          <ShowTerminalButton processId={t.processId} primary={i === 0} label="Answer in its terminal"
            ariaLabel={`Answer in its terminal: ${t.name}`} onShow={() => onFocusTerminal(t.processId, t.hostKey)} />
          {#if where}<span class="hint">{where}</span>{/if}
        </div>
      {/if}
    </li>
  {/each}
</ul>

<style>
  .waiting {
    container-type: inline-size;
    list-style: none;
    margin: 0;
    padding: 0;
    font-size: var(--fs-meta);
  }

  li {
    display: flex;
    flex-wrap: wrap;
    align-items: flex-start;
    gap: 6px 10px;
    padding: 8px 0;
    border-bottom: 1px solid var(--border);
  }

  li:last-child {
    border-bottom: none;
  }

  .ring-dot {
    position: relative;
    display: inline-block;
    flex: none;
    width: 10px;
    height: 10px;
    margin-top: 4px;
    border-radius: 50%;
  }

  .what {
    flex: 1 1 16em;
    min-width: 0;
  }

  p {
    margin: 0;
  }

  .ask {
    font-size: var(--font-size);
    font-weight: 600;
    overflow-wrap: anywhere;
  }

  .first .ask {
    font-size: calc(var(--font-size) * 1.25);
  }

  .who {
    display: flex;
    flex-wrap: wrap;
    gap: 0 10px;
    margin-top: 2px;
    color: var(--text-muted);
  }

  .name {
    color: var(--text-primary);
  }

  .where {
    color: var(--text-muted);
    overflow-wrap: anywhere;
  }

  .mono {
    font-family: var(--font-mono);
  }

  .go {
    display: flex;
    flex-direction: column;
    align-items: flex-end;
    gap: 3px;
    max-width: 22em;
  }

  .hint {
    color: var(--text-muted);
  }

  /* Narrow: the button goes under the question it answers, at the same left edge. */
  @container (max-width: 460px) {
    .go {
      flex-basis: 100%;
      align-items: flex-start;
      padding-left: 20px;
    }
  }
</style>

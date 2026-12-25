<script lang="ts">
  /**
   * A project's builds, tests and lint: one trend line per check (its outcomes oldest to newest, pass rate,
   * median duration and direction, all the daemon's), the tests that failed and later passed (flaky
   * suspects), and the most recent runs with their counts. Data: the host's CheckStore (bounded history).
   */
  import When from '$lib/components/When.svelte';
  import type { ProjectView } from '$lib/types/project-summary';
  import { hostLabelOf } from '$lib/utils/host-name';
  import { agoText, durationText, runText, TREND_WORD } from '$lib/utils/project-summary';
  import ProjectRunSparkline from './ProjectRunSparkline.svelte';

  interface Props {
    project: Pick<ProjectView, 'checks'>;
    now: number;
  }

  let { project, now }: Props = $props();
  const c = $derived(project.checks);
</script>

<div data-testid="project-checks">
  {#if c.recent.length === 0 && c.trends.length === 0}
    <p class="empty">No build, test or lint run has been recorded for this project yet.</p>
  {:else}
    <ul class="trends">
      {#each c.trends as t (t.hostKey + '/' + t.kind + '/' + t.tool)}
        <li class="trend" data-testid="project-trend" data-direction={t.direction}>
          <span class="what">{t.kind}{t.tool ? ` (${t.tool})` : ''}{#if t.hostKey !== 'local'}{' '}<span class="muted">{hostLabelOf(t.hostKey, t.hostLabel)}</span>{/if}</span>
          <span class="dots" aria-hidden="true">
            {#each t.outcomes as o, i (i)}<span class="dot state-{o}"></span>{/each}
          </span>
          <span class="muted">
            {t.passedRuns}/{t.runs} passed · median {durationText(t.medianDurationMs)} · {TREND_WORD[t.direction]}
          </span>
        </li>
      {/each}
    </ul>

    {#if c.flaky.length > 0}
      <h4>Flaky suspects</h4>
      <ul class="flaky">
        {#each c.flaky as f (f.hostKey + '/' + f.tool + '/' + f.name)}
          <li data-testid="project-flaky">
            <span class="mono">{f.name}</span>
            {#if f.hostKey !== 'local'}<span class="muted">{hostLabelOf(f.hostKey, f.hostLabel)}</span>{/if}
            <span class="muted">failed {f.failures} of {f.runs} runs · last <When at={f.lastFailedAtMs}>{agoText(f.lastFailedAtMs, now)}</When></span>
          </li>
        {/each}
      </ul>
    {/if}

    <h4>Recent runs <ProjectRunSparkline runs={c.recent} width={80} height={14} /></h4>
    <ul class="runs">
      {#each c.recent as r (r.hostKey + '/' + r.id)}
        <li class="run state-{r.state}" data-testid="project-run" data-run-id={r.id}>
          <span class="status">{r.state === 'cut-off' ? 'cut off' : r.state}</span>
          <span>{runText(r)}</span>
          {#if r.hostKey !== 'local'}<span class="muted">{hostLabelOf(r.hostKey, r.hostLabel)}</span>{/if}
          <span class="muted"><When at={r.startedAtMs}>{agoText(r.startedAtMs, now)}</When></span>
        </li>
      {/each}
    </ul>
  {/if}
</div>

<style>
  .empty {
    margin: 0;
    font-size: var(--fs-meta);
    color: var(--text-subtle);
  }

  ul {
    list-style: none;
    margin: 0;
    padding: 0;
    font-size: var(--fs-meta);
  }

  h4 {
    display: flex;
    align-items: center;
    gap: 8px;
    margin: 8px 0 2px;
    font-size: var(--fs-label);
    color: var(--text-muted);
    font-weight: 600;
  }

  .trend,
  .run,
  .flaky li {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 2px 8px;
    padding: 2px 0;
  }

  .what {
    font-weight: 600;
    min-width: 8em;
  }

  .what .muted {
    font-weight: normal;
  }

  .dots {
    display: inline-flex;
    gap: 2px;
  }

  .dot {
    width: 7px;
    height: 7px;
    border-radius: 50%;
    background: var(--text-subtle);
  }

  .dot.state-passed {
    background: var(--accent-green);
  }

  .dot.state-failed {
    background: var(--tx-error);
  }

  .dot.state-running {
    background: var(--accent-blue);
  }

  .status {
    min-width: 5.5em;
    font-weight: 600;
  }

  .run.state-passed .status {
    color: var(--accent-green);
  }

  .run.state-failed .status {
    color: var(--tx-error);
  }

  .run.state-running .status {
    color: var(--accent-blue);
  }

  .muted {
    color: var(--text-subtle);
  }

  .mono {
    font-family: var(--font-mono);
    overflow-wrap: anywhere;
  }
</style>

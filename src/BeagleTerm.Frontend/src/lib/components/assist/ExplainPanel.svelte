<script lang="ts">
  /** What a finished line did, stage by stage (`sm:form-explain`): each command, its synopsis, and every argument with the parameter it bound to. */
  import { onDestroy } from 'svelte';
  import { explainLine, type Explanation } from './assist-model';

  interface Props {
    line: string;
    sessionManagerId?: string;
  }

  let { line, sessionManagerId }: Props = $props();

  let explanation = $state<Explanation | null>(null);
  let error = $state<string | null>(null);
  const controller = new AbortController();
  onDestroy(() => controller.abort());

  void (async () => {
    const outcome = await explainLine(sessionManagerId, line, controller.signal);
    if (controller.signal.aborted) return;
    if (outcome.ok) explanation = outcome.value;
    else error = outcome.error;
  })();
</script>

<div class="explain" data-testid="explain-panel">
  {#if error}
    <div class="err">{error}</div>
  {:else if !explanation}
    <div class="muted">Explaining…</div>
  {:else if explanation.stages.length === 0}
    <div class="muted">Nothing to explain in this line.</div>
  {:else}
    <ol class="stages">
      {#each explanation.stages as stage, i (i)}
        <li class="stage" data-testid="explain-stage">
          <div class="stage-head">
            {#if stage.command}
              <code class="cmd">{stage.command}</code>
              {#if stage.aliasOf}<span class="muted">(typed as {stage.aliasOf})</span>{/if}
              {#if stage.commandType}<span class="muted">{stage.commandType}{stage.module ? ` · ${stage.module}` : ''}</span>{/if}
            {:else}
              <code class="cmd">{stage.text}</code><span class="muted">an expression: its value goes down the pipeline</span>
            {/if}
          </div>
          {#if stage.synopsis}<div class="synopsis">{stage.synopsis}</div>{/if}
          {#if stage.pipelineInput}<div class="muted">From the previous stage: {stage.pipelineInput}</div>{/if}
          {#if stage.arguments.length > 0}
            <ul class="args">
              {#each stage.arguments as a, j (j)}
                <li>
                  <code>{a.text}</code>
                  {#if a.parameter}
                    → <code class="param">-{a.parameter}</code>{#if a.positional}<span class="muted">{' '}(by position)</span>{/if}{#if a.type}<span class="muted">{' '}{a.type}</span>{/if}
                    {#if a.description}<div class="desc">{a.description}</div>{/if}
                  {:else}
                    <span class="err"> binds to no parameter{a.description ? `: ${a.description}` : ''}</span>
                  {/if}
                </li>
              {/each}
            </ul>
          {/if}
        </li>
      {/each}
    </ol>
    {#if explanation.errors.length > 0}<div class="err">{explanation.errors.join(' · ')}</div>{/if}
  {/if}
</div>

<style>
  .explain { font-size: calc(12 * var(--px)); padding: 6px 8px; margin: 4px 0; border-left: 2px solid var(--accent, #6af); background: var(--surface-raised, rgba(255,255,255,0.03)); }
  .stages { margin: 0; padding-left: 18px; display: flex; flex-direction: column; gap: 6px; }
  .stage-head { display: flex; gap: 8px; align-items: baseline; flex-wrap: wrap; }
  .cmd { font-weight: 600; }
  code { font-family: var(--font-mono, monospace); }
  .param { color: var(--ansi-cyan, #4ec9b0); }
  .args { margin: 2px 0 0; padding-left: 16px; }
  .desc { opacity: 0.7; margin-left: 12px; }
  .synopsis { opacity: 0.9; }
  .muted { opacity: 0.6; }
  .err { color: var(--ansi-red, #f66); }
</style>

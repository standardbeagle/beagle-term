<script lang="ts">
  /**
   * tree: the user walks a decision tree. Each answer reveals the next question; a step already
   * taken can be changed, which drops everything after it. The agent's recommended branch is marked
   * at each node. The answer is the path of branch ids.
   */
  import { takeBranch, walkTree, type Draft, type InterviewQuestion } from '../interview-model';

  interface Props {
    question: InterviewQuestion;
    draft: Draft;
    locked: boolean;
  }

  let { question, draft = $bindable(), locked }: Props = $props();

  const walk = $derived(walkTree(question, draft.path ?? []));
  const taken = $derived(walk.steps.filter((s) => s.branch));
  const current = $derived(walk.complete ? null : walk.steps.at(-1) ?? null);
</script>

<div class="tree">
  {#if taken.length}
    <ol class="steps" aria-label="Your path">
      {#each taken as step, i (step.node.id)}
        <li data-step={step.node.id}>
          <span class="q">{step.node.title}</span>
          <span class="a">{step.branch!.label}</span>
          {#if step.node.recommended === step.branch!.id}<span class="rec">recommended</span>{/if}
          {#if !locked}
            <button type="button" class="link" aria-label="Change: {step.node.title}"
              onclick={() => (draft.path = (draft.path ?? []).slice(0, i))}>change</button>
          {/if}
        </li>
      {/each}
    </ol>
  {/if}

  {#if current}
    {@const node = current.node}
    {@const depth = walk.steps.length - 1}
    <div class="node" data-node={node.id}>
      {#if taken.length}<div class="nq">{node.title}</div>{/if}
      {#if node.body}<div class="body">{node.body}</div>{/if}
      <div class="branches" role="group" aria-label={node.title}>
        {#each node.branches as b, i (b.id)}
          <button type="button" class="branch" class:recommended={node.recommended === b.id} disabled={locked} data-option={b.id}
            onclick={() => takeBranch(draft, depth, b.id)}>
            <span class="row">
              {#if i < 9}<span class="key">{i + 1}</span>{/if}
              <span class="label">{b.label}</span>
              {#if node.recommended === b.id}<span class="rec">recommended</span>{/if}
              {#if b.next}<span class="more" aria-hidden="true">›</span>{/if}
            </span>
            {#if b.detail}<span class="detail">{b.detail}</span>{/if}
          </button>
        {/each}
      </div>
    </div>
  {:else if walk.complete}
    <div class="outcome" data-testid="tree-outcome">
      <span class="hint">Where this leads:</span> <b>{walk.outcome || taken.at(-1)?.branch?.label}</b>
    </div>
  {/if}
</div>

<style>
  .tree {
    margin-top: 8px;
    display: flex;
    flex-direction: column;
    gap: 6px;
  }
  .steps {
    margin: 0;
    padding-left: 20px;
    display: flex;
    flex-direction: column;
    gap: 2px;
  }
  .steps .q {
    color: var(--fg-muted);
  }
  .steps .q::after {
    content: ' →';
  }
  .steps .a {
    font-weight: 600;
  }
  .nq {
    font-weight: 600;
  }
  .body {
    color: var(--fg-muted);
  }
  .branches {
    display: flex;
    flex-direction: column;
    gap: 4px;
    margin-top: 4px;
  }
  .branch {
    text-align: left;
    border: 1px solid var(--border-color);
    background: var(--bg-secondary);
    color: inherit;
    border-radius: 6px;
    padding: 6px 10px;
    min-height: 36px;
    font: inherit;
    cursor: pointer;
    display: flex;
    flex-direction: column;
    gap: 2px;
    touch-action: manipulation;
  }
  .branch:hover:not(:disabled) {
    border-color: var(--accent);
  }
  .branch.recommended {
    border-style: dashed;
    border-color: var(--accent);
  }
  .branch:disabled {
    opacity: 0.55;
    cursor: default;
  }
  .row {
    display: flex;
    gap: 8px;
    align-items: center;
  }
  .label {
    flex: 1;
  }
  .key {
    color: var(--fg-muted);
    font-size: calc(11 * var(--px));
    border: 1px solid var(--border-color);
    border-radius: 3px;
    padding: 0 4px;
  }
  .detail {
    color: var(--fg-muted);
    font-size: 0.92em;
  }
  .more {
    color: var(--fg-muted);
  }
  .rec {
    font-size: calc(10 * var(--px));
    color: var(--accent);
  }
  .outcome {
    border-left: 3px solid var(--accent-green);
    padding: 4px 8px;
    background: var(--bg-secondary);
    border-radius: 4px;
  }
  .hint {
    color: var(--fg-muted);
  }
</style>

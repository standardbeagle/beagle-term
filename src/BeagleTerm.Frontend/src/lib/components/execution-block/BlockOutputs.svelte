<script lang="ts">
  /** A block's outputs in order: text, objects, errors, notes, AI answers and prompts. Its terminal is the block's own. */
  import type { Snippet } from 'svelte';
  import type { Execution } from '$lib/types';
  import ConnectFailedActs from '../ConnectFailedActs.svelte';
  import ConsolePrompt from '../ConsolePrompt.svelte';
  import ObjectResult from '../object-grid/ObjectResult.svelte';
  import OutputBlock from '../OutputBlock.svelte';
  import RunAgain from '../RunAgain.svelte';
  import SlotStartAgain from '../SlotStartAgain.svelte';
  import { groupOutputs, type OutputGroup } from '../output-groups';

  interface Props {
    execution: Execution;
    liveSessionId: string | undefined;
    /** Counts up: every object result shows its grid. */
    gridRequest: number;
    terminal: Snippet<[Extract<OutputGroup, { type: 'pty' }>]>;
  }

  let { execution, liveSessionId, gridRequest, terminal }: Props = $props();

  let copyLabel = $state('Copy');
</script>

{#each groupOutputs(execution.outputs) as group (group.key)}
  {#if group.type === 'text'}
    <OutputBlock block={group.block.block} />
  {:else if group.type === 'objects'}
    <ObjectResult objects={group.objects} sessionManagerId={execution.sessionManagerId} viewKey={`${execution.id}:${group.key}`} {gridRequest} />
  {:else if group.type === 'error'}
    <div class="error-message">{group.message}</div>
    {#if group.connectFailed}<ConnectFailedActs failed={group.connectFailed} />{/if}
  {:else if group.type === 'info'}
    <div class="info-message">{group.message}{#if group.startAgain}<SlotStartAgain executionId={execution.id} remoteCompile={group.startAgain.remoteCompile} />{/if}{#if group.runAgain && liveSessionId && !execution.endTime}<RunAgain executionId={execution.id} line={group.runAgain} />{/if}</div>
  {:else if group.type === 'ai-response'}
    <div class="ai-response">
      <pre class="ai-response-content">{group.output.content}{#if !group.output.done}<span class="ai-cursor">|</span>{/if}</pre>
      {#if group.output.done}
        <button
          type="button"
          class="copy-btn"
          onclick={() => {
            navigator.clipboard.writeText(group.output.content);
            copyLabel = 'Copied!';
            setTimeout(() => { copyLabel = 'Copy'; }, 1500);
          }}
        >{copyLabel}</button>
      {/if}
    </div>
  {:else if group.type === 'prompt'}
    <ConsolePrompt promptId={group.promptId} />
  {:else if group.type === 'pty'}
    {@render terminal(group)}
  {/if}
{/each}

<style>
  .error-message {
    color: var(--stderr);
    white-space: pre-wrap;
    word-break: break-word;
  }

  .info-message {
    color: var(--info);
    /* Several lines are several lines (/help prints a list), as in an error. */
    white-space: pre-wrap;
    word-break: break-word;
    font-size: 0.9em;
    font-style: italic;
    padding: var(--spacing-xs) var(--spacing-sm);
    background-color: color-mix(in srgb, var(--accent-blue) 10%, var(--bg-primary));
    border-left: 2px solid var(--accent-blue);
    border-radius: 2px;
    margin: var(--spacing-xs) 0;
  }

  .ai-response {
    position: relative;
    padding: var(--spacing-sm);
    background-color: color-mix(in srgb, var(--accent-cyan) 8%, var(--bg-primary));
    border-left: 2px solid var(--accent-cyan);
    border-radius: 2px;
    margin: var(--spacing-xs) 0;
  }

  .ai-response-content {
    margin: 0;
    white-space: pre-wrap;
    word-break: break-word;
    font-family: var(--font-mono);
    font-size: var(--font-size);
    color: var(--fg-primary);
    line-height: 1.5;
  }

  .ai-cursor {
    animation: blink 1s step-end infinite;
    color: var(--accent-cyan);
  }

  @keyframes blink {
    50% { opacity: 0; }
  }

  .copy-btn {
    position: absolute;
    top: var(--spacing-xs);
    right: var(--spacing-xs);
    padding: 2px 8px;
    background: var(--bg-tertiary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: var(--fg-secondary);
    font-size: 0.75em;
    cursor: pointer;
    transition: all 0.15s;
  }

  .copy-btn:hover {
    background: var(--bg-hover);
    color: var(--fg-primary);
    border-color: var(--accent-cyan);
  }
</style>

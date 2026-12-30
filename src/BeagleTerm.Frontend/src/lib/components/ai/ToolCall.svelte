<script lang="ts">
  /**
   * A tool the agent used, folded to a line where it happened. Open, it shows the change, the command with its output, the
   * to-do list or what the tool answered; a subagent's shows its assignment, the calls it made, and its report.
   */
  import LongText from './LongText.svelte';
  import ToolCall from './ToolCall.svelte';
  import WorkLine from './WorkLine.svelte';
  import { KIND_ICON } from '$lib/stores/chat-turn-fold';
  import { callWaits } from '$lib/stores/chat-turns';
  import { linkedText } from '$lib/utils/agent-path-links';
  import { stripAnsi } from '$lib/utils/claude-pty';
  import { callInput, callOutcome, callTarget, callTitle, linesOf, todosOf, toolKind } from '$lib/utils/tool-call';
  import type { AiChatSession, ToolCallEntry } from '$lib/stores/ai-chat.svelte';

  interface Props {
    call: ToolCallEntry;
    /** Every call made under this one, at any depth. */
    nested?: ToolCallEntry[];
    session: AiChatSession;
    /** The folder the agent works in: paths inside it are shown from there. */
    root?: string | null;
  }
  let { call, nested = [], session, root }: Props = $props();

  const own = $derived(nested.filter((c) => c.parentId === call.id));
  const todos = $derived(todosOf(call));
  const input = $derived(callInput(call));
  const output = $derived(stripAnsi(call.content));

  const asked = $derived(session.pendingPermission?.toolUseId ?? session.pendingQuestion?.toolUseId);
  const waiting = $derived(asked ? callWaits(session.messages, call, asked) : undefined);

  /** A subagent says what it does now until it has something to report. */
  const outcome = $derived(call.subagent && call.state === 'running' ? call.subagent.doing ?? '' : callOutcome(call));

  const MARKS = { completed: '☑', in_progress: '▶', pending: '☐' };
  const STATES = { completed: 'done', in_progress: 'in progress', pending: 'to do' };
</script>

{#snippet detail()}
  {#if input}<LongText lines={linesOf(input)} label={call.subagent ? 'Assignment' : 'Input'} />{/if}
  {#if todos}
    <ul class="todos">
      {#each todos as todo, i (i)}
        <li class={todo.state}><span role="img" aria-label={STATES[todo.state]}>{MARKS[todo.state]}</span> {todo.text}</li>
      {/each}
    </ul>
  {:else if call.change}
    <div class="path" {@attach linkedText(call.change.path)}></div>
    {#each call.change.hunks as hunk, i (i)}
      <LongText lines={hunk.lines} diff label="Change" />
    {/each}
  {:else if call.fileLines !== undefined && typeof call.input.file_path === 'string'}
    <div class="path" {@attach linkedText(call.input.file_path)}></div>
  {/if}
  {#each own as child (child.id)}
    <ToolCall call={child} {nested} {session} {root} />
  {/each}
  {#if output && !todos && (!call.change || call.state === 'failed')}
    <LongText lines={linesOf(output)} label={call.subagent ? 'Report' : 'Output'} />
  {:else if call.state === 'running' && !input && !todos && !call.change && own.length === 0}
    <div class="none">Nothing yet</div>
  {/if}
{/snippet}

<WorkLine entry={call} {session} icon={call.subagent ? '🤖' : KIND_ICON[toolKind(call.name)]} title={callTitle(call)}
  target={callTarget(call, root)} {outcome} {waiting} {detail} />

<style>
  .path { font-family: var(--font-mono); overflow-wrap: anywhere; }
  .none { opacity: 0.7; }
  .todos { list-style: none; margin: 0; padding: 0; display: grid; gap: 0.1rem; }
  .todos .completed { opacity: 0.7; text-decoration: line-through; }
  .todos .in_progress { font-weight: 600; }
</style>

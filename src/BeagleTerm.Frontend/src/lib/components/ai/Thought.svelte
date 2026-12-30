<script lang="ts">
  /** A stretch of the agent's thinking, folded to a line; its text where the model gives it. */
  import LongText from './LongText.svelte';
  import WorkLine from './WorkLine.svelte';
  import { KIND_ICON } from '$lib/stores/chat-turn-fold';
  import { linesOf } from '$lib/utils/tool-call';
  import type { AiChatSession, ThinkingEntry } from '$lib/stores/ai-chat.svelte';

  let { thought, session }: { thought: ThinkingEntry; session: AiChatSession } = $props();
</script>

{#snippet detail()}
  <LongText lines={linesOf(thought.content)} label="Thinking" />
{/snippet}

<WorkLine entry={thought} {session} icon={KIND_ICON.think} title={thought.state === 'running' ? 'Thinking' : 'Thought'}
  detail={thought.content ? detail : undefined} />

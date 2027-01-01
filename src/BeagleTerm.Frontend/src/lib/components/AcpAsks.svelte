<script lang="ts" module>
  import type { AcpPermissionPrompt } from '$lib/stores/acp-chat-state.svelte';

  /** The agent's question or request in words, for who cannot see its card. */
  export function asksInWords(asked: AcpPermissionPrompt | null): string | null {
    if (!asked) return null;
    return asked.elicitation ? `asks: ${asked.elicitation.message ?? asked.title}` : `asks for your approval: ${asked.title}`;
  }
</script>

<script lang="ts">
  /** Where an `/acp` chat's agent asks: its permission requests and its questions, one on screen at a time. */
  import { keyboardBack } from '$lib/actions/keyboard-back';
  import type { AcpPrompts } from '$lib/stores/acp-prompts.svelte';
  import AcpPermissionCard from './AcpPermissionCard.svelte';
  import AcpQuestionCard from './AcpQuestionCard.svelte';
  import AgentCacheNote from './AgentCacheNote.svelte';
  import AskGuard from './AskGuard.svelte';

  /** `asked`: the one on screen. `agentId`: the chat in its host's list of paused agents. */
  let { asked, prompts, agentId }: { asked: AcpPermissionPrompt | null; prompts: AcpPrompts; agentId: string | null } = $props();
</script>

<AskGuard asked={asked?.requestId ?? null}>
  {#if asked}
    {#key asked.requestId}
      <div class="acp-permission" use:keyboardBack={asked.requestId}>
        {#if asked.elicitation}
          <AcpQuestionCard
            elicitation={asked.elicitation}
            failure={asked.failure}
            draft={asked.draft}
            onAnswer={prompts.answerQuestion}
            onCancel={() => prompts.respondPermission(null)}
            onDismiss={prompts.dismissPermission}
          >
            {#snippet cost()}<AgentCacheNote {agentId} />{/snippet}
          </AcpQuestionCard>
        {:else}
          <AcpPermissionCard {asked} {prompts} />
        {/if}
      </div>
    {/key}
  {/if}
</AskGuard>

<style>
  .acp-permission {
    display: flex;
    justify-content: center;
    padding: var(--spacing-sm);
    background: color-mix(in srgb, var(--intent-warning) 12%, var(--bg-secondary));
    border-top: 1px solid var(--intent-warning);
  }
</style>

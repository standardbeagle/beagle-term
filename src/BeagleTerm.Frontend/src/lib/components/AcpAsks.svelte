<script lang="ts" module>
  import type { AcpPermissionPrompt } from '$lib/stores/acp-chat-state.svelte';

  /** The agent's question or request in words, for who cannot see its card. */
  export function asksInWords(asked: AcpPermissionPrompt | null): string | null {
    if (!asked) return null;
    return asked.elicitation ? `asks: ${asked.elicitation.message ?? asked.title}` : `asks for your approval: ${asked.title}`;
  }
</script>

<script lang="ts">
  /** Where an `/acp` chat's agent asks: its permission requests, its questions and its plan, one on screen at a time. */
  import { keyboardBack } from '$lib/actions/keyboard-back';
  import type { AcpPrompts } from '$lib/stores/acp-prompts.svelte';
  import type { AcpChatState } from '$lib/stores/acp-chat-state.svelte';
  import { askedBy, type ChatTurnFold } from '$lib/stores/chat-turn-fold';
  import AcpPermissionCard from './AcpPermissionCard.svelte';
  import AcpQuestionCard from './AcpQuestionCard.svelte';
  import AcpPlanAsk from './AcpPlanAsk.svelte';
  import AgentCacheNote from './AgentCacheNote.svelte';
  import AskGuard from './AskGuard.svelte';

  interface Props {
    kept: AcpChatState;
    prompts: AcpPrompts;
    /** The chat in its host's list of paused agents. */
    agentId: string | null;
    agentName: string;
    /** The chat's turns: who makes the call that is asked about. */
    folds: Record<string, ChatTurnFold>;
    /** Sends the agent a message of the user's. */
    onTell: (message: string) => void;
    onSetOption: (optionId: string, value: string) => Promise<boolean>;
  }
  let { kept, prompts, agentId, agentName, folds, onTell, onSetOption }: Props = $props();

  const asked = $derived(kept.pendingPermission);
  const plan = $derived(!asked && prompts.planWaits ? kept.plan.open : null);
</script>

<AskGuard asked={asked?.requestId ?? (plan ? `plan:${plan.callId}` : null)}>
  {#if asked}
    {#key asked.requestId}
      <div class="acp-permission" use:keyboardBack={asked.requestId}>
        {#if kept.openAsks > 1}
          <div class="count" role="status" data-testid="acp-asks-count">1 of {kept.openAsks} requests that wait for you</div>
        {/if}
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
          <AcpPermissionCard {asked} {prompts} askedBy={askedBy(Object.values(folds), asked.callId)} {onTell} />
        {/if}
      </div>
    {/key}
  {:else if plan}
    {#key plan}
      <div class="acp-plan-ask"><AcpPlanAsk {plan} {agentName} options={kept.configOptions} stillOpen={(p) => kept.plan.open === p} {onTell} {onSetOption} /></div>
    {/key}
  {/if}
</AskGuard>

<style>
  .acp-permission {
    display: flex;
    flex-direction: column;
    gap: var(--spacing-sm);
    padding: var(--spacing-sm);
    --question-surface: color-mix(in srgb, var(--intent-warning) 12%, var(--bg-secondary));
    background: var(--question-surface);
    border-top: 1px solid var(--intent-warning);
  }
  /* Below the messages, not over them: what the agent did to come to its plan can be read to its last row. */
  .acp-plan-ask { display: contents; }
  .acp-plan-ask :global(.permission-overlay.in-place) { position: relative; flex: 0 1 auto; max-height: 65%; }
  .count { font-size: 0.8em; font-weight: 600; color: var(--tx-warn); }
</style>

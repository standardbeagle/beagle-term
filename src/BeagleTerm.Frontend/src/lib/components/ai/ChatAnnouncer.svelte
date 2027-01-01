<script lang="ts">
  /**
   * Says to a screen reader what happens in a chat that the user may not be looking at: the agent asks for something, a turn has
   * ended or failed, the connection is lost. Politely, once each, and never the answer while it is written.
   */
  import type { ActivityState } from '$lib/utils/activity-state';
  import { chatNews } from '$lib/utils/chat-news';
  import type { AiChatSession } from '$lib/stores/ai-chat.svelte';

  interface Props {
    session: AiChatSession;
    state: ActivityState;
    /** The agent's name, as its messages have it. */
    agent: string;
    /** What the agent asks, where the session does not hold it. */
    asks: string | null;
    /** The agent would refuse a message now. */
    refuses: boolean;
  }

  let { session, state: now, agent, asks, refuses }: Props = $props();

  const news = chatNews();
  const words = $derived.by(() => {
    if (session.pendingPermission) return `asks for your approval: ${session.pendingPermission.tool}`;
    if (session.pendingQuestion) return `asks: ${session.pendingQuestion.question}`;
    return asks;
  });
  let said = $state('');
  $effect(() => {
    const last = session.messages.at(-1);
    said = news({ state: now, agent, asks: words, failed: refuses || (last?.role === 'system' && last.failed === true) });
  });
</script>

<div class="news" role="status" data-testid="chat-news">{said}</div>

<style>
  .news {
    position: absolute;
    width: 1px;
    height: 1px;
    margin: -1px;
    overflow: hidden;
    clip-path: inset(50%);
    white-space: nowrap;
  }
</style>

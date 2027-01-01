<!--
  The earlier conversations of an /acp chat's agent, to open one again (`/resume`), in the shared ConversationList. A press on a row
  goes to the chat that has the conversation open, or hands it to the caller, which starts the agent on it. An agent that cannot do
  this says so here, instead of showing an empty list.
-->
<script lang="ts">
  import ConversationList from './ConversationList.svelte';
  import { listAcpConversations, type AcpConversation } from '$lib/stores/acp-conversations';

  interface Props {
    sessionId: string;
    agentName: string;
    /** Words the list opens searched for. */
    query?: string;
    onClose: () => void;
    onOpen: (conversation: AcpConversation) => void;
    /** Goes to the chat that has a conversation. Null, or why it could not, in the user's words. */
    onShow: (sessionId: string) => string | null;
  }

  let { sessionId, agentName, query = '', onClose, onOpen, onShow }: Props = $props();

  let unsupported = $state(false);
  let failure = $state<{ id: string; message: string } | null>(null);

  async function read(what: { query: string; cursor: string | null }, signal: AbortSignal) {
    const page = await listAcpConversations(sessionId, what, signal);
    if (page.ok && !signal.aborted) unsupported = !page.value.supported;
    return page;
  }

  function pick(c: AcpConversation): void {
    const why = c.openIn ? onShow(c.openIn) : c.folderExists ? null : `Its folder is gone: ${c.cwd}`;
    if (why) { failure = { id: c.id, message: why }; return; }
    onClose();
    if (!c.openIn) onOpen(c);
  }

  const says = (c: AcpConversation) =>
    c.openIn ? 'Go to its chat.' : c.folderExists ? `Resume it in ${c.cwd}` : `Its folder is gone: ${c.cwd}`;
</script>

{#snippet above()}
  {#if unsupported}
    <p class="muted" role="status" data-testid="resume-unsupported">{agentName} cannot open earlier conversations in BeagleTerm.</p>
  {/if}
{/snippet}

{#snippet facts(c: AcpConversation)}
  {#if c.openIn}<span data-testid="resume-state">Open in a chat</span>{/if}
{/snippet}

{#snippet under(c: AcpConversation)}
  {#if failure?.id === c.id}<p class="error" role="alert" data-testid="resume-failure">{failure.message}</p>{/if}
{/snippet}

<ConversationList {read} {query} {says} {above} {facts} {under} {onClose} busy={false} onPick={pick} finds="title or folder" testid="acp-resume-list"
  none={unsupported ? null : `${agentName} has no earlier conversation in this folder.`} />

<script lang="ts">
  /**
   * "Start agent" in a project's sheet: pick claude or agy, optionally say what it should do, and either start it now
   * if its host has room or add it to the back of the project's queue. Both go through the host's backlog
   * (`project-agents.svelte.ts`), so the host's slot and priority rules decide when it actually starts; below the
   * form, the project's queue on that host shows each start as it goes from queued to running, and opens the agent's
   * terminal once it has one.
   *
   * Needs the device's Start agents scope; without it the button says how to turn it on instead of opening the form.
   *
   * "ACP chat" instead of "Terminal" starts agy, opencode, codex, cursor or copilot as an `/acp` agent chat in the
   * project's folder on its host (`chat:start`; Start agents and Agent chats), and opens the chat.
   */
  import { unsent } from '../unsent';
  import { BACKLOG_AGENTS, MAX_PROMPT_CHARS, backlogDetail, backlogStateWord, hasTerminal, type BacklogAgent } from '$lib/utils/backlog';
  import { cardAgent } from '$lib/utils/card-identity';
  import { START_AGENTS_OFF, type ProjectAgents, type StartWhen } from '../project-agents.svelte';
  import { CHAT_AGENTS, CHAT_AGENT_LABEL, type ChatAgent } from '../chats.svelte';
  import ChatsOff from './ChatsOff.svelte';
  import type { Approvals } from '../approvals';

  interface Props {
    agents: ProjectAgents;
    /** Whether this device has the Start agents scope (the web host enforces it either way). */
    canStart: boolean;
    /** Opens a terminal; false when the phone does not list it yet. */
    onopen: (processId: string) => boolean;
    /**
     * Starts an `/acp` chat in the project and opens it, with what was written since (`rest`) in its box; absent, only
     * terminals are offered. Resolves to a refusal.
     */
    onstartchat?: (agent: ChatAgent, prompt: string, rest: () => string) => Promise<string | null>;
    /** Whether this device has the Agent chats scope as well. */
    canChat?: boolean;
    scopes?: readonly string[];
    /** For turning agent chats on from here; and called when that may have changed what this phone may do. */
    approvals?: Approvals | null;
    onscopes?: () => void;
  }

  let { agents, canStart, onopen, onstartchat, canChat = false, scopes, approvals = null, onscopes }: Props = $props();

  /** A terminal (claude or agy through the backlog), or an `/acp` agent chat. */
  let kind = $state<'terminal' | 'chat'>('terminal');
  let chatAgent = $state<ChatAgent>('agy');
  let chatBusy = $state(false);

  async function startChat(): Promise<void> {
    if (!onstartchat || chatBusy || !canChat) return;
    chatBusy = true;
    const sent = prompt;
    const refusal = await onstartchat(chatAgent, sent, () => unsent(prompt, sent));
    chatBusy = false;
    if (refusal) {
      message = { ok: false, text: refusal };
      return;
    }
    message = null;
    prompt = unsent(prompt, sent);
    open = false;
  }

  const AGENT_LABEL: Record<BacklogAgent, string> = { claude: 'Claude', agy: 'Antigravity (agy)' };

  let open = $state(false);
  let agent = $state<BacklogAgent>('claude');
  let prompt = $state('');
  let message = $state<{ ok: boolean; text: string } | null>(null);
  /** The item this sheet just started, so its row can say so. */
  let startedId = $state<string | null>(null);

  function toggle(): void {
    message = canStart ? null : { ok: false, text: START_AGENTS_OFF };
    open = canStart && !open;
  }

  async function start(when: StartWhen): Promise<void> {
    const sent = prompt;
    const r = await agents.startAgent({ agent, prompt: sent, when });
    if (!r.text) return;
    message = { ok: r.ok, text: r.text };
    if (r.ok) {
      startedId = r.id;
      prompt = unsent(prompt, sent);
      open = !!prompt;
    }
  }

  function openTerminal(processId: string): void {
    if (!onopen(processId)) message = { ok: true, text: 'Its terminal is starting; it will be listed above in a moment.' };
  }
</script>

<div class="start-agent">
  <button type="button" class="new" onclick={toggle} aria-expanded={open} data-testid="mobile-project-start-agent">
    Start agent
  </button>

  {#if open}
    <form class="form" data-testid="mobile-start-agent-form"
      onsubmit={(e) => { e.preventDefault(); void (kind === 'chat' ? startChat() : start('now')); }}>
      {#if onstartchat}
        <fieldset class="agents kinds">
          <legend>As</legend>
          <label class="agent" class:chosen={kind === 'terminal'}>
            <input type="radio" name="kind" value="terminal" bind:group={kind} data-testid="mobile-start-kind-terminal" />
            Terminal
          </label>
          <label class="agent" class:chosen={kind === 'chat'}>
            <input type="radio" name="kind" value="chat" bind:group={kind} data-testid="mobile-start-kind-chat" />
            ACP chat
          </label>
        </fieldset>
      {/if}
      {#if kind === 'chat'}
        <fieldset class="agents wrap">
          <legend>Agent</legend>
          {#each CHAT_AGENTS as a (a)}
            <label class="agent" class:chosen={chatAgent === a}>
              <input type="radio" name="chat-agent" value={a} bind:group={chatAgent} data-testid={`mobile-start-chat-${a}`} />
              {CHAT_AGENT_LABEL[a]}
            </label>
          {/each}
        </fieldset>
      {:else}
      <fieldset class="agents">
        <legend>Agent</legend>
        {#each BACKLOG_AGENTS as a (a)}
          <label class="agent" class:chosen={agent === a}>
            <input type="radio" name="agent" value={a} bind:group={agent} data-testid={`mobile-start-agent-${a}`} />
            {AGENT_LABEL[a]}
          </label>
        {/each}
      </fieldset>
      {/if}
      <label class="task">
        <span>What should it do? <span class="muted">(optional)</span></span>
        <textarea bind:value={prompt} rows="4" maxlength={MAX_PROMPT_CHARS} placeholder="Leave empty to open it at its prompt"
          data-testid="mobile-start-agent-prompt"></textarea>
      </label>
      {#if kind === 'chat' && !canChat}
      <ChatsOff {approvals} {scopes} onchanged={onscopes} />
      {:else if kind === 'chat'}
      <div class="actions">
        <button type="submit" class="primary" disabled={chatBusy} data-testid="mobile-start-chat">
          {chatBusy ? 'Starting…' : 'Start chat'}
        </button>
      </div>
      <p class="muted hint">The agent starts in the project’s folder on its computer, and the chat opens here and in BeagleTerm’s chats.</p>
      {:else}
      <div class="actions">
        <button type="submit" class="primary" disabled={agents.busy} data-testid="mobile-start-agent-now">
          {agents.busy ? 'Starting…' : 'Start now if there’s room'}
        </button>
        <button type="button" disabled={agents.busy} onclick={() => void start('queue')} data-testid="mobile-start-agent-queue">
          Add to queue
        </button>
      </div>
      <p class="muted hint">The host starts it in its own terminal when it has room, in its backlog’s order.</p>
      {/if}
    </form>
  {/if}

  {#if message}
    <p class:error={!message.ok} class="message" role={message.ok ? 'status' : 'alert'} data-testid="mobile-start-agent-message">
      {message.text}
    </p>
  {/if}

  {#if agents.items.length}
    <h3 class="queue-title">Agents started here</h3>
    <ul class="queue" data-testid="mobile-project-backlog">
      {#each agents.items as item (item.id)}
        <li class="row" data-state={item.state} data-testid="mobile-backlog-item">
          <div class="what">
            <strong>{item.title}</strong>
            <span class="muted">
              <span class="agent">{cardAgent(item.agent).label}</span> · {backlogStateWord(item)}{#if backlogDetail(item)}{' '}— {backlogDetail(item)}{/if}{#if item.id === startedId}{' '}· started from this phone{/if}
            </span>
          </div>
          {#if hasTerminal(item) && item.state === 'running' && item.processId}
            <button type="button" onclick={() => openTerminal(item.processId!)} data-testid="mobile-backlog-open">Open</button>
          {/if}
        </li>
      {/each}
    </ul>
  {:else if agents.listError}
    <p class="muted">{agents.listError}</p>
  {/if}
</div>

<style>
  .start-agent {
    display: flex;
    flex-direction: column;
    gap: 10px;
  }

  .new {
    min-height: 52px;
    border-radius: 14px;
    border: 1px dashed var(--border);
    background: transparent;
    color: var(--text-primary);
    font: inherit;
    font-weight: 600;
  }

  .form {
    display: flex;
    flex-direction: column;
    gap: 12px;
    padding: 12px;
    border: 1px solid var(--border);
    border-radius: 14px;
  }

  .agents {
    display: flex;
    gap: 8px;
    border: none;
    padding: 0;
    margin: 0;
  }

  .agents legend {
    font-weight: 600;
    margin-bottom: 6px;
  }

  .agent {
    flex: 1;
    display: flex;
    align-items: center;
    gap: 6px;
    min-height: 44px;
    padding: 0 10px;
    border: 1px solid var(--border);
    border-radius: 10px;
  }

  .agents.wrap {
    flex-wrap: wrap;
  }

  .agents.wrap .agent {
    flex: 1 1 40%;
  }

  .agent.chosen {
    border-color: var(--accent);
  }

  .task {
    display: flex;
    flex-direction: column;
    gap: 6px;
  }

  textarea {
    font: inherit;
    font-size: 16px;
    border-radius: 10px;
    border: 1px solid var(--border);
    background: transparent;
    color: var(--text-primary);
    padding: 8px;
    resize: vertical;
  }

  .actions {
    display: flex;
    flex-direction: column;
    gap: 8px;
  }

  .actions button,
  .row button {
    min-height: 48px;
    border-radius: 12px;
    border: 1px solid var(--border);
    background: transparent;
    color: var(--text-primary);
    font: inherit;
    font-weight: 600;
  }

  .actions .primary {
    background: var(--accent);
    color: var(--text-on-accent);
    border: none;
  }

  .muted {
    color: var(--text-muted);
  }

  .hint {
    font-size: 13px;
    margin: 0;
  }

  .message {
    font-size: 14px;
    margin: 0;
  }

  .error {
    color: var(--intent-error);
  }

  .queue-title {
    font-size: 14px;
    margin: 8px 0 0;
    color: var(--text-muted);
  }

  .queue {
    list-style: none;
    margin: 0;
    padding: 0;
    display: flex;
    flex-direction: column;
    gap: 8px;
  }

  .row {
    display: flex;
    align-items: center;
    gap: 10px;
    padding: 10px 12px;
    border: 1px solid var(--border);
    border-radius: 12px;
  }

  .row .what {
    flex: 1;
    min-width: 0;
    display: flex;
    flex-direction: column;
    gap: 2px;
    overflow-wrap: anywhere;
  }

  .row .what span {
    font-size: 13px;
  }

  .row button {
    padding: 0 16px;
  }
</style>

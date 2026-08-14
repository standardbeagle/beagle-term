<script lang="ts">
  import { flushSync } from 'svelte';
  import { send, on } from '$lib/stores/messages';
  import { summarizeToolArgs } from '$lib/utils/tools';
  import AiChat from '$lib/components/AiChat.svelte';
  import type { AiChatProviderConfig, AiChatHelpers } from '$lib/components/AiChat.svelte';
  import type { AiChatSession } from '$lib/stores/ai-chat.svelte';

  interface Props {
    session: AiChatSession;
    /**
     * CLI to attach the ACP pipe to, as typed after `/acp` (e.g. `opencode`). Undefined
     * falls back to BEAGLE_ACP_COMMAND and then the default agent. The backend adds the
     * CLI's ACP activation flags — see AcpAgentRegistry.
     */
    command?: string;
    initialPrompt?: string;
    sessionManagerId?: string;
    onClose?: () => void;
    onBackground?: () => void;
    onInsertCommand?: (command: string) => void;
  }

  let { session, command, initialPrompt, sessionManagerId, onClose, onBackground, onInsertCommand }: Props = $props();

  const agentLabel = $derived(command?.trim().split(/\s+/)[0] ?? '');

  // Name the agent in the header. Which CLI is on the other end of the pipe is the one thing
  // a user cannot otherwise tell — every ACP agent renders through this same panel.
  const providerConfig: AiChatProviderConfig = $derived({
    title: agentLabel ? `${agentLabel} (ACP)` : 'Agent (ACP)',
    icon: '\u{1F50C}',
    assistantLabel: agentLabel || 'Agent',
    accentColor: 'accent-green',
    emptyStateText: agentLabel
      ? `Ask ${agentLabel}.`
      : 'Ask the ACP agent (configure via BEAGLE_ACP_COMMAND).',
  });

  let reasoningContent = $state('');
  let showReasoning = $state(false);

  interface AcpPermissionOption { optionId: string; name?: string; kind?: string; }
  let pendingPermission = $state<{ requestId: string; title: string; options: AcpPermissionOption[] } | null>(null);

  function abortResponse() {
    if (!session.sessionId) return;
    send('acp:abort', { sessionId: session.sessionId });
  }

  function respondPermission(optionId: string | null) {
    if (!pendingPermission || !session.sessionId) return;
    send('acp:permissionResponse', optionId
      ? { sessionId: session.sessionId, requestId: pendingPermission.requestId, optionId }
      : { sessionId: session.sessionId, requestId: pendingPermission.requestId, cancelled: true });
    pendingPermission = null;
    session.updateStatus('Responding...', session.lastResponse);
  }

  function setup(sess: AiChatSession, helpers: AiChatHelpers): () => void {
    const unsubCreated = on<{ sessionId: string; correlationId?: string }>('acp:created', (payload) => {
      if (payload.correlationId !== sess.correlationId) return;
      // flushSync: new-session readiness + initial-prompt message from a WS handler — paint now.
      flushSync(() => {
        sess.sessionId = payload.sessionId;
        sess.isConnected = true;
        sess.updateStatus('Connected', sess.lastResponse);

        if (initialPrompt && !sess.initialPromptSent) {
          sess.initialPromptSent = true;
          sess.isProcessing = true;
          sess.updateStatus('Thinking...', sess.lastResponse);
          sess.messages = [...sess.messages, {
            id: crypto.randomUUID(),
            role: 'user',
            content: initialPrompt,
            timestamp: new Date()
          }];
        }
      });
    });

    const unsubDelta = on<{ sessionId: string; content: string }>('acp:delta', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      // flushSync: streamed ACP tokens mutate sess.messages from a WS handler — paint live.
      flushSync(() => {
        helpers.setActiveTool(null);
        sess.updateStatus('Responding...', sess.lastResponse);
        const existingIdx = sess.messages.findIndex(m => m.role === 'assistant' && m.isStreaming);
        if (existingIdx >= 0) {
          sess.messages[existingIdx].content += payload.content;
        } else {
          sess.messages.push({
            id: crypto.randomUUID(),
            role: 'assistant',
            content: payload.content,
            timestamp: new Date(),
            isStreaming: true
          });
        }
      });
    });

    const unsubReasoning = on<{ sessionId: string; content: string }>('acp:reasoning', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      // flushSync: streamed reasoning text mutated from a WS handler — paint live.
      flushSync(() => {
        reasoningContent += payload.content;
      });
    });

    const unsubIdle = on<{ sessionId: string }>('acp:idle', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      // flushSync: finalizes streaming state + status from a WS handler — paint now.
      flushSync(() => {
        sess.isProcessing = false;
        helpers.setActiveTool(null);
        reasoningContent = '';
        sess.updateStatus(sess.isConnected ? 'Ready' : 'Disconnected', sess.lastResponse);
        sess.messages = sess.messages.map(m => m.isStreaming ? { ...m, isStreaming: false } : m);
      });
    });

    const unsubExited = on<{ sessionId: string }>('acp:exited', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      // flushSync: exit status mutated from a WS handler — paint now.
      flushSync(() => {
        sess.isConnected = false;
        sess.isProcessing = false;
        helpers.setActiveTool(null);
        sess.updateStatus('Exited', sess.lastResponse);
      });
    });

    const unsubError = on<{ sessionId: string; error: string }>('acp:error', (payload) => {
      if (sess.sessionId !== null && payload.sessionId !== sess.sessionId) return;
      // flushSync: appends an error message from a WS handler — paint now.
      flushSync(() => {
        sess.isProcessing = false;
        helpers.setActiveTool(null);
        sess.updateStatus('Error', sess.lastResponse);
        sess.messages = [...sess.messages, {
          id: crypto.randomUUID(),
          role: 'system' as const,
          content: payload.error,
          timestamp: new Date()
        }];
      });
    });

    const unsubToolStart = on<{ sessionId: string; toolName: string; args: string }>('acp:toolStart', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      // flushSync: tool-activity status mutated from a WS handler — paint now.
      flushSync(() => {
        helpers.setActiveTool({ name: payload.toolName, args: summarizeToolArgs(payload.args) });
        sess.updateStatus(`Running ${payload.toolName}...`, sess.lastResponse);
      });
    });

    const unsubToolComplete = on<{ sessionId: string }>('acp:toolComplete', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      // flushSync: status mutated from a WS handler — paint now.
      flushSync(() => {
        sess.updateStatus('Responding...', sess.lastResponse);
      });
    });

    const unsubPermission = on<{ sessionId: string; request: string }>('acp:permissionRequest', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      try {
        const req = JSON.parse(payload.request) as {
          requestId: string;
          options: AcpPermissionOption[];
          toolCall?: { title?: string; kind?: string } | null;
        };
        // flushSync: permission prompt + status mutated from a WS handler — paint now.
        flushSync(() => {
          pendingPermission = {
            requestId: req.requestId,
            title: req.toolCall?.title ?? 'The agent requests permission',
            options: req.options ?? [],
          };
          sess.updateStatus('Permission requested...', sess.lastResponse);
        });
      } catch {
        /* malformed permission payload — ignore */
      }
    });

    if (!sess.sessionId) {
      send('acp:create', { command, initialPrompt, correlationId: sess.correlationId, sessionManagerId });
    }

    return () => {
      unsubCreated();
      unsubDelta();
      unsubReasoning();
      unsubIdle();
      unsubExited();
      unsubError();
      unsubToolStart();
      unsubToolComplete();
      unsubPermission();

      if (sess.sessionId) {
        send('acp:close', { sessionId: sess.sessionId });
      }
    };
  }

  function handleSendMessage(sess: AiChatSession, content: string) {
    send('acp:input', { sessionId: sess.sessionId, content });
  }
</script>

<AiChat
  {session}
  provider={providerConfig}
  onSetup={setup}
  onSendMessage={handleSendMessage}
  onAbortRequest={abortResponse}
  {onClose}
  {onBackground}
  {onInsertCommand}
>
  {#snippet headerRightExtra()}
    {#if session.isProcessing}
      <button type="button" class="abort-btn" onclick={abortResponse} title="Stop response (Escape)">
        Stop
      </button>
    {/if}
  {/snippet}

  {#snippet belowMessages()}
    {#if reasoningContent}
      <button type="button" class="reasoning-toggle" onclick={() => showReasoning = !showReasoning}>
        {showReasoning ? 'Hide' : 'Show'} reasoning
      </button>
    {/if}
  {/snippet}

  {#snippet messagesExtra()}
    {#if reasoningContent && showReasoning}
      <div class="reasoning-block"><div class="reasoning-content">{reasoningContent}</div></div>
    {/if}
  {/snippet}

  {#snippet overlays()}
    {#if pendingPermission}
      <div class="acp-permission">
        <div class="acp-permission-card">
          <div class="acp-permission-title">{pendingPermission.title}</div>
          <div class="acp-permission-options">
            {#each pendingPermission.options as opt (opt.optionId)}
              <button type="button" class="acp-option-btn" onclick={() => respondPermission(opt.optionId)}>
                {opt.name ?? opt.optionId}
              </button>
            {/each}
            <button type="button" class="acp-option-btn cancel" onclick={() => respondPermission(null)}>
              Cancel
            </button>
          </div>
        </div>
      </div>
    {/if}
  {/snippet}
</AiChat>

<style>
  .abort-btn {
    padding: 4px 12px;
    background-color: var(--intent-error);
    border: none;
    border-radius: 4px;
    color: white;
    font-size: 0.8em;
    font-weight: 500;
    cursor: pointer;
    transition: all 0.15s;
  }
  .abort-btn:hover { background-color: color-mix(in srgb, var(--intent-error) 85%, white); }

  .reasoning-toggle {
    padding: 4px 12px;
    margin: 0 var(--spacing-md);
    background: color-mix(in srgb, var(--category-accent) 15%, var(--bg-secondary));
    border: 1px solid color-mix(in srgb, var(--category-accent) 30%, var(--border-color));
    border-radius: 4px;
    color: var(--category-accent);
    font-size: 0.75em;
    cursor: pointer;
    flex-shrink: 0;
  }

  .reasoning-block {
    align-self: flex-start;
    max-width: 85%;
    padding: var(--spacing-sm) var(--spacing-md);
    background: color-mix(in srgb, var(--category-accent) 10%, var(--bg-secondary));
    border: 1px solid color-mix(in srgb, var(--category-accent) 25%, var(--border-color));
    border-radius: 8px;
  }
  .reasoning-content {
    font-size: 0.8em;
    color: var(--fg-muted);
    white-space: pre-wrap;
    word-break: break-word;
    line-height: 1.4;
    font-style: italic;
  }

  .acp-permission {
    display: flex;
    justify-content: center;
    padding: var(--spacing-sm);
    background: color-mix(in srgb, var(--intent-warning) 12%, var(--bg-secondary));
    border-top: 1px solid var(--intent-warning);
  }
  .acp-permission-card { display: flex; flex-direction: column; gap: var(--spacing-sm); width: 100%; }
  .acp-permission-title { font-size: 0.85em; color: var(--fg-secondary); }
  .acp-permission-options { display: flex; flex-wrap: wrap; gap: var(--spacing-sm); }
  .acp-option-btn {
    padding: 6px 14px;
    background-color: var(--intent-success, var(--accent-green));
    border: none;
    border-radius: 4px;
    color: var(--bg-primary);
    font-size: 0.85em;
    font-weight: 500;
    cursor: pointer;
  }
  .acp-option-btn.cancel { background-color: var(--bg-tertiary); color: var(--fg-secondary); }
  .acp-option-btn:hover { filter: brightness(1.1); }
</style>

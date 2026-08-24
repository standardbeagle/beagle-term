<script lang="ts">
  import { tick, flushSync } from 'svelte';
  import { send, on } from '$lib/stores/messages';
  import { summarizeToolArgs } from '$lib/utils/tools';
  import AiChat from '$lib/components/AiChat.svelte';
  import type { AiChatProviderConfig, AiChatHelpers } from '$lib/components/AiChat.svelte';
  import type { AiChatSession } from '$lib/stores/ai-chat.svelte';
  import type {
    CopilotDeltaPayload,
    CopilotIdlePayload,
    CopilotCreatedPayload,
    CopilotErrorPayload,
    CopilotToolStartPayload,
    CopilotToolCompletePayload,
    CopilotReasoningPayload,
    CopilotCompactionStartPayload,
    CopilotCompactionCompletePayload,
    CopilotInputRequestPayload,
    CopilotModelsPayload
  } from '$lib/types';

  interface Props {
    session: AiChatSession;
    initialPrompt?: string;
    model?: string;
    sessionManagerId?: string;
    /**
     * Desktop this chat belongs to. Forwarded to AiChat, which owns the panel state ring and
     * escalates to the desktop tab when the agent stops and needs the user.
     */
    desktopId?: string;
    onClose?: () => void;
    onBackground?: () => void;
    onInsertCommand?: (command: string) => void;
  }

  let { session, initialPrompt, model, sessionManagerId, desktopId, onClose, onBackground, onInsertCommand }: Props = $props();

  const providerConfig: AiChatProviderConfig = {
    title: 'Copilot',
    icon: '\u2666',
    assistantLabel: 'Copilot',
    accentColor: 'accent-cyan',
    emptyStateText: 'Ask Copilot about PowerShell commands.',
  };

  let isAborting = $state(false);
  let reasoningContent = $state('');
  let showReasoning = $state(false);
  let isCompacting = $state(false);
  let availableModels: { id: string; name: string }[] = $state([]);
  let selectedModel: string | null = $state(null);

  function abortResponse() {
    if (!session.sessionId || isAborting) return;
    isAborting = true;
    send('copilot:abort', { sessionId: session.sessionId });
  }

  function setup(sess: AiChatSession, helpers: AiChatHelpers): () => void {
    const unsubCreated = on<CopilotCreatedPayload & { correlationId?: string }>('copilot:created', (payload) => {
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

    const unsubDelta = on<CopilotDeltaPayload>('copilot:delta', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;

      // flushSync: streamed Copilot tokens mutate sess.messages from a WS handler — paint live.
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

    const unsubIdle = on<CopilotIdlePayload>('copilot:idle', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;

      // flushSync: finalizes streaming state from a WS handler — paint now.
      flushSync(() => {
        sess.isProcessing = false;
        isAborting = false;
        helpers.setActiveTool(null);
        reasoningContent = '';
        sess.updateStatus(sess.isConnected ? 'Ready' : 'Disconnected', sess.lastResponse);
        sess.messages = sess.messages.map(m =>
          m.isStreaming ? { ...m, isStreaming: false } : m
        );
      });
    });

    const unsubExited = on<{ sessionId: string }>('copilot:exited', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      // flushSync: exit status mutated from a WS handler — paint now.
      flushSync(() => {
        sess.isConnected = false;
        sess.isProcessing = false;
        isAborting = false;
        helpers.setActiveTool(null);
        sess.updateStatus('Exited', sess.lastResponse);
      });
    });

    const unsubError = on<CopilotErrorPayload>('copilot:error', (payload) => {
      if (sess.sessionId !== null && payload.sessionId !== sess.sessionId) return;

      // flushSync: appends an error message from a WS handler — paint now.
      flushSync(() => {
        sess.isProcessing = false;
        isAborting = false;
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

    const unsubToolStart = on<CopilotToolStartPayload>('copilot:toolStart', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      // flushSync: tool-activity status mutated from a WS handler — paint now.
      flushSync(() => {
        helpers.setActiveTool({ name: payload.toolName, args: summarizeToolArgs(payload.args) });
        sess.updateStatus(`Running ${payload.toolName}...`, sess.lastResponse);
      });
    });

    const unsubToolComplete = on<CopilotToolCompletePayload>('copilot:toolComplete', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      // flushSync: status mutated from a WS handler — paint now.
      flushSync(() => {
        sess.updateStatus('Responding...', sess.lastResponse);
      });
    });

    const unsubReasoning = on<CopilotReasoningPayload>('copilot:reasoning', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      // flushSync: streamed reasoning text mutated from a WS handler — paint live.
      flushSync(() => {
        reasoningContent += payload.content;
      });
    });

    const unsubCompactionStart = on<CopilotCompactionStartPayload>('copilot:compactionStart', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      // flushSync: compaction indicator mutated from a WS handler — paint now.
      flushSync(() => {
        isCompacting = true;
        sess.updateStatus('Compacting context...', sess.lastResponse);
      });
    });

    const unsubCompactionComplete = on<CopilotCompactionCompletePayload>('copilot:compactionComplete', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      // flushSync: compaction indicator mutated from a WS handler — paint now.
      flushSync(() => {
        isCompacting = false;
        sess.updateStatus(sess.isProcessing ? 'Responding...' : 'Ready', sess.lastResponse);
      });
    });

    const unsubInputRequest = on<CopilotInputRequestPayload>('copilot:inputRequest', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      // flushSync: input-request prompt + message mutated from a WS handler — paint now.
      flushSync(() => {
        sess.pendingInputRequest = { question: payload.question };
        sess.updateStatus('Waiting for input...', sess.lastResponse);
        sess.messages = [...sess.messages, {
          id: crypto.randomUUID(),
          role: 'system',
          content: payload.question,
          timestamp: new Date()
        }];
      });
      tick().then(() => {
        /* input focus is handled by AiChat's onMount */
      });
    });

    const unsubModels = on<CopilotModelsPayload>('copilot:models', (payload) => {
      // flushSync: model list mutated from a WS handler — paint now.
      flushSync(() => {
        availableModels = payload.models;
      });
    });

    const unsubBridgeFailed = on<{ correlationId?: string; provider?: string; reason?: string }>('copilot:bridgeFailed', (payload) => {
      if (payload.correlationId !== sess.correlationId) return;
      // flushSync: bridge-failure fallback UI mutated from a WS handler — paint now.
      flushSync(() => {
        sess.isProcessing = false;
        sess.updateStatus('Bridge unavailable', sess.lastResponse);
        sess.bridgeFailure = { provider: payload.provider ?? 'copilot', reason: payload.reason ?? 'Remote bridge unavailable' };
      });
    });

    if (!sess.sessionId) {
      send('copilot:create', {
        initialPrompt,
        model: selectedModel || model,
        correlationId: sess.correlationId,
        sessionManagerId,
      });
      send('copilot:listModels', {});
    }

    return () => {
      unsubCreated();
      unsubDelta();
      unsubIdle();
      unsubExited();
      unsubError();
      unsubToolStart();
      unsubToolComplete();
      unsubReasoning();
      unsubCompactionStart();
      unsubCompactionComplete();
      unsubInputRequest();
      unsubModels();
      unsubBridgeFailed();

      if (sess.sessionId) {
        send('copilot:close', { sessionId: sess.sessionId });
      }
    };
  }

  function handleSendMessage(sess: AiChatSession, content: string) {
    const hadPendingInput = sess.pendingInputRequest !== null;
    if (hadPendingInput) {
      sess.pendingInputRequest = null;
    }
    send('copilot:input', { sessionId: sess.sessionId, content });
  }

  function handleAbort() {
    abortResponse();
  }

  const inputEnabled = $derived(session.pendingInputRequest !== null);

  const processingPlaceholder = $derived(
    session.pendingInputRequest
      ? `Answer: ${session.pendingInputRequest.question}`
      : 'Waiting for response...'
  );
</script>

<AiChat
  {session}
  {desktopId}
  provider={providerConfig}
  onSetup={setup}
  onSendMessage={handleSendMessage}
  onAbortRequest={handleAbort}
  inputEnabledDuringProcessing={inputEnabled}
  {processingPlaceholder}
  {onClose}
  {onBackground}
  {onInsertCommand}
>
  {#snippet headerExtra()}
    {#if availableModels.length > 1}
      <select
        class="model-select"
        bind:value={selectedModel}
        disabled={session.isProcessing}
      >
        {#each availableModels as m (m.id)}
          <option value={m.id}>{m.name}</option>
        {/each}
      </select>
    {/if}
  {/snippet}

  {#snippet headerRightExtra()}
    {#if session.isProcessing && !isAborting}
      <button type="button" class="abort-btn" onclick={abortResponse} title="Stop response (Escape)">
        Stop
      </button>
    {/if}
  {/snippet}

  {#snippet messagesExtra()}
    {#if reasoningContent && showReasoning}
      <div class="reasoning-block">
        <div class="reasoning-content">{reasoningContent}</div>
      </div>
    {/if}

    {#if isCompacting}
      <div class="compaction-indicator">
        <span class="spinner small"></span>
        Compacting conversation context...
      </div>
    {/if}
  {/snippet}

  {#snippet belowMessages()}
    {#if reasoningContent}
      <button type="button" class="reasoning-toggle" onclick={() => showReasoning = !showReasoning}>
        {showReasoning ? 'Hide' : 'Show'} reasoning
      </button>
    {/if}
  {/snippet}

  {#snippet overlays()}
    {#if session.bridgeFailure}
      <div class="bridge-failure-bar">
        <button
          class="local-fallback-btn"
          onclick={() => {
            session.bridgeFailure = null;
            send('ai:localFallback', {
              provider: 'copilot',
              correlationId: session.correlationId,
              initialPrompt,
              model: selectedModel || model,
              // The local agent belongs to the same session the remote one failed for; the
              // backend resolves its working directory from this and has no other way to know it.
              sessionManagerId,
            });
          }}
        >Run locally instead?</button>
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

  .abort-btn:hover {
    background-color: color-mix(in srgb, var(--intent-error) 85%, white);
  }

  .abort-btn:active {
    transform: scale(0.98);
  }

  .model-select {
    padding: 2px 6px;
    font-size: 0.75em;
    background: var(--bg-secondary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    color: var(--fg-secondary);
    font-family: var(--font-mono);
    cursor: pointer;
  }

  .model-select:disabled {
    opacity: 0.5;
    cursor: not-allowed;
  }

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
    transition: all 0.15s;
  }

  .reasoning-toggle:hover {
    background: color-mix(in srgb, var(--category-accent) 25%, var(--bg-secondary));
  }

  .reasoning-block {
    align-self: flex-start;
    max-width: 85%;
    padding: var(--spacing-sm) var(--spacing-md);
    background: color-mix(in srgb, var(--category-accent) 10%, var(--bg-secondary));
    border: 1px solid color-mix(in srgb, var(--category-accent) 25%, var(--border-color));
    border-radius: 8px;
    animation: fadeIn 0.2s ease-out;
  }

  @keyframes fadeIn {
    from { opacity: 0; transform: translateY(8px); }
    to { opacity: 1; transform: translateY(0); }
  }

  .reasoning-content {
    font-size: 0.8em;
    color: var(--fg-muted);
    white-space: pre-wrap;
    word-break: break-word;
    line-height: 1.4;
    font-style: italic;
  }

  .compaction-indicator {
    align-self: center;
    display: flex;
    align-items: center;
    gap: var(--spacing-sm);
    padding: var(--spacing-xs) var(--spacing-md);
    font-size: 0.8em;
    color: var(--intent-warning);
    animation: fadeIn 0.2s ease-out;
  }

  .spinner.small {
    width: 12px;
    height: 12px;
    border-width: 1.5px;
    border-color: color-mix(in srgb, var(--intent-warning) 30%, transparent);
    border-top-color: var(--intent-warning);
    border-radius: 50%;
    animation: spin 0.8s linear infinite;
  }

  @keyframes spin {
    to { transform: rotate(360deg); }
  }

  .bridge-failure-bar {
    display: flex;
    justify-content: center;
    padding: var(--spacing-sm);
    background: color-mix(in srgb, var(--intent-warning) 15%, var(--bg-secondary));
    border-top: 1px solid var(--intent-warning);
  }

  .local-fallback-btn {
    padding: 6px 16px;
    background-color: var(--intent-warning);
    border: none;
    border-radius: 4px;
    color: var(--bg-primary);
    font-size: 0.85em;
    font-weight: 500;
    cursor: pointer;
    transition: all 0.15s;
  }

  .local-fallback-btn:hover {
    background-color: color-mix(in srgb, var(--intent-warning) 85%, white);
  }
</style>

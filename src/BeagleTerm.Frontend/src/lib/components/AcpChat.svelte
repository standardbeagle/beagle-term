<script lang="ts">
  import { flushSync } from 'svelte';
  import ProviderModelSelect from './ProviderModelSelect.svelte';
  import AcpActivity from './AcpActivity.svelte';
  import { createAcpActivity } from '$lib/stores/acp-activity.svelte';
  import { isTwoStageSetting } from '$lib/utils/provider-model';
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
    /**
     * OPTIONAL override that starts the agent somewhere other than its session's own directory.
     * Leave unset for the normal case: the backend resolves the working directory from
     * `sessionManagerId` (see SessionScope), because only the host running the agent knows
     * where a session actually is — a GUI-side path is meaningless on an SSH or WSL host.
     * Setting this derives a side session rather than moving the parent.
     */
    cwd?: string;
    sessionManagerId?: string;
    /**
     * Desktop this chat belongs to. Recorded with the session so a reload knows which desktop
     * to bring the agent back on — the same linkage inline PTYs use (desktop:recordAttachment).
     */
    desktopId?: string;
    /**
     * A surviving server-side session to REATTACH to instead of starting a new agent. Set by the
     * restore path; the agent is already running and mid-conversation, and the host replays what
     * it produced while the GUI was away.
     */
    attachSessionId?: string;
    onClose?: () => void;
    onBackground?: () => void;
    onInsertCommand?: (command: string) => void;
  }

  let { session, command, initialPrompt, cwd, sessionManagerId, desktopId, attachSessionId,
        onClose, onBackground, onInsertCommand }: Props = $props();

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

  /**
   * Settings the agent reports about itself (opencode: model / mode / effort). Discovered at
   * session/new and refreshed whenever the agent applies a change — the agent stays the source
   * of truth, so the UI never assumes a requested value took effect.
   */
  interface AcpConfigChoice { value: string; name?: string }
  interface AcpConfigOption {
    id: string;
    name?: string;
    category?: string;
    type?: string;
    currentValue?: string;
    options?: AcpConfigChoice[];
  }
  let configOptions = $state<AcpConfigOption[]>([]);

  // Live view of the agent's work, built from the raw acp:update stream.
  const activity = createAcpActivity();

  /**
   * Puts a marker in the transcript the first time a batch produces a tool call, so the run
   * renders where it happened — between the text before it and the text after.
   *
   * The position is approximate on purpose. Agents run tools concurrently, a backgrounded
   * command lands whenever it lands, and a file read early in a turn can shape prose written
   * much later; the protocol reports none of that. What it does report is order of arrival, and
   * "the tools that ran between these two passages" is a general timeline rather than a claim
   * about causality.
   */
  function placeBatchMarker(sess: AiChatSession) {
    const batchId = activity.currentBatchId;
    if (!batchId) return;
    if (sess.messages.some((m) => m.toolBatchId === batchId)) return;

    sess.messages = [...sess.messages, {
      id: crypto.randomUUID(),
      role: 'tools',
      content: '',
      timestamp: new Date(),
      toolBatchId: batchId
    }];
  }

  function setConfigOption(optionId: string, value: string) {
    if (!session.sessionId) return;
    send('acp:setConfigOption', { sessionId: session.sessionId, optionId, value });
  }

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
    // The agent is unblocked as of now, so its silence clock starts here — not back when it
    // asked. Without this the wait the user just spent deciding would be reported as the
    // agent's own silence the instant they clicked.
    activity.noteUserResponded();
    session.updateStatus('Responding...', session.lastResponse);
  }

  function setup(sess: AiChatSession, helpers: AiChatHelpers): () => void {
    const unsubCreated = on<{ sessionId: string; correlationId?: string }>('acp:created', (payload) => {
      if (payload.correlationId !== sess.correlationId) return;
      // Tell the backend which desktop owns this agent, so a reload can reattach rather than
      // stranding a running agent nobody can reach. Same linkage inline PTYs record.
      //
      // owner/source are deliberately null, unlike an inline PTY's record. A PTY lives inside one
      // process's execution stream, so it must name that process or two PowerShell tabs on one
      // desktop would fight over resurrecting it. A chat is a per-DESKTOP overlay with no owning
      // process, and its host is recovered at restore from the desktop's session manager (see
      // queueAgentRestores) rather than from a value frozen here — which would go stale the
      // moment the desktop reconnects to a different host.
      if (desktopId) {
        send('desktop:recordAttachment', {
          desktopId,
          id: payload.sessionId,
          kind: 'acp',
          command: command ?? '',
          ownerProcessId: null,
          sourceKind: null,
          sourceUri: null
        });
      }

      // flushSync: new-session readiness + initial-prompt message from a WS handler — paint now.
      flushSync(() => {
        sess.sessionId = payload.sessionId;
        sess.isConnected = true;
        sess.updateStatus('Connected', sess.lastResponse);

        // Not on a reattach: the prompt was sent to this agent when it was first opened, and its
        // reply is in the replayed transcript. Sending it again would ask the same question twice.
        if (initialPrompt && !attachSessionId && !sess.initialPromptSent) {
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
      activity.noteActivity();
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
      activity.noteActivity();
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
        // The turn is over, so any outstanding block is over with it. A stale flag would
        // otherwise suppress the silence warning for the whole of the NEXT turn.
        activity.noteUserResponded();
        reasoningContent = '';
        sess.updateStatus(sess.isConnected ? 'Ready' : 'Disconnected', sess.lastResponse);
        sess.messages = sess.messages.map(m => m.isStreaming ? { ...m, isStreaming: false } : m);
      });
    });

    const unsubExited = on<{ sessionId: string }>('acp:exited', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      // The agent is gone, so there is nothing left to restore. Drop the desktop linkage now
      // rather than leaving a record a future reload would try (and fail) to reattach.
      send('desktop:forgetAttachment', { id: payload.sessionId });
      // flushSync: exit status mutated from a WS handler — paint now.
      flushSync(() => {
        sess.isConnected = false;
        sess.isProcessing = false;
        helpers.setActiveTool(null);
        sess.updateStatus('Exited', sess.lastResponse);
      });
    });

    const unsubConfigOptions = on<{ sessionId: string; options: AcpConfigOption[] }>(
      'acp:configOptions',
      (payload) => {
        if (payload.sessionId !== sess.sessionId) return;
        // flushSync: the picker is built from $state mutated in a WS handler — paint now.
        flushSync(() => {
          configOptions = payload.options ?? [];
        });
      }
    );

    // Every session/update, raw. This is where a running tool call's status and streamed content
    // arrive — the information a spinner alone cannot convey.
    const unsubUpdate = on<{ sessionId: string; kind: string; update: Record<string, unknown> }>(
      'acp:update',
      (payload) => {
        if (payload.sessionId !== sess.sessionId) return;
        // flushSync: activity state mutated from a WS handler — paint now.
        flushSync(() => {
          activity.apply(payload.kind, payload.update ?? {});
          placeBatchMarker(sess);
        });
      }
    );

    const unsubError = on<{ sessionId: string; error: string }>('acp:error', (payload) => {
      if (sess.sessionId !== null && payload.sessionId !== sess.sessionId) return;

      // A reattach that failed names a session the host no longer has — it died between the
      // liveness check and this call. Drop the desktop linkage so the next reload does not try
      // it again; without this a dead record reopens a broken chat on every restart.
      if (attachSessionId && !sess.sessionId && payload.sessionId === attachSessionId) {
        send('desktop:forgetAttachment', { id: attachSessionId });
      }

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
          // Stop the silence clock: from here the agent is waiting on the human, and anything
          // it "fails" to produce is the prompt's fault, not the agent's.
          activity.noteAwaitingUser();
          // Flash the tab (and the taskbar, if the window is not focused). The prompt lives
          // inside one desktop's overlay, so on any other tab it is invisible — the agent just
          // appears to have stopped.
        });
      } catch {
        /* malformed permission payload — ignore */
      }
    });

    if (sess.sessionId) {
      // Already bound. setup() re-runs whenever this component remounts (a reactive prop shifts,
      // a reconnect re-renders the overlay), and the handlers above have just been re-registered,
      // which is all a live session needs.
      //
      // Emphatically NOT a second acp:attach: attach replays the agent's ENTIRE transcript, and
      // replaying it into a chat that already holds those messages merges the replay with the
      // live stream — every token arrives twice ("**KeyKey features features**"). `acp:create`
      // was guarded against re-running from the start; `acp:attach` was not, and it is the more
      // damaging of the two because the daemon answers it with a whole conversation.
    } else if (attachSessionId) {
      // Reattach: the agent is already running on its host. It answers with acp:created bound to
      // this correlation id, then replays everything it produced while detached, so the ordinary
      // handlers above rebuild the conversation with no restore-specific rendering.
      send('acp:attach', {
        sessionId: attachSessionId,
        correlationId: sess.correlationId,
        sessionManagerId
      });
    } else {
      send('acp:create', { command, initialPrompt, cwd, correlationId: sess.correlationId, sessionManagerId });
    }

    return () => {
      unsubCreated();
      unsubConfigOptions();
      unsubDelta();
      unsubReasoning();
      unsubIdle();
      unsubExited();
      unsubError();
      unsubUpdate();
      unsubToolStart();
      unsubToolComplete();
      unsubPermission();

      // Close the AGENT only when the chat itself was closed — `close()` clears `init`, so an
      // inactive session here means the user (or a removed desktop) ended it. An unmount with the
      // session still active is incidental (a re-render, a page teardown), and killing the agent
      // there is what made a running agent disappear on reload. Detached is the resting state;
      // the host detaches on its own when the connection drops.
      if (sess.sessionId && !sess.active) {
        send('acp:close', { sessionId: sess.sessionId });
        send('desktop:forgetAttachment', { id: sess.sessionId });
      }
    };
  }

  function handleSendMessage(sess: AiChatSession, content: string) {
    send('acp:input', { sessionId: sess.sessionId, content });
  }
</script>

<AiChat
  slashCommands={activity.commands}
  {session}
  {desktopId}
  needsInput={pendingPermission !== null}
  provider={providerConfig}
  onSetup={setup}
  onSendMessage={handleSendMessage}
  onAbortRequest={abortResponse}
  {onClose}
  {onBackground}
  {onInsertCommand}
>
  {#snippet headerRightExtra()}
    <!--
      Agent settings come from the agent itself, in the session/new result — there is no
      config file the app reads. Rendering them generically means whatever an agent exposes
      (opencode: model / mode / effort) appears without this component knowing the names.
    -->
    {#each configOptions as opt (opt.id)}
      {#if opt.options?.length}
        {#if isTwoStageSetting(opt.options)}
          <!--
            provider/model values, or simply too many to scan. A <select> forces the user to read
            a flat list whose left half repeats and whose right half is the part they came for.
          -->
          <!-- History is namespaced by AGENT and setting: opencode's models are not gemini's,
               and its model list is not its mode list. `agentLabel` is the CLI the pipe is
               attached to, which is what makes two agents' catalogues distinct. -->
          <ProviderModelSelect
            label={opt.name ?? opt.id}
            choices={opt.options}
            value={opt.currentValue ?? ''}
            disabled={!session.isConnected}
            historyKey={`acp:${agentLabel || 'default'}/${opt.id}`}
            onselect={(value) => setConfigOption(opt.id, value)}
          />
        {:else}
          <label class="acp-config" title={opt.name ?? opt.id}>
            <span class="acp-config-label">{opt.name ?? opt.id}</span>
            <select
              value={opt.currentValue ?? ''}
              disabled={!session.isConnected}
              onchange={(e) => setConfigOption(opt.id, (e.currentTarget as HTMLSelectElement).value)}
            >
              {#each opt.options as choice (choice.value)}
                <option value={choice.value}>{choice.name ?? choice.value}</option>
              {/each}
            </select>
          </label>
        {/if}
      {/if}
    {/each}

    {#if session.isProcessing}
      <button type="button" class="abort-btn" onclick={abortResponse} title="Stop response (Escape)">
        Stop
      </button>
    {/if}
  {/snippet}

  {#snippet toolBatch(batchId: string)}
    <AcpActivity {activity} {batchId} processing={session.isProcessing} />
  {/snippet}

  {#snippet belowMessages()}
    <!-- Session-level only: the plan and the silence warning. The tool calls themselves are
         inline in the transcript above, beside the text they produced. -->
    <AcpActivity {activity} processing={session.isProcessing} />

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

  .acp-config {
    display: inline-flex;
    align-items: center;
    gap: 0.25rem;
    font-size: 0.75rem;
    color: var(--text-secondary);
  }

  .acp-config-label {
    opacity: 0.7;
  }

  .acp-config select {
    background: var(--bg-tertiary);
    color: var(--text-primary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    padding: 0.1rem 0.2rem;
    font-size: 0.75rem;
    max-width: 12rem;
  }

  .acp-config select:disabled {
    opacity: 0.5;
  }
</style>

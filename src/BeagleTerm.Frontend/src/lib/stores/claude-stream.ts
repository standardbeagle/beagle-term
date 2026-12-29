/**
 * What Claude says on its stream, put in the chat: the transcript, the tool it uses, compaction, the turn's end and its
 * figures. What it asks the user goes to `claude-prompts.svelte.ts`, its settings to `claude-controls.svelte.ts`. Live
 * output, a replayed ring and a stored transcript all come through here.
 */
import { systemNote } from './ai-chat.svelte';
import { HANDOVER_MARKER_SUBTYPE } from './claude-handover';
import type { ClaudeChatContext, ClaudeChatParts } from './claude-process-link.svelte';
import type { AiChatHelpers } from '$lib/components/AiChat.svelte';
import { noteCompaction, readClaudeCompactMetadata } from '$lib/utils/chat-compaction';
import { buildControlErrorResponse, classifyClaudeMessage, claudeRateLimitLabel } from '$lib/utils/claude-messages';
import type { ClaudeStreamMessage, ClaudeTurnFailure } from '$lib/utils/claude-messages';
import { OUTPUT_MISSING_SUBTYPE, CLAUDE_INPUT_EOL, type ClaudeOutputParser } from '$lib/utils/claude-pty';
import { summarizeToolArgs } from '$lib/utils/tools';

const MAX_FAILURE_CHARS = 500;

export type ClaudeStream = ReturnType<typeof createClaudeStream>;

export function createClaudeStream(chat: ClaudeChatContext, parts: Omit<ClaudeChatParts, 'stream'>) {
  const { session } = chat;

  /** Compactions seen in this chat's stream, and whether the last one is still running. Plain: handlers only. */
  let claudeCompactions = 0;
  let claudeCompactionRunning = false;
  /** After a handover marker in the stream: the conversation the next init must name (else it is a fresh one). */
  let resumedFrom: string | null = null;

  /** The CLI said the user stopped the running turn: the error its `result` then reports is not a failure. */
  let turnInterrupted = false;

  /** Says in the transcript that a turn failed, and why. */
  function noteTurnFailed({ reason }: ClaudeTurnFailure) {
    // A refused API call arrives as Claude's own message and again as the reason.
    const said = session.messages.findLast((m) => m.role === 'assistant')?.content.trim();
    const short = reason.length > MAX_FAILURE_CHARS ? `${reason.slice(0, MAX_FAILURE_CHARS - 1)}…` : reason;
    systemNote(session, reason && reason !== said ? `This turn failed: ${short}` : 'This turn failed.');
  }

  function processClaudeJson(msg: ClaudeStreamMessage, helpers: AiChatHelpers) {
    switch (msg.type) {
      case 'system':
        if (msg.permissionMode) parts.controls.applyCliPermissionMode(msg.permissionMode);
        if (msg.subtype === HANDOVER_MARKER_SUBTYPE) {
          // The daemon's mark where this chat goes on with a conversation: the init that follows must name the same one.
          // It says what is above; without that it came back from a terminal (D8), and what happened there is in
          // Claude's conversation, not in this transcript.
          resumedFrom = msg.sessionId ?? null;
          systemNote(session, msg.detail ?? 'Continued in a terminal. What happened there is part of the conversation but is not shown here.');
          break;
        }
        if (msg.subtype === OUTPUT_MISSING_SUBTYPE) {
          systemNote(session, `Part of this chat is not shown here (${msg.detail}).`);
          break;
        }
        // Compaction is reported as a status (`compacting`) and then a boundary. One line in the
        // transcript, written at the start and rewritten at the end (chat-compaction.ts).
        if (msg.subtype === 'status' && msg.status === 'compacting') {
          if (!claudeCompactionRunning) claudeCompactions++;
          claudeCompactionRunning = true;
          noteCompaction(session, { id: `claude-${claudeCompactions}`, phase: 'running' });
        } else if (msg.subtype === 'compact_boundary') {
          if (!claudeCompactionRunning) claudeCompactions++;
          claudeCompactionRunning = false;
          noteCompaction(session, {
            id: `claude-${claudeCompactions}`, phase: 'completed', ...readClaudeCompactMetadata(msg.compactMetadata)
          });
        }
        if (msg.subtype === 'init') {
          if (resumedFrom !== null) {
            if (msg.sessionId && msg.sessionId !== resumedFrom) {
              systemNote(session, 'Claude could not resume the conversation from the terminal, so this is a new session.');
            }
            resumedFrom = null;
          }
          if (msg.sessionId) parts.recovery.noteConversation(msg.sessionId);
          if (msg.model) parts.controls.noteModel(msg.model);
          session.stats.recordModel(msg.model);
          parts.link.cliReady(msg.model || 'unknown');
        }
        break;

      case 'assistant':
        // The user stopped this turn and it was settled locally (the interrupt went unconfirmed):
        // its late output must not flip the chat back to working.
        if (session.turnAbandoned) break;
        if (msg.message) {
          const blocks = msg.message.content;
          const toolUses = blocks.filter((c) => c.type === 'tool_use');
          for (const t of toolUses) session.stats.recordToolStart(t.name, t.id);
          session.stats.recordModel(msg.message.model);
          // A model call's input side is the whole conversation it was sent: the context fill.
          const u = msg.message.usage;
          if (u?.input_tokens !== undefined && !msg.subagent) {
            session.stats.recordContext(u.input_tokens + (u.cache_read_input_tokens ?? 0) + (u.cache_creation_input_tokens ?? 0));
          }
          if (toolUses.length > 0) {
            const lastTool = toolUses[toolUses.length - 1];
            const toolName = lastTool.name || 'tool';
            helpers.setActiveTool({ name: toolName, args: summarizeToolArgs(lastTool.input) });
            session.updateStatus(`Using ${toolName}...`, session.lastResponse);
          }

          const content = blocks
            .filter((c) => c.type === 'text')
            .map((c) => c.text ?? '')
            .join('');

          if (content && !msg.subagent) {
            helpers.setActiveTool(null);
            session.updateStatus('Responding...', session.lastResponse);
            const cliMessageId = msg.message.id;
            const isStreaming = msg.message.stop_reason === null;
            const existing = cliMessageId ? session.messages.findLast((m) => m.cliMessageId === cliMessageId) : undefined;
            if (existing) {
              existing.content += `\n\n${content}`;
              existing.isStreaming = isStreaming;
            } else {
              // The next message: what came before it is complete, and stays.
              session.messages = [...session.messages.map((m) => (m.isStreaming ? { ...m, isStreaming: false } : m)), {
                id: crypto.randomUUID(),
                role: 'assistant',
                content,
                timestamp: new Date(),
                isStreaming,
                ...(cliMessageId ? { cliMessageId } : {})
              }];
            }
          }
        }
        break;

      case 'permission_request':
        parts.prompts.permissionRequested(msg.request);
        break;

      case 'question_request':
        parts.prompts.questionRequested(msg.question);
        break;

      case 'control_request_unsupported':
        // Refused, or the CLI blocks on an answer this chat will never give. Not on replay: it
        // was refused when it was live.
        if (!parts.link.replaying) {
          parts.link.send(buildControlErrorResponse(msg.requestId, `Unsupported control request: ${msg.subtype || 'unknown'}`)
            + CLAUDE_INPUT_EOL);
        }
        break;

      case 'control_cancel':
        parts.prompts.withdraw(msg.requestId);
        break;

      case 'user':
        // A terminal's conversation opened as this chat: its prompts come seeded from Claude's transcript.
        if (msg.seededText) session.messages = [...session.messages, { id: crypto.randomUUID(), role: 'user', content: msg.seededText, timestamp: new Date() }];
        if (msg.interrupted) turnInterrupted = true;
        parts.prompts.settleReplayedPrompts(msg.toolResultIds);
        for (const _ of msg.toolResultIds) session.stats.recordToolEnd();
        break;

      case 'rate_limit':
        session.stats.recordQuota({
          label: claudeRateLimitLabel(msg.rateLimitType),
          remainingPct: msg.utilization !== undefined ? Math.max(0, (1 - msg.utilization) * 100) : undefined,
          resetsAt: msg.resetsAt,
          status: msg.status
        });
        break;

      case 'control_response':
        // The answer to a control request of this chat's (a setting, `initialize`).
        // Otherwise the answer to an interrupt. Success is followed by the turn's `result`, which
        // is the confirmation the shell waits on; a refusal leaves the shell's stop deadline to
        // settle it.
        parts.controls.answered(msg);
        break;

      case 'result':
        parts.prompts.turnEnded();
        // Not for a turn that was stopped, nor for a CLI refusing its `--resume`: it ends, and that is said when it does.
        if (msg.failure && !msg.failure.stopped && !turnInterrupted && !session.turnAbandoned && !session.startingCli?.resume) {
          noteTurnFailed(msg.failure);
        }
        turnInterrupted = false;
        // A stopped turn the CLI has now finished on its own: nothing of it is left to ignore.
        session.endAbandonedTurn();
        session.isProcessing = false;
        // The turn is over, so nothing it asked can still be answered. Left up, a prompt kept the
        // ring on needs-input for a CLI that was merely idle, and an answer would go nowhere.
        session.pendingPermission = null;
        session.pendingQuestion = null;
        helpers.setActiveTool(null);
        session.updateStatus(session.isConnected ? 'Ready' : 'Disconnected', session.lastResponse);
        session.messages = session.messages.map(m =>
          m.isStreaming ? { ...m, isStreaming: false } : m
        );

        if (msg.total_cost_usd) {
          session.totalCost = msg.total_cost_usd;
        }
        // The CLI's cost is the process's running total; its usage is this turn's.
        session.stats.recordCost(msg.total_cost_usd, 'total');
        session.stats.recordTurnDuration(msg.duration_ms);
        session.stats.recordContext(undefined, msg.contextWindow);
        if (msg.usage) {
          session.stats.recordUsage({
            inputTokens: msg.usage.input_tokens,
            outputTokens: msg.usage.output_tokens,
            cacheReadTokens: msg.usage.cache_read_input_tokens,
            cacheWriteTokens: msg.usage.cache_creation_input_tokens
          });
        }

        if (msg.usage) {
          const { input_tokens, output_tokens } = msg.usage;
          const costUsd = msg.total_cost_usd;
          const lastAssistant = [...session.messages].reverse().find(m => m.role === 'assistant');
          if (lastAssistant) {
            session.messages = session.messages.map(m =>
              m.id === lastAssistant.id
                ? { ...m, usage: {
                    inputTokens: input_tokens,
                    outputTokens: output_tokens,
                    costUsd
                  }}
                : m
            );
          }
        }
        break;
    }
  }

  /**
   * Feeds one chunk (or, with no data, the end of the stream) through the stream's parser. The
   * parser carries the decoder and the unterminated tail between chunks — a record or a UTF-8
   * character cut by a chunk boundary is completed by the next one, not lost.
   */
  function parseOutputLines(parser: ClaudeOutputParser, data: Uint8Array | null, helpers: AiChatHelpers) {
    for (const raw of data ? parser.push(data) : parser.flush()) {
      processClaudeJson(classifyClaudeMessage(raw), helpers);
    }
  }

  return { parseOutputLines };
}

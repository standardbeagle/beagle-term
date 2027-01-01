/**
 * What Claude says on its stream, put in the chat: the transcript, the status, compaction, the turn's end and its
 * figures. What it asks the user goes to `claude-prompts.svelte.ts`, its settings to `claude-controls.svelte.ts`. Live
 * output, a replayed ring and a stored transcript all come through here.
 */
import { systemNote, type AiChatSession } from './ai-chat.svelte';
import { createPageSession } from './chat-history';
import { createStampReader, withPlace } from './chat-record';
import { runningCall, subagentOf } from './chat-turns';
import { createClaudeTranscript, type ClaudeTranscriptRecord } from './claude-transcript';
import { HANDOVER_MARKER_SUBTYPE } from './claude-handover';
import { showIdle, showPhase } from './claude-phase';
import type { ClaudeChatContext, ClaudeChatParts } from './claude-process-link.svelte';
import { noteCompaction, readClaudeCompactMetadata } from '$lib/utils/chat-compaction';
import { buildControlErrorResponse, classifyClaudeMessage, claudeRateLimitLabel } from '$lib/utils/claude-messages';
import type { ClaudeStreamMessage, ClaudeTurnFailure } from '$lib/utils/claude-messages';
import { modelName, sameModel } from '$lib/utils/claude-model';
import { createClaudeOutputParser, OUTPUT_MISSING_SUBTYPE, CLAUDE_INPUT_EOL, type ClaudeOutputParser } from '$lib/utils/claude-pty';
import { base64ToBytes } from '$lib/utils/base64';

const MAX_FAILURE_CHARS = 500;

export type ClaudeStream = ReturnType<typeof createClaudeStream>;

export function createClaudeStream(chat: ClaudeChatContext, parts: Omit<ClaudeChatParts, 'stream'>) {
  const { session } = chat;

  /** The compaction that is running. Plain: handlers only. */
  let compaction: string | null = null;

  /** Where in the chat's record the lines stand. */
  const stamps = createStampReader();
  /** After a handover marker in the stream: the conversation the next init must name (else it is a fresh one). */
  let resumedFrom: string | null = null;

  /** The CLI said the user stopped the running turn: the error its `result` then reports is not a failure. */
  let turnInterrupted = false;

  const transcript = createClaudeTranscript();

  /** Puts a record in the transcript, and what the chat does now in its status. */
  function show(msg: ClaudeTranscriptRecord) {
    session.messages = transcript.apply(session.messages, msg, session.point);
  }

  /** The model that answered last though another is chosen: said once, until it changes. */
  let toldModel: string | null = null;

  /** Claude may answer with another model than the chat runs (in plan mode, or when one is overloaded): said in words. */
  function noteAnsweringModel(model: string) {
    const chosen = parts.controls.runningModel;
    const other = !!chosen && !sameModel(chosen, model);
    parts.controls.noteAnswering(other ? modelName(model) : null);
    if (!other) { toldModel = null; return; }
    if (toldModel === model) return;
    toldModel = model;
    const planning = parts.controls.cliPermissionMode === 'plan' ? ' in plan mode' : '';
    systemNote(session, `Claude answers with ${modelName(model)}${planning}, not with ${modelName(chosen)}, the model this chat is set to.`);
  }

  /** What Claude does now: the call without a result, else what it says or thinks. */
  function showStatus() {
    const call = runningCall(session.messages);
    const last = session.messages.findLast((m) => m.role !== 'user');
    showPhase(session, {
      phase: 'working', doing: call ? { tool: call.name } : last?.role === 'assistant' ? 'answer' : undefined
    });
  }

  /** Says in the transcript that a turn failed, and why. */
  function noteTurnFailed({ reason }: ClaudeTurnFailure) {
    // A refused API call arrives as Claude's own message and again as the reason.
    const said = session.messages.findLast((m) => m.role === 'assistant')?.content.trim();
    const short = reason.length > MAX_FAILURE_CHARS ? `${reason.slice(0, MAX_FAILURE_CHARS - 1)}…` : reason;
    systemNote(session, reason && reason !== said ? `This turn failed: ${short}` : 'This turn failed.', true);
  }

  function processClaudeJson(msg: ClaudeStreamMessage) {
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
          compaction ??= `claude-${session.point.mark().id}`;
          noteCompaction(session, { id: compaction, phase: 'running' });
        } else if (msg.subtype === 'compact_boundary') {
          noteCompaction(session, {
            id: compaction ?? `claude-${session.point.mark().id}`, phase: 'completed', ...readClaudeCompactMetadata(msg.compactMetadata)
          });
          compaction = null;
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
          parts.link.cliReady(msg.model);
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
          if (!msg.parentToolUseId) session.stats.recordModel(msg.message.model);
          // A model call's input side is the whole conversation it was sent: the context fill.
          const u = msg.message.usage;
          if (u?.input_tokens !== undefined && !msg.parentToolUseId) {
            session.stats.recordContext(u.input_tokens + (u.cache_read_input_tokens ?? 0) + (u.cache_creation_input_tokens ?? 0));
          }
          if (!msg.parentToolUseId && msg.message.model) noteAnsweringModel(msg.message.model);
          show(msg);
          // A subagent in the background works on after the turn: the chat itself does nothing then.
          if (!msg.parentToolUseId) showStatus();
        }
        break;

      case 'partial':
        if (session.turnAbandoned) break;
        show(msg);
        showStatus();
        break;

      // What a subagent does counts as life, whichever turn started it.
      case 'task':
        show(msg);
        session.noteActivity();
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

      case 'answer':
      case 'control_cancel':
        parts.prompts.withdraw(msg.requestId);
        break;

      case 'user':
        // The host keeps each prompt in the chat's record. One that arrives live is on screen already: this window sent it, or the queue said so.
        if (msg.seededText && !parts.link.replaying) { session.messages = withPlace(session.messages, msg.seededText, session.point); break; }
        show(msg);
        if (msg.seededText) session.stats.recordPastTurns(1);
        // An earlier conversation has no turn ends: a stop in it says nothing of the next one here.
        if (msg.interrupted && !msg.seeded) turnInterrupted = true;
        parts.prompts.callsEnded(msg.toolResults.map((r) => r.id));
        for (const _ of msg.toolResults) session.stats.recordToolEnd();
        if (msg.toolResults.some((r) => !subagentOf(session.messages, r.id)) && !session.turnAbandoned) showStatus();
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
        session.isProcessing = parts.link.replaysIntoTurn();
        // The turn is over, so nothing it asked can still be answered. Left up, a prompt kept the
        // ring on needs-input for a CLI that was merely idle, and an answer would go nowhere.
        session.pendingPermission = null;
        session.pendingQuestion = null;
        if (!session.isProcessing) showIdle(session);
        show(msg);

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
        parts.link.turnEnded();
        break;
    }
  }

  /**
   * Feeds one chunk (or, with no data, the end of the stream) through the stream's parser. The
   * parser carries the decoder and the unterminated tail between chunks — a record or a UTF-8
   * character cut by a chunk boundary is completed by the next one, not lost.
   */
  function parseOutputLines(parser: ClaudeOutputParser, data: Uint8Array | null) {
    for (const raw of data ? parser.push(data) : parser.flush()) {
      const point = stamps.read(raw, parts.link.replaying);
      if (point) session.reading(point, () => processClaudeJson(classifyClaudeMessage(raw)));
    }
    if (!data) stamps.end();
  }

  /** Shows a page of the chat's record that stands in front of what is there. */
  function showOlder(chunks: string[]): AiChatSession {
    const page = createPageSession();
    const older = createClaudeStream({ ...chat, session: page }, pastOnly());
    const parser = createClaudeOutputParser();
    for (const chunk of chunks) older.parseOutputLines(parser, base64ToBytes(chunk));
    older.parseOutputLines(parser, null);
    page.messages = transcript.settleOlder(page.messages);
    return page;
  }

  return { parseOutputLines, showOlder };
}

/** The other parts of a chat, for a stream that is the past: nothing in it asks, sets or starts anything. */
function pastOnly(): Omit<ClaudeChatParts, 'stream'> {
  const nothing = () => {};
  let runningModel: string | null = null;
  return {
    link: { replaying: true, replaysIntoTurn: () => false, send: () => null, cliReady: nothing, turnEnded: nothing },
    prompts: { permissionRequested: nothing, questionRequested: nothing, withdraw: nothing, callsEnded: nothing, turnEnded: nothing },
    controls: {
      get runningModel() { return runningModel; },
      cliPermissionMode: 'default', applyCliPermissionMode: nothing, answered: nothing,
      noteModel: (model: string) => { runningModel = model; },
      noteAnswering: nothing
    },
    recovery: { noteConversation: nothing }
  } as unknown as Omit<ClaudeChatParts, 'stream'>;
}

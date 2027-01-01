/**
 * What Claude asks the user in a `/claude` chat, a permission or a question: raised, answered, withdrawn, held while the
 * chat is read back, and asked again when the answer did not arrive (model: refused-answer).
 */
import { ownActs } from '$lib/utils/question-hold.svelte';
import { flushSync } from 'svelte';
import { showPhase } from './claude-phase';
import type { ClaudeChatContext, ClaudeChatParts } from './claude-process-link.svelte';
import {
  shouldAutoApprove, buildPermissionResponse, buildQuestionResponse, questionAnswers
} from '$lib/utils/claude-messages';
import type { ClaudePermissionAnswer, ClaudePermissionRequest, ClaudeQuestion } from '$lib/utils/claude-messages';
import { CLAUDE_INPUT_EOL } from '$lib/utils/claude-pty';

export type ClaudePrompts = ReturnType<typeof createClaudePrompts>;

/** Call while the chat's component is created. */
export function createClaudePrompts(chat: ClaudeChatContext, parts: Pick<ClaudeChatParts, 'link' | 'controls'>) {
  const { session } = chat;

  /**
   * Prompts seen in the replay that nothing after them settled, by CLI request id. A prompt the
   * CLI is still BLOCKED on has nothing after it — no tool result, no cancel, no end of turn —
   * because a blocked CLI emits nothing more for that turn. Raising it again once the replay is
   * over is what lets a reload land on the prompt instead of a chat that waits forever on an
   * answer nobody can give. Answered prompts are settled by their tool result, voided ones by
   * `control_cancel_request`, and everything by the turn's `result`.
   */
  const replayedPrompts = new Map<string, { permission?: ClaudePermissionRequest; question?: ClaudeQuestion }>();

  /** The prompts raised in this turn, by the tool call each is about. */
  const raisedFor = new Map<string, string>();

  function raise({ permission, question }: { permission?: ClaudePermissionRequest; question?: ClaudeQuestion }) {
    const { toolUseId, requestId } = (permission ?? question)!;
    if (toolUseId) raisedFor.set(toolUseId, requestId);
    if (permission) session.pendingPermission = permission;
    else if (question) session.pendingQuestion = question;
  }

  /**
   * A call that has its result waits for no answer: one was given, in the replay, here, or in another window. Nothing else
   * says so of another window's: the CLI does not repeat what it was told.
   */
  function callsEnded(toolUseIds: string[]) {
    if (toolUseIds.length === 0) return;
    for (const [id, p] of replayedPrompts) {
      const toolUseId = p.permission?.toolUseId ?? p.question?.toolUseId;
      if (toolUseId && toolUseIds.includes(toolUseId)) replayedPrompts.delete(id);
    }
    for (const id of toolUseIds) {
      const requestId = raisedFor.get(id);
      if (requestId) withdraw(requestId);
      raisedFor.delete(id);
    }
  }

  function raiseUnsettledReplayedPrompt() {
    const open = [...replayedPrompts.values()];
    replayedPrompts.clear();
    if (open.length === 0 || session.turnAbandoned) return;
    // Raised as a dialog, never auto-answered: the user decides what a recovered prompt means.
    for (const prompt of open) raise(prompt);
    session.isProcessing = true;
    flushSync();
  }

  /**
   * The prompt the user answered last, until the CLI shows it is over ({@link settleAnswered}). Its dialog closes with
   * the click, and a refused answer leaves the CLI blocked on it: the refusal puts it back. Plain: nothing renders it.
   */
  let answeredPrompts: {
    correlationId: string; permission?: ClaudePermissionRequest; question?: ClaudeQuestion; draft?: Record<string, unknown>; reason?: string;
  }[] = [];

  /** The CLI withdrew it, or its turn ended: a refusal that comes after this must not ask it again. */
  function settleAnswered(requestId?: string) {
    answeredPrompts = requestId === undefined ? []
      : answeredPrompts.filter((a) => (a.permission ?? a.question)?.requestId !== requestId);
  }

  /**
   * The prompt on screen again because its answer was refused, and why: its dialog says so and can be dismissed. A
   * question comes back with what was filled in (`draft`), a no with the `reason` that was written.
   */
  let refusedPrompt = $state<{ requestId: string; why: string; draft?: Record<string, unknown>; reason?: string } | null>(null);
  const refusalOf = (requestId: string) => (refusedPrompt?.requestId === requestId ? refusedPrompt : null);

  /**
   * Puts a prompt whose answer was refused back up, behind those that wait by now. Not after Stop, whose
   * interrupt withdraws what the turn asked.
   */
  function askAgain(correlationId: string, why: string) {
    const answered = answeredPrompts.find((a) => a.correlationId === correlationId);
    if (!answered) return;
    answeredPrompts = answeredPrompts.filter((a) => a !== answered);
    if (session.turnAbandoned) return;
    ownActs.undo((answered.permission ?? answered.question)!.requestId);
    if (answered.permission) session.pendingPermission = answered.permission;
    else if (answered.question) session.pendingQuestion = answered.question;
    refusedPrompt = { requestId: (answered.permission ?? answered.question)!.requestId, why, draft: answered.draft, reason: answered.reason };
  }

  /** Closes a prompt that cannot be answered from here (another window holds the chat, or the link stays down). */
  function dismissPrompt() {
    const shown = session.pendingPermission ?? session.pendingQuestion;
    if (shown) closeByUser(shown.requestId);
  }

  /** The user is done with it: what waits behind it comes up, and the press that did it is not one on that. */
  function closeByUser(requestId: string) {
    ownActs.mark(requestId);
    session.settleAsk(requestId);
  }

  /** Says, in the transcript, that an answer to a prompt could not be sent. */
  function noteUndelivered(what: string) {
    session.messages = [...session.messages, {
      id: crypto.randomUUID(),
      role: 'system',
      content: `Your ${what} was not sent: Claude is not running in this chat.`,
      timestamp: new Date()
    }];
  }

  // The dialog goes whether or not the answer could be sent. It used to stay up when there was no
  // process to send to — a modal over the chat that neither button could dismiss.
  function answerPermission(request: ClaudePermissionRequest, answer: ClaudePermissionAnswer): string | null {
    return parts.link.send(buildPermissionResponse(request, answer) + CLAUDE_INPUT_EOL);
  }

  function sendPermissionResponse(answer: ClaudePermissionAnswer) {
    const request = session.pendingPermission;
    if (!request) return;
    closeByUser(request.requestId);
    const correlationId = answerPermission(request, answer);
    if (correlationId) {
      answeredPrompts.push({ correlationId, permission: request, ...(answer.allow ? {} : { reason: answer.reason }) });
      if (answer.allow) showPhase(session, { phase: 'working', doing: { tool: request.tool } });
    }
    else noteUndelivered('permission answer');
  }

  /** `content`: the card's values; null when the user cancelled it. */
  function sendQuestionResponse(content: Record<string, unknown> | null) {
    const question = session.pendingQuestion;
    if (!question) return;
    closeByUser(question.requestId);
    const correlationId = parts.link.send(buildQuestionResponse(question, content && questionAnswers(question, content)) + CLAUDE_INPUT_EOL);
    if (correlationId) answeredPrompts.push({ correlationId, question, ...(content ? { draft: content } : {}) });
    else noteUndelivered('answer');
  }

  /** Claude asks to use a tool. */
  function permissionRequested(permReq: ClaudePermissionRequest) {
    // Replayed: probably answered long ago (see the link's `replaying`) — held, and raised only if
    // nothing after it settles it (raiseUnsettledReplayedPrompt).
    if (parts.link.replaying) { replayedPrompts.set(permReq.requestId, { permission: permReq }); return; }
    // A turn the user stopped: refuse rather than leave the CLI waiting on nobody.
    if (session.turnAbandoned) { answerPermission(permReq, { allow: false }); return; }
    const attached = permReq.tool === 'Read' && session.attachments.gave(permReq.input.file_path);
    const auto = attached || shouldAutoApprove(permReq, parts.controls.permissionMode);
    if (auto !== null) answerPermission(permReq, { allow: auto });
    else raise({ permission: permReq });
  }

  /** Claude asks a question. */
  function questionRequested(question: ClaudeQuestion) {
    if (parts.link.replaying) { replayedPrompts.set(question.requestId, { question }); return; }
    if (session.turnAbandoned) {
      parts.link.send(buildQuestionResponse(question, null) + CLAUDE_INPUT_EOL);
      return;
    }
    raise({ question });
  }

  /** The CLI withdrew a prompt — an interrupt voided it. Its dialog must not outlive it. */
  function withdraw(requestId: string) {
    replayedPrompts.delete(requestId);
    settleAnswered(requestId);
    session.settleAsk(requestId);
  }

  /** The turn is over: nothing it asked, in the replay or live, can be asked again. */
  function turnEnded() {
    replayedPrompts.clear();
    raisedFor.clear();
    settleAnswered();
  }

  return {
    permissionRequested,
    questionRequested,
    withdraw,
    turnEnded,
    callsEnded,
    raiseUnsettledReplayedPrompt,
    settleAnswered,
    sendPermissionResponse,
    sendQuestionResponse,
    askAgain,
    refusalOf,
    dismissPrompt
  };
}

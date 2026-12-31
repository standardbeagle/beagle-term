/**
 * Parsing and classification for Claude CLI stream-JSON messages, and the control protocol the
 * chat speaks back.
 *
 * Claude CLI with `--output-format stream-json` emits one JSON object per line. Spawned with
 * `--permission-prompt-tool stdio` (see `CLAUDE_STREAM_JSON_ARGS`) it also asks its HOST — this
 * chat — before using a tool, over the same stream, and takes an interrupt from it. The shapes,
 * verified against the real CLI (2.1.x):
 *
 *   CLI  → host  {"type":"control_request","request_id":R,"request":{"subtype":"can_use_tool",
 *                  "tool_name":"Write","input":{...},"description":"...","tool_use_id":"toolu_.."}}
 *   host → CLI   {"type":"control_response","response":{"subtype":"success","request_id":R,
 *                  "response":{"behavior":"allow","updatedInput":{...}}}}      (or behavior "deny")
 *   host → CLI   {"type":"control_request","request_id":I,"request":{"subtype":"interrupt"}}
 *   CLI  → host  {"type":"control_cancel_request","request_id":R}   (the prompt the interrupt voided)
 *                {"type":"control_response","response":{"subtype":"success","request_id":I,...}}
 *                ... then the turn's `result`.
 *
 * A question (`AskUserQuestion`) is a `can_use_tool` like any other; it is answered by allowing
 * it with `answers` added to its input.
 *
 * This replaced two invented shapes (`assistant:control_request`, `assistant:ask_user_question`)
 * that no CLI ever emitted: the CLI was never told a host would answer, so it denied every
 * prompt itself (`system/permission_denied`) and Stop had nothing to send.
 */

import { ownWords, type ElicitationField } from './acp-elicitation';

/** A permission request from Claude asking to use a tool. */
export interface ClaudePermissionRequest {
  tool: string;
  path?: string;
  description?: string;
  /** Of a command: what Claude says it is for. Claude's own words, shown beside the command and never instead of it. */
  purpose?: string;
  /** The CLI's control request id; the answer must name it. */
  requestId: string;
  /** The tool input as the CLI proposed it; an allow hands it back unchanged as `updatedInput`. */
  input: Record<string, unknown>;
  /** The tool call this prompt is about — how a replayed prompt is known to be settled. */
  toolUseId?: string;
  /**
   * What "always allow" grants, from the CLI's own `permission_suggestions` (the rule its terminal
   * UI offers as "don't ask again"), scoped to this session. Absent when the CLI suggested none.
   */
  sessionGrants?: ClaudePermissionUpdate[];
  /** The CLI offers to stop asking about edits for the rest of the session ({@link ACCEPT_EDITS}). */
  offersAcceptEdits?: boolean;
}

/** The user's answer to a permission request. `grants`: what it allows beyond this one use. `reason`: told to Claude. */
export type ClaudePermissionAnswer = { allow: true; grants?: ClaudePermissionUpdate[] } | { allow: false; reason?: string };

/** The tool Claude hands a finished plan over with. Its plan is always the user's to judge. */
export const EXIT_PLAN_MODE = 'ExitPlanMode';

/** A permission rule change the CLI applies with an allow (`updatedPermissions`). */
export interface ClaudePermissionUpdate {
  type: 'addRules' | 'addDirectories' | 'setMode';
  destination: 'session';
  mode?: 'acceptEdits' | 'default';
  behavior?: 'allow';
  rules?: { toolName: string; ruleContent?: string }[];
  directories?: string[];
}

/**
 * The CLI's suggestions turned into grants for THIS session only. The CLI suggests writing allow
 * rules to the project's `.claude/settings.local.json` (`localSettings`); a chat button must not
 * change files the user did not open, so every grant is re-scoped to `session` and ends with the
 * CLI. Only allow rules and directories are kept: a suggested mode change (`setMode`) is the
 * permission-mode picker's job, and a deny or ask rule is not "allow".
 */
export function sessionGrantsOf(raw: unknown): ClaudePermissionUpdate[] | undefined {
  if (!Array.isArray(raw)) return undefined;
  const grants: ClaudePermissionUpdate[] = [];
  for (const s of raw) {
    if (!isRecord(s)) continue;
    if (s.type === 'addRules' && s.behavior === 'allow' && Array.isArray(s.rules)) {
      const rules = s.rules
        .filter((r): r is Record<string, unknown> => isRecord(r) && typeof r.toolName === 'string' && r.toolName !== '')
        .map((r) => ({ toolName: r.toolName as string, ...(typeof r.ruleContent === 'string' ? { ruleContent: r.ruleContent } : {}) }));
      if (rules.length) grants.push({ type: 'addRules', behavior: 'allow', rules, destination: 'session' });
    } else if (s.type === 'addDirectories' && Array.isArray(s.directories)) {
      const directories = s.directories.filter((d): d is string => typeof d === 'string' && d !== '');
      if (directories.length) grants.push({ type: 'addDirectories', directories, destination: 'session' });
    }
  }
  return grants.length ? grants : undefined;
}

/** What an "always allow" covers, in words: `Bash(touch x)`, `Edit`, `files in /repo`. */
export function describeGrants(grants: ClaudePermissionUpdate[]): string {
  const parts: string[] = [];
  for (const g of grants) {
    for (const r of g.rules ?? []) parts.push(r.ruleContent ? `${r.toolName}(${r.ruleContent})` : r.toolName);
    for (const d of g.directories ?? []) parts.push(`files in ${d}`);
  }
  return parts.join(', ');
}

/** Claude changes files without asking from here on, and asks about everything else as before. */
export const ACCEPT_EDITS: ClaudePermissionUpdate[] = [{ type: 'setMode', mode: 'acceptEdits', destination: 'session' }];
/** Claude asks before each change of a file. */
export const ASK_EACH_EDIT: ClaudePermissionUpdate[] = [{ type: 'setMode', mode: 'default', destination: 'session' }];
/**
 * What {@link ACCEPT_EDITS} allows. Seen with 2.1.358: in that mode mkdir, touch, cp, rm, rmdir, sed and `>` run in the
 * working folder without a question too, so "edits" alone would say less than is granted.
 */
export const ACCEPT_EDITS_SCOPE = 'Claude creates, changes and deletes files in its working folder and any folder added to it without asking, also with commands such as rm and sed, until this session ends or you change the mode';

/** What the card of a plan, a command or a change draws in its own way. */
const DRAWN = {
  plan: ['plan', 'planFilePath'],
  command: ['command'],
  change: ['file_path', 'notebook_path', 'old_string', 'new_string', 'replace_all', 'edits', 'content', 'cell_id', 'cell_type', 'edit_mode', 'new_source']
};

/** The rest of what Claude calls the tool with: an approval covers it too, so it is shown. `risky`: it lifts a protection. */
export function restOfInput(request: ClaudePermissionRequest, drawnAs?: keyof typeof DRAWN): { name: string; value: string; risky: boolean }[] {
  const drawn = new Set<string>(drawnAs ? DRAWN[drawnAs] : []);
  return Object.entries(request.input)
    .filter(([name, value]) => !drawn.has(name) && value !== undefined && value !== request.path && value !== request.purpose)
    .map(([name, value]) => ({
      name, value: typeof value === 'string' ? value : JSON.stringify(value, null, 1),
      risky: name === 'dangerouslyDisableSandbox' && value !== false
    }));
}

/** What allowing the request's {@link ClaudePermissionRequest.sessionGrants} covers, in words that are never narrower than the rule. */
export function grantScope(request: Pick<ClaudePermissionRequest, 'sessionGrants' | 'input'>): string {
  const parts = (request.sessionGrants ?? []).flatMap((g) => [
    ...(g.rules ?? []).map((r) => ruleScope(r, request.input.command)),
    ...(g.directories ?? []).map((d) => `${d} as a folder Claude works in`)
  ]);
  return parts.length ? `${parts.join(', and ')}, until this session ends` : '';
}

function ruleScope({ toolName, ruleContent }: { toolName: string; ruleContent?: string }, command: unknown): string {
  if (!ruleContent) return `every use of ${toolName}`;
  const beginning = typeof command === 'string' ? /^([^*]+)(?: |:)\*$/.exec(ruleContent)?.[1] : undefined;
  if (beginning) return `every command that begins with “${beginning}”`;
  if (ruleContent === command && !ruleContent.includes('*')) return `“${ruleContent}”`;
  // Any other rule is the CLI's to read: as it is written.
  return `what Claude's rule ${toolName}(${ruleContent}) matches`;
}

/** One question of an `AskUserQuestion` call. */
export interface ClaudeQuestionItem {
  /** Its text: the key of its answer in the `answers` the CLI reads. */
  question: string;
  /** The CLI's one- or two-word name for it. */
  header?: string;
  options: { label: string; description?: string }[];
  multiSelect: boolean;
}

/** A question from Claude asking the user for input (the `AskUserQuestion` tool): one call, one or more questions. */
export interface ClaudeQuestion {
  /** Every question text, in order. */
  question: string;
  requestId: string;
  input: Record<string, unknown>;
  /** Empty when the call names none: it is then answered with text ({@link questionFields}). */
  questions: ClaudeQuestionItem[];
  toolUseId?: string;
}

/** Permission auto-approve modes. */
export type ClaudePermissionMode = 'default' | 'acceptEdits' | 'dangerously-skip' | 'plan';

/** The tool the CLI asks its questions through; answered, not approved. */
const ASK_USER_QUESTION = 'AskUserQuestion';

const NO_QUESTION_TEXT = 'Claude is asking for your input.';

function questionItems(input: Record<string, unknown>): ClaudeQuestionItem[] {
  return (Array.isArray(input.questions) ? input.questions : []).filter(isRecord).flatMap((q) => {
    const question = str(q.question);
    if (!question) return [];
    const header = str(q.header);
    const options = (Array.isArray(q.options) ? q.options : []).filter(isRecord).flatMap((o) => {
      const label = str(o.label);
      const description = str(o.description);
      return label ? [{ label, ...(description ? { description } : {}) }] : [];
    });
    return [{ question, ...(header ? { header } : {}), options, multiSelect: q.multiSelect === true }];
  });
}

/**
 * The card's fields for a question call, one for each question: its options and a place for own words, or text alone
 * when it has no options. Keyed by position (`q0`, `q0_other`): two questions can share a header.
 */
export function questionFields(question: Pick<ClaudeQuestion, 'questions'>): ElicitationField[] {
  const items = question.questions.length ? question.questions : [{ question: NO_QUESTION_TEXT, options: [], multiSelect: false }];
  return items.map((q: ClaudeQuestionItem, i): ElicitationField => {
    const key = `q${i}`;
    const base = { key, title: q.header ?? (items.length > 1 ? `Question ${i + 1}` : 'Question'), description: q.question, required: true };
    if (q.options.length === 0) return { kind: 'text', ...base, secret: false, multiline: true };
    const choices = q.options.map((o) => ({ value: o.label, label: o.label, description: o.description }));
    return { kind: q.multiSelect ? 'multi' : 'choice', ...base, choices, ownWordsKey: `${key}_other` };
  });
}

/**
 * The filled-in card as the `answers` the CLI reads: question text → answer. Several choices are joined with commas, in
 * the order the options stand, own words last (as the CLI's own dialog does it); a single choice gives way to own words.
 */
export function questionAnswers(question: Pick<ClaudeQuestion, 'questions'>, content: Record<string, unknown>): Record<string, string> {
  const answers: Record<string, string> = {};
  questionFields(question).forEach((field, i) => {
    const own = ownWords(field, content);
    const value = content[field.key];
    const answer = field.kind === 'multi'
      ? [...field.choices.map((c) => c.value).filter((v) => Array.isArray(value) && value.includes(v)), ...(own ? [own] : [])].join(', ')
      : own || (typeof value === 'string' ? value.trim() : '');
    if (answer) answers[question.questions[i]?.question ?? 'answer'] = answer;
  });
  return answers;
}

function controlRequestOf(msg: Record<string, unknown>): { requestId: string; request: Record<string, unknown> } | null {
  if (msg.type !== 'control_request') return null;
  if (typeof msg.request_id !== 'string' || !msg.request_id || !isRecord(msg.request)) return null;
  return { requestId: msg.request_id, request: msg.request };
}

/**
 * The tool permission the CLI is asking for, or null when the message is not one (including a
 * question, which {@link parseUserQuestion} takes).
 */
export function parsePermissionRequest(msg: Record<string, unknown>): ClaudePermissionRequest | null {
  const control = controlRequestOf(msg);
  if (!control || control.request.subtype !== 'can_use_tool') return null;
  const tool = typeof control.request.tool_name === 'string' ? control.request.tool_name : '';
  if (!tool || tool === ASK_USER_QUESTION) return null;

  const input = isRecord(control.request.input) ? control.request.input : {};
  const path = [input.file_path, input.notebook_path, input.path].find((p) => typeof p === 'string') as string | undefined;
  // What the user is approving: a command line for Bash, else the CLI's own one-line summary.
  const description = typeof input.command === 'string'
    ? input.command
    : typeof control.request.description === 'string' ? control.request.description : undefined;
  const purpose = typeof input.command === 'string' ? str(input.description) ?? str(control.request.description) : undefined;
  const suggestions = control.request.permission_suggestions;
  const offersAcceptEdits = EDIT_TOOLS.has(tool) && Array.isArray(suggestions)
    && suggestions.some((s) => isRecord(s) && s.type === 'setMode' && s.mode === 'acceptEdits');
  return {
    tool,
    path,
    description,
    ...(purpose ? { purpose } : {}),
    ...(offersAcceptEdits ? { offersAcceptEdits } : {}),
    requestId: control.requestId,
    input,
    toolUseId: typeof control.request.tool_use_id === 'string' ? control.request.tool_use_id : undefined,
    ...(sessionGrantsOf(control.request.permission_suggestions) ? { sessionGrants: sessionGrantsOf(control.request.permission_suggestions) } : {}),
  };
}

/** The question the CLI is asking the user (`AskUserQuestion`), or null. */
export function parseUserQuestion(msg: Record<string, unknown>): ClaudeQuestion | null {
  const control = controlRequestOf(msg);
  if (!control || control.request.subtype !== 'can_use_tool') return null;
  if (control.request.tool_name !== ASK_USER_QUESTION) return null;

  const input = isRecord(control.request.input) ? control.request.input : {};
  const questions = questionItems(input);
  return {
    question: questions.length > 0 ? questions.map((q) => q.question).join('\n\n') : NO_QUESTION_TEXT,
    requestId: control.requestId,
    input,
    questions,
    toolUseId: typeof control.request.tool_use_id === 'string' ? control.request.tool_use_id : undefined,
  };
}

/* -------------------------------------------------------------------------- */
/* Stream message schema (discriminated union)                                */
/* -------------------------------------------------------------------------- */

/**
 * A single content block inside an assistant message (`text`, `tool_use`, or
 * any future/unknown block). Fields are optional because the runtime schema is
 * untrusted — we only rely on `type` to discriminate and read the rest defensively.
 */
export interface ClaudeContentBlock {
  type: string;
  text?: string;
  name?: string;
  input?: string | object;
  /** A tool_use block's id — the same call is re-sent as the record streams. */
  id?: string;
  /** What a `thinking` block says; empty where the model keeps it to itself. */
  thinking?: string;
}

/** Token counts as the CLI reports them (an assistant record's, or a turn's on `result`). */
export interface ClaudeUsage {
  input_tokens?: number;
  output_tokens?: number;
  cache_read_input_tokens?: number;
  cache_creation_input_tokens?: number;
}

/** Body of an `assistant` stream message. */
export interface ClaudeAssistantBody {
  /**
   * Which message the record belongs to. The CLI sends a message block by block, a record for each: records under one
   * id are parts of one message, and another id is the next message (measured with 2.1.358).
   */
  id?: string;
  content: ClaudeContentBlock[];
  /** `null` on what the CLI streams, the last record of a turn included; the turn's `result` is what ends it. */
  stop_reason?: string | null;
  /** The record's model call: its input side is how full the context window is right now. */
  usage?: ClaudeUsage;
  model?: string;
}

export interface ClaudeSystemMessage {
  type: 'system';
  subtype?: string;
  model?: string;
  /** The CLI's own conversation id (`session_id` on the init message); `--resume` takes it. */
  sessionId?: string;
  /** The CLI's permission mode, on `init` and on every `status` that reports a change. */
  permissionMode?: string;
  /** A `status` message's state: `compacting` while the CLI compacts, null once it is done. */
  status?: string | null;
  /** A `compact_boundary`'s `compact_metadata` (`trigger`, `pre_tokens`), as sent. */
  compactMetadata?: unknown;
  /** What the daemon says in a line of its own ({@link OUTPUT_MISSING_SUBTYPE}). */
  detail?: string;
}

export interface ClaudeAssistantMessage {
  type: 'assistant';
  message: ClaudeAssistantBody | null;
  /** The call that started the subagent which wrote it (`parent_tool_use_id`): its words are not this conversation's. */
  parentToolUseId?: string;
  /** The user stopped it here. */
  aborted?: true;
  /** How long a `thinking` block took. */
  thinkingMs?: number;
  /** When the CLI wrote the record, epoch ms: true also when it is replayed. */
  at?: number;
}

/**
 * A piece of an answer that is still being written (`stream_event`, with `--include-partial-messages`). The daemon passes
 * these on and keeps none; the `assistant` record that follows says the whole block again.
 */
export interface ClaudePartialMessage {
  type: 'partial';
  piece:
    | { kind: 'message'; id: string }
    | { kind: 'block'; block: 'text' | 'thinking' | 'other' }
    | { kind: 'text'; text: string };
}

/** What the CLI reports on a task it runs for a tool call: a subagent, or a command left running. */
export interface ClaudeTaskMessage {
  type: 'task';
  toolUseId: string;
  state: 'running' | 'done' | 'failed' | 'interrupted';
  /** It goes on after the call that started it has its result. */
  background?: true;
  /** What it does now, in the CLI's words. */
  doing?: string;
  /** What it reported when it was done. */
  report?: string;
  at?: number;
}

/** What a tool call came to. */
export interface ClaudeToolResult {
  id: string;
  text: string;
  failed?: true;
  /** The CLI's own account of it (`tool_use_result`), as sent. */
  detail?: Record<string, unknown>;
}

/** The CLI asks permission to use a tool. */
export interface ClaudePermissionRequestMessage {
  type: 'permission_request';
  request: ClaudePermissionRequest;
}

/** The CLI asks the user a question. */
export interface ClaudeQuestionRequestMessage {
  type: 'question_request';
  question: ClaudeQuestion;
}

/** A control request this chat does not implement; it must be refused, or the CLI waits on it. */
export interface ClaudeUnsupportedControlRequestMessage {
  type: 'control_request_unsupported';
  requestId: string;
  subtype: string;
}

/** The CLI withdrew a prompt (an interrupt voided it): its dialog must go. */
export interface ClaudeControlCancelMessage {
  type: 'control_cancel';
  requestId: string;
}

/** The CLI's answer to a control request this chat sent (an interrupt, a setting, `initialize`). */
export interface ClaudeControlResponseMessage {
  type: 'control_response';
  requestId: string;
  ok: boolean;
  error?: string;
  /** The success payload, when the request has one (`initialize`, `set_model`, `get_settings`). */
  response?: Record<string, unknown>;
}

/** A `user` record: the CLI echoing a turn's tool results (and an interrupt's notice). */
export interface ClaudeUserMessage {
  type: 'user';
  /** The tool calls this record settles — a replayed prompt for one of these was answered. */
  toolResults: ClaudeToolResult[];
  at?: number;
  /** The CLI's notice that the user stopped the turn; its `result` follows. */
  interrupted?: true;
  /** That notice stands in an earlier conversation, where no `result` follows. */
  seeded?: true;
  /**
   * The user's own prompt, on a line of the daemon's (`beagleterm_seed`): each one it gave the CLI, and those of a
   * terminal's conversation that opened as a chat. The CLI's own `user` lines never carry it: they echo tool results only.
   */
  seededText?: string;
}

/** Why a turn ended without finishing. */
export interface ClaudeTurnFailure {
  /** The CLI's words, or its name for the error; empty when it gave neither. */
  reason: string;
  /** The user stopped the turn: the CLI reports that as an error too. */
  stopped: boolean;
}

export interface ClaudeResultMessage {
  type: 'result';
  /** Set when the turn failed (`is_error`). */
  failure?: ClaudeTurnFailure;
  total_cost_usd?: number;
  usage?: ClaudeUsage;
  /** The turn's wall time, as the CLI measured it (real even when the record is replayed). */
  duration_ms?: number;
  /** The largest context window among the models the turn used (`modelUsage[*].contextWindow`). */
  contextWindow?: number;
}

/**
 * The CLI's report on a subscription rate-limit window (`rate_limit_event`). Fields as the CLI
 * names them; any may be missing, so the strip shows only what came.
 */
export interface ClaudeRateLimitMessage {
  type: 'rate_limit';
  /** five_hour, seven_day, seven_day_opus, ... */
  rateLimitType?: string;
  /** allowed, allowed_warning, rejected. */
  status?: string;
  /** Epoch ms. */
  resetsAt?: number;
  /** 0..1, how much of the window is used. */
  utilization?: number;
}

/** The host's note in the stream that a permission or a question was answered, in whichever window. */
export interface ClaudeAnswerMessage {
  type: 'answer';
  requestId: string;
}

/** Anything malformed or of an unrecognized `type` — handled, never thrown. */
export interface ClaudeUnknownMessage {
  type: 'unknown';
  raw: unknown;
}

/**
 * The Claude CLI `--output-format stream-json` message schema, discriminated by
 * `type`. `classifyClaudeMessage` narrows an untrusted payload into exactly one
 * of these variants so callers can `switch` without `any`.
 */
export type ClaudeStreamMessage =
  | ClaudeSystemMessage
  | ClaudeAssistantMessage
  | ClaudePartialMessage
  | ClaudeTaskMessage
  | ClaudePermissionRequestMessage
  | ClaudeQuestionRequestMessage
  | ClaudeUnsupportedControlRequestMessage
  | ClaudeControlCancelMessage
  | ClaudeControlResponseMessage
  | ClaudeUserMessage
  | ClaudeResultMessage
  | ClaudeRateLimitMessage
  | ClaudeAnswerMessage
  | ClaudeUnknownMessage;

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

function toContentBlock(raw: unknown): ClaudeContentBlock {
  const c = isRecord(raw) ? raw : {};
  const input = typeof c.input === 'string' || isRecord(c.input) ? (c.input as string | object) : undefined;
  return {
    type: typeof c.type === 'string' ? c.type : '',
    text: typeof c.text === 'string' ? c.text : undefined,
    name: typeof c.name === 'string' ? c.name : undefined,
    input,
    ...(typeof c.id === 'string' ? { id: c.id } : {}),
    ...(typeof c.thinking === 'string' ? { thinking: c.thinking } : {}),
  };
}

/** A tool result's content: text, or a list whose texts are read and whose pictures are named. */
function resultText(raw: unknown): string {
  if (typeof raw === 'string') return raw;
  if (!Array.isArray(raw)) return '';
  return raw.filter(isRecord).flatMap((c) => {
    if (typeof c.text === 'string') return [c.text];
    if (c.type === 'tool_reference') return str(c.tool_name) ? [c.tool_name as string] : [];
    return c.type === 'image' ? ['(picture)'] : [];
  }).join('\n');
}

function parsePartial(event: unknown): ClaudePartialMessage | null {
  if (!isRecord(event)) return null;
  switch (event.type) {
    case 'message_start': {
      const id = isRecord(event.message) ? str(event.message.id) : undefined;
      return id ? { type: 'partial', piece: { kind: 'message', id } } : null;
    }
    case 'content_block_start': {
      const kind = isRecord(event.content_block) ? event.content_block.type : undefined;
      return { type: 'partial', piece: { kind: 'block', block: kind === 'text' || kind === 'thinking' ? kind : 'other' } };
    }
    case 'content_block_delta': {
      const delta = isRecord(event.delta) ? event.delta : {};
      const text = delta.type === 'text_delta' ? str(delta.text) : delta.type === 'thinking_delta' ? str(delta.thinking) : undefined;
      return text ? { type: 'partial', piece: { kind: 'text', text } } : null;
    }
    default: return null;
  }
}

function parseTask(raw: Record<string, unknown>): ClaudeTaskMessage | null {
  const toolUseId = str(raw.tool_use_id);
  if (!toolUseId) return null;
  const at = toEpochMs(raw.timestamp ?? raw.written_at);
  const base = { type: 'task' as const, toolUseId, ...(at !== undefined ? { at } : {}) };
  switch (raw.subtype) {
    case 'task_started': return { ...base, state: 'running', ...(raw.is_backgrounded === true ? { background: true } : {}) };
    case 'task_progress': return { ...base, state: 'running', ...(str(raw.description) ? { doing: str(raw.description) } : {}) };
    case 'task_notification': return {
      ...base,
      state: raw.status === 'completed' ? 'done' : raw.status === 'failed' ? 'failed' : 'interrupted',
      ...(str(raw.summary) ? { report: str(raw.summary) } : {}),
    };
    default: return null;
  }
}

function parseAssistantBody(raw: unknown): ClaudeAssistantBody | null {
  if (!isRecord(raw)) return null;
  const content = Array.isArray(raw.content) ? raw.content.map(toContentBlock) : [];
  const sr = raw.stop_reason;
  const stop_reason = typeof sr === 'string' ? sr : sr === null ? null : undefined;
  const usage = parseUsage(raw.usage);
  return {
    ...(str(raw.id) ? { id: str(raw.id) } : {}),
    content,
    stop_reason,
    ...(usage ? { usage } : {}),
    // `<synthetic>` is the CLI's name for a message it wrote itself (a refused call): no model.
    ...(typeof raw.model === 'string' && !raw.model.startsWith('<') ? { model: raw.model } : {}),
  };
}

const num = (v: unknown): number | undefined => (typeof v === 'number' && Number.isFinite(v) ? v : undefined);

function parseUsage(raw: unknown): ClaudeUsage | undefined {
  if (!isRecord(raw)) return undefined;
  const u: ClaudeUsage = {
    input_tokens: num(raw.input_tokens),
    output_tokens: num(raw.output_tokens),
  };
  const cr = num(raw.cache_read_input_tokens);
  const cw = num(raw.cache_creation_input_tokens);
  if (cr !== undefined) u.cache_read_input_tokens = cr;
  if (cw !== undefined) u.cache_creation_input_tokens = cw;
  return u;
}

/**
 * A `result`'s failure. `is_error` decides, not `subtype`: a call the API refused is an error of subtype `success`.
 * Lines the CLI writes for its own developers (`[ede_diagnostic]`) are no reason to show anyone.
 */
function parseTurnFailure(raw: Record<string, unknown>): ClaudeTurnFailure | undefined {
  if (raw.is_error !== true) return undefined;
  const errors = (Array.isArray(raw.errors) ? raw.errors : [])
    .filter((e): e is string => typeof e === 'string' && !e.startsWith('[ede_diagnostic]'));
  const subtype = str(raw.subtype);
  const reason = (str(raw.result) ?? errors.join('\n')).trim() || (subtype && subtype !== 'success' ? subtype.replace(/_/g, ' ') : '');
  return {
    reason,
    stopped: str(raw.terminal_reason)?.startsWith('aborted') === true,
  };
}

function maxContextWindow(raw: unknown): number | undefined {
  if (!isRecord(raw)) return undefined;
  let max: number | undefined;
  for (const m of Object.values(raw)) {
    const w = isRecord(m) ? num(m.contextWindow) : undefined;
    if (w !== undefined && (max === undefined || w > max)) max = w;
  }
  return max;
}

/** Seconds or milliseconds since the epoch, or an ISO string → epoch ms. */
function toEpochMs(v: unknown): number | undefined {
  if (typeof v === 'number' && Number.isFinite(v)) return v < 1e12 ? v * 1000 : v;
  if (typeof v === 'string') { const t = Date.parse(v); return Number.isNaN(t) ? undefined : t; }
  return undefined;
}

function parseRateLimit(raw: Record<string, unknown>): ClaudeRateLimitMessage {
  const info = isRecord(raw.rate_limit_info) ? raw.rate_limit_info : raw;
  const str = (v: unknown) => (typeof v === 'string' ? v : undefined);
  const msg: ClaudeRateLimitMessage = { type: 'rate_limit' };
  const kind = str(info.rateLimitType) ?? str(info.rate_limit_type);
  const status = str(info.status);
  const resetsAt = toEpochMs(info.resetsAt ?? info.resets_at);
  const utilization = num(info.utilization);
  if (kind) msg.rateLimitType = kind;
  if (status) msg.status = status;
  if (resetsAt !== undefined) msg.resetsAt = resetsAt;
  if (utilization !== undefined) msg.utilization = utilization;
  return msg;
}

/**
 * Validates and classifies an untrusted parsed stream-JSON object into a typed
 * {@link ClaudeStreamMessage}. Never throws: any malformed payload (non-object,
 * missing/unknown `type`, wrong-shaped fields) becomes `{ type: 'unknown', raw }`,
 * preserving the runtime tolerance of the previous `any`-based dispatch.
 */
export function classifyClaudeMessage(raw: unknown): ClaudeStreamMessage {
  if (!isRecord(raw)) return { type: 'unknown', raw };

  switch (raw.type) {
    case 'stream_event':
      // A subagent's pieces are not this conversation's text.
      return (str(raw.parent_tool_use_id) ? null : parsePartial(raw.event)) ?? { type: 'unknown', raw };
    case 'system': {
      const task = parseTask(raw);
      if (task) return task;
      return {
        type: 'system',
        subtype: typeof raw.subtype === 'string' ? raw.subtype : undefined,
        model: typeof raw.model === 'string' ? raw.model : undefined,
        ...(typeof raw.session_id === 'string' ? { sessionId: raw.session_id } : {}),
        ...(typeof raw.permissionMode === 'string' ? { permissionMode: raw.permissionMode } : {}),
        ...('status' in raw && (typeof raw.status === 'string' || raw.status === null) ? { status: raw.status as string | null } : {}),
        ...(typeof raw.detail === 'string' ? { detail: raw.detail } : {}),
        ...(raw.compact_metadata !== undefined ? { compactMetadata: raw.compact_metadata } : {}),
      };
    }
    case 'assistant': {
      const parentToolUseId = str(raw.parent_tool_use_id);
      const at = toEpochMs(raw.timestamp);
      const thinkingMs = num(raw.thinking_duration_ms);
      return {
        type: 'assistant',
        message: parseAssistantBody(raw.message),
        ...(parentToolUseId ? { parentToolUseId } : {}),
        ...(raw.aborted === true ? { aborted: true } : {}),
        ...(thinkingMs !== undefined ? { thinkingMs } : {}),
        ...(at !== undefined ? { at } : {}),
      };
    }
    case 'control_request': {
      const question = parseUserQuestion(raw);
      if (question) return { type: 'question_request', question };
      const request = parsePermissionRequest(raw);
      if (request) return { type: 'permission_request', request };
      const control = controlRequestOf(raw);
      if (!control) return { type: 'unknown', raw };
      return {
        type: 'control_request_unsupported',
        requestId: control.requestId,
        subtype: typeof control.request.subtype === 'string' ? control.request.subtype : '',
      };
    }
    case 'control_cancel_request':
      return typeof raw.request_id === 'string' && raw.request_id
        ? { type: 'control_cancel', requestId: raw.request_id }
        : { type: 'unknown', raw };
    case 'control_response': {
      const response = isRecord(raw.response) ? raw.response : null;
      if (!response || typeof response.request_id !== 'string') return { type: 'unknown', raw };
      return {
        type: 'control_response',
        requestId: response.request_id,
        ok: response.subtype === 'success',
        ...(typeof response.error === 'string' ? { error: response.error } : {}),
        ...(isRecord(response.response) ? { response: response.response } : {}),
      };
    }
    case 'user': {
      const body = isRecord(raw.message) ? raw.message : null;
      const content = body && Array.isArray(body.content) ? body.content : [];
      const results = content.filter((c): c is Record<string, unknown> => isRecord(c) && c.type === 'tool_result' && !!str(c.tool_use_id));
      // The CLI's own account names no call, so it is read only where there is one it can be about.
      const detail = results.length === 1 && isRecord(raw.tool_use_result) ? raw.tool_use_result : undefined;
      const toolResults = results.map((c): ClaudeToolResult => ({
        id: c.tool_use_id as string,
        text: resultText(c.content),
        ...(c.is_error === true ? { failed: true } : {}),
        ...(detail ? { detail } : {}),
      }));
      const at = toEpochMs(raw.timestamp);
      const when = at !== undefined ? { at } : {};
      const interrupted = content.some((c) => isRecord(c) && c.type === 'text' && str(c.text)?.startsWith('[Request interrupted by user'));
      if (raw.beagleterm_seed === true && toolResults.length === 0 && !interrupted) {
        const text = typeof body?.content === 'string' ? body.content
          : content.filter((c): c is Record<string, unknown> => isRecord(c) && c.type === 'text' && typeof c.text === 'string')
            .map((c) => c.text as string).join('\n');
        if (text.trim()) return { type: 'user', toolResults, seededText: text, ...when };
      }
      return { type: 'user', toolResults, ...(interrupted ? { interrupted: true, ...(raw.beagleterm_seed === true ? { seeded: true } : {}) } : {}), ...when };
    }
    case 'result': {
      const failure = parseTurnFailure(raw);
      return {
        type: 'result',
        ...(failure ? { failure } : {}),
        total_cost_usd: typeof raw.total_cost_usd === 'number' ? raw.total_cost_usd : undefined,
        usage: parseUsage(raw.usage),
        ...(num(raw.duration_ms) !== undefined ? { duration_ms: num(raw.duration_ms) } : {}),
        ...(maxContextWindow(raw.modelUsage) !== undefined ? { contextWindow: maxContextWindow(raw.modelUsage) } : {}),
      };
    }
    case 'beagleterm_answer':
      return str(raw.request_id) ? { type: 'answer', requestId: raw.request_id as string } : { type: 'unknown', raw };
    case 'rate_limit_event':
      return parseRateLimit(raw);
    default:
      return { type: 'unknown', raw };
  }
}

/** Tools that are auto-approved in acceptEdits mode. */
const EDIT_TOOLS = new Set(['Edit', 'Write', 'MultiEdit', 'NotebookEdit']);

/**
 * Determines whether a permission request should be auto-approved
 * based on the current mode.
 *
 * - `dangerously-skip`: auto-approve everything
 * - `acceptEdits`: auto-approve the tools that change files, prompt for others
 * - `plan`: deny everything (Claude operates in read-only mode)
 * - `default`: always prompt the user
 *
 * A finished plan is judged by the user in every mode but `plan`, whose answer is no.
 */
export function shouldAutoApprove(
  request: ClaudePermissionRequest,
  mode: ClaudePermissionMode,
): boolean | null {
  switch (mode) {
    case 'dangerously-skip':
      return request.tool === EXIT_PLAN_MODE ? null : true;
    case 'plan':
      return false;
    case 'acceptEdits':
      return EDIT_TOOLS.has(request.tool) ? true : null;
    case 'default':
      return null;
  }
}

/**
 * Detects the permission mode from Claude CLI args.
 *
 * Checks for `--dangerously-skip-permissions`, `--allowedTools` (acceptEdits heuristic),
 * and `--plan` flags. Falls back to `'default'`.
 */
export function detectPermissionMode(args: string[]): ClaudePermissionMode {
  for (let i = 0; i < args.length; i++) {
    const arg = args[i];
    if (arg === '--dangerously-skip-permissions') return 'dangerously-skip';
    if (arg === '--plan') return 'plan';
    // The CLI's own spelling. Its other modes (default, manual, auto, dontAsk) decide for
    // themselves what to ask; whatever they do ask reaches the user.
    if (arg === '--permission-mode') {
      switch (args[i + 1]) {
        case 'bypassPermissions': return 'dangerously-skip';
        case 'plan': return 'plan';
        case 'acceptEdits': return 'acceptEdits';
      }
    }
  }
  if (args.includes('--allowedTools')) return 'acceptEdits';
  return 'default';
}

function controlSuccess(requestId: string, response: Record<string, unknown>): string {
  return JSON.stringify({ type: 'control_response', response: { subtype: 'success', request_id: requestId, response } });
}

const DENIED = 'The user denied this tool use';
const DISMISSED = 'The user dismissed the question without answering.';

/**
 * The answer to a tool permission prompt. An allow hands the CLI's proposed input back unchanged
 * (`updatedInput` is required); a deny carries the reason the model is shown.
 */
export function buildPermissionResponse(request: Pick<ClaudePermissionRequest, 'requestId' | 'input'>, answer: ClaudePermissionAnswer): string {
  if (!answer.allow) {
    const reason = answer.reason?.trim();
    return controlSuccess(request.requestId, { behavior: 'deny', message: reason ? `${DENIED}, and says: ${reason}` : `${DENIED}.` });
  }
  return controlSuccess(request.requestId, {
    behavior: 'allow', updatedInput: request.input, ...(answer.grants?.length ? { updatedPermissions: answer.grants } : {})
  });
}

/**
 * Whether a failed call's result is the user's own no, as this chat words it ({@link buildPermissionResponse}), with the
 * reason that was given. The CLI hands the words back as the call's result, so a replay and another window know it too.
 */
export function denialOf(result: string): { reason: string } | null {
  if (result === `${DENIED}.` || result === DISMISSED) return { reason: '' };
  const says = `${DENIED}, and says: `;
  return result.startsWith(says) ? { reason: result.slice(says.length) } : null;
}

/**
 * The answer to a question. Answered: the question tool is allowed with `answers`
 * ({@link questionAnswers}) added to its input. Dismissed (null): denied, so the CLI is not left
 * waiting on a dialog the user closed.
 */
export function buildQuestionResponse(
  question: Pick<ClaudeQuestion, 'requestId' | 'input'>,
  answers: Record<string, string> | null,
): string {
  if (!answers) {
    return controlSuccess(question.requestId, { behavior: 'deny', message: DISMISSED });
  }
  return controlSuccess(question.requestId, {
    behavior: 'allow',
    updatedInput: { ...question.input, answers },
  });
}

/** Asks the CLI to stop its running turn; it answers, voids any open prompt, then ends the turn. */
export function buildInterruptRequest(requestId: string): string {
  return JSON.stringify({ type: 'control_request', request_id: requestId, request: { subtype: 'interrupt' } });
}

/** Refuses a control request this chat does not implement, so the CLI does not wait on it. */
export function buildControlErrorResponse(requestId: string, error: string): string {
  return JSON.stringify({ type: 'control_response', response: { subtype: 'error', request_id: requestId, error } });
}

// --- session controls ---------------------------------------------------------------------------
//
// The CLI answers these on the same stream (verified against 2.1.331):
//
//   initialize                          → { commands, models, current_permission_mode, ... }
//   set_model {model}                   → { model: <resolved id> }   (takes a `models[].value`)
//   set_permission_mode {mode}          → { mode }, then a `system/status` carrying permissionMode
//   apply_flag_settings {settings:{effortLevel}}  — null clears it. An unknown level is ACCEPTED
//                                         silently, so only a model's own levels may be offered.
//   get_settings                        → { effective: { effortLevel? } }
//
// Everything offered comes from the CLI's own answer, never from a list kept here — except the
// permission modes, which `initialize` does not list. The CLI refuses an unknown one by name.

/** A command the CLI runs when a prompt starts with `/name`. */
export interface ClaudeCommand {
  name: string;
  description?: string;
  argumentHint?: string;
}

/** A model the CLI offers, and the effort levels it takes. */
export interface ClaudeModelChoice {
  /** What `set_model` takes (`default`, `opus`, a full id). */
  value: string;
  /** The model id it runs as — what `system/init` reports. */
  resolvedModel?: string;
  displayName: string;
  description?: string;
  effortLevels: string[];
  supportsAutoMode: boolean;
}

export interface ClaudeSessionControls {
  commands: ClaudeCommand[];
  models: ClaudeModelChoice[];
  permissionMode?: string;
}

/** The CLI's permission modes, in the order a picker lists them. */
export const CLAUDE_PERMISSION_MODES: readonly { value: string; label: string; needsAutoMode?: boolean }[] = [
  { value: 'default', label: 'Ask' },
  { value: 'acceptEdits', label: 'Accept edits' },
  { value: 'plan', label: 'Plan' },
  { value: 'auto', label: 'Auto', needsAutoMode: true },
  { value: 'dontAsk', label: "Don't ask" },
  { value: 'bypassPermissions', label: 'Bypass' },
];

const str = (v: unknown): string | undefined => (typeof v === 'string' && v ? v : undefined);

/** Reads `initialize`'s answer. Null when it is not one (no command or model list). */
export function parseInitializeResponse(raw: Record<string, unknown> | undefined): ClaudeSessionControls | null {
  if (!raw || (!Array.isArray(raw.commands) && !Array.isArray(raw.models))) return null;
  const commands: ClaudeCommand[] = (Array.isArray(raw.commands) ? raw.commands : [])
    .filter(isRecord)
    .flatMap((c) => {
      const name = str(c.name);
      return name ? [{ name, description: str(c.description), argumentHint: str(c.argumentHint) }] : [];
    });
  const models: ClaudeModelChoice[] = (Array.isArray(raw.models) ? raw.models : [])
    .filter(isRecord)
    .flatMap((m) => {
      const value = str(m.value);
      if (!value) return [];
      return [{
        value,
        resolvedModel: str(m.resolvedModel),
        displayName: str(m.displayName) ?? value,
        description: str(m.description),
        effortLevels: Array.isArray(m.supportedEffortLevels) && m.supportsEffort !== false
          ? m.supportedEffortLevels.filter((l): l is string => typeof l === 'string')
          : [],
        supportsAutoMode: m.supportsAutoMode === true,
      }];
    });
  return { commands, models, permissionMode: str(raw.current_permission_mode) };
}

/** The effective effort level in `get_settings`' answer, or null when none is set. */
export function parseEffortSetting(raw: Record<string, unknown> | undefined): string | null {
  const effective = raw && isRecord(raw.effective) ? raw.effective : null;
  return effective ? str(effective.effortLevel) ?? null : null;
}

/**
 * The picker entry the CLI's running model is: a remembered choice when it still resolves to that
 * model, else the first entry that does (`default` and `opus` can name the same model).
 */
export function currentModelChoice(models: readonly ClaudeModelChoice[], runningModel: string | undefined,
  chosen: string | null): ClaudeModelChoice | null {
  const byChoice = chosen ? models.find((m) => m.value === chosen) : undefined;
  if (byChoice && (!runningModel || byChoice.resolvedModel === runningModel || byChoice.value === runningModel)) return byChoice;
  if (!runningModel) return byChoice ?? null;
  return models.find((m) => m.resolvedModel === runningModel || m.value === runningModel) ?? null;
}

/**
 * The local auto-answer mode a CLI permission mode implies. The CLI applies its own mode before it
 * asks anything, so only what it still asks reaches this chat; `plan` maps to `default` here rather
 * than to the args' deny-all, because plan mode asks to EXIT plan, and that must reach the user. `acceptEdits` too: the edits
 * it still asks about are outside the working folder or in protected files, which "accept edits" does not cover.
 */
export function autoModeForCliMode(mode: string): ClaudePermissionMode {
  return mode === 'bypassPermissions' ? 'dangerously-skip' : 'default';
}

export function buildControlRequest(requestId: string, request: Record<string, unknown>): string {
  return JSON.stringify({ type: 'control_request', request_id: requestId, request });
}

export const buildInitializeRequest = (id: string) => buildControlRequest(id, { subtype: 'initialize' });
export const buildGetSettingsRequest = (id: string) => buildControlRequest(id, { subtype: 'get_settings' });
export const buildSetModelRequest = (id: string, model: string) => buildControlRequest(id, { subtype: 'set_model', model });
export const buildSetPermissionModeRequest = (id: string, mode: string) =>
  buildControlRequest(id, { subtype: 'set_permission_mode', mode });
/** `null` clears the session's level, so the CLI's own default applies. */
export const buildSetEffortRequest = (id: string, effort: string | null) =>
  buildControlRequest(id, { subtype: 'apply_flag_settings', settings: { effortLevel: effort } });

/** The strip's name for a Claude rate-limit window. */
export function claudeRateLimitLabel(kind: string | undefined): string {
  switch (kind) {
    case 'five_hour': return '5h';
    case 'seven_day': return 'week';
    case 'seven_day_opus': return 'week (Opus)';
    case 'seven_day_sonnet': return 'week (Sonnet)';
    case undefined: case '': return 'limit';
    default: return kind.replace(/_/g, ' ');
  }
}

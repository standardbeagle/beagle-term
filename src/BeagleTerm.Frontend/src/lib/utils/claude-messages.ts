/**
 * Parsing and classification for Claude CLI stream-JSON messages.
 *
 * Claude CLI with `--output-format stream-json` emits one JSON object per line.
 * This module extracts permission requests and user questions from that stream
 * so the UI can prompt the user and send responses back.
 */

/** A permission request from Claude asking to use a tool. */
export interface ClaudePermissionRequest {
  tool: string;
  path?: string;
  description?: string;
}

/** A question from Claude asking the user for input. */
export interface ClaudeQuestion {
  question: string;
}

/** Permission auto-approve modes. */
export type ClaudePermissionMode = 'default' | 'acceptEdits' | 'dangerously-skip' | 'plan';

/**
 * Checks whether a parsed Claude JSON message is a permission request.
 * Returns the extracted request or null if not a permission message.
 */
export function parsePermissionRequest(msg: Record<string, unknown>): ClaudePermissionRequest | null {
  if (msg.type !== 'assistant:control_request') return null;

  const tool = typeof msg.tool === 'string' ? msg.tool : '';
  if (!tool) return null;

  return {
    tool,
    path: typeof msg.path === 'string' ? msg.path : undefined,
    description: typeof msg.description === 'string' ? msg.description : undefined,
  };
}

/**
 * Checks whether a parsed Claude JSON message is a user question.
 * Returns the extracted question or null if not a question message.
 */
export function parseUserQuestion(msg: Record<string, unknown>): ClaudeQuestion | null {
  if (msg.type !== 'assistant:ask_user_question') return null;

  const question = typeof msg.question === 'string' ? msg.question : '';
  if (!question) return null;

  return { question };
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
}

/** Body of an `assistant` stream message. */
export interface ClaudeAssistantBody {
  content: ClaudeContentBlock[];
  /** `null` while the assistant is still streaming; a string once it stops. */
  stop_reason?: string | null;
}

export interface ClaudeSystemMessage {
  type: 'system';
  subtype?: string;
  model?: string;
  /** The CLI's own conversation id (`session_id` on the init message); `--resume` takes it. */
  sessionId?: string;
}

export interface ClaudeAssistantMessage {
  type: 'assistant';
  message: ClaudeAssistantBody | null;
}

export interface ClaudeControlRequestMessage {
  type: 'assistant:control_request';
  request: ClaudePermissionRequest | null;
}

export interface ClaudeAskUserQuestionMessage {
  type: 'assistant:ask_user_question';
  question: ClaudeQuestion | null;
}

export interface ClaudeResultMessage {
  type: 'result';
  total_cost_usd?: number;
  usage?: { input_tokens?: number; output_tokens?: number };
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
  | ClaudeControlRequestMessage
  | ClaudeAskUserQuestionMessage
  | ClaudeResultMessage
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
  };
}

function parseAssistantBody(raw: unknown): ClaudeAssistantBody | null {
  if (!isRecord(raw)) return null;
  const content = Array.isArray(raw.content) ? raw.content.map(toContentBlock) : [];
  const sr = raw.stop_reason;
  const stop_reason = typeof sr === 'string' ? sr : sr === null ? null : undefined;
  return { content, stop_reason };
}

function parseUsage(raw: unknown): { input_tokens?: number; output_tokens?: number } | undefined {
  if (!isRecord(raw)) return undefined;
  return {
    input_tokens: typeof raw.input_tokens === 'number' ? raw.input_tokens : undefined,
    output_tokens: typeof raw.output_tokens === 'number' ? raw.output_tokens : undefined,
  };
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
    case 'system':
      return {
        type: 'system',
        subtype: typeof raw.subtype === 'string' ? raw.subtype : undefined,
        model: typeof raw.model === 'string' ? raw.model : undefined,
        ...(typeof raw.session_id === 'string' ? { sessionId: raw.session_id } : {}),
      };
    case 'assistant':
      return { type: 'assistant', message: parseAssistantBody(raw.message) };
    case 'assistant:control_request':
      return { type: 'assistant:control_request', request: parsePermissionRequest(raw) };
    case 'assistant:ask_user_question':
      return { type: 'assistant:ask_user_question', question: parseUserQuestion(raw) };
    case 'result':
      return {
        type: 'result',
        total_cost_usd: typeof raw.total_cost_usd === 'number' ? raw.total_cost_usd : undefined,
        usage: parseUsage(raw.usage),
      };
    default:
      return { type: 'unknown', raw };
  }
}

/** Tools that are auto-approved in acceptEdits mode. */
const EDIT_TOOLS = new Set(['Edit', 'Write', 'MultiEdit']);

/**
 * Determines whether a permission request should be auto-approved
 * based on the current mode.
 *
 * - `dangerously-skip`: auto-approve everything
 * - `acceptEdits`: auto-approve Edit/Write/MultiEdit, prompt for others
 * - `plan`: deny everything (Claude operates in read-only mode)
 * - `default`: always prompt the user
 */
export function shouldAutoApprove(
  request: ClaudePermissionRequest,
  mode: ClaudePermissionMode,
): boolean | null {
  switch (mode) {
    case 'dangerously-skip':
      return true;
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
  for (const arg of args) {
    if (arg === '--dangerously-skip-permissions') return 'dangerously-skip';
    if (arg === '--plan') return 'plan';
  }
  if (args.includes('--allowedTools')) return 'acceptEdits';
  return 'default';
}

/**
 * Builds the JSON response string for a permission control response.
 */
export function buildPermissionResponse(allowed: boolean): string {
  return JSON.stringify({ type: 'control_response', allowed });
}

/**
 * Builds the JSON response string for a user question response.
 */
export function buildQuestionResponse(response: string): string {
  return JSON.stringify({ type: 'user_response', response });
}

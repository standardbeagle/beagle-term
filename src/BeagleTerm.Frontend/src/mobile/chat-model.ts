/**
 * One `/acp` agent chat as the phone shows it, built from what the daemon sends a watcher (`chat:watch`): the
 * conversation so far, replayed, then the statement of what is live (`acp.attached`), then each notification as it
 * happens. The same notifications the desktop chat (`AcpChat.svelte`) reads, read the same way — streamed text,
 * thinking, tool calls merged by id, the plan replaced whole, permission requests and the agent's questions — into a
 * plain record a phone screen renders. Pure: no wire, no runes; the screen holds it in `$state` and the tests drive it.
 *
 * What differs from the desktop chat is layout only: a turn's tool calls are one collapsed row (the run of tools a
 * turn made, with the one running now named), and a prompt sent while a turn runs waits in a queue here and is sent
 * when the turn ends — the agent takes one prompt at a time (`AcpService.StartTurn` refuses a second), so the queue
 * is the client's, as on the desktop.
 */
import { acpAgent, agentFace } from '$lib/utils/dock-identity';
import { compareNames } from '$lib/utils/formats.svelte';
import { readElicitation, type AcpElicitation } from '$lib/utils/acp-elicitation';
import type { AcpConfigOption } from '$lib/stores/acp-chat-state.svelte';
import { foldTerminal, type AcpTerminalState } from '$lib/utils/acp-terminal';
import type { ActivityState } from '$lib/utils/activity-state';
import { resolveActivityState } from '$lib/utils/activity-state';
import { gapNote } from '$lib/stores/chat-record';
import { ACP_PERMISSION_WORDS, parseAcpPermission, type AcpPermissionLevel } from '$lib/stores/acp-permission.svelte';

export type ToolStatus = 'pending' | 'in_progress' | 'completed' | 'failed' | 'interrupted';

export interface ChatTool {
  id: string;
  title: string;
  kind: string;
  status: ToolStatus;
}

export interface PlanEntry {
  content: string;
  priority?: string;
  status: 'pending' | 'in_progress' | 'completed';
}

export type ChatItem =
  | { id: string; type: 'user'; text: string; queued?: false }
  | { id: string; type: 'assistant'; text: string; streaming: boolean }
  | { id: string; type: 'system'; text: string; tone: 'info' | 'error' }
  /** One turn's tool calls, collapsed: their ids in the order first seen. */
  | { id: string; type: 'tools'; toolIds: string[] }
  /** A command the agent runs as a BeagleTerm terminal, where it started. */
  | { id: string; type: 'terminal'; terminalId: string };

export interface ChatQuestion {
  requestId: string;
  title: string;
  options: { optionId: string; name?: string; kind?: string }[];
  elicitation?: AcpElicitation;
  /** Why BeagleTerm's review put it to the user, at that level. */
  reason?: string;
  /** Set when the answer did not reach the agent: shown on the card. */
  failure?: string;
  /** What the user had filled in then. */
  draft?: Record<string, unknown>;
}

export interface QueuedPrompt {
  promptId: string;
  text: string;
}

export interface ChatModel {
  chatId: string;
  agent: string | null;
  items: ChatItem[];
  tools: Record<string, ChatTool>;
  /** The agent's terminals, by id (the conversation's `terminal` items name them). */
  terminals: Record<string, AcpTerminalState>;
  plan: PlanEntry[];
  /** The agent's thinking in the running turn (cleared when it ends). */
  thinking: string;
  options: AcpConfigOption[];
  /** How much the agent may do without asking, as the host last said; null before it has, or for an ended chat. */
  permission: AcpPermissionLevel | null;
  /** The agent's own mode, by name, when the host says it skips questions the level promises. */
  skipsQuestions: string | null;
  /** A turn is running. */
  busy: boolean;
  exited: boolean;
  /** Read back after a daemon restart: the agent ended with it; Resume starts it again over this conversation. */
  recovered: boolean;
  /** The user closed it on a computer. */
  closed: boolean;
  /** Before the attach statement: history, whose questions are not open until the statement says so. */
  replaying: boolean;
  question: ChatQuestion | null;
  /** Asked while {@link question} still waits, the oldest first: each is shown once the ones before it are settled. */
  questionsBehind: ChatQuestion[];
  /** The question on a card (the Inbox has it) the agent waits for the user on. */
  waitingOn: string | null;
  /** The question whose answer is on its way: open again only if that fails while nothing else has closed it. */
  answering: ChatQuestion | null;
  /** The last question the replay carried: live only if the statement names it. */
  replayedQuestions: ChatQuestion[];
  queue: QueuedPrompt[];
  /** When the agent last said anything (the state ring's silence clock). */
  lastActivityAt: number;
  /** The turn's tools row, while the turn runs. */
  turnTools: string | null;
  /** Notifications the daemon dropped from its ring before this watch (a gap in the history above). */
  dropped: number;
}

/** Most items kept: a chat lives for days, a phone renders the latest. */
export const MAX_ITEMS = 400;
/** Most tool calls kept (the oldest ended ones go first, as on the desktop). */
export const MAX_TOOLS = 500;
/** A prompt the composer takes (the web host's bound is `AgentChatHandler.MaxPromptChars`). */
export const MAX_PROMPT_CHARS = 32 * 1024;
/** Prompts waiting for the running turn. */
export const MAX_QUEUE = 10;

const TURN_KINDS: ReadonlySet<string> = new Set(['agent_message_chunk', 'agent_thought_chunk', 'tool_call', 'tool_call_update', 'plan']);

type Obj = Record<string, unknown>;
const isObj = (v: unknown): v is Obj => typeof v === 'object' && v !== null && !Array.isArray(v);
const str = (v: unknown): string | undefined => (typeof v === 'string' ? v : undefined);

let counter = 0;
/** A local id for a row (not a wire id). */
export const localId = (prefix: string): string =>
  typeof crypto !== 'undefined' && crypto.randomUUID ? `${prefix}-${crypto.randomUUID()}` : `${prefix}-${++counter}`;

export function createChat(chatId: string, agent: string | null = null, now = Date.now()): ChatModel {
  return {
    chatId, agent, items: [], tools: {}, terminals: {}, plan: [], thinking: '', options: [], permission: null, skipsQuestions: null,
    busy: false, exited: false,
    recovered: false, closed: false, replaying: true, question: null, questionsBehind: [], waitingOn: null, answering: null, replayedQuestions: [], queue: [],
    lastActivityAt: now, turnTools: null, dropped: 0
  };
}

function push(chat: ChatModel, item: ChatItem): void {
  chat.items.push(item);
  if (chat.items.length <= MAX_ITEMS) return;
  for (const gone of chat.items.splice(0, chat.items.length - MAX_ITEMS))
    if (gone.type === 'terminal') delete chat.terminals[gone.terminalId];
}

function system(chat: ChatModel, text: string, tone: 'info' | 'error' = 'info'): void {
  push(chat, { id: localId('sys'), type: 'system', text, tone });
}

function endStreaming(chat: ChatModel): void {
  for (const item of chat.items) if (item.type === 'assistant' && item.streaming) item.streaming = false;
}

/** The turn is over: open calls stop, the thinking goes, the turn's tools row closes. */
function endTurn(chat: ChatModel): void {
  chat.busy = false;
  chat.thinking = '';
  chat.turnTools = null;
  endStreaming(chat);
  for (const t of Object.values(chat.tools)) if (t.status === 'pending' || t.status === 'in_progress') t.status = 'interrupted';
}

/** One of the agent's terminals started, was read or ended (`acp.terminal`, a read, the attach statement). */
export function applyTerminal(chat: ChatModel, payload: unknown): void {
  const next = foldTerminal((id) => chat.terminals[id], payload);
  if (!next) return;
  const isNew = !chat.terminals[next.terminalId];
  chat.terminals[next.terminalId] = next;
  if (isNew) push(chat, { id: `term-${next.terminalId}`, type: 'terminal', terminalId: next.terminalId });
}

/** What the statement says is open now; one the replay left running that it does not list ended unseen. */
function applyTerminals(chat: ChatModel, list: unknown): void {
  const listed = new Set<string>();
  for (const t of Array.isArray(list) ? list : []) {
    applyTerminal(chat, t);
    if (isObj(t) && typeof t.terminalId === 'string') listed.add(t.terminalId);
  }
  for (const t of Object.values(chat.terminals))
    if (t.state === 'running' && !listed.has(t.terminalId)) applyTerminal(chat, { terminalId: t.terminalId, state: 'exited' });
}

/** Whether a command of the agent's is still running: the chat is then working, turn or no turn. */
export function hasRunningTerminal(chat: Pick<ChatModel, 'terminals'>): boolean {
  return Object.values(chat.terminals).some((t) => t.state === 'running');
}

/** The host has this prompt: it is not waiting to be sent, whatever became of the reply that would have said so. */
function hostHas(chat: ChatModel, promptId: string | undefined): void {
  if (promptId && chat.queue.some((q) => q.promptId === promptId)) chat.queue = chat.queue.filter((q) => q.promptId !== promptId);
}

/** Nothing the agent asked is open any more. */
function closeQuestions(chat: ChatModel): void {
  chat.question = null;
  chat.questionsBehind = [];
  chat.answering = null;
}

/** Shows what the agent asks, behind what it asked before; one that is open already is changed where it stands. */
export function askQuestion(chat: ChatModel, q: ChatQuestion): void {
  const behind = chat.questionsBehind.findIndex((b) => b.requestId === q.requestId);
  if (!chat.question || chat.question.requestId === q.requestId) chat.question = q;
  else if (behind >= 0) chat.questionsBehind[behind] = q;
  else chat.questionsBehind.push(q);
}

/** Takes one question off, and shows the next. False when it was not the one on screen. */
export function settleQuestion(chat: ChatModel, requestId: string): boolean {
  chat.questionsBehind = chat.questionsBehind.filter((q) => q.requestId !== requestId);
  if (chat.question?.requestId !== requestId) return false;
  chat.question = chat.questionsBehind.shift() ?? null;
  return true;
}

/** This one question is closed: answered here, at another window, or by the level. */
function closeQuestion(chat: ChatModel, requestId: string | undefined): boolean {
  if (!requestId) return false;
  if (chat.answering?.requestId === requestId) chat.answering = null;
  return settleQuestion(chat, requestId);
}

function userText(chat: ChatModel, text: string, id?: string): void {
  if (id && chat.items.some((i) => i.id === id)) return;
  push(chat, { id: id ?? localId('user'), type: 'user', text });
  // A new prompt is a new turn: its tools are a row of their own, its text a message of its own.
  chat.turnTools = null;
  endStreaming(chat);
}

function upsertTool(chat: ChatModel, update: Obj, isNew: boolean): void {
  const id = str(update.toolCallId);
  if (!id) return;
  const existing = chat.tools[id];
  const status = (str(update.status) as ToolStatus | undefined) ?? existing?.status ?? (isNew ? 'pending' : 'in_progress');
  chat.tools[id] = {
    id,
    title: str(update.title) ?? existing?.title ?? str(update.kind) ?? 'tool',
    kind: str(update.kind) ?? existing?.kind ?? 'other',
    status
  };
  if (existing) return;
  // The turn's one tools row: opened by its first call, wherever that came in the turn.
  let row = chat.turnTools ? chat.items.find((i) => i.id === chat.turnTools && i.type === 'tools') : undefined;
  if (!row) {
    row = { id: localId('tools'), type: 'tools', toolIds: [] };
    push(chat, row);
    chat.turnTools = row.id;
  }
  if (row.type === 'tools') row.toolIds.push(id);
  const ids = Object.keys(chat.tools);
  if (ids.length > MAX_TOOLS) {
    for (const old of ids.slice(0, ids.length - MAX_TOOLS)) {
      const t = chat.tools[old];
      if (t.status !== 'pending' && t.status !== 'in_progress') delete chat.tools[old];
    }
  }
}

function readQuestion(raw: unknown): ChatQuestion | null {
  let req: Obj = {};
  if (typeof raw === 'string') {
    try {
      const parsed = JSON.parse(raw) as unknown;
      if (isObj(parsed)) req = parsed;
    } catch {
      return null;
    }
  } else if (isObj(raw)) req = raw;
  const requestId = str(req.requestId);
  if (!requestId) return null;
  const elicitation = readElicitation(req as { kind?: unknown; elicitation?: unknown });
  const toolCall = isObj(req.toolCall) ? req.toolCall : null;
  const options = Array.isArray(req.options)
    ? req.options.filter(isObj).filter((o) => typeof o.optionId === 'string')
        .map((o) => ({ optionId: o.optionId as string, name: str(o.name), kind: str(o.kind) }))
    : [];
  // At "BeagleTerm reviews" the command itself is the title: the agent's own words for it are not evidence.
  const review = isObj(req.review) ? req.review : null;
  const reason = str(review?.reason);
  return {
    requestId,
    ...(reason ? { reason } : {}),
    title: (reason ? str(review?.subject) : null) ?? str(toolCall?.title) ?? (elicitation ? elicitation.message : 'The agent asks for permission'),
    options,
    ...(elicitation ? { elicitation } : {})
  };
}

/**
 * Applies one daemon notification (`{method, params}`, as `chat:event` carries it). Unknown methods and kinds are
 * ignored: an older or newer daemon's extra news is not an error.
 */
export function applyEvent(chat: ChatModel, event: unknown, now = Date.now()): void {
  if (!isObj(event)) return;
  const method = str(event.method);
  const p = isObj(event.params) ? event.params : {};
  switch (method) {
    case 'acp.delta': {
      const text = str(p.content) ?? '';
      if (!text) return;
      chat.lastActivityAt = now;
      chat.busy = true;
      const last = chat.items[chat.items.length - 1];
      if (last?.type === 'assistant' && last.streaming) last.text += text;
      else push(chat, { id: localId('msg'), type: 'assistant', text, streaming: true });
      return;
    }
    case 'acp.reasoning':
      chat.lastActivityAt = now;
      chat.busy = true;
      chat.thinking = (chat.thinking + (str(p.content) ?? '')).slice(-8000);
      return;
    case 'acp.update': {
      const kind = str(p.kind) ?? '';
      const update = isObj(p.update) ? p.update : {};
      if (kind === 'user_message_chunk') {
        // The user's own prompt as the transcript records it. An agent may echo the prompt it was just given; only
        // that one is passed over — asking the same thing again later is a prompt of its own.
        const content = isObj(update.content) ? update.content : update;
        const text = str(content.text);
        const promptId = str(p.promptId);
        hostHas(chat, promptId);
        const last = chat.items[chat.items.length - 1];
        if (text && (promptId || !(last?.type === 'user' && last.text === text))) userText(chat, text, promptId);
        return;
      }
      if (TURN_KINDS.has(kind)) {
        chat.busy = true;
        chat.lastActivityAt = now;
      }
      if (kind === 'tool_call') upsertTool(chat, update, true);
      else if (kind === 'tool_call_update') upsertTool(chat, update, false);
      else if (kind === 'plan') {
        chat.plan = Array.isArray(update.entries)
          ? update.entries.filter(isObj).map((e) => ({
              content: str(e.content) ?? '',
              priority: str(e.priority),
              status: (str(e.status) as PlanEntry['status']) ?? 'pending'
            }))
          : [];
      }
      return;
    }
    case 'acp.toolStart': {
      const id = str(p.toolCallId);
      if (id) upsertTool(chat, { toolCallId: id, title: str(p.toolName), status: 'in_progress' }, true);
      chat.lastActivityAt = now;
      return;
    }
    case 'acp.terminal':
      applyTerminal(chat, p);
      chat.lastActivityAt = now;
      return;
    case 'acp.permissionRequest': {
      const q = readQuestion(p.request);
      if (!q) {
        if (!chat.replaying) system(chat, 'The agent asked something this phone cannot read. Stop the turn to release it.', 'error');
        return;
      }
      if (chat.replaying) chat.replayedQuestions.push(q);
      else askQuestion(chat, q);
      return;
    }
    case 'acp.permissionResolved':
      if (closeQuestion(chat, str(p.requestId))) chat.lastActivityAt = now;
      return;
    case 'acp.waitingOn':
      chat.waitingOn = str(p.waitingOn) ?? null;
      chat.lastActivityAt = now;
      return;
    case 'acp.created':
      chat.permission = parseAcpPermission(p.permission) ?? chat.permission;
      return;
    case 'acp.permissionLevel':
      chat.permission = parseAcpPermission(p.level) ?? chat.permission;
      return;
    case 'acp.permissionAutoApproved': {
      // A request nobody clicked on is still on the record, live and in the history alike.
      const level = parseAcpPermission(p.level);
      const option = str(p.optionName);
      const what = str(p.title)?.trim() || 'a tool call';
      if (level === 'review' && str(p.reason)) system(chat, `Allowed by BeagleTerm: ${str(p.reason)} — ${str(p.subject)?.trim() || what}`);
      else system(chat, `Approved automatically (${level ? ACP_PERMISSION_WORDS[level].label : 'permission level'}): `
        + `${what}${option ? ` — “${option}”` : ''}`);
      closeQuestion(chat, str(p.requestId));
      chat.replayedQuestions = chat.replayedQuestions.filter((q) => q.requestId !== str(p.requestId));
      chat.lastActivityAt = now;
      return;
    }
    case 'acp.prompted':
      if (typeof p.content === 'string') {
        hostHas(chat, str(p.promptId));
        userText(chat, p.content, str(p.promptId));
        chat.busy = true;
        chat.lastActivityAt = now;
      }
      return;
    case 'acp.turnBegan':
      chat.busy = true;
      chat.lastActivityAt = now;
      return;
    case 'acp.idle':
      endTurn(chat);
      closeQuestions(chat);
      return;
    case 'acp.error': {
      const text = str(p.error) ?? str(p.message);
      if (text) system(chat, text, 'error');
      return;
    }
    case 'acp.gap':
      system(chat, gapNote(p), 'error');
      return;
    case 'acp.signedOut':
      // The daemon decided it and words it (AcpSignIn). A signed-out session takes no prompts, its first one
      // included, so without this a chat started here on a signed-out agent would sit silent.
      endTurn(chat);
      system(chat, `${str(p.message) ?? 'The agent is signed out. Sign it in from a terminal, then Retry.'} Retry is in the chat on your computer.`, 'error');
      return;
    case 'acp.exited':
      if (chat.replaying) return;   // restated by the attach statement
      endTurn(chat);
      chat.exited = true;
      closeQuestions(chat);
      return;
    case 'acp.closed':
      endTurn(chat);
      chat.exited = true;
      chat.closed = true;
      closeQuestions(chat);
      return;
    case 'acp.configOptions':
      chat.options = Array.isArray(p.options) ? (p.options.filter(isObj) as unknown as AcpConfigOption[]) : [];
      chat.skipsQuestions = str(p.skipsQuestions) ?? null;
      return;
    case 'acp.attached':
      applyAttached(chat, p);
      return;
  }
}

/** The end of the replay: what is live now — a running turn, the one open question, an ended agent. */
export function applyAttached(chat: ChatModel, p: Obj): void {
  chat.replaying = false;
  const replayed = chat.replayedQuestions;
  chat.replayedQuestions = [];
  // As it stands now: the levels in the replay are history, and an ended chat has none.
  chat.permission = parseAcpPermission(p.permission);
  if (p.recovered === true || p.exited === true) {
    endTurn(chat);
    chat.exited = true;
    chat.recovered = p.recovered === true;
    chat.question = null;
    chat.waitingOn = null;
    applyTerminals(chat, []);   // an agent that is gone holds none
    return;
  }
  applyTerminals(chat, p.terminals);
  const busy = p.busy === true;
  if (!busy) endTurn(chat);
  else chat.busy = true;
  const pending = Array.isArray(p.pendingPermissionIds) ? p.pendingPermissionIds : [];
  chat.question = null;
  chat.questionsBehind = [];
  for (const q of replayed) if (pending.includes(q.requestId)) askQuestion(chat, q);
  chat.waitingOn = str(p.waitingOn) ?? null;
}

/** The state ring's word for the chat (the app's shared vocabulary). */
export function chatActivity(chat: Pick<ChatModel, 'exited' | 'busy' | 'question' | 'waitingOn' | 'lastActivityAt' | 'terminals'>, connected: boolean, now: number): ActivityState {
  // A running command is work however quiet it is: never "ready", and never "stalled".
  const blockedOnUser = !!chat.question || chat.waitingOn !== null;
  if (connected && !chat.exited && !blockedOnUser && hasRunningTerminal(chat)) return 'working';
  return resolveActivityState({
    connected: connected && !chat.exited,
    busy: chat.busy,
    blockedOnUser,
    lastActivityAt: chat.lastActivityAt,
    now
  });
}

/** The tool row's summary: how many, and the one running now. */
export function toolsSummary(chat: ChatModel, ids: readonly string[]): { count: number; running: ChatTool | null; failed: number } {
  const tools = ids.map((id) => chat.tools[id]).filter((t): t is ChatTool => !!t);
  return {
    count: tools.length,
    running: tools.find((t) => t.status === 'in_progress') ?? tools.find((t) => t.status === 'pending') ?? null,
    failed: tools.filter((t) => t.status === 'failed').length
  };
}

/** Whether a prompt typed now is sent or waits: the agent takes one at a time. */
export function mustQueue(chat: Pick<ChatModel, 'busy' | 'question' | 'queue'>): boolean {
  return chat.busy || !!chat.question || chat.queue.length > 0;
}

/** Puts a prompt in the queue; false when it is full or the text is not a prompt. */
export function enqueue(chat: ChatModel, text: string): boolean {
  const t = text.trim();
  if (!t || t.length > MAX_PROMPT_CHARS || chat.queue.length >= MAX_QUEUE) return false;
  chat.queue.push({ promptId: localId('prompt'), text: t });
  return true;
}

/** The next queued prompt to send, when the agent is free for it (and removes it). */
export function takeNext(chat: ChatModel): QueuedPrompt | null {
  if (chat.busy || chat.question || chat.exited || chat.replaying) return null;
  return chat.queue.shift() ?? null;
}

/** Shows a prompt the phone sent (before the daemon's echo, which is then a duplicate and skipped by its id). */
export function showSent(chat: ChatModel, prompt: QueuedPrompt): void {
  userText(chat, prompt.text, prompt.promptId);
  chat.busy = true;
}

// --- The list ---------------------------------------------------------------------------------------------------

export interface ChatPlace {
  project: string | null;
  projectKey: string | null;
  folder: string | null;
  branch: string | null;
}

export interface ChatSummary {
  chatId: string;
  /** The routing id of its host (null: this computer). */
  via: string | null;
  agent: string | null;
  busy: boolean;
  waiting: number;
  /** One of `waiting` is the question on a card, which the Inbox lists. */
  waitsOnCard: boolean;
  exited: boolean;
  recovered: boolean;
  /** A window holds it now (the desktop shows it). */
  attached: boolean;
  permission: AcpPermissionLevel | null;
  lastActivity: string | null;
  place: ChatPlace | null;
}

/** `chat:list`'s reply, read defensively. */
export function parseChatList(raw: unknown, via: string | null): ChatSummary[] {
  const list = isObj(raw) && Array.isArray(raw.chats) ? raw.chats : [];
  const out: ChatSummary[] = [];
  for (const c of list) {
    if (!isObj(c) || !str(c.chatId)) continue;
    const place = isObj(c.place) ? c.place : null;
    out.push({
      chatId: c.chatId as string,
      via,
      agent: str(c.agent) ?? null,
      busy: c.busy === true,
      waiting: typeof c.waiting === 'number' ? c.waiting : 0,
      waitsOnCard: c.waitsOnCard === true,
      exited: c.exited === true,
      recovered: c.recovered === true,
      attached: c.attached === true,
      permission: parseAcpPermission(c.permission),
      lastActivity: str(c.lastActivity) ?? null,
      place: place ? {
        project: str(place.project) ?? null,
        projectKey: str(place.projectKey) ?? null,
        folder: str(place.folder) ?? null,
        branch: str(place.branch) ?? null
      } : null
    });
  }
  return out;
}

/** A listed chat's ring: needs-input outranks working, as everywhere. */
export function summaryActivity(c: ChatSummary): ActivityState {
  if (c.exited) return 'disconnected';
  if (c.waiting > 0) return 'needs-input';
  return c.busy ? 'working' : 'ready';
}

/** Chats with something to answer in the chat itself, for the dock's count: a card is the Inbox's, and counted there. */
export const chatsToAnswer = (chats: readonly ChatSummary[]): number =>
  chats.filter((c) => !c.exited && c.waiting > (c.waitsOnCard ? 1 : 0)).length;

/** The agent's display name. */
export function agentName(agent: string | null): string {
  return agent ? agentFace(acpAgent(agent)).label : 'Agent';
}

/** A chat's title in a list: its project (and folder when it is not the project's own), else its agent. */
export function chatTitle(c: Pick<ChatSummary, 'agent' | 'place'>): string {
  const where = c.place?.project ?? c.place?.folder;
  return where ? `${agentName(c.agent)} · ${where}` : agentName(c.agent);
}

/** Chats grouped by project (in no project last), the ones that need the user first within each group. */
export function groupChats(chats: readonly ChatSummary[]): { key: string; name: string; chats: ChatSummary[] }[] {
  const groups = new Map<string, { key: string; name: string; chats: ChatSummary[] }>();
  for (const c of chats) {
    const key = `${c.via ?? ''}|${c.place?.projectKey ?? ''}`;
    const name = c.place?.project ?? 'Other chats';
    let g = groups.get(key);
    if (!g) groups.set(key, (g = { key, name, chats: [] }));
    g.chats.push(c);
  }
  const rank = (c: ChatSummary) => (c.waiting > 0 ? 0 : c.busy ? 1 : c.exited ? 3 : 2);
  const out = [...groups.values()];
  for (const g of out) g.chats.sort((a, b) => rank(a) - rank(b) || (b.lastActivity ?? '').localeCompare(a.lastActivity ?? ''));
  return out.sort((a, b) => (a.name === 'Other chats' ? 1 : 0) - (b.name === 'Other chats' ? 1 : 0) || compareNames(a.name, b.name));
}

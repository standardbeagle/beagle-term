/**
 * The Claude Code conversations of a chat's project, and opening one again in a chat.
 *
 * The chat's host owns both: it reads its own conversation files, knows who has a conversation now, and starts the CLI. The
 * window shows the list, sends which one the user picked, and opens the chat the host started.
 */
import { tryRequest, type RpcOutcome } from '$lib/stores/rpc';

export type ConversationState = 'closed' | 'open' | 'terminal' | 'resting' | 'starting';

export interface ClaudeConversation {
  id: string;
  title: string;
  /** ISO 8601 UTC. */
  lastActivity: string;
  cwd: string;
  folderExists: boolean;
  branch?: string | null;
  state: ConversationState;
  processId?: string | null;
  /** The conversation this one was started from: a thread, or a copy. */
  parentId?: string | null;
}

export interface ConversationPage {
  project: string;
  items: ClaudeConversation[];
  /** Null: there are no more. A search's page can be empty and still have one. */
  nextCursor?: string | null;
}

/** Where to go on: the conversation's own folder (absent), the project's, its worktree made again, or a copy in a new one. */
export type ResumeFolder = 'project' | 'recreate' | 'copy';

export type ResumeAnswer =
  | { status: 'resumed'; chatProcessId: string; sessionManagerId?: string; conversationId: string; cwd: string }
  | { status: 'elsewhere'; state: ConversationState; processId?: string | null; sessionManagerId?: string | null }
  | { status: 'folder-gone'; cwd: string; branch?: string | null; canRecreate: boolean; project?: string | null };

/** The asking chat: its session manager, its folder, and the command line a new chat like it would have. */
export interface AskingChat {
  sessionManagerId: string;
  cwd: string;
  argv: string[];
}

/** The host gives the CLI a minute to prove that it has the conversation, after making a worktree when one is asked for. */
const RESUME_SILENCE_MS = 120_000;

export function listConversations(
  from: Pick<AskingChat, 'sessionManagerId' | 'cwd'>, what: { query?: string; cursor?: string | null }, signal: AbortSignal
): Promise<RpcOutcome<ConversationPage>> {
  return tryRequest<ConversationPage>('claudeconv:list', {
    sessionManagerId: from.sessionManagerId,
    cwd: from.cwd,
    ...(what.query ? { query: what.query } : {}),
    ...(what.cursor ? { cursor: what.cursor } : {})
  }, { signal });
}

export function resumeConversation(from: AskingChat, conversationId: string, folder?: ResumeFolder): Promise<RpcOutcome<ResumeAnswer>> {
  return tryRequest<ResumeAnswer>('process:claude-resume', {
    sessionManagerId: from.sessionManagerId,
    cwd: from.cwd,
    conversationId,
    command: from.argv[0],
    args: from.argv.slice(1),
    ...(folder ? { folder } : {})
  }, { timeoutMs: RESUME_SILENCE_MS });
}

const CONVERSATION_ID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

/** What a typed `/resume` asks for: one conversation, or the list, searched for the words after it. Null: not that command. */
export function parseResumeCommand(text: string): { id: string } | { query: string } | null {
  const typed = /^\/resume(?:\s+([\s\S]*))?$/i.exec(text.trim());
  if (!typed) return null;
  const rest = (typed[1] ?? '').trim();
  return CONVERSATION_ID.test(rest) ? { id: rest.toLowerCase() } : { query: rest };
}

/** The flags of this chat that a conversation it opens starts with: its model, effort and permission level, as they are now. */
export function flagsToPassOn(args: readonly string[], now: { model?: string | null; permissionMode?: string | null }): string[] {
  const out: string[] = [];
  for (let i = 0; i < args.length; i++) {
    const [flag, inline] = args[i].split(/=(.*)/s, 2);
    const replaced = (flag === '--model' && now.model)
      || ((flag === '--permission-mode' || flag === '--dangerously-skip-permissions') && now.permissionMode);
    if (flag === '--dangerously-skip-permissions') {
      if (!replaced) out.push(flag);
    } else if (flag === '--model' || flag === '--permission-mode' || flag === '--effort') {
      const value = inline ?? args[++i];
      if (value !== undefined && !replaced) out.push(flag, value);
    }
  }
  if (now.model) out.push('--model', now.model);
  if (now.permissionMode) out.push('--permission-mode', now.permissionMode);
  return out;
}

export interface ConversationRow { conversation: ClaudeConversation; depth: number }

/**
 * The list as shown: newest first, with a conversation started from another one under it. A family stands where its newest
 * member does. One whose parent is not in the list (yet) stands by itself.
 */
export function nestConversations(items: readonly ClaudeConversation[]): ConversationRow[] {
  const byId = new Map(items.map((c) => [c.id, c]));
  const children = new Map<string, ClaudeConversation[]>();
  for (const c of items) {
    if (!c.parentId || !byId.has(c.parentId)) continue;
    const list = children.get(c.parentId);
    if (list) list.push(c); else children.set(c.parentId, [c]);
  }
  const rows: ConversationRow[] = [];
  const shown = new Set<string>();
  const show = (c: ClaudeConversation, depth: number) => {
    if (shown.has(c.id)) return;
    shown.add(c.id);
    rows.push({ conversation: c, depth });
    for (const child of children.get(c.id) ?? []) show(child, depth + 1);
  };
  for (const c of items) {
    let top = c;
    const seen = new Set([c.id]);
    for (let up = top.parentId ? byId.get(top.parentId) : undefined; up && !seen.has(up.id); up = up.parentId ? byId.get(up.parentId) : undefined) {
      seen.add(up.id);
      top = up;
    }
    show(top, 0);
  }
  return rows;
}

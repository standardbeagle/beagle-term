/**
 * The Claude Code conversations of a chat's project, and opening one again in a chat.
 *
 * The chat's host owns both: it reads its own conversation files, knows who has a conversation now, and starts the CLI. The
 * window shows the list, sends which one the user picked, and opens the chat the host started.
 */
import { tryRequest, type RpcOutcome } from '$lib/stores/rpc';
import { resumeWanted } from '$lib/utils/claude-command';

export type ConversationState = 'closed' | 'open' | 'terminal' | 'resting' | 'starting';

/** What the list of earlier conversations shows of each, whichever agent had it (ConversationList). */
export interface ListedConversation {
  id: string;
  title: string;
  /** ISO 8601 UTC. Null where the agent does not say. */
  lastActivity?: string | null;
  cwd: string;
  folderExists: boolean;
  /** The conversation this one was started from: a thread, or a copy. */
  parentId?: string | null;
}

export interface ClaudeConversation extends ListedConversation {
  lastActivity: string;
  branch?: string | null;
  state: ConversationState;
  processId?: string | null;
  /** Bytes of its file, with what the tools answered. Absent from an older host. */
  size?: number;
  /** The title is a name the user gave it. */
  renamed?: boolean;
}

export interface ConversationPreview {
  /** Oldest first; `at` is ISO 8601 UTC. */
  items: { role: 'user' | 'assistant'; text: string; at?: string | null }[];
  /** More was said before these. */
  earlier: boolean;
}

export interface ConversationPage {
  project: string;
  items: ClaudeConversation[];
  /** Null: there are no more. A search's page can be empty and still have one. */
  nextCursor?: string | null;
}

/** Where to go on: the conversation's own folder (absent), the project's, its worktree made again; or a copy, in a new
 * worktree (`copy`) or in the same folder (`fork`). */
export type ResumeFolder = 'project' | 'recreate' | 'copy' | 'fork';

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
  from: Pick<AskingChat, 'sessionManagerId' | 'cwd'>, what: { query?: string; cursor?: string | null; here?: boolean; limit?: number }, signal: AbortSignal
): Promise<RpcOutcome<ConversationPage>> {
  return tryRequest<ConversationPage>('claudeconv:list', {
    sessionManagerId: from.sessionManagerId,
    cwd: from.cwd,
    ...(what.query ? { query: what.query } : {}),
    ...(what.cursor ? { cursor: what.cursor } : {}),
    ...(what.here ? { here: true } : {}),
    ...(what.limit ? { limit: what.limit } : {})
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

/** The last messages of a conversation, to tell it from others before it is opened. */
export function previewConversation(sessionManagerId: string, id: string, signal: AbortSignal): Promise<RpcOutcome<ConversationPreview>> {
  return tryRequest<ConversationPreview>('claudeconv:preview', { sessionManagerId, id }, { signal });
}

/** Gives it a name of the user's, or with an empty one its own title back. The host keeps the name; Claude's file is not written. */
export function renameConversation(
  from: Pick<AskingChat, 'sessionManagerId' | 'cwd'>, id: string, name: string
): Promise<RpcOutcome<{ title: string; renamed: boolean }>> {
  return tryRequest('claudeconv:rename', { sessionManagerId: from.sessionManagerId, cwd: from.cwd, id, name });
}

/** What a typed `/resume` asks for: one conversation, or the list, searched for the words after it. Null: not that command. */
export function parseResumeCommand(text: string): { pick: string } | { query: string } | null {
  const typed = /^\/resume(?:\s+([\s\S]*))?$/i.exec(text.trim());
  if (!typed) return null;
  return resumeWanted(typed[1] ?? '');
}

/**
 * The flags of this chat that another CLI for it, or a conversation it opens, starts with: its model, effort, permission level and
 * extra directories, as they are now. An effort of null was chosen: the CLI's default. Undefined: the one it started with.
 */
export function flagsToPassOn(args: readonly string[], now: { model?: string | null; permissionMode?: string | null; effort?: string | null }): string[] {
  const out: string[] = [];
  for (let i = 0; i < args.length; i++) {
    const [flag, inline] = args[i].split(/=(.*)/s, 2);
    const replaced = (flag === '--model' && now.model) || (flag === '--effort' && now.effort !== undefined)
      || ((flag === '--permission-mode' || flag === '--dangerously-skip-permissions') && now.permissionMode);
    if (flag === '--dangerously-skip-permissions') {
      if (!replaced) out.push(flag);
    } else if (flag === '--model' || flag === '--permission-mode' || flag === '--effort') {
      const value = inline ?? args[++i];
      // `default` is what a thread is told (argsForThread), no level the CLI takes.
      if (value !== undefined && !replaced && !(flag === '--effort' && value === 'default')) out.push(flag, value);
    } else if (flag === '--add-dir') {
      if (inline) out.push(flag, inline);
      while (i + 1 < args.length && !args[i + 1].startsWith('-')) out.push(flag, args[++i]);
    }
  }
  if (now.model) out.push('--model', now.model);
  if (now.permissionMode) out.push('--permission-mode', now.permissionMode);
  if (now.effort) out.push('--effort', now.effort);
  return out;
}

export interface ConversationRow<T> { conversation: T; depth: number }

/**
 * The list as shown: newest first, with a conversation started from another one under it. A family stands where its newest
 * member does. One whose parent is not in the list (yet) stands by itself.
 */
export function nestConversations<T extends ListedConversation>(items: readonly T[]): ConversationRow<T>[] {
  const byId = new Map(items.map((c) => [c.id, c]));
  const children = new Map<string, T[]>();
  for (const c of items) {
    if (!c.parentId || !byId.has(c.parentId)) continue;
    const list = children.get(c.parentId);
    if (list) list.push(c); else children.set(c.parentId, [c]);
  }
  const rows: ConversationRow<T>[] = [];
  const shown = new Set<string>();
  const show = (c: T, depth: number) => {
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

import { parseComesBack, returnsBy, type ComesBack } from './process-resume';

/**
 * What a session server replace cut off comes back by itself — the daemon decides (its shutdown ledger), the window
 * carries it out through the chat's own Resume. This is the window's half of that for agent chats (`/acp`,
 * `/claude`): a recovered chat whose verdict says it comes back as its `conversation` AND either `continue` (it was working, or waiting on the
 * user, when the replace cut it — the daemon sends the continuation once the resume is up) or `ready` (it was idle and
 * its conversation resumes: an upgrade brings it back ready, with nothing sent) is resumed without a click. Any other
 * stays recovered, read-only, until the user acts. Only a real resume is automatic — a chat with no conversation to
 * resume would start over, which is never done behind the user's back.
 */
export interface ContinuableWire {
  restart?: boolean;
  continue?: boolean;
  /** Idle and resumable when it was cut: comes back ready (`LedgerDecision.Ready`). */
  ready?: boolean;
  why?: string;
  /** What coming back means (`ComesBack`): only `conversation` is resumed here. */
  back?: ComesBack;
}

export function readContinuable(value: unknown): ContinuableWire | null {
  if (!value || typeof value !== 'object') return null;
  const v = value as Record<string, unknown>;
  const back = parseComesBack(v.back);
  return {
    ...(back ? { back } : {}),
    restart: v.restart === true,
    continue: v.continue === true,
    ready: v.ready === true,
    ...(typeof v.why === 'string' ? { why: v.why } : {})
  };
}

/** Resume this recovered chat by itself: the daemon said so, and the chat resumes its conversation rather than starting over. */
export function shouldAutoResume(continuable: unknown, resumes: boolean): boolean {
  const c = readContinuable(continuable);
  return !!c && returnsBy({ restart: c.restart === true, back: c.back }) === 'conversation'
    && (c.continue === true || c.ready === true) && resumes;
}

/** The continuation the daemon sent as a resumed chat's first prompt (`*.created {continued}`), or null. */
export function continuedPrompt(payload: unknown): string | null {
  const c = payload && typeof payload === 'object' ? (payload as { continued?: unknown }).continued : undefined;
  return typeof c === 'string' && c.trim() !== '' ? c : null;
}

/**
 * Whether a resumed chat's agent took its conversation back (`acp:created {contextRestored}`, the daemon's verdict on
 * `session/load`): true resumed, false a FRESH conversation in place of the one asked for, null when nothing was asked
 * to resume (or a daemon too old to say).
 */
export function contextRestored(payload: unknown): boolean | null {
  const c = payload && typeof payload === 'object' ? (payload as { contextRestored?: unknown }).contextRestored : undefined;
  return typeof c === 'boolean' ? c : null;
}

/**
 * The divider a chat shows when it restarted with a fresh conversation in place of the one it asked to resume. The
 * restart emptied the chat, so it also says where the old conversation is: its desktop record stays, and restore opens it.
 */
export function freshConversationNotice(agent: string): string {
  const subject = agent.charAt(0).toUpperCase() + agent.slice(1);
  return `${subject} could not resume the previous conversation, so this is a new one and ${agent} does not remember the old one. The old one is kept: it opens again, as a chat of its own, when this window reloads.`;
}

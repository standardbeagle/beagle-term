/**
 * What a session server replace cut off comes back by itself — the daemon decides (its shutdown ledger), the window
 * carries it out through the chat's own Resume. This is the window's half of that for agent chats (`/acp`, `/copilot`,
 * `/claude`): a recovered chat whose verdict says `restart` AND `continue` (it was working, or waiting on the user,
 * when the replace was announced) is resumed without a click; a chat that was done stays recovered, read-only, until
 * the user acts. Only a real resume is automatic — a chat with no conversation to resume would start over, which is
 * never done behind the user's back.
 */
export interface ContinuableWire {
  restart?: boolean;
  continue?: boolean;
  why?: string;
}

export function readContinuable(value: unknown): ContinuableWire | null {
  if (!value || typeof value !== 'object') return null;
  const v = value as Record<string, unknown>;
  return {
    restart: v.restart === true,
    continue: v.continue === true,
    ...(typeof v.why === 'string' ? { why: v.why } : {})
  };
}

/** Resume this recovered chat by itself: the daemon said so, and the chat resumes its conversation rather than starting over. */
export function shouldAutoResume(continuable: unknown, resumes: boolean): boolean {
  const c = readContinuable(continuable);
  return !!c && c.restart === true && c.continue === true && resumes;
}

/** The continuation the daemon sent as a resumed chat's first prompt (`*.created {continued}`), or null. */
export function continuedPrompt(payload: unknown): string | null {
  const c = payload && typeof payload === 'object' ? (payload as { continued?: unknown }).continued : undefined;
  return typeof c === 'string' && c.trim() !== '' ? c : null;
}

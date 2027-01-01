/** The earlier conversations of an `/acp` chat's agent. The agent keeps them; its host asks it (`acp:conversations`). */
import { tryRequest, type RpcOutcome } from './rpc';
import type { ListedConversation } from './claude-conversations';

export interface AcpConversation extends ListedConversation {
  /** The chat that has it open now, by its session id. */
  openIn?: string | null;
}

export interface AcpConversationPage {
  /** False: this agent cannot list its conversations, or cannot open one again. */
  supported: boolean;
  items: AcpConversation[];
  nextCursor?: string | null;
}

/** The host asks the agent, which may take 30 seconds. */
const SILENCE_MS = 40_000;

export function listAcpConversations(
  sessionId: string, what: { query: string; cursor: string | null }, signal: AbortSignal
): Promise<RpcOutcome<AcpConversationPage>> {
  return tryRequest<AcpConversationPage>('acp:conversations', {
    sessionId,
    ...(what.query ? { query: what.query } : {}),
    ...(what.cursor ? { cursor: what.cursor } : {})
  }, { signal, timeoutMs: SILENCE_MS });
}

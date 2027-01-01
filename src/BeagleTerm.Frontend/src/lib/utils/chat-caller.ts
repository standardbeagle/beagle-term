/**
 * What an `/acp` agent posts and waits as: its chat is no process, so the daemon calls it by this prefix and the chat's session id
 * (`AgentChatCallers.Prefix`).
 */
const ACP_CALLER = 'acp-';

export const acpCallerId = (sessionId: string): string => ACP_CALLER + sessionId;

/** An `/acp` chat's id, which names no terminal, wherever the chat is. */
export const isChatCaller = (processId: string): boolean => processId.startsWith(ACP_CALLER);

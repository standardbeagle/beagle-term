/**
 * Where a turn stands in a chat's transcript, and what its end or an interruption does to the entries it holds. Pure,
 * and the same for every agent (model: claude-chat-answer).
 *
 * A turn's entries are those after the entry marked `endsTurn`. Prompts at the end that nothing has answered yet are
 * not its own: Ctrl+Enter shows the next prompt while the agent is still reporting the end of the turn it interrupts.
 */
import { endStreaming, type ChatMessage, type ToolCallEntry, type WorkState } from './ai-chat.svelte';

/** The running turn's entries: `[from, to)`. Empty when nothing came after the last turn's end. */
function turnRange(messages: ChatMessage[]): { from: number; to: number } {
  const from = messages.findLastIndex((m) => m.endsTurn) + 1;
  let to = messages.length;
  while (to > from + 1 && messages[to - 1].role === 'user') to--;
  return { from, to };
}

/** Its state is settled: nothing more is heard of this call. `at`: when, if that is known. */
function settled<T extends { state: WorkState; endedAt?: Date }>(entry: T, state: WorkState, at: Date | undefined): T {
  const endedAt = entry.endedAt ?? at;
  return { ...entry, state, ...(endedAt ? { endedAt } : {}) };
}

/** A call or a thought that was still going stops as `interrupted`; a subagent in the background goes on. */
function cutOff(m: ChatMessage, at: Date | undefined, andBackground = false): ChatMessage {
  if (m.role === 'thinking' && m.state === 'running') return { ...settled(m, 'interrupted', at), isStreaming: false };
  if (m.role === 'tool' && m.state === 'running' && (andBackground || !m.subagent?.background)) return settled(m, 'interrupted', at);
  return m;
}

/** Calls of a subagent that goes on in the background go on with it. */
function inBackground(messages: ChatMessage[]): (m: ChatMessage) => boolean {
  const calls = new Map(messages.flatMap((m): [string, ToolCallEntry][] => (m.role === 'tool' ? [[m.id, m]] : [])));
  return (m) => {
    for (let at = m.role === 'tool' ? m : undefined; at; at = at.parentId ? calls.get(at.parentId) : undefined) {
      if (at.subagent?.background && at.state === 'running') return true;
    }
    return false;
  };
}

/** The user stopped the running turn, or sent something that overtook it: its last entry says so. */
export function interruptTurn(messages: ChatMessage[], at?: Date): ChatMessage[] {
  const { from, to } = turnRange(messages);
  if (from >= to) return messages;
  let last = to - 1;
  while (last >= from && !showsInterruption(messages[last])) last--;
  const goesOn = inBackground(messages);
  return messages.map((m, i) => {
    if (i < from || i >= to) return m;
    const cut = goesOn(m) ? m : cutOff(m, at);
    const quiet = cut.isStreaming ? { ...cut, isStreaming: false } : cut;
    return i === last ? { ...quiet, interrupted: true } : quiet;
  });
}

/** The subagent `id` is over: a call of its own that has no result gets none any more. */
export function subagentOver(messages: ChatMessage[], id: string, at?: Date): ChatMessage[] {
  return messages.map((m) => {
    if (m.role !== 'tool' || m.parentId !== id || m.state !== 'running') return m;
    return settled(m, 'interrupted', at);
  });
}

/** The agent ended its turn: nothing of it is still being written, and what comes next is another one's. */
export function endTurn(messages: ChatMessage[], at?: Date): ChatMessage[] {
  const { from, to } = turnRange(messages);
  if (from >= to) return endStreaming(messages);
  const goesOn = inBackground(messages);
  return endStreaming(messages.map((m, i) => {
    if (i < from || i >= to) return m;
    const cut = goesOn(m) ? m : cutOff(m, at);
    return i === to - 1 ? { ...cut, endsTurn: true } : cut;
  }));
}

/** The agent is gone: what was still going never finishes. */
export function agentGone(messages: ChatMessage[], at?: Date): ChatMessage[] {
  const working = messages.some((m) => m.isStreaming || ((m.role === 'tool' || m.role === 'thinking') && m.state === 'running'));
  return (working ? interruptTurn(messages, at) : messages).map((m) => cutOff(m, at, true));
}

/** The last thing the agent said in the running turn, or -1. */
export function lastProseOfTurn(messages: ChatMessage[]): number {
  const { from, to } = turnRange(messages);
  for (let i = to - 1; i >= from; i--) if (messages[i].role === 'assistant') return i;
  return -1;
}

/** Whether the running turn was interrupted. */
export function turnInterrupted(messages: ChatMessage[]): boolean {
  const { from, to } = turnRange(messages);
  return messages.slice(from, to).some((m) => m.interrupted);
}

/** The app's own notes, and what a subagent did, are not where the agent stopped. */
const showsInterruption = (m: ChatMessage) => m.role !== 'tools' && m.role !== 'system' && !isNested(m);

const isNested = (m: ChatMessage) => m.role === 'tool' && m.parentId !== undefined;

/** The call the agent carries out now: the first of the running turn that has no result yet. It does not wait for one in the background. */
export function runningCall(messages: ChatMessage[]): ToolCallEntry | undefined {
  const { from, to } = turnRange(messages);
  return messages.slice(from, to).find((m): m is ToolCallEntry => m.role === 'tool' && !isNested(m) && m.state === 'running' && !m.subagent?.background);
}

/**
 * What an unfinished call waits for while the agent asks about the call `asked`: the user, when it is that call or the
 * subagent that made it, or its turn, when the same agent made it after that call. Subagents run side by side.
 */
export function callWaits(messages: ChatMessage[], call: ToolCallEntry, asked: string): 'user' | 'turn' | undefined {
  if (call.state !== 'running') return undefined;
  const at = messages.findIndex((m) => m.role === 'tool' && m.id === asked);
  const asking = messages[at];
  for (let m: ChatMessage | undefined = asking; m?.role === 'tool'; m = subagentOf(messages, m.id)) if (m.id === call.id) return 'user';
  return asking?.role === 'tool' && !call.subagent && call.parentId === asking.parentId && messages.indexOf(call) > at ? 'turn' : undefined;
}

/** The subagent a call belongs to, or undefined for one of the agent's own. */
export function subagentOf(messages: ChatMessage[], callId: string | undefined): ToolCallEntry | undefined {
  const byId = (id: string | undefined) => messages.find((m): m is ToolCallEntry => m.role === 'tool' && m.id === id);
  return byId(byId(callId)?.parentId);
}

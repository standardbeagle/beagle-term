/**
 * What a `/claude` chat's header says: the phase the chat is in, and the one place that puts it in words.
 */
import { SIGNED_OUT, type AiChatSession } from './ai-chat.svelte';
import type { ChatRefusal } from './chat-queue';
import { dayTime } from '$lib/utils/formats.svelte';

export type ClaudePhase =
  /** Not usable yet, and something is on its way. `doing`: what, when it is not a new CLI. */
  | { phase: 'starting'; doing?: 'attach' | 'read-record' | 'wake' }
  /** Takes a prompt. `after`: what it just came through. A chat at rest is ready too: a prompt starts it again. */
  | { phase: 'ready'; after?: 'start' | 'attach'; model?: string }
  | { phase: 'ready'; after: 'rest'; error?: string | null }
  /** A turn runs. `doing`: the tool it uses, or that it answers. */
  | { phase: 'working'; doing?: 'answer' | { tool: string } }
  /** It would refuse a prompt: signed out, or its usage limit is reached. */
  | { phase: 'refuses'; refusal: ChatRefusal }
  /** Takes no prompt, though its CLI may run or be started again. */
  | { phase: 'not-ready'; why: 'silent' | 'start-failed' | 'attach-silent' | 'attach-failed' | 'held-elsewhere' | 'disconnected' }
  /** Nothing runs behind it here. */
  | { phase: 'ended'; exitCode: number | null }
  | { phase: 'ended'; why: 'daemon-restarted' | 'record' | 'record-unavailable' | 'in-terminal' | 'terminal-exited' };

const STARTING = { attach: 'Reattaching...', 'read-record': 'Reading the saved record...', wake: 'Starting again...' };

const NOT_READY = {
  silent: 'Not ready',
  'start-failed': 'Failed to start',
  'attach-silent': 'Could not reattach',
  'attach-failed': 'Reattach failed',
  'held-elsewhere': 'Held by another window',
  disconnected: 'Disconnected'
};

const ENDED = {
  'daemon-restarted': 'Session daemon restarted',
  record: 'Saved record (read-only)',
  'record-unavailable': 'Transcript unavailable',
  'in-terminal': 'In a terminal',
  'terminal-exited': 'Terminal exited'
};

export function claudePhaseText(now: ClaudePhase): string {
  switch (now.phase) {
    case 'starting': return now.doing ? STARTING[now.doing] : 'Starting...';
    case 'ready':
      switch (now.after) {
        case 'start': return now.model ? `Connected (${now.model})` : 'Connected';
        case 'attach': return 'Reattached';
        case 'rest': return now.error ?? 'Finished, stopped to save memory';
        default: return 'Ready';
      }
    case 'working':
      if (!now.doing) return 'Thinking...';
      return now.doing === 'answer' ? 'Responding...' : `Using ${now.doing.tool}...`;
    case 'refuses':
      if (now.refusal.why === 'signed-out') return SIGNED_OUT;
      return now.refusal.until === null ? 'Limit reached' : `Limit reached until ${dayTime(now.refusal.until, Date.now())}`;
    case 'not-ready': return NOT_READY[now.why];
    case 'ended':
      if ('why' in now) return ENDED[now.why];
      return now.exitCode === null ? 'Ended' : `Exited (${now.exitCode})`;
  }
}

/** Shows the phase in the chat's header. It counts as a sign of life, as every status does. */
export function showPhase(session: Pick<AiChatSession, 'updateStatus' | 'lastResponse'>, now: ClaudePhase): void {
  session.updateStatus(claudePhaseText(now), session.lastResponse);
}

/** No turn runs (any more): ready, if its host is there. */
export function showIdle(session: Pick<AiChatSession, 'updateStatus' | 'lastResponse' | 'isConnected'>): void {
  showPhase(session, session.isConnected ? { phase: 'ready' } : { phase: 'not-ready', why: 'disconnected' });
}

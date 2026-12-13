/**
 * The one reader left of the Copilot SDK integration: a recorded `copilot` chat's transcript.
 *
 * BeagleTerm no longer runs the Copilot SDK (Copilot CLI is the ACP agent `copilot`). Desktops
 * still hold `kind: 'copilot'` attachments, and their hosts still hold those chats' transcripts,
 * so restore asks `copilot:transcript` for each record and reopens a found one read-only
 * (LegacyCopilotChat). The request never deletes anything; closing the chat forgets only the
 * layout record.
 */
import { tryRequest, type RpcOutcome } from './rpc';
import type { ChatMessage } from './ai-chat.svelte';

/** One line of a legacy transcript, as the daemon's `copilot.transcript` reports it. */
export interface LegacyCopilotMessage {
  role: 'assistant' | 'tool' | 'system' | 'user';
  content: string;
}

/** `copilot:transcript:result`'s `result`. `found: false` — the host has no transcript for it. */
export interface LegacyCopilotTranscript {
  sessionId: string;
  found: boolean;
  messages?: LegacyCopilotMessage[] | null;
  lastActivityUtc?: string;
}

/** Silence budget for one transcript read — the file may be large and the host slow. */
export const LEGACY_TRANSCRIPT_TIMEOUT_MS = 20_000;

/** Reads a legacy Copilot chat's transcript from the host its session manager names. */
export async function requestCopilotTranscript(
  sessionManagerId: string | undefined,
  sessionId: string,
  timeoutMs = LEGACY_TRANSCRIPT_TIMEOUT_MS
): Promise<RpcOutcome<LegacyCopilotTranscript>> {
  const outcome = await tryRequest<{ result?: LegacyCopilotTranscript }>(
    'copilot:transcript',
    { sessionManagerId, sessionId },
    {
      resultTypes: ['copilot:transcript:result'],
      errorTypes: ['copilot:transcript:error'],
      timeoutMs
    }
  );
  if (!outcome.ok) return outcome;
  const result = outcome.value?.result;
  return {
    ok: true,
    value: result && typeof result === 'object'
      ? { ...result, sessionId: result.sessionId ?? sessionId, found: result.found === true }
      : { sessionId, found: false }
  };
}

/**
 * The transcript as the shared chat shell's messages. A tool line has no `tools` batch to render
 * into (that marker belongs to a live provider's tool calls), so it is shown as a system line.
 */
export function legacyTranscriptMessages(
  messages: readonly LegacyCopilotMessage[] | null | undefined,
  at: Date = new Date()
): ChatMessage[] {
  const out: ChatMessage[] = [];
  for (const m of messages ?? []) {
    if (!m || typeof m.content !== 'string' || m.content === '') continue;
    const role: ChatMessage['role'] = m.role === 'assistant' || m.role === 'user' ? m.role : 'system';
    out.push({ id: crypto.randomUUID(), role, content: m.content, timestamp: at });
  }
  return out;
}

export const LEGACY_COPILOT_NOTICE =
  'Recovered Copilot transcript — BeagleTerm no longer runs the Copilot SDK. Copilot CLI is available as an ACP agent.';
export const LEGACY_COPILOT_RESTART_LABEL = 'Start an ACP chat';

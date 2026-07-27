/**
 * Claude PTY session lifecycle utilities.
 *
 * Extracted from ClaudeChat.svelte to enable unit testing of:
 * - Protocol selection (process vs legacy)
 * - Output line parsing (JSON line splitting)
 * - Input routing (permission/question responses via process or legacy)
 */

/**
 * Determines whether to use the process:spawn protocol or legacy claude:* messages.
 * When a sessionManagerId is available, the session server can spawn claude as a PTY
 * process directly, avoiding the legacy claude:create path.
 */
export function shouldUseProcessProtocol(sessionManagerId: string | undefined): boolean {
  return !!sessionManagerId;
}

/**
 * Parses raw output data into individual JSON message objects.
 * Claude CLI with `--output-format stream-json` emits one JSON object per line.
 * Partial or non-JSON lines are silently skipped (they arrive when a line is split
 * across multiple output events).
 *
 * @returns Array of parsed JSON objects from complete lines.
 */
export function parseClaudeOutputLines(data: string): unknown[] {
  const results: unknown[] = [];
  const lines = data.split('\n');
  for (const line of lines) {
    const trimmed = line.trim();
    if (!trimmed) continue;
    try {
      results.push(JSON.parse(trimmed));
    } catch {
      // Partial line or non-JSON content — skip
    }
  }
  return results;
}

export interface ClaudeInputTarget {
  protocol: 'process' | 'legacy';
  processId?: string;
  sessionId?: string | null;
}

/**
 * Resolves the target for sending input to the Claude session.
 * Returns null if no valid target is available (no processId or sessionId yet).
 */
export function resolveInputTarget(
  useProcessProtocol: boolean,
  processId: string | null,
  sessionId: string | null
): ClaudeInputTarget | null {
  if (useProcessProtocol) {
    if (!processId) return null;
    return { protocol: 'process', processId };
  }
  if (!sessionId) return null;
  return { protocol: 'legacy', sessionId };
}

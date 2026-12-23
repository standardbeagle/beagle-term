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
 * CLI flags that put the Claude CLI into the bidirectional stream-json protocol this
 * module parses and speaks. They are not optional decoration: spawned without them the
 * CLI starts its interactive TUI, never emits the `system/init` line that marks the chat
 * connected, and the panel sits on "Starting..." forever.
 *
 * `--print` takes NO value. It is a boolean flag ("-p, --print  Print response and exit"),
 * so a value after it is parsed as the positional PROMPT — `--print -` opened every chat by
 * asking Claude to answer "-", which it replied to with "I received only a '-' with no task."
 * The prompt arrives on stdin as JSON under `--input-format stream-json`; nothing belongs on
 * the command line.
 *
 * `--permission-prompt-tool stdio` makes THIS CHAT the one that answers permission prompts and
 * questions, as `control_request`s on the same stream (see claude-messages.ts). Without it a
 * `--print` CLI has no one to ask: it denied every tool that needed approval on its own
 * (`system/permission_denied`), so the Approve dialog could never appear.
 */
export const CLAUDE_STREAM_JSON_ARGS = [
  '--input-format', 'stream-json',
  '--output-format', 'stream-json',
  '--verbose',
  '--permission-prompt-tool', 'stdio',
  '--print',
] as const;

/**
 * Builds the full argument list for spawning the Claude CLI: the stream-json protocol
 * flags first, then any user-supplied flags (`--model`, permission modes, ...).
 */
export function buildClaudeSpawnArgs(userArgs: readonly string[] = []): string[] {
  return [...CLAUDE_STREAM_JSON_ARGS, ...userArgs];
}

/**
 * Line terminator BETWEEN records — appended after each serialized object, never inside one.
 * Newlines within a message's own text are escaped by JSON.stringify and are unaffected.
 *
 * A bare LF, which is what JSON Lines specifies: "Line Terminator is '\n'". CRLF is allowed by
 * that spec only because JSON ignores whitespace around a value, not because it is a terminator.
 *
 * This was CRLF while the CLI ran under a PTY, whose line discipline completes a line on
 * carriage return — a bare LF left the message sitting unterminated in the driver, so it was
 * never delivered and the chat waited forever. On a pipe (see PipeProcessConnection) there is no
 * discipline in the way, and the CR becomes a stray byte on the end of every record.
 */
export const CLAUDE_INPUT_EOL = '\n';

/**
 * Wraps outgoing chat text in the stream-json user envelope the CLI expects on stdin.
 * Plain text is silently ignored by the CLI in this mode, so every send must go through here.
 */
export function buildClaudeUserMessage(content: string): string {
  return JSON.stringify({
    type: 'user',
    message: { role: 'user', content },
  }) + CLAUDE_INPUT_EOL;
}

/**
 * Terminal control sequences, which the CLI's own output is interleaved with because the
 * session server runs it under a PTY rather than a pipe.
 *
 *   ESC ] ... (BEL | ESC \)   OSC — window-title sets, e.g. `ESC]0;C:\...\node.exe BEL`
 *   ESC [ ... final-byte      CSI — cursor/erase, e.g. `ESC[?25l ESC[2J ESC[m ESC[H`
 *   ESC (single other byte)   two-character escapes
 *
 * ConPTY prepends a screen-init burst to the first write, so the `system/init` line arrives
 * as `ESC[?25l ESC[2J ESC[m ESC[H{"type":"system"...}`. JSON.parse rejects that outright, and
 * because unparseable lines are skipped as "probably partial", the chat silently never
 * connected and sat on "Starting..." forever. A raw ESC byte can never be part of a JSON
 * value (JSON escapes control characters as \u001b), so stripping these is lossless.
 */
const ANSI_CONTROL_SEQUENCES =
  // eslint-disable-next-line no-control-regex
  /\u001b\][^\u0007\u001b]*(?:\u0007|\u001b\\)|\u001b\[[0-?]*[ -/]*[@-~]|\u001b[@-Z\\-_]/g;

/**
 * Removes terminal control sequences from PTY output, leaving the payload text.
 */
export function stripAnsi(text: string): string {
  return text.replace(ANSI_CONTROL_SEQUENCES, '');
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
  const lines = stripAnsi(data).split('\n');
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

/** A record this app makes of the daemon's plain line about output it could not keep (`PtyOutputPump.NotKeptLocked`). */
export const OUTPUT_MISSING_SUBTYPE = 'beagleterm_output_missing';
const OUTPUT_MISSING_LINE = /^\[(earlier output is missing[^\]]*)\]$/;

/**
 * Stateful parser for a chunked byte stream of the CLI's output.
 *
 * Output arrives in arbitrary chunks (PTY reads, ring replay slices), so a record — and even a
 * single multi-byte UTF-8 character — can be cut anywhere. Decoding each chunk with a fresh
 * TextDecoder turns a split character into U+FFFD, and parsing each chunk on its own discards
 * both halves of a split record. One parser must therefore live as long as the stream: it
 * decodes with `{ stream: true }` and holds the unterminated tail until its newline arrives.
 * Live delivery and replay each use one parser for the whole stream.
 *
 * Control sequences are stripped per COMPLETE line, so one split across chunks is still seen
 * whole. CR/LF handling is the same as `parseClaudeOutputLines` (a trailing CR is trimmed).
 */
export interface ClaudeOutputParser {
  /** Feeds the next chunk; returns the records it completed. */
  push(chunk: Uint8Array): unknown[];
  /** End of stream: parses whatever unterminated tail remains. */
  flush(): unknown[];
}

export function createClaudeOutputParser(): ClaudeOutputParser {
  const decoder = new TextDecoder();
  let tail = '';

  const parseLine = (raw: string): unknown[] => {
    const trimmed = stripAnsi(raw).trim();
    if (!trimmed) return [];
    try {
      return [JSON.parse(trimmed)];
    } catch {
      const missing = OUTPUT_MISSING_LINE.exec(trimmed);
      return missing ? [{ type: 'system', subtype: OUTPUT_MISSING_SUBTYPE, detail: missing[1] }] : []; // else non-JSON noise
    }
  };

  return {
    push(chunk) {
      tail += decoder.decode(chunk, { stream: true });
      const lines = tail.split('\n');
      tail = lines.pop() ?? '';
      const results = lines.flatMap(parseLine);
      // A complete object with no newline yet (the CLI flushed the record, the terminator is
      // still to come) is delivered now rather than held; a truncated one cannot parse.
      if (tail.trim()) {
        const eager = parseLine(tail);
        if (eager.length === 1 && typeof eager[0] === 'object' && eager[0] !== null) {
          results.push(eager[0]);
          tail = '';
        }
      }
      return results;
    },
    flush() {
      const rest = tail + decoder.decode();
      tail = '';
      return parseLine(rest);
    },
  };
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

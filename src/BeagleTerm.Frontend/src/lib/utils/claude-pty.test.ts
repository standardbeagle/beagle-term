import { describe, it, expect } from 'vitest';
import {
  shouldUseProcessProtocol,
  parseClaudeOutputLines,
  createClaudeOutputParser,
  resolveInputTarget,
  buildClaudeSpawnArgs,
  buildClaudeUserMessage,
  CLAUDE_STREAM_JSON_ARGS,
  stripAnsi,
} from './claude-pty';

describe('claude-pty', () => {
  // These two guard the contract that the process:spawn migration silently broke: spawned
  // without the stream-json flags the real CLI opens its TUI and never emits the init line,
  // so the chat sits on "Starting..." forever; sent plain text it ignores the message.
  describe('buildClaudeSpawnArgs', () => {
    it('requests bidirectional stream-json so the CLI never opens its interactive TUI', () => {
      const args = buildClaudeSpawnArgs();
      expect(args).toEqual([
        '--input-format', 'stream-json',
        '--output-format', 'stream-json',
        '--verbose',
        // This chat answers permission prompts and questions; without it the CLI denies them itself.
        '--permission-prompt-tool', 'stdio',
        '--print',
      ]);
    });

    it('passes --print as a bare flag, never with a value', () => {
      // `-p, --print` is boolean. A value after it is taken as the positional PROMPT, so
      // `--print -` made every chat open by asking Claude to answer "-" — which it did:
      // "I received only a '-' with no task." The prompt belongs on stdin as stream-json.
      const args = buildClaudeSpawnArgs();
      const afterPrint = args[args.indexOf('--print') + 1];
      expect(afterPrint).toBeUndefined();
    });

    it('appends user flags after the protocol flags', () => {
      expect(buildClaudeSpawnArgs(['--model', 'opus'])).toEqual([
        ...CLAUDE_STREAM_JSON_ARGS,
        '--model',
        'opus',
      ]);
    });

    it('never drops the protocol flags, whatever the caller passes', () => {
      const args = buildClaudeSpawnArgs(['--permission-mode', 'acceptEdits']);
      expect(args).toContain('--input-format');
      expect(args).toContain('--output-format');
      expect(args.filter((a) => a === 'stream-json')).toHaveLength(2);
    });

    it('does not mutate the caller\'s array', () => {
      const userArgs = ['--model', 'opus'];
      buildClaudeSpawnArgs(userArgs);
      expect(userArgs).toEqual(['--model', 'opus']);
    });
  });

  describe('PTY control sequences', () => {
    // Captured from a real run: ConPTY prepends a screen-init burst to the first write and
    // appends an OSC window-title set. JSON.parse rejects both, and the "skip partial lines"
    // branch then swallowed the failure — the chat hung on "Starting..." with no error.
    it('parses the init line despite the ConPTY screen-init prefix', () => {
      const line =
        '\u001b[?25l\u001b[2J\u001b[m\u001b[H' +
        '{"type":"system","subtype":"init","model":"mock-claude-test"}\r\n';

      expect(parseClaudeOutputLines(line)).toEqual([
        { type: 'system', subtype: 'init', model: 'mock-claude-test' },
      ]);
    });

    it('parses a line followed by an OSC window-title sequence', () => {
      const line =
        '{"type":"result","subtype":"success"}\r\n' +
        '\u001b]0;C:\\Program Files\\nodejs\\node.exe\u0007';

      expect(parseClaudeOutputLines(line)).toEqual([
        { type: 'result', subtype: 'success' },
      ]);
    });

    it('handles an OSC sequence terminated by ST instead of BEL', () => {
      const line = '\u001b]0;title\u001b\\{"type":"system"}\n';
      expect(parseClaudeOutputLines(line)).toEqual([{ type: 'system' }]);
    });

    it('keeps escaped control characters inside JSON string values intact', () => {
      // \u001b inside a JSON string is the six-character escape, not a raw ESC byte,
      // so the stripper must not touch it.
      const line = '{"type":"assistant","text":"\\u001b[31mred\\u001b[0m"}\n';
      const [parsed] = parseClaudeOutputLines(line) as Array<{ text: string }>;
      expect(parsed.text).toBe('\u001b[31mred\u001b[0m');
    });

    it('strips sequences without disturbing surrounding payload text', () => {
      expect(stripAnsi('\u001b[2Jhello\u001b[0m world')).toBe('hello world');
      expect(stripAnsi('no escapes here')).toBe('no escapes here');
    });

    it('still parses clean pipe output that carries no control sequences', () => {
      expect(parseClaudeOutputLines('{"type":"system"}\n{"type":"result"}\n')).toEqual([
        { type: 'system' },
        { type: 'result' },
      ]);
    });
  });

  describe('buildClaudeUserMessage', () => {
    // The CLI is spawned on pipes now, so there is no line discipline to satisfy and "\n" is the
    // protocol's own terminator. Under the old PTY transport this had to be "\r\n": a bare "\n"
    // left the message unterminated in the driver, so it was never delivered and the chat waited
    // forever. On a pipe the CR is not a terminator at all, just a stray byte on every JSON line.
    it('terminates the line with a bare newline, as the pipe protocol specifies', () => {
      const line = buildClaudeUserMessage('hi');
      expect(line.endsWith('\n')).toBe(true);
      expect(line.endsWith('\r\n')).toBe(false);
    });

    it('wraps content in the stream-json user envelope with a trailing newline', () => {
      const line = buildClaudeUserMessage('What is 2+2?');
      expect(line.endsWith('\n')).toBe(true);
      expect(JSON.parse(line)).toEqual({
        type: 'user',
        message: { role: 'user', content: 'What is 2+2?' },
      });
    });

    it('produces exactly one line for multi-line content', () => {
      // A raw newline in the payload would split the frame and corrupt the protocol.
      const line = buildClaudeUserMessage('line one\nline two');
      expect(line.trimEnd().split('\n')).toHaveLength(1);
      expect(JSON.parse(line).message.content).toBe('line one\nline two');
    });

    it('round-trips through the output parser', () => {
      const [parsed] = parseClaudeOutputLines(buildClaudeUserMessage('hi'));
      expect(parsed).toEqual({ type: 'user', message: { role: 'user', content: 'hi' } });
    });
  });

  describe('shouldUseProcessProtocol', () => {
    it('returns true when sessionManagerId is provided', () => {
      expect(shouldUseProcessProtocol('sm-123')).toBe(true);
    });

    it('returns false when sessionManagerId is undefined', () => {
      expect(shouldUseProcessProtocol(undefined)).toBe(false);
    });

    it('returns false when sessionManagerId is empty string', () => {
      expect(shouldUseProcessProtocol('')).toBe(false);
    });
  });

  describe('parseClaudeOutputLines', () => {
    it('parses single JSON line', () => {
      const data = '{"type":"system","subtype":"init","model":"claude-4"}\n';
      const results = parseClaudeOutputLines(data);
      expect(results).toHaveLength(1);
      expect(results[0]).toEqual({ type: 'system', subtype: 'init', model: 'claude-4' });
    });

    it('parses multiple JSON lines', () => {
      const data = [
        '{"type":"system","subtype":"init"}',
        '{"type":"assistant","message":{"content":[]}}',
        '{"type":"result","total_cost_usd":0.01}',
      ].join('\n');
      const results = parseClaudeOutputLines(data);
      expect(results).toHaveLength(3);
      expect((results[0] as any).type).toBe('system');
      expect((results[1] as any).type).toBe('assistant');
      expect((results[2] as any).type).toBe('result');
    });

    it('skips empty lines', () => {
      const data = '{"type":"system"}\n\n\n{"type":"result"}\n';
      const results = parseClaudeOutputLines(data);
      expect(results).toHaveLength(2);
    });

    it('skips non-JSON noise lines without throwing', () => {
      // Whole-string parsing is only for complete input; a record cut across chunks is the
      // stateful parser's job (see createClaudeOutputParser below), never "skipped as partial".
      const results = parseClaudeOutputLines('not json\n{"type":"system"}\nplain text\n');
      expect(results).toEqual([{ type: 'system' }]);
    });

    it('returns empty array for empty input', () => {
      expect(parseClaudeOutputLines('')).toEqual([]);
    });

    it('returns empty array for whitespace-only input', () => {
      expect(parseClaudeOutputLines('   \n  \n')).toEqual([]);
    });

    it('handles lines without trailing newline', () => {
      const data = '{"type":"system"}';
      const results = parseClaudeOutputLines(data);
      expect(results).toHaveLength(1);
    });

    it('preserves nested JSON structures', () => {
      const data = '{"type":"assistant","message":{"content":[{"type":"text","text":"hello"}]}}\n';
      const results = parseClaudeOutputLines(data);
      expect(results).toHaveLength(1);
      const msg = results[0] as any;
      expect(msg.message.content[0].text).toBe('hello');
    });
  });

  describe('createClaudeOutputParser (chunked stream)', () => {
    const enc = new TextEncoder();
    const records = [
      { type: 'system', subtype: 'init', model: 'claude-4' },
      { type: 'assistant', message: { content: [{ type: 'text', text: 'héllo wörld 世界 \u{1F600} done' }] } },
      { type: 'result', total_cost_usd: 0.01 },
    ];
    // CRLF endings and an ANSI burst, as a PTY-era stream carries them.
    const stream = enc.encode(
      '\u001b[?25l\u001b[2J' + records.map((r) => JSON.stringify(r)).join('\r\n') + '\r\n'
    );

    function feed(cuts: number[]): unknown[] {
      const parser = createClaudeOutputParser();
      const out: unknown[] = [];
      let prev = 0;
      for (const cut of [...cuts, stream.length]) {
        out.push(...parser.push(stream.slice(prev, cut)));
        prev = cut;
      }
      out.push(...parser.flush());
      return out;
    }

    it('yields every record when the stream arrives whole', () => {
      expect(feed([])).toEqual(records);
    });

    it('yields every record when split at EVERY single byte offset (incl. mid-multibyte)', () => {
      for (let cut = 1; cut < stream.length; cut++) {
        expect(feed([cut])).toEqual(records);
      }
    });

    it('yields every record when delivered one byte at a time', () => {
      const all = Array.from({ length: stream.length - 1 }, (_, i) => i + 1);
      expect(feed(all)).toEqual(records);
    });

    it('splits inside a multibyte character without producing U+FFFD', () => {
      const emoji = enc.encode(JSON.stringify({ t: '\u{1F600}' }) + '\n');
      const mid = emoji.indexOf(0xf0) + 2; // 2 of the emoji's 4 bytes
      const parser = createClaudeOutputParser();
      expect(parser.push(emoji.slice(0, mid))).toEqual([]);
      expect(parser.push(emoji.slice(mid))).toEqual([{ t: '\u{1F600}' }]);
    });

    it('holds an unterminated record until its newline, then delivers it once', () => {
      const parser = createClaudeOutputParser();
      expect(parser.push(enc.encode('{"type":"res'))).toEqual([]);
      expect(parser.push(enc.encode('ult"}'))).toEqual([{ type: 'result' }]);
      expect(parser.push(enc.encode('\n'))).toEqual([]);
    });

    it('does not strip a control sequence that is split across chunks', () => {
      const parser = createClaudeOutputParser();
      expect(parser.push(enc.encode('\u001b[?2'))).toEqual([]);
      expect(parser.push(enc.encode('5l{"type":"system"}\n'))).toEqual([{ type: 'system' }]);
    });

    it('passes on the daemon\'s line about output it could not keep, and what follows it', () => {
      const parser = createClaudeOutputParser();
      expect(parser.push(enc.encode('{"type":"assi\n[earlier output is missing: 23 KB could not be kept]\nrest"}\n{"type":"result"}\n'))).toEqual([
        { type: 'system', subtype: 'beagleterm_output_missing', detail: 'earlier output is missing: 23 KB could not be kept' },
        { type: 'result' }
      ]);
    });

    it('flush drops a tail that never completed instead of throwing', () => {
      const parser = createClaudeOutputParser();
      expect(parser.push(enc.encode('{"type":"sys'))).toEqual([]);
      expect(parser.flush()).toEqual([]);
    });
  });

  describe('resolveInputTarget', () => {
    it('returns process target when using process protocol with valid processId', () => {
      const target = resolveInputTarget(true, 'proc-1', null);
      expect(target).toEqual({ protocol: 'process', processId: 'proc-1' });
    });

    it('returns null when using process protocol without processId', () => {
      const target = resolveInputTarget(true, null, 'session-1');
      expect(target).toBeNull();
    });

    it('returns legacy target when not using process protocol with valid sessionId', () => {
      const target = resolveInputTarget(false, null, 'session-1');
      expect(target).toEqual({ protocol: 'legacy', sessionId: 'session-1' });
    });

    it('returns null when not using process protocol without sessionId', () => {
      const target = resolveInputTarget(false, null, null);
      expect(target).toBeNull();
    });

    it('prefers process protocol even when sessionId is available', () => {
      const target = resolveInputTarget(true, 'proc-1', 'session-1');
      expect(target).toEqual({ protocol: 'process', processId: 'proc-1' });
    });
  });
});

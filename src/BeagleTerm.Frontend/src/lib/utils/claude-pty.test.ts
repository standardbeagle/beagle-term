import { describe, it, expect } from 'vitest';
import {
  shouldUseProcessProtocol,
  parseClaudeOutputLines,
  resolveInputTarget,
} from './claude-pty';

describe('claude-pty', () => {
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

    it('skips non-JSON lines without throwing', () => {
      const data = 'not json\n{"type":"system"}\npartial {broken\n';
      const results = parseClaudeOutputLines(data);
      expect(results).toHaveLength(1);
      expect((results[0] as any).type).toBe('system');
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

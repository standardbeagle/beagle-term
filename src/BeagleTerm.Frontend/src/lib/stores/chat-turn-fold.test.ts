import { describe, it, expect } from 'vitest';
import {
  editShare, foldCountsText, foldElapsedMs, foldEntries, formatTurnDuration, layoutTranscript, parseTurnFold,
  standingRows, type ChatTurnFold
} from './chat-turn-fold';
import type { ChatMessage } from './ai-chat.svelte';

function msg(id: string, role: 'user' | 'assistant' | 'system' | 'tools', content: string, extra: object = {}): ChatMessage {
  return { id, role, content, timestamp: new Date(0), ...extra } as ChatMessage;
}

function wireFold(extra: Record<string, unknown> = {}) {
  return {
    ordinal: 3, state: 'completed', startedAt: 1000, endedAt: 42_000, elapsedMs: 41_000,
    counts: { tools: 5, edits: 2, commands: 3, commandsFailed: 1, reads: 0, searches: 0, fetches: 0, other: 0, failed: 1 },
    latest: { id: 'c3', kind: 'execute', title: 'npm test', status: 'failed' },
    rows: [
      { id: 'e1', kind: 'edit', title: 'a.ts', path: '/w/a.ts', status: 'completed', afterSeg: 1, folded: true, ms: 10 },
      { id: 'c3', kind: 'execute', title: 'npm test', status: 'failed', afterSeg: 2, folded: false, ms: 900 }
    ],
    rowsOmitted: 0,
    segments: [
      { key: '3:0', index: 0, folded: false },
      { key: '3:1', index: 1, folded: true },
      { key: '3:2', index: 2, folded: false }
    ],
    anchorSegment: 1, hasFold: true, awaitingUser: false,
    ...extra
  };
}

function fold(extra: Record<string, unknown> = {}): ChatTurnFold {
  return parseTurnFold(wireFold(extra), 0)!;
}

describe('parseTurnFold', () => {
  it('reads the daemon snapshot', () => {
    const f = fold();
    expect(f.ordinal).toBe(3);
    expect(f.rows).toHaveLength(2);
    expect(f.rows[0].path).toBe('/w/a.ts');
    expect(f.segments.map((s) => s.folded)).toEqual([false, true, false]);
  });

  it('refuses what is not a fold', () => {
    expect(parseTurnFold(null)).toBeNull();
    expect(parseTurnFold({ ordinal: 1, state: 'bogus' })).toBeNull();
    expect(parseTurnFold({ state: 'running' })).toBeNull();
  });

  it('drops rows and segments without an id', () => {
    const f = parseTurnFold(wireFold({ rows: [{ title: 'x' }], segments: [{ index: 0 }] }))!;
    expect(f.rows).toEqual([]);
    expect(f.segments).toEqual([]);
  });
});

describe('fold line words', () => {
  it('names only what happened, with command failures beside the commands', () => {
    expect(foldCountsText(fold().counts)).toBe('Edited 2 files · ran 3 commands (1 failed)');
    expect(foldCountsText({ tools: 13, edits: 4, commands: 3, commandsFailed: 0, reads: 12, searches: 0, fetches: 0, other: 0, failed: 0, denied: 0, subagents: 0 }))
      .toBe('Edited 4 files · ran 3 commands · read 12 files');
    expect(foldCountsText({ tools: 1, edits: 0, commands: 0, commandsFailed: 0, reads: 1, searches: 0, fetches: 0, other: 0, failed: 1, denied: 0, subagents: 0 }))
      .toBe('Read 1 file · 1 failed');
  });

  it('formats durations', () => {
    expect(formatTurnDuration(41_000)).toBe('41s');
    expect(formatTurnDuration(130_000)).toBe('2m 10s');
    expect(formatTurnDuration(3_780_000)).toBe('1h 03m');
  });

  it('counts a running turn on from when it was received, and a settled one not at all', () => {
    const running = fold({ state: 'running' });
    expect(foldElapsedMs(running, 5_000, true)).toBe(46_000);
    expect(foldElapsedMs(running, 5_000, false)).toBe(41_000);
    expect(foldElapsedMs(fold(), 5_000, true)).toBe(41_000);
  });

  it('the edit share is edits over calls', () => {
    expect(editShare(fold().counts)).toBeCloseTo(0.4);
  });
});

describe('layoutTranscript (D17: your message, the work, the answer)', () => {
  const messages = [
    msg('u', 'user', 'fix it'),
    msg('a0', 'assistant', 'A long finding that stays in front.', { segKey: '3:0' }),
    msg('a1', 'assistant', 'Running the tests.', { segKey: '3:1' }),
    msg('a2', 'assistant', 'The answer.', { segKey: '3:2' }),
    // Where the final fold arrived on a replay: after the answer.
    msg('m', 'tools', '', { turnKey: '3' })
  ];

  it('puts the fold before the first prose at its anchor, and the folded narration inside it', () => {
    const items = layoutTranscript(messages, { '3': fold() });
    expect(items.map((i) => (i.kind === 'message' ? i.message.id : i.kind.toUpperCase()))).toEqual(['u', 'a0', 'FOLD', 'a2']);
    const f = items[2];
    expect(f.kind === 'fold' && f.folded.map((m) => m.id)).toEqual(['a1']);
  });

  it('falls back to the marker when no prose of the turn reaches the anchor', () => {
    const items = layoutTranscript(
      [msg('u', 'user', 'go'), msg('a0', 'assistant', 'Long', { segKey: '3:0' }), msg('m', 'tools', '', { turnKey: '3' })],
      { '3': fold({ segments: [{ key: '3:0', index: 0, folded: false }], anchorSegment: 1 }) }
    );
    expect(items.map((i) => (i.kind === 'message' ? i.message.id : i.kind.toUpperCase()))).toEqual(['u', 'a0', 'FOLD']);
  });

  it('leaves a transcript with no folds exactly as it was', () => {
    const plain = [msg('u', 'user', 'hi'), msg('a', 'assistant', 'hello', { segKey: '9:0' })];
    expect(layoutTranscript(plain, {}).map((i) => i.kind === 'message' && i.message.id)).toEqual(['u', 'a']);
  });

  it('a turn without a fold (text only) shows no fold line', () => {
    const items = layoutTranscript(messages, { '3': fold({ hasFold: false }) });
    expect(items.some((i) => i.kind === 'fold')).toBe(false);
  });
});

describe('fold body', () => {
  it('interleaves folded prose and folded calls in the order they happened', () => {
    const f = fold({
      rows: [
        { id: 'r1', kind: 'read', title: 'a', status: 'completed', afterSeg: 1, folded: true, ms: 1 },
        { id: 'r2', kind: 'read', title: 'b', status: 'completed', afterSeg: 2, folded: true, ms: 1 },
        { id: 'f', kind: 'execute', title: 'x', status: 'failed', afterSeg: 2, folded: false, ms: 1 }
      ],
      segments: [{ key: '3:0', index: 0, folded: true }, { key: '3:1', index: 1, folded: true }]
    });
    const entries = foldEntries(f, [msg('a1', 'assistant', 'second', { segKey: '3:1' }), msg('a0', 'assistant', 'first', { segKey: '3:0' })]);
    expect(entries.map((e) => (e.kind === 'row' ? e.row.id : e.message.id))).toEqual(['a0', 'r1', 'a1', 'r2']);
    expect(standingRows(f).map((r) => r.id)).toEqual(['f']);
  });
});

import { describe, it, expect } from 'vitest';
import type { TerminalOutput } from '$lib/types';
import { coalesceText } from './text-coalesce';

const t = (content: string, stream = 'stdout') =>
  ({ type: 'text', block: { content, stream, timestamp: '' } }) as TerminalOutput;
const obj = { type: 'object', data: { kind: 'generic' } } as unknown as TerminalOutput;
const contents = (out: TerminalOutput[]) => out.map((o) => (o.type === 'text' ? o.block.content : o.type));

describe('coalesceText', () => {
  it('merges a run of lines into one record', () => {
    const out = coalesceText(Array.from({ length: 5_000 }, (_, i) => t(`line ${i}`)));
    expect(out).toHaveLength(1);
    expect((out[0] as { block: { content: string } }).block.content.split('\n')).toHaveLength(5_000);
  });

  it('returns the same array when nothing merges', () => {
    const items = [t('a'), obj, t('b'), t('c', 'stderr')];
    expect(coalesceText(items)).toBe(items);
  });

  it('never merges across another record or another stream', () => {
    expect(contents(coalesceText([t('a'), t('b'), obj, t('c'), t('d'), t('e', 'stderr'), t('f', 'stderr')])))
      .toEqual(['a\nb', 'object', 'c\nd', 'e\nf']);
    expect(contents(coalesceText([t('a'), obj, t('b'), t('c')]))).toEqual(['a', 'object', 'b\nc']);
  });

  it('does not double a newline a line already ends with, and resets colours between lines', () => {
    expect(contents(coalesceText([t('a\n'), t('b')]))).toEqual(['a\nb']);
    expect(contents(coalesceText([t('\x1b[31mred'), t('plain')]))).toEqual(['\x1b[31mred\x1b[0m\nplain']);
  });

  it('bounds a merged record', () => {
    const out = coalesceText(Array.from({ length: 100 }, () => t('x'.repeat(99))), 1000);
    expect(out.length).toBeGreaterThanOrEqual(10);
    for (const o of out) expect((o as { block: { content: string } }).block.content.length).toBeLessThan(1000);
  });

  it('leaves the records it did not merge as they were', () => {
    const first = t('a');
    const items = [first, obj, t('b'), t('c')];
    expect(coalesceText(items)[0]).toBe(first);
  });
});

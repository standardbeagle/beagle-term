import { describe, it, expect } from 'vitest';
import type { TerminalOutput } from '$lib/types';
import { appendCappedOutputs, outputWeight, truncateOutput, MAX_OUTPUTS } from './execution-output-cap';

function text(content: string): TerminalOutput {
  return { type: 'text', block: { content, stream: 'stdout', timestamp: '' } } as TerminalOutput;
}

function chars(outputs: readonly TerminalOutput[]): number {
  return outputs.reduce((n, o) => n + outputWeight(o), 0);
}

describe('execution output cap', () => {
  it('keeps the tail of one huge output behind a marker', () => {
    const big = 'a'.repeat(5_000) + 'THE-END';
    const out = truncateOutput(text(big), 1_000) as Extract<TerminalOutput, { type: 'text' }>;
    expect(out.block.content.endsWith('THE-END')).toBe(true);
    expect(out.block.content).toContain('4,007 earlier characters');
    expect(out.block.content.length).toBeLessThan(1_100);

    const err = truncateOutput({ type: 'error', message: 'e'.repeat(3_000) }, 1_000) as { message: string };
    expect(err.message.length).toBeLessThan(1_100);
  });

  it('bounds the size of an execution by dropping its oldest outputs, never the newest', () => {
    let outputs: TerminalOutput[] = [];
    for (let i = 0; i < 100; i++) {
      outputs = appendCappedOutputs(outputs, [text(`${i}:` + 'x'.repeat(98))], { maxChars: 2_000 });
    }
    expect(chars(outputs)).toBeLessThanOrEqual(2_000);
    expect((outputs.at(-1) as Extract<TerminalOutput, { type: 'text' }>).block.content.startsWith('99:')).toBe(true);
  });

  it('never drops the pty record that binds a block to its terminal', () => {
    let outputs: TerminalOutput[] = [{ type: 'pty', args: [], attachSessionId: 'p-1' }];
    for (let i = 0; i < 50; i++) outputs = appendCappedOutputs(outputs, [text('y'.repeat(100))], { maxChars: 500 });
    expect(outputs[0]).toEqual({ type: 'pty', args: [], attachSessionId: 'p-1' });
    expect(chars(outputs)).toBeLessThanOrEqual(500);
  });

  it('keeps the count cap, and does not touch the array it was given', () => {
    const start = Array.from({ length: MAX_OUTPUTS }, (_, i) => text(String(i)));
    const next = appendCappedOutputs(start, [text('new')]);
    expect(next).toHaveLength(MAX_OUTPUTS);
    expect(start).toHaveLength(MAX_OUTPUTS);
    expect((next[0] as Extract<TerminalOutput, { type: 'text' }>).block.content).toBe('1');
  });
});

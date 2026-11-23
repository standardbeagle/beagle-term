import { describe, it, expect } from 'vitest';
import { createOutputFlow } from './output-flow';

function harness(every = 100) {
  const calls: string[] = [];
  const flow = createOutputFlow((n) => calls.push(`ack ${n}`), () => calls.push('stop'), every);
  return { calls, flow };
}

describe('createOutputFlow', () => {
  it('opens the window with an empty ack before anything is parsed', () => {
    const { calls } = harness();
    expect(calls).toEqual(['ack 0']);
  });

  it('batches acks, carrying every byte parsed', () => {
    const { calls, flow } = harness();
    flow.parsed(60);
    flow.parsed(30);
    expect(calls).toEqual(['ack 0']);
    flow.parsed(30); // 120
    flow.parsed(50);
    flow.parsed(70); // 120
    expect(calls).toEqual(['ack 0', 'ack 120', 'ack 120']);
    expect(flow.pending).toBe(0);
  });

  it('a single large write is acked whole', () => {
    const { calls, flow } = harness();
    flow.parsed(1000);
    expect(calls).toEqual(['ack 0', 'ack 1000']);
  });

  it('ending tells the daemon to stop counting, once, and acks nothing after', () => {
    const { calls, flow } = harness();
    flow.parsed(50);
    flow.end();
    flow.end();
    flow.parsed(500);
    expect(calls).toEqual(['ack 0', 'stop']);
  });

  it('ending for an exited process sends nothing', () => {
    const { calls, flow } = harness();
    flow.end(false);
    expect(calls).toEqual(['ack 0']);
  });
});

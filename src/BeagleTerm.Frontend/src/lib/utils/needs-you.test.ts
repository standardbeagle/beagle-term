import { describe, it, expect } from 'vitest';
import { needsYouCountText, needsYouLine, needsYouTarget, nextNeedsYou } from './needs-you';

describe('the needs-you count', () => {
  it('speaks the one phrase', () => {
    expect(needsYouCountText(1)).toBe('1 needs you');
    expect(needsYouCountText(2)).toBe('2 need you');
  });
  it('lists a question as where › who: its first 60 characters · its age', () => {
    const title = 'x'.repeat(80);
    expect(needsYouLine({ title, where: 'D1', asker: 'deploy', since: 0 }, 12 * 60_000))
      .toBe(`D1 › deploy: ${'x'.repeat(59)}… · 12m`);
  });
});

describe('the count\'s press (Decision 6)', () => {
  const q = (key: string, since: number) => ({ key, since });

  it('goes oldest first, then each press the next oldest, wrapping', () => {
    const items = [q('c', 30), q('a', 10), q('b', 20)];
    expect(nextNeedsYou(items, null, null)?.key).toBe('a');
    expect(nextNeedsYou(items, 'a', 10)?.key).toBe('b');
    expect(nextNeedsYou(items, 'c', 30)?.key).toBe('a');
  });

  it('goes on from where an answered one stood by age', () => {
    expect(nextNeedsYou([q('a', 10), q('c', 30)], 'b', 20)?.key).toBe('c');
    expect(nextNeedsYou([q('a', 10)], 'z', 99)?.key).toBe('a');
    expect(nextNeedsYou([], null, null)).toBeNull();
  });

  it('finds the tile a question is asked on, or none for one no tile shown here asks', () => {
    const panes = new Map([['dp1', { desktopId: 'd', processId: 'p' }]]);
    const locate = (id: string) => panes.get(id);
    const ref = { to: 'process' as const, desktopId: 'd', processId: 'p' };
    expect(needsYouTarget({ kind: 'post', key: 'k', since: 0, post: { from: { processId: 'dp1' } } }, locate)).toEqual(ref);
    expect(needsYouTarget({ kind: 'post', key: 'k', since: 0, post: { from: { processId: 'elsewhere' } } }, locate)).toBeNull();
    expect(needsYouTarget({ kind: 'surface', key: 'k', since: 0, surface: { ownerProcessId: 'dp1' } }, locate)).toEqual(ref);
    expect(needsYouTarget({ kind: 'request', key: 'k', since: 0, entry: { act: { act: 'show-dialog' } } }, locate)).toBeNull();
    expect(needsYouTarget({ kind: 'thread', key: 'k', since: 0, entry: { act: { act: 'go-terminal', ref } } }, locate)).toEqual(ref);
    expect(needsYouTarget({ kind: 'thread', key: 'k', since: 0, entry: { act: { act: 'reconnect', hostKey: 'h' } } }, locate)).toBeNull();
  });

  it('names the block in a console that holds more than one terminal', () => {
    const locate = () => ({ desktopId: 'd', processId: 'p', executionId: 'e1' });
    expect(needsYouTarget({ kind: 'surface', key: 'k', since: 0, surface: { ownerProcessId: 'dp1' } }, locate))
      .toEqual({ to: 'process', desktopId: 'd', processId: 'p', executionId: 'e1' });
  });
});

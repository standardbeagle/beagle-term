import { describe, it, expect } from 'vitest';
import { machineLabel, paneTileState, tileState } from './tile-header';

const now = 10 * 60_000;

describe('tileState — one vocabulary (Decision 4)', () => {
  it.each([
    [{ daemon: 'needs-input' }, 'needs', 'needs you', 'needs'],
    [{ daemon: 'working' }, 'working', null, null],
    [{ daemon: 'working', quietSince: now - 4 * 60_000 }, 'stalled', 'quiet 4m', 'muted'],
    [{ daemon: 'idle', agent: true }, 'idle', null, null],
    [{ daemon: 'idle' }, 'shell', null, null],
    [{}, 'pending', null, null],
    [{ daemon: 'working', disconnected: true }, 'off', 'disconnected', 'off'],
    [{ ended: true, exitCode: 0 }, 'done', null, 'done'],
    [{ ended: true, exitCode: 1 }, 'fail', 'failed · exit 1', 'fail'],
    [{ ended: true, exitKnown: false }, 'exit', 'ended', 'muted'],
  ])('%o → %s / %s', (facts, orb, word, tone) => {
    const s = tileState({ ended: false, now, ...facts });
    expect([s.orb, s.word, s.tone]).toEqual([orb, word, tone]);
  });

  it('the pane rule speaks the same words', () => {
    expect(paneTileState('needs-input', 'shell').word).toBe('needs you');
    expect(paneTileState('ready', 'shell').orb).toBe('shell');
    expect(paneTileState('ready', 'agent').orb).toBe('idle');
  });
});

describe('machineLabel — one host name per machine (Decision 3)', () => {
  it('is plain text on the home machine, a chip elsewhere, `a › b` through ssh', () => {
    expect(machineLabel({ host: 'devbox', home: 'devbox' })).toMatchObject({ text: 'devbox', chip: false });
    expect(machineLabel({ host: 'stage3', home: 'devbox' })).toMatchObject({ text: 'stage3', chip: true });
    expect(machineLabel({ host: 'stage3', home: null }).chip).toBe(true);
    expect(machineLabel({ host: 'devbox', home: 'devbox', remote: 'stage3' }))
      .toEqual({ text: 'devbox › stage3', chip: true, title: 'stage3, reached via ssh from devbox' });
  });
});

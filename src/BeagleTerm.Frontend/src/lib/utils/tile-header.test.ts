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
    [{ agent: true }, 'pending', 'no status', 'muted'],
    [{ daemon: 'unknown', agent: true }, 'pending', 'no status', 'muted'],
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

describe('an end somebody asked for', () => {
  it('is said as stopped, never as a failure; a kill by the system still is one', () => {
    const asked = { outcome: 'cancelled', cancelledBy: 'owner', alerts: false } as const;
    const killed = { outcome: 'infra-failed', cause: 'killed-sigkill', alerts: true } as const;
    expect(tileState({ ended: true, exitCode: 137, outcome: asked, now })).toMatchObject({ orb: 'exit', word: 'stopped' });
    expect(tileState({ ended: true, exitCode: 137, outcome: killed, now }).orb).toBe('fail');
  });
});

describe('a turn that is over with background work running (the daemon\'s phase: background)', () => {
  // It is still work, so it moves, but never as the live turn: every agent that left a shell or a subagent running behind
  // its answer used to look mid-turn on screen, and then, drawn with the idle-looking calm orb, looked stopped.
  it('the tile header draws the background orb (slow, dimmed), never the live turn, and says working', () => {
    const s = tileState({ daemon: 'working', background: true, ended: false, now });
    expect(s.orb).toBe('background');
    expect(s.label).toBe('working');
    expect(tileState({ daemon: 'working', ended: false, now }).orb).toBe('working');
  });

  it('gone quiet, needs you and ended still outrank it', () => {
    expect(tileState({ daemon: 'working', background: true, quietSince: now - 5 * 60_000, ended: false, now }).orb).toBe('stalled');
    expect(tileState({ daemon: 'needs-input', background: true, ended: false, now }).orb).toBe('needs');
    expect(tileState({ daemon: 'working', background: true, ended: true, exitCode: 0, now }).orb).toBe('done');
  });

  it('the pane header follows the same rule, only for a working state', () => {
    expect(paneTileState('working', 'agent', true)).toMatchObject({ orb: 'background', label: 'working' });
    expect(paneTileState('working', 'agent').orb).toBe('working');
    expect(paneTileState('needs-input', 'agent', true).orb).toBe('needs');
    expect(paneTileState('ready', 'agent', true).orb).toBe('idle');
  });
});

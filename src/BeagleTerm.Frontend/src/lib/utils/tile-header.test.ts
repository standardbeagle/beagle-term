import { describe, it, expect } from 'vitest';
import { headerAriaLabel, headerProject, machineLabel, paneTileState, tileState } from './tile-header';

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

describe('headerProject — the place on the right', () => {
  it('leaves the project out when the name or the directory already says it', () => {
    expect(headerProject({ name: 'Claude Code · agnt', project: 'agnt', branch: 'main', cwd: '/w/agnt' }).project).toBeNull();
    expect(headerProject({ name: 'Deploy panel fix', project: 'beagle-term', branch: 'main', cwd: '/w/core/beagle-term' }).project).toBeNull();
    expect(headerProject({ name: 'Deploy panel fix', project: 'beagle-term', branch: 'main', cwd: '/w/core/beagle-term/src' }).project).toBe('beagle-term');
  });
  it('middle-elides a long branch, keeping its end, and gives the whole one as a tooltip', () => {
    const p = headerProject({ name: 'x', project: 'p', branch: 'fix/inbox-reconnect', cwd: null }, 13);
    expect(p.branch).toBe('fix/in…onnect');
    expect(p.branchTitle).toBe('fix/inbox-reconnect');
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

describe('the header is one accessible group', () => {
  it('reads name, state, project, directory, host', () => {
    expect(headerAriaLabel({ name: 'Deploy', state: 'needs you', project: 'bt', branch: 'main', cwd: '/w/bt', host: 'devbox' }))
      .toBe('Deploy, needs you, in bt main, /w/bt, on devbox');
  });
});

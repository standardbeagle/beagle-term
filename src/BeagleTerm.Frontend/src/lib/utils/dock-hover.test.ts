import { describe, it, expect } from 'vitest';
import { dockHoverRows, formatSpan, hostLine, lastNonBlank, stateLine, type DockHoverInput } from './dock-hover';
import { dockIdentity } from './dock-identity';

const NOW = Date.parse('2026-12-01T12:00:00Z');
const repo = { state: 'repo' as const, root: '/src/alpha', branch: 'feat/x' };

function input(over: Partial<DockHoverInput> = {}): DockHoverInput {
  return {
    identity: dockIdentity({ type: 'pty', command: 'claude', displayName: 'claude', daemonAgent: 'claude', repo, cwd: '/src/alpha/web' }),
    repo,
    cwd: '/src/alpha/web',
    host: { kind: 'wsl', label: 'Ubuntu-24.04' },
    state: 'working',
    stateSince: NOW - 14 * 60_000,
    now: NOW,
    desktopName: 'Desktop 2',
    ...over
  };
}

const byKey = (rows: ReturnType<typeof dockHoverRows>) => Object.fromEntries(rows.map((r) => [r.key, r]));

describe('dockHoverRows', () => {
  it('says who, on what, where, how long, and which desktop', () => {
    const rows = byKey(dockHoverRows(input({ model: 'opus' })));
    expect(rows.agent.value).toBe('Claude Code · opus');
    expect(rows.project.value).toBe('alpha · feat/x');
    expect(rows.cwd.value).toBe('/src/alpha/web');
    expect(rows.host.value).toBe('WSL · Ubuntu-24.04');
    expect(rows.state.value).toBe('Working 14m');
    expect(rows.desktop.value).toBe('Desktop 2');
    expect(rows.reviews).toBeUndefined();
  });

  it('has the whole title first, for a list that had to cut it', () => {
    expect(dockHoverRows(input({ title: 'Summit transparent feature rendering' }))[0]).toEqual({ key: 'title', label: 'Title', value: 'Summit transparent feature rendering' });
    expect(byKey(dockHoverRows(input())).title).toBeUndefined();
  });

  it('shows what it is waiting on, as attention, when it needs input', () => {
    const rows = dockHoverRows(input({ state: 'needs-input', stateSince: NOW - 2 * 60_000, waitingOn: 'Do you want to proceed?', lastLine: 'Do you want to proceed?' }));
    const k = byKey(rows);
    expect(k.state.value).toBe('Needs you since 2m');
    expect(k.state.attention).toBe(true);
    expect(k.waiting).toMatchObject({ value: 'Do you want to proceed?', attention: true });
    // The same line is not repeated as the last line.
    expect(k.last).toBeUndefined();
  });

  it('shows the last line of output when it is not waiting', () => {
    const k = byKey(dockHoverRows(input({ lastLine: '✓ 42 tests passed', status: 'running tests' })));
    expect(k.status.value).toBe('running tests');
    expect(k.last.value).toBe('✓ 42 tests passed');
    expect(k.waiting).toBeUndefined();
  });

  it('lists the reviews waiting from this terminal', () => {
    const k = byKey(dockHoverRows(input({
      reviews: [
        { title: 'Plan: dock identity', since: new Date(NOW - 5 * 60_000).toISOString() },
        { title: '', since: new Date(NOW - 60_000).toISOString() }
      ]
    })));
    expect(k.reviews.value).toBe('2 waiting · oldest 5m');
    expect(k.reviews.items).toEqual(['Plan: dock identity', 'Untitled']);
  });

  it('names the program, not an agent, for a plain terminal', () => {
    const k = byKey(dockHoverRows(input({
      identity: dockIdentity({ type: 'pty', command: 'htop', displayName: 'htop' }),
      commandLine: 'htop -d 5', repo: undefined, cwd: undefined, host: { kind: 'local', label: 'This PC' }
    })));
    expect(k.agent).toBeUndefined();
    expect(k.program.value).toBe('htop -d 5');
    expect(k.project).toBeUndefined();
    expect(k.host.value).toBe('This PC');
  });

  it('says exited, suspended or interrupted over the activity state', () => {
    expect(byKey(dockHoverRows(input({ exited: true, exitCode: 3 }))).state.value).toBe('Exited (3)');
    expect(byKey(dockHoverRows(input({ suspended: true }))).state.value).toMatch(/^Suspended/);
    const lost = byKey(dockHoverRows(input({ state: 'disconnected', stateSince: undefined, interruption: 'session lost' })));
    expect(lost.state).toMatchObject({ value: 'Disconnected — session lost', attention: true });
  });
});

describe('helpers', () => {
  it('formats spans compactly', () => {
    expect(formatSpan(5_000)).toBe('5s');
    expect(formatSpan(14 * 60_000)).toBe('14m');
    expect(formatSpan(125 * 60_000)).toBe('2h 5m');
    expect(formatSpan(120 * 60_000)).toBe('2h');
    expect(formatSpan(3 * 86_400_000)).toBe('3d');
    expect(formatSpan(-10)).toBe('0s');
  });

  it('leaves out a duration it does not know', () => {
    expect(stateLine('ready', undefined, NOW)).toBe('Idle');
    expect(stateLine('ready', NOW + 1000, NOW)).toBe('Idle');
  });

  it('names hosts by kind', () => {
    expect(hostLine('local', 'This PC')).toBe('This PC');
    expect(hostLine('workspace', 'buildhost3')).toBe('SSH · buildhost3');
    expect(hostLine('wsl', 'WSL')).toBe('WSL');
    // A computer name that already says it is WSL is not prefixed again.
    expect(hostLine('wsl', 'basebox (WSL Ubuntu-24.04)')).toBe('basebox (WSL Ubuntu-24.04)');
    expect(hostLine('wsl', 'basebox (WSL)')).toBe('basebox (WSL)');
  });

  it('finds the last line that is not blank', () => {
    expect(lastNonBlank(['a', '  b  ', '', '   '])).toBe('b');
    expect(lastNonBlank([])).toBeUndefined();
    expect(lastNonBlank(undefined)).toBeUndefined();
  });
});

describe('dockHoverRows motion', () => {
  it('says why its ring is still, after the state row', () => {
    const rows = dockHoverRows(input({ motion: 'Still: on battery' }));
    const keys = rows.map((r) => r.key);
    expect(keys.indexOf('motion')).toBe(keys.indexOf('state') + 1);
    expect(byKey(rows).motion.value).toBe('Still: on battery');
  });

  it('has no motion row when there is nothing to explain, or it has exited', () => {
    expect(byKey(dockHoverRows(input())).motion).toBeUndefined();
    expect(byKey(dockHoverRows(input({ motion: 'Still: on battery', exited: true, exitCode: 0 }))).motion).toBeUndefined();
  });
});

import { describe, it, expect } from 'vitest';
import {
  agoLabel, checkActivityState, compactSummary, countsLabel, durationLabel, groupDiagnostics, latestPerTool,
  locationLabel, openPathFor, parseCheckRun, relativeToRoot, samePath, type CheckRun
} from './checks';

function run(over: Partial<CheckRun>): CheckRun {
  return {
    id: over.id ?? Math.random().toString(36).slice(2),
    kind: 'build',
    tool: 'dotnet',
    startedAt: '2026-12-01T10:00:00Z',
    state: 'passed',
    counts: { errors: 0, warnings: 0, passed: 0, failed: 0, skipped: 0 },
    diagnostics: [],
    failedTests: [],
    ...over
  };
}

describe('parseCheckRun', () => {
  it('accepts a run off the wire and fills what is missing', () => {
    const r = parseCheckRun({ id: 'c1', kind: 'test', tool: 'vitest', state: 'failed', startedAt: 'x', counts: { failed: 2, passed: -1 } });
    expect(r?.counts).toEqual({ errors: 0, warnings: 0, passed: 0, failed: 2, skipped: 0 });
    expect(r?.diagnostics).toEqual([]);
    expect(r?.failedTests).toEqual([]);
    expect(r?.outcome).toBeUndefined();
  });

  it('reads the daemon\'s outcome and ignores one it does not know', () => {
    const r = parseCheckRun({ id: 'c1', kind: 'test', tool: 'vitest', state: 'failed', startedAt: 'x',
      outcome: { outcome: 'failed-verdict', cause: 'tests-failed', alerts: false } });
    expect(r?.outcome).toEqual({ outcome: 'failed-verdict', cause: 'tests-failed', cancelledBy: null, alerts: false });
    expect(parseCheckRun({ id: 'c1', kind: 'test', tool: 'vitest', state: 'failed', startedAt: 'x', outcome: { outcome: 'bad' } })?.outcome)
      .toBeUndefined();
  });

  it('refuses what is not a run', () => {
    expect(parseCheckRun(null)).toBeNull();
    expect(parseCheckRun({ id: 'c1', kind: 'deploy', tool: 'x', state: 'passed' })).toBeNull();
    expect(parseCheckRun({ kind: 'build', tool: 'x', state: 'passed' })).toBeNull();
  });

  it('drops malformed diagnostics and tests', () => {
    const r = parseCheckRun({ id: 'c', kind: 'lint', tool: 'eslint', state: 'failed', startedAt: 'x',
      diagnostics: [{ message: 'ok', severity: 'error' }, null, { severity: 'error' }], failedTests: [{ name: 't' }, {}] });
    expect(r?.diagnostics).toHaveLength(1);
    expect(r?.failedTests).toHaveLength(1);
  });
});

describe('the activity state of a run', () => {
  it('running is working; failing tests are a delivered verdict, ready; only the machinery\'s fault needs the user', () => {
    expect(checkActivityState({ state: 'running' })).toBe('working');
    expect(checkActivityState({ state: 'failed', outcome: { outcome: 'failed-verdict' as const, cause: 'tests-failed', alerts: false } })).toBe('ready');
    expect(checkActivityState({ state: 'failed', outcome: { outcome: 'infra-failed' as const, cause: 'tool-missing', alerts: true } })).toBe('needs-input');
    // No outcome (an older daemon): never an alarm the daemon did not raise.
    expect(checkActivityState({ state: 'failed' })).toBe('ready');
    expect(checkActivityState({ state: 'passed' })).toBe('ready');
    expect(checkActivityState({ state: 'cancelled' })).toBe('ready');
  });
});

describe('compactSummary', () => {
  it('says build ✓ · test 2 failed · lint 3⚠: failing tests are findings, never a ✗', () => {
    const s = compactSummary([
      run({ kind: 'build', state: 'passed' }),
      run({ kind: 'test', tool: 'vitest', state: 'failed', counts: { errors: 0, warnings: 0, passed: 9, failed: 2, skipped: 0 } }),
      run({ kind: 'lint', tool: 'eslint', state: 'failed', counts: { errors: 0, warnings: 3, passed: 0, failed: 0, skipped: 0 } })
    ]);
    expect(s).toBe('build ✓ · test 2 failed · lint 3⚠');
  });

  it('keeps the ✗ for a run the machinery failed', () => {
    expect(compactSummary([
      run({ kind: 'test', tool: 'testwalk', state: 'failed', exitCode: 2, outcome: { outcome: 'infra-failed', cause: 'harness-unreadable', alerts: true } })
    ])).toBe('test ✗');
    expect(compactSummary([
      run({ kind: 'build', state: 'failed', counts: { errors: 1, warnings: 0, passed: 0, failed: 0, skipped: 0 } })
    ])).toBe('build 1 error');
  });

  it('is empty with nothing, marks a running kind, and the newest run of a tool wins', () => {
    expect(compactSummary([])).toBe('');
    expect(compactSummary([
      run({ kind: 'build', state: 'failed', counts: { errors: 4, warnings: 0, passed: 0, failed: 0, skipped: 0 }, startedAt: '2026-12-01T09:00:00Z' }),
      run({ kind: 'build', state: 'running', startedAt: '2026-12-01T10:00:00Z' })
    ])).toBe('build …');
    expect(compactSummary([
      run({ kind: 'build', state: 'failed', counts: { errors: 4, warnings: 0, passed: 0, failed: 0, skipped: 0 }, startedAt: '2026-12-01T09:00:00Z' }),
      run({ kind: 'build', state: 'passed', startedAt: '2026-12-01T10:00:00Z' })
    ])).toBe('build ✓');
  });

  it('of two tools of one kind, the worse news is shown', () => {
    expect(compactSummary([
      run({ kind: 'test', tool: 'dotnet', state: 'passed' }),
      run({ kind: 'test', tool: 'vitest', state: 'failed', counts: { errors: 0, warnings: 0, passed: 0, failed: 1, skipped: 0 } })
    ])).toBe('test 1 failed');
  });
});

describe('rows and labels', () => {
  it('one row per kind and tool, build before test before lint', () => {
    const rows = latestPerTool([
      run({ kind: 'lint', tool: 'eslint' }), run({ kind: 'test', tool: 'vitest' }), run({ kind: 'build', tool: 'dotnet' }),
      run({ kind: 'test', tool: 'vitest', startedAt: '2026-12-01T11:00:00Z', id: 'newer' })
    ]);
    expect(rows.map((r) => `${r.kind}:${r.tool}`)).toEqual(['build:dotnet', 'test:vitest', 'lint:eslint']);
    expect(rows[1].id).toBe('newer');
  });

  it('counts, durations and ages read as a person says them', () => {
    expect(countsLabel(run({ counts: { errors: 1, warnings: 2, passed: 0, failed: 0, skipped: 0 } }))).toBe('1 error · 2 warnings');
    expect(countsLabel(run({ state: 'passed' }))).toBe('passed');
    expect(durationLabel(850)).toBe('850ms');
    expect(durationLabel(125_000)).toBe('2m 5s');
    const now = Date.parse('2026-12-01T10:02:00Z');
    expect(agoLabel('2026-12-01T10:00:00Z', now)).toBe('2m ago');
    expect(agoLabel('2026-12-01T10:01:50Z', now)).toBe('just now');
  });

  it('groups diagnostics by file, errors first, file-less last', () => {
    const groups = groupDiagnostics([
      { file: 'b.ts', line: 9, severity: 'warning', message: 'w' },
      { file: null, severity: 'error', message: 'general' },
      { file: 'a.ts', line: 5, severity: 'warning', message: 'w2' },
      { file: 'a.ts', line: 7, severity: 'error', message: 'e' }
    ]);
    expect(groups.map((g) => g.file)).toEqual(['a.ts', 'b.ts', null]);
    expect(groups[0].diagnostics[0].message).toBe('e');
    expect(groups[0].errors).toBe(1);
  });

  it('a relative path opens under the directory the tool ran in; an absolute one as printed', () => {
    expect(openPathFor('src/a.ts', { cwd: '/repo/web', repoRoot: '/repo' })).toBe('/repo/web/src/a.ts');
    expect(openPathFor('/etc/x', { cwd: '/repo' })).toBe('/etc/x');
    expect(openPathFor('C:\\r\\a.cs', { cwd: 'C:\\r' })).toBe('C:\\r\\a.cs');
    expect(openPathFor('a.cs', { cwd: 'C:\\r\\' })).toBe('C:\\r\\a.cs');
    expect(locationLabel('a.ts', 3, 4)).toBe('a.ts:3:4');
    expect(relativeToRoot('/repo/src/a.ts', '/repo/')).toBe('src/a.ts');
    expect(relativeToRoot('C:/Repo/a.cs', 'c:\\repo')).toBe('a.cs');
  });

  it('compares repository paths as the daemon does', () => {
    expect(samePath('C:\\Repo\\', 'c:/repo')).toBe(true);
    expect(samePath('/repo/', '/repo')).toBe(true);
    expect(samePath('/Repo', '/repo')).toBe(false);
    expect(samePath(null, null)).toBe(false);
  });
});

describe('a run that was cut off with the session server', () => {
  const cut = (over: Partial<CheckRun> = {}) => run({
    state: 'cut-off', outcome: { outcome: 'unknown', cause: 'cut-off-not-run-again', alerts: false }, ...over
  });

  it('is read off the wire as its own state', () => {
    expect(parseCheckRun({ id: 'c1', kind: 'test', tool: 'vitest', state: 'cut-off', startedAt: 'x' })?.state).toBe('cut-off');
  });

  it('says so, before anything it had counted', () => {
    expect(countsLabel(cut())).toBe('cut off, not run again');
    expect(countsLabel(cut({ counts: { errors: 0, warnings: 0, passed: 3, failed: 0, skipped: 0 } }))).toBe('cut off, not run again · 3 passed');
  });

  it('has ended, is no failure and asks for nobody', () => {
    expect(checkActivityState(cut())).toBe(checkActivityState(run({ state: 'cancelled' })));
    expect(compactSummary([cut()])).toBe(compactSummary([run({ state: 'cancelled' })]));
  });
});

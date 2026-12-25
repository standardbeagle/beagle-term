import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

// Svelte's client build: the server build's `flushSync` runs nothing, so a store write inside it is lost.
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(),
  on: () => () => {},
  onConnectionChange: () => () => {},
  discardQueued: () => {},
  getConnectionStatus: () => 'connected'
}));
const { openChecksPanel } = vi.hoisted(() => ({ openChecksPanel: vi.fn((_run: unknown) => null) }));
vi.mock('./checks-open', () => ({ openChecksPanel }));

import { checkRunLine, checkRunLineSource, CHECK_RUN_SOURCE } from './check-run-lines';
import { parseCheckRun } from './checks';
import { checksStore } from '$lib/stores/checks.svelte';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import { runLineSources } from '$lib/stores/run-line-sources.svelte';
import { planView } from '$lib/stores/plan-view.svelte';

beforeEach(() => {
  checksStore.reset();
  openChecksPanel.mockClear();
});

afterEach(() => sessionManagerStore.cleanup());

describe('check runs as info lines (§6.6)', () => {
  it('a check run is a line that opens its checks: kind, tool, counts', () => {
    const run = parseCheckRun({
      id: 'c1', kind: 'test', tool: 'vitest', state: 'failed', startedAt: '2026-12-06T11:50:00Z', endedAt: '2026-12-06T11:55:00Z',
      cwd: '/w/app', counts: { failed: 2, passed: 10 }
    })!;
    const l = checkRunLine(run)!;
    expect(l).toMatchObject({
      id: 'check:c1', source: CHECK_RUN_SOURCE, kind: 'test', name: 'vitest', state: 'failed', detail: '2 failed · 10 passed',
      openLabel: 'Open checks', openHint: 'opens its checks', opensWork: true
    });
    expect(l.endedAt).toBe(Date.parse('2026-12-06T11:55:00Z'));
    planView.open('overview');
    l.open();
    expect(openChecksPanel).toHaveBeenCalledWith(run);
    // Nothing was opened, so the page that lies over the desktop stays; an opened panel is under it.
    expect(planView.isOpen).toBe(true);
    openChecksPanel.mockReturnValueOnce({ id: 'panel-1' } as never);
    l.open();
    expect(planView.isOpen).toBe(false);
    expect(checkRunLine(parseCheckRun({ id: 'c2', kind: 'build', tool: 'tsc', state: 'running', startedAt: '2026-12-06T11:59:00Z' })!)!.detail)
      .toBe('running');
  });

  it("the source places each run by its path on the host it ran on, and drops one whose host is gone or unplaced", () => {
    expect(runLineSources.all).toContain(checkRunLineSource);
    sessionManagerStore.adoptSessionManager({
      id: 'sm1', connectionKind: 'ssh', connectionUri: 'workspace://u@h:22', connectionKey: 'u@h:22', cwd: '/w', env: {}, shellPath: 'bash', state: 'connected'
    } as never);
    const at = '2026-12-06T11:50:00Z';
    checksStore.changed({ sessionManagerId: 'sm1', run: { id: 'c1', kind: 'test', tool: 'vitest', state: 'passed', startedAt: at, repoRoot: '/w/app', cwd: '/w/app/src' } });
    checksStore.changed({ sessionManagerId: 'sm1', run: { id: 'c2', kind: 'build', tool: 'tsc', state: 'passed', startedAt: at, cwd: '/w/unknown' } });
    checksStore.changed({ sessionManagerId: 'sm-gone', run: { id: 'c3', kind: 'lint', tool: 'eslint', state: 'passed', startedAt: at, cwd: '/w/app' } });
    const asked: Array<[string | null, string]> = [];
    const lines = checkRunLineSource.lines({
      projectKeyOf: (host, path) => {
        asked.push([host, path]);
        return path === '/w/app' ? 'origin:x.com/o/app' : undefined;
      }
    });
    expect(lines.map((l) => [l.id, l.projectKey])).toEqual([['check:c1', 'origin:x.com/o/app']]);
    expect(asked).toEqual([['u@h:22', '/w/app'], ['u@h:22', '/w/unknown']]);
  });
});

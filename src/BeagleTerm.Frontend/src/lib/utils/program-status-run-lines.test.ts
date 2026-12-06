import { describe, it, expect, vi } from 'vitest';

vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(),
  on: () => () => {},
  onConnectionChange: () => () => {},
  discardQueued: () => {},
  getConnectionStatus: () => 'connected'
}));
const { openNode } = vi.hoisted(() => ({ openNode: vi.fn() }));
vi.mock('./rail-open', () => ({ openNode }));

import {
  programStatusRunLine, programStatusRunLines, programStatusRunLineSource, runKindOf, PROGRAM_STATUS_RUN_SOURCE,
  type StatusTerminal
} from './program-status-run-lines';
import { runLineSources } from '$lib/stores/run-line-sources.svelte';
import type { ProgramStatusRecord } from '$lib/terminal/program-status';

const term = (records: ProgramStatusRecord[], over: Partial<StatusTerminal> = {}): StatusTerminal => ({
  processId: 'dp1', desktopId: 'd1', desktopProcessId: 'p1', name: 'bash', hostKey: null, path: '/w/app', records, ...over
});

describe('finished program-status records as Projects info lines (§6.6)', () => {
  it('a done or error record with an app is a finished run that opens its terminal and names it', () => {
    const t = term([]);
    const done = programStatusRunLine(t, { id: 'test', state: 'done', app: 'cargo', msg: '42 passed', at: 1000 })!;
    expect(done).toMatchObject({
      id: `${PROGRAM_STATUS_RUN_SOURCE}:dp1:test`, source: PROGRAM_STATUS_RUN_SOURCE, kind: 'test', name: 'cargo',
      state: 'passed', detail: '42 passed · in bash', startedAt: 1000, endedAt: 1000, opensWork: true
    });
    done.open();
    expect(openNode).toHaveBeenCalledWith({ to: 'process', desktopId: 'd1', processId: 'p1' });
    const failed = programStatusRunLine(t, { id: null, state: 'error', app: 'dotnet', title: 'dotnet build', at: 5 })!;
    expect(failed).toMatchObject({ state: 'failed', name: 'dotnet build', detail: 'failed · in bash', kind: 'build' });
  });

  it('a live or nameless record is not a line', () => {
    const t = term([]);
    expect(programStatusRunLine(t, { id: 'a', state: 'working', app: 'cargo', at: 1 })).toBeNull();
    expect(programStatusRunLine(t, { id: 'a', state: 'blocked', app: 'cargo', at: 1 })).toBeNull();
    expect(programStatusRunLine(t, { id: 'a', state: 'idle', app: 'cargo', at: 1 })).toBeNull();
    expect(programStatusRunLine(t, { id: 'a', state: 'done', at: 1 })).toBeNull();
  });

  it('reads the run kind from the app, title and id', () => {
    expect(runKindOf({ id: null, state: 'done', app: 'vitest', at: 1 })).toBe('test');
    expect(runKindOf({ id: 'unit', state: 'done', app: 'tman', title: 'dotnet test', at: 1 })).toBe('test');
    expect(runKindOf({ id: null, state: 'done', app: 'cargo', title: 'clippy', at: 1 })).toBe('lint');
    expect(runKindOf({ id: null, state: 'done', app: 'cargo', at: 1 })).toBe('build');
  });

  it("places lines under the project of the terminal's own directory; drops a terminal that has none or none placed", () => {
    const records: ProgramStatusRecord[] = [
      { id: null, state: 'working', app: 'tman', at: 1 },
      { id: 'build', state: 'done', app: 'tman', at: 2 },
      { id: 'test', state: 'error', app: 'tman', msg: '2 failed', at: 3 }
    ];
    const ctx = { projectKeyOf: vi.fn((_h: string | null, p: string) => (p === '/w/app' ? 'proj:app' : null)) };
    const lines = programStatusRunLines([term(records), term(records, { processId: 'dp2', path: '/elsewhere' }), term(records, { processId: 'dp3', path: null })], ctx);
    expect(lines.map((l) => [l.id, l.projectKey])).toEqual([
      ['program-status:dp1:build', 'proj:app'],
      ['program-status:dp1:test', 'proj:app']
    ]);
    expect(ctx.projectKeyOf).toHaveBeenCalledTimes(2); // once per terminal with a line, not per record
  });

  it('is registered with the run-line sources', () => {
    expect(runLineSources.all).toContain(programStatusRunLineSource);
  });
});

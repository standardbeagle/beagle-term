import { describe, it, expect, vi, beforeEach } from 'vitest';
import {
  jumpOf, requestSmartCdJump, onSmartCdJump, cdLineFor, retargetForJump, resetSmartCdJumpsForTest,
  SMART_CD_JUMP_TYPE, type SmartCdJump, type RetargetDeps
} from './smart-cd-jumps';
import type { ObjectData } from '$lib/types/terminal';
import type { DesktopProcess } from '$lib/types/desktop';
import type { ConsoleMachine } from '$lib/utils/console-target';

function row(properties: Record<string, unknown>, typeName = SMART_CD_JUMP_TYPE): ObjectData {
  return { id: 'o1', typeName, displayName: typeName, kind: 'object', properties } as unknown as ObjectData;
}

const jumpRow = row({
  Host: 'beagle@devbox:22', HostKind: 'workspace', HostUri: 'workspace://beagle@devbox', HostLabel: 'devbox',
  Path: '/home/beagle/work/core/agnt', Label: 'devbox:/home/beagle/work/core/agnt'
});

const cli = { id: 'cli-1' } as DesktopProcess;
const machine = (hostKey: string, number: number, home = false): ConsoleMachine =>
  ({ hostKey, number, label: hostKey, home } as ConsoleMachine);

function deps(machines: ConsoleMachine[], over: Partial<RetargetDeps> = {}): RetargetDeps & { added: unknown[]; targeted: string[] } {
  const added: unknown[] = [];
  const targeted: string[] = [];
  return {
    added, targeted,
    machinesOf: () => machines,
    setTarget: async (_c, hostKey) => { targeted.push(hostKey); return null; },
    addMachine: async (_c, other) => { added.push(other); machines.push(machine(other.hostKey!, machines.length + 1)); return { hostKey: other.hostKey! }; },
    profileIdFor: () => undefined,
    ...over
  };
}

beforeEach(() => resetSmartCdJumpsForTest());

describe('smart cd jumps', () => {
  it('reads a jump row: the host as the console targets it, the path, the line to show', () => {
    expect(jumpOf(jumpRow)).toEqual({
      hostKey: 'beagle@devbox:22', kind: 'ssh', uri: 'workspace://beagle@devbox', label: 'devbox',
      path: '/home/beagle/work/core/agnt', display: 'devbox:/home/beagle/work/core/agnt'
    });
  });

  it('ignores any other row, and a jump row missing its host or path', () => {
    expect(jumpOf(row({ Host: 'x', HostKind: 'wsl', Path: '/p' }, 'System.IO.DirectoryInfo'))).toBeNull();
    expect(jumpOf(row({ HostKind: 'wsl', Path: '/p' }))).toBeNull();
    expect(jumpOf(row({ Host: 'x', HostKind: 'wsl' }))).toBeNull();
  });

  it('hands a jump to the listeners with the process it came from; not a jump is not handed', () => {
    const seen: [string, SmartCdJump][] = [];
    const off = onSmartCdJump((pid, j) => seen.push([pid, j]));
    expect(requestSmartCdJump('p1', jumpRow)).toBe(true);
    expect(requestSmartCdJump('p1', row({}, 'Other'))).toBe(false);
    off();
    requestSmartCdJump('p1', jumpRow);
    expect(seen).toHaveLength(1);
    expect(seen[0][0]).toBe('p1');
  });

  it('quotes a path only when it needs it, as a PowerShell literal', () => {
    expect(cdLineFor('/home/u/work/agnt')).toBe('cd /home/u/work/agnt');
    expect(cdLineFor("/home/u/my proj's")).toBe("cd '/home/u/my proj''s'");
  });

  it('cross-host jump: a host already in the console is targeted, not added again', async () => {
    const d = deps([machine('local', 1, true), machine('beagle@devbox:22', 2)]);
    const outcome = await retargetForJump(cli, jumpOf(jumpRow)!, d);
    expect(outcome).toEqual({ machine: expect.objectContaining({ hostKey: 'beagle@devbox:22' }) });
    expect(d.targeted).toEqual(['beagle@devbox:22']);
    expect(d.added).toEqual([]);
  });

  it('cross-host jump: a host the console lacks is added through its saved connection', async () => {
    const d = deps([machine('local', 1, true)], { profileIdFor: (k) => (k === 'beagle@devbox:22' ? 'prof-devbox' : undefined) });
    const outcome = await retargetForJump(cli, jumpOf(jumpRow)!, d);
    expect('machine' in outcome && outcome.machine.hostKey).toBe('beagle@devbox:22');
    expect(d.added).toEqual([expect.objectContaining({
      kind: 'ssh', uri: 'workspace://beagle@devbox', hostKey: 'beagle@devbox:22', label: 'devbox', profileId: 'prof-devbox'
    })]);
  });

  it("a refusal is the console's, passed on", async () => {
    const d = deps([machine('local', 1, true)], { addMachine: vi.fn(async () => ({ message: 'Too many machines' })) });
    expect(await retargetForJump(cli, jumpOf(jumpRow)!, d)).toEqual({ message: 'Too many machines' });
  });
});

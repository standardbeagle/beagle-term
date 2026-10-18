import { describe, it, expect } from 'vitest';
import { resolveTileTarget } from './tile-target';
import type { Desktop, DesktopProcess } from '$lib/types/desktop';

function tile(id: string, name: string, extra: Partial<DesktopProcess> = {}): DesktopProcess {
  return { id, name, type: 'pty', command: name, state: 'running', startedAt: '', ...extra };
}

function desktops(...tiles: DesktopProcess[][]): Desktop[] {
  return tiles.map((processes, i) => ({
    id: `d${i + 1}`, name: `D${i + 1}`, processes, foregroundProcessId: null, outputStream: [], createdAt: ''
  }));
}

describe('resolveTileTarget', () => {
  // A tile from process:spawn or restore has no legacy sessionId — what every one of these
  // commands used to require.
  const layout = desktops(
    [tile('tile-aaaa', 'htop', { daemonProcessId: 'process:1111' }),
     { id: 'ps', name: 'PowerShell', type: 'powershell', command: 'pwsh', state: 'running', startedAt: '' }],
    [tile('tile-bbbb', 'vim', { daemonProcessId: 'process:2222' })]
  );

  it('finds a current tile by name, with the desktop it is on', () => {
    const r = resolveTileTarget(layout, 'VIM');
    expect(r).toEqual({ ok: true, ref: { desktopId: 'd2', tile: layout[1].processes[0] } });
  });

  it('finds a tile by its own id, by the daemon process it runs, and by a prefix', () => {
    expect(resolveTileTarget(layout, 'tile-aaaa').ok && resolveTileTarget(layout, 'tile-aaaa')).toMatchObject({ ref: { desktopId: 'd1' } });
    expect(resolveTileTarget(layout, 'process:2222')).toMatchObject({ ok: true, ref: { desktopId: 'd2' } });
    expect(resolveTileTarget(layout, 'tile-b')).toMatchObject({ ok: true, ref: { desktopId: 'd2' } });
  });

  it('never matches a PowerShell process', () => {
    expect(resolveTileTarget(layout, 'PowerShell')).toEqual({ ok: false, error: 'No session matching "PowerShell"' });
  });

  it('every refusal says why', () => {
    expect(resolveTileTarget(layout, 'tile-')).toMatchObject({ ok: false, error: expect.stringContaining('Ambiguous') });
    expect(resolveTileTarget(desktops([]), 'x')).toEqual({ ok: false, error: 'No sessions available' });
    const twins = desktops([tile('a', 'top'), tile('b', 'top')]);
    expect(resolveTileTarget(twins, 'top')).toMatchObject({ ok: false, error: expect.stringContaining('Ambiguous name') });
  });
});

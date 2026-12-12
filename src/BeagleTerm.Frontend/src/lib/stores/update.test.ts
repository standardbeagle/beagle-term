import { describe, it, expect, vi, beforeEach } from 'vitest';

const h = vi.hoisted(() => ({ handlers: new Map<string, (p: unknown) => void>(), send: vi.fn(), toast: vi.fn() }));
vi.mock('./messages', () => ({
  on: (t: string, fn: (p: unknown) => void) => { h.handlers.set(t, fn); return () => h.handlers.delete(t); },
  send: (...a: unknown[]) => h.send(...a),
  onConnectionChange: () => () => {}
}));
vi.mock('./notifications.svelte', () => ({ notificationStore: { record: () => ({}), showToast: (...a: unknown[]) => h.toast(...a) } }));

import { updateStore } from './update.svelte';

const push = (p: Record<string, unknown>) => h.handlers.get('update:state')!(p);

beforeEach(() => { updateStore.reset(); h.send.mockClear(); h.toast.mockClear(); });

describe('updateStore', () => {
  it('offers nothing until a release is available', () => {
    push({ phase: 'idle', currentVersion: '1.0.0' });
    expect(updateStore.visible).toBe(false);
    push({ phase: 'available', currentVersion: '1.0.0', availableVersion: '1.1.0' });
    expect(updateStore.visible).toBe(true);
  });

  it('announces a version once, however often the state is pushed', () => {
    push({ phase: 'available', currentVersion: '1.0.0', availableVersion: '1.1.0' });
    push({ phase: 'available', currentVersion: '1.0.0', availableVersion: '1.1.0', progress: 0 });
    expect(h.toast).toHaveBeenCalledTimes(1);
    push({ phase: 'available', currentVersion: '1.0.0', availableVersion: '1.2.0' });
    expect(h.toast).toHaveBeenCalledTimes(2);
  });

  it('ignores a phase it does not know instead of rendering a guess', () => {
    push({ phase: 'ready', currentVersion: '1.0.0' });
    push({ phase: 'banana' });
    expect(updateStore.state.phase).toBe('ready');
  });

  it('sends the three requests the user can make', () => {
    updateStore.check(); updateStore.download(); updateStore.apply();
    expect(h.send.mock.calls.map((c) => c[0])).toEqual(['update:check', 'update:download', 'update:apply']);
  });
});

describe('updateStore, an install that upgrades by command (Linux, macOS)', () => {
  const cmd = 'curl -fsSL https://raw.githubusercontent.com/standardbeagle/beagle-term/main/scripts/install.sh | sh';

  it('carries the command and says to run the installer, not to download', () => {
    push({ phase: 'available', currentVersion: '1.2.0', availableVersion: '1.3.0', manualUpgradeCommand: cmd });
    expect(updateStore.manual).toBe(true);
    expect(updateStore.state.manualUpgradeCommand).toBe(cmd);
    expect(updateStore.visible).toBe(true);
    expect(h.toast).toHaveBeenCalledWith('Update available', expect.stringContaining('Run the installer again'), 'info');
  });

  it('a Velopack install is not manual', () => {
    push({ phase: 'available', currentVersion: '1.2.0', availableVersion: '1.3.0' });
    expect(updateStore.manual).toBe(false);
    expect(h.toast).toHaveBeenCalledWith('Update available', expect.stringContaining('ready to download'), 'info');
  });
});

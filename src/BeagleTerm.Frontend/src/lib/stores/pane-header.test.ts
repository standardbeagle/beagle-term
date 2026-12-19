/**
 * The console pane (the CLI wrapper) and a terminal started at its prompt are two identities: the pane's header names
 * the shell and its machine and says no place (the prompt line does), and never takes the terminal's.
 */
import { describe, it, expect, vi, afterEach } from 'vitest';

vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(),
  on: vi.fn(() => () => {}),
  discardQueued: vi.fn(),
  onConnectionChange: vi.fn(() => () => {}),
  getConnectionStatus: vi.fn(() => 'connected')
}));

import { paneHeaderFacts } from './pane-header';
import { terminalPlaces } from './terminal-places.svelte';
import type { DesktopProcess } from '$lib/types/desktop';

const proc = (over: Partial<DesktopProcess>): DesktopProcess => ({
  id: 'sh', name: 'pwsh', type: 'powershell', command: 'pwsh', state: 'running', startedAt: '', ...over
} as DesktopProcess);

afterEach(() => terminalPlaces.clear());

describe('paneHeaderFacts — a console pane', () => {
  it('names the shell and its machine, with no place of its own, while a terminal runs in front of it', () => {
    terminalPlaces.note('sh', { project: { key: 'k1', name: 'site', branch: 'main' }, folder: null, cwd: '/w/site', cwdSource: 'osc7' });
    terminalPlaces.note('dp-agent', { project: { key: 'k2', name: 'tool', branch: 'fix/deploy' }, folder: null, cwd: '/w/tool', cwdSource: 'foreground' });
    const h = paneHeaderFacts({ process: proc({}), fronted: true, state: 'ready', homeHost: null });
    expect(h.name).toBe('pwsh');
    expect(h.place).toBeNull();
    expect(h.project).toBeNull();
    expect(h.machine?.text).toBeTruthy();
    // Neither the shell's place (the prompt line says it) nor the terminal's (its own header says it).
    expect(h.label).not.toMatch(/site|tool|\/w\//);
    // Only the orb's resting kind follows the terminal in front: an idle agent is a ring.
    expect(h.state.orb).toBe('idle');
  });

  it('a terminal tile\'s pane still says its own place', () => {
    terminalPlaces.note('dp-1', { project: { key: 'k2', name: 'tool', branch: 'main' }, folder: null, cwd: '/w/tool', cwdSource: 'foreground' });
    const h = paneHeaderFacts({ process: proc({ id: 't1', type: 'pty', name: 'claude', daemonProcessId: 'dp-1' }), homeHost: null });
    expect(h.place?.cwd).toBe('/w/tool');
    expect(h.project?.branch).toBe('main');
  });
});

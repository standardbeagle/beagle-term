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
    expect(h.machine?.text).toBeTruthy();
    // The console pane's own template, `{name} {host}` by default.
    expect(h.title.text).toBe(`pwsh ${h.machine!.text}`);
    expect(h.title.pieces.find((p) => p.primary)?.key).toBe('name');
    // Neither the shell's place (the prompt line says it) nor the terminal's (its own header says it).
    expect(h.label).not.toMatch(/site|tool|\/w\//);
    // Only the orb's resting kind follows the terminal in front: an idle agent is a ring.
    expect(h.state.orb).toBe('idle');
  });

  it('a remote tab that is still connecting is named after its address, never after this computer', () => {
    const uri = 'psremote://u@10.0.0.9:2232?transport=ssh';
    const h = paneHeaderFacts({ process: proc({ cliRole: 'cli', source: { kind: 'psremote', uri } }), homeHost: null });
    expect(h.machine).toMatchObject({ text: 'u@10.0.0.9:2232', title: 'u@10.0.0.9:2232' });
  });

  it('a terminal tile\'s pane still says its own place', () => {
    terminalPlaces.note('dp-1', { project: { key: 'k2', name: 'tool', branch: 'main' }, folder: null, cwd: '/w/tool', cwdSource: 'foreground' });
    const h = paneHeaderFacts({ process: proc({ id: 't1', type: 'pty', name: 'claude', daemonProcessId: 'dp-1' }), homeHost: null });
    expect(h.place?.cwd).toBe('/w/tool');
    // A terminal's template: project first, then branch, then machine.
    expect(h.title.pieces.filter((p) => p.key !== 'literal').map((p) => [p.key, p.text]).slice(0, 2))
      .toEqual([['project', 'tool'], ['branch', 'main']]);
  });

  it('a console pane whose template asks for its place shows the SHELL\'s, never the terminal\'s in front', () => {
    terminalPlaces.note('sh', { project: { key: 'k1', name: 'site', branch: 'main' }, folder: null, cwd: '/w/site', cwdSource: 'osc7' });
    terminalPlaces.note('dp-agent', { project: { key: 'k2', name: 'tool', branch: 'fix/deploy' }, folder: null, cwd: '/w/tool', cwdSource: 'foreground' });
    const h = paneHeaderFacts({ process: proc({}), fronted: true, homeHost: null, template: '{name} {project} {branch}' });
    expect(h.title.text).toBe('pwsh site main');
    expect(h.title.text).not.toContain('tool');
  });

  it('a tile with a panel shown elsewhere names its program first, as the panel\'s "from" does', () => {
    const h = paneHeaderFacts({ process: proc({ id: 't2', type: 'pty', name: '/work/x/usage-fake', command: '/work/x/usage-fake' }), homeHost: null, besidePanels: true });
    expect(h.title.pieces.find((p) => p.primary)?.text).toBe('usage-fake');
  });
});


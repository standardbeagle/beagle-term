import { describe, expect, it, vi, beforeEach } from 'vitest';

const h = vi.hoisted(() => ({ createDesktop: vi.fn(() => 'd9'), createPtyProcess: vi.fn() }));
vi.mock('$lib/stores/desktop.svelte', () => ({ desktopStore: h }));

import { installOnHost } from './host-install';

const command = 'sudo apt-get update && sudo apt-get install -y tar';
const terminal = ['ssh', '-t', 'devbox', command];

describe('Install it for me', () => {
  beforeEach(() => vi.clearAllMocks());

  it('shows the exact command first, and runs nothing when the answer is no', () => {
    const asked: string[] = [];
    expect(installOnHost('devbox', command, terminal, (m) => { asked.push(m); return false; })).toBe(false);
    expect(asked[0]).toContain(command);
    expect(asked[0]).toContain('devbox');
    expect(h.createPtyProcess).not.toHaveBeenCalled();
  });

  it('runs it in a terminal of its own, with the argv the backend composed', () => {
    expect(installOnHost('devbox', command, terminal, () => true)).toBe(true);
    expect(h.createDesktop).toHaveBeenCalledWith('Set up devbox');
    expect(h.createPtyProcess).toHaveBeenCalledWith('d9', 'ssh', ['-t', 'devbox', command], undefined, { name: 'Set up devbox' });
  });

  it('asks nothing when there is no command or no terminal for the host', () => {
    const ask = vi.fn(() => true);
    expect(installOnHost('devbox', null, terminal, ask)).toBe(false);
    expect(installOnHost('devbox', command, null, ask)).toBe(false);
    expect(ask).not.toHaveBeenCalled();
  });
});

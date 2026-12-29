// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL component; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(
    resolve(dirname(packagePath), pkg.module)
  );
});

// The terminal drags in xterm, which no unit test may import (AGENTS.md). The stub records the
// props it was mounted with: what the block attaches, and through which session manager.
const inline = vi.hoisted(() => ({ props: [] as Record<string, unknown>[] }));
vi.mock('./InlinePtyTerminal.svelte', () => ({
  default: (_anchor: unknown, props: Record<string, unknown>) => { inline.props.push({ ...props }); }
}));
const rpc = vi.hoisted(() => ({ tryRequest: vi.fn() }));
vi.mock('$lib/stores/rpc', () => rpc);

import { mount, unmount, flushSync, tick } from 'svelte';
import { originOf } from '$lib/stores/link-open.svelte';
import AcpTerminalBlock from './AcpTerminalBlock.svelte';
import type { AcpTerminalState } from '$lib/stores/acp-terminals.svelte';

let mounted: ReturnType<typeof mount> | null = null;
afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  document.body.innerHTML = '';
  inline.props = [];
  rpc.tryRequest.mockReset();
});

function render(terminal: AcpTerminalState, chatSessionId: string | null = 'chat-1', sessionManagerId = 'sm-chat') {
  const target = document.createElement('div');
  document.body.appendChild(target);
  mounted = mount(AcpTerminalBlock, { target, props: { terminal, chatSessionId, sessionManagerId } });
  flushSync();
  return target;
}

const running: AcpTerminalState = { terminalId: 'proc-1', state: 'running', command: 'npm test', cwd: '/w', sessionManagerId: 'sm-term' };

describe('AcpTerminalBlock', () => {
  it("attaches a running terminal's daemon process through its own session manager", () => {
    const target = render(running);
    expect(inline.props).toHaveLength(1);
    expect(inline.props[0].attachSessionId).toBe('proc-1');
    expect(inline.props[0].sessionManagerId).toBe('sm-term');
    expect(target.querySelector('[data-testid="acp-terminal-status"]')!.textContent!.trim()).toBe('running');
    expect(target.textContent).toContain('npm test');
  });

  it("falls back to the chat's session manager when the daemon named none", () => {
    render({ ...running, sessionManagerId: undefined });
    expect(inline.props[0].sessionManagerId).toBe('sm-chat');
  });

  it("Stop sends the chat's terminal kill and shows a refusal", async () => {
    rpc.tryRequest.mockResolvedValue({ ok: false, error: { message: 'That terminal is no longer open' } });
    const target = render(running);
    target.querySelector<HTMLButtonElement>('[data-testid="acp-terminal-stop"]')!.click();
    expect(rpc.tryRequest).toHaveBeenCalledWith('acp:terminalKill', { sessionId: 'chat-1', terminalId: 'proc-1' });
    await tick(); await tick();
    flushSync();
    expect(target.querySelector('[role="alert"]')!.textContent).toContain('no longer open');
  });

  it('shows the recorded last screen of a terminal that had ended, with no attach and no Stop', () => {
    const target = render({ terminalId: 'proc-2', state: 'exited', command: 'ls', exitCode: 2, screen: 'ls: nope' });
    expect(inline.props).toHaveLength(0);
    expect(target.querySelector('[data-testid="acp-terminal-screen"]')!.textContent).toBe('ls: nope');
    expect(target.querySelector('[data-testid="acp-terminal-stop"]')).toBeNull();
    expect(target.querySelector('[data-testid="acp-terminal-status"]')!.textContent!.trim()).toBe('exit 2');
  });

  it("links the addresses and files on a recorded screen, as the terminal's host's", () => {
    const target = render({ terminalId: 'proc-3', state: 'exited', cwd: '/w', sessionManagerId: 'sm-term', screen: 'http://localhost:5173/ from src/a.ts:3' });
    const screen = target.querySelector<HTMLElement>('[data-testid="acp-terminal-screen"]')!;
    const [web, file] = screen.querySelectorAll('a');
    expect(web.getAttribute('href')).toBe('http://localhost:5173/');
    expect(originOf(web)).toEqual({ sessionManagerId: 'sm-term' });
    expect(file.dataset).toMatchObject({ path: 'src/a.ts', line: '3' });
    expect(screen.dataset.cwd).toBe('/w');
  });

  it('cannot Stop without a chat to address', () => {
    const target = render(running, null);
    expect(target.querySelector<HTMLButtonElement>('[data-testid="acp-terminal-stop"]')!.disabled).toBe(true);
  });
});

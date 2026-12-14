// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(
    resolve(dirname(packagePath), pkg.module)
  );
});
// No xterm in unit tests (AGENTS.md).
vi.mock('./InlinePtyTerminal.svelte', () => ({ default: () => {} }));
vi.mock('$lib/stores/rpc', () => ({ tryRequest: vi.fn() }));

import { mount, unmount, flushSync } from 'svelte';
import AcpActivity from './AcpActivity.svelte';
import { createAcpActivity } from '$lib/stores/acp-activity.svelte';
import { createAcpTerminals } from '$lib/stores/acp-terminals.svelte';

let mounted: ReturnType<typeof mount> | null = null;
afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  document.body.innerHTML = '';
});

function setup() {
  const activity = createAcpActivity();
  const terminals = createAcpTerminals();
  activity.apply('tool_call', { toolCallId: 'c1', title: 'node ticker', kind: 'execute', status: 'pending' });
  activity.apply('tool_call_update', { toolCallId: 'c1', status: 'in_progress', content: [{ type: 'terminal', terminalId: 'p1' }] });
  terminals.apply({ terminalId: 'p1', state: 'running', command: 'node ticker', sessionManagerId: 'sm' });
  const batchId = activity.toolCalls[0].batchId;
  const target = document.createElement('div');
  document.body.appendChild(target);
  mounted = mount(AcpActivity, { target, props: { activity, batchId, processing: true, terminals, chatSessionId: 'chat', sessionManagerId: 'sm' } });
  flushSync();
  return { activity, terminals, target };
}

const block = (t: HTMLElement) => t.querySelector<HTMLElement>('[data-testid="acp-terminal"]');

describe('AcpActivity with agent terminals', () => {
  it("shows our terminal in its call, and not an id the agent made up", () => {
    const { activity, target } = setup();
    expect(block(target)!.dataset.state).toBe('running');
    flushSync(() => activity.apply('tool_call', {
      toolCallId: 'c2', title: 'codex exec', kind: 'execute', status: 'in_progress',
      content: [{ type: 'terminal', terminalId: 'exec-123' }]
    }));
    expect(target.querySelectorAll('[data-testid="acp-terminal"]')).toHaveLength(1);
  });

  it('an exit reaches the block it is shown in', () => {
    const { terminals, target } = setup();
    flushSync(() => terminals.apply({ terminalId: 'p1', state: 'exited', exitCode: 0 }));
    expect(block(target)!.dataset.state).toBe('exited');
    expect(target.querySelector('[data-testid="acp-terminal-stop"]')).toBeNull();
  });

  it('a call the agent finished stays open while its terminal runs, and folds away once it ends', () => {
    const { activity, terminals, target } = setup();
    flushSync(() => activity.apply('tool_call_update', { toolCallId: 'c1', status: 'completed' }));
    expect(block(target)!.dataset.state).toBe('running');
    flushSync(() => terminals.apply({ terminalId: 'p1', state: 'exited', exitCode: 0 }));
    expect(block(target)).toBeNull();
    expect(target.querySelector('.done-bar')).not.toBeNull();
  });
});

// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL component; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

import { mount, unmount, tick } from 'svelte';
import type { ApprovalState, Approvals } from '../approvals';
import ChatsOff from './ChatsOff.svelte';

let mounted: Record<string, unknown> | null = null;

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  document.body.innerHTML = '';
});

function fake(state: ApprovalState, turnOn: () => Promise<string | null> = async () => null) {
  const at = { state };
  const approvals: Approvals = {
    status: async () => ({ state: at.state, registered: at.state === 'ready', approve: at.state !== 'not-allowed' }),
    register: vi.fn(async () => {
      at.state = 'ready';
      return null;
    }),
    forget: async () => {},
    answer: async () => null,
    answerPrompt: async () => null,
    turnOn: vi.fn(turnOn)
  };
  return approvals;
}

async function render(approvals: Approvals | null) {
  const host = document.createElement('div');
  document.body.appendChild(host);
  const onchanged = vi.fn();
  mounted = mount(ChatsOff as never, { target: host, props: { approvals, onchanged } }) as Record<string, unknown>;
  const q = (id: string) => host.querySelector<HTMLButtonElement>(`[data-testid="${id}"]`);
  const shows = (state: ApprovalState) =>
    vi.waitFor(async () => {
      await tick();
      expect(q('mobile-chats-off')?.dataset.state).toBe(state);
    });
  return { q, shows, onchanged };
}

describe('agent chats are off for this phone', () => {
  it('one tap asks for Face ID and turns them on, then what the phone may do is read again', async () => {
    const approvals = fake('ready');
    const { q, shows, onchanged } = await render(approvals);
    await shows('ready');
    q('mobile-chats-turn-on')!.click();
    await vi.waitFor(() => expect(onchanged).toHaveBeenCalledTimes(1));
    expect(approvals.turnOn).toHaveBeenCalledExactlyOnceWith('chats');
    expect(q('mobile-chats-problem')).toBeNull();
  });

  it('sets Face ID up first where it is not, and only a second tap turns them on', async () => {
    const approvals = fake('unregistered');
    const { q, shows } = await render(approvals);
    await shows('unregistered');
    expect(q('mobile-chats-turn-on')).toBeNull();
    q('mobile-chats-setup')!.click();
    await shows('ready');
    expect(approvals.turnOn).not.toHaveBeenCalled();
    await vi.waitFor(() => expect(q('mobile-chats-turn-on')?.disabled).toBe(false));
  });

  it('without Approve from the computer it says where to turn them on, with nothing to tap', async () => {
    const { q, shows } = await render(fake('not-allowed'));
    await shows('not-allowed');
    expect(q('mobile-chats-off')?.textContent).toMatch(/Turn on “Agent chats”.*Remote access.*“Approve”/s);
    expect(document.querySelector('button')).toBeNull();
  });

  it('says a refusal and can be tried again; a lost answer still reads what the phone may do', async () => {
    const answers: Array<() => Promise<string | null>> = [async () => 'Cancelled.', () => Promise.reject(new TypeError('network'))];
    const { q, shows, onchanged } = await render(fake('ready', () => answers.shift()!()));
    await shows('ready');
    q('mobile-chats-turn-on')!.click();
    await vi.waitFor(() => expect(q('mobile-chats-problem')?.textContent).toBe('Cancelled.'));
    await vi.waitFor(() => expect(q('mobile-chats-turn-on')?.disabled).toBe(false));
    q('mobile-chats-turn-on')!.click();
    await vi.waitFor(() => expect(q('mobile-chats-problem')?.textContent).toMatch(/did not answer/));
    await vi.waitFor(() => expect(onchanged).toHaveBeenCalledTimes(2));
  });

  it('off the web host there is nothing to verify with', async () => {
    const { q } = await render(null);
    expect(q('mobile-chats-off')?.textContent).toContain('Agent chats');
    expect(document.querySelector('button')).toBeNull();
  });
});

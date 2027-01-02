import { beforeEach, describe, expect, it, vi } from 'vitest';

/** Desktop layouts as the window asks for them: names, the words of the list, and what it does with the daemon's answers. */

const state = vi.hoisted(() => ({ desktops: [] as { id: string; name: string }[] }));
vi.mock('svelte', async () => ({ ...(await vi.importActual<typeof import('svelte')>('svelte')), flushSync: (fn?: () => void) => fn?.() }));
vi.mock('./rpc', () => ({ tryRequest: vi.fn() }));
vi.mock('./center-focus.svelte', () => ({ centerFocus: { request: vi.fn() } }));
vi.mock('./desktop.svelte', () => ({
  desktopStore: {
    get desktops() { return state.desktops; },
    setActiveDesktop: vi.fn(),
    remote: { open: vi.fn((id: string) => { state.desktops.push({ id, name: id }); }), startWaiting: vi.fn() }
  }
}));

import { commandLine, desktopLayouts, layoutNameFrom, tileWords } from './desktop-layouts.svelte';
import { desktopStore } from './desktop.svelte';
import { tryRequest } from './rpc';

const answers = (value: unknown) => vi.mocked(tryRequest).mockResolvedValueOnce({ ok: true, value } as never);
const refuses = (message: string) => vi.mocked(tryRequest).mockResolvedValueOnce({ ok: false, error: { message } } as never);

beforeEach(() => {
  vi.clearAllMocks();
  state.desktops = [{ id: 'main', name: 'Main' }];
});

describe('desktop layouts', () => {
  it('makes a name the daemon takes from a desktop\'s', () => {
    expect(layoutNameFrom('Web shop (copy)')).toBe('web-shop-copy');
    expect(layoutNameFrom('../..')).toBe('desktop');
    expect(layoutNameFrom('店')).toBe('desktop');
    expect(layoutNameFrom('x'.repeat(90))).toHaveLength(64);
  });

  it('shows a command so that its words can be told apart', () => {
    expect(commandLine(['npm', 'run', 'dev'])).toBe('npm run dev');
    expect(commandLine(['sh', '-c', "echo 'a b'; rm x", ''])).toBe("sh -c 'echo '\\''a b'\\''; rm x' ''");
    expect(tileWords({ kind: 'terminal', name: 'a', argv: ['ls'], waits: false, host: 'ssh://box' })).toBe('starts at once: ls on ssh://box');
    expect(tileWords({ kind: 'terminal', name: 'a', argv: ['ls'], waits: true, folder: 'web' })).toBe('waits for Start: ls in web');
  });

  it('draws an opened desktop once and goes to it', async () => {
    answers({ id: 'new', desktops: [{ id: 'new' }] });
    expect(await desktopLayouts.open('main', 'dev', false)).toBeNull();
    answers({ id: 'new', desktops: [{ id: 'new' }] });
    await desktopLayouts.open('main', 'dev', false);
    expect(desktopStore.remote.open).toHaveBeenCalledTimes(1);
    expect(desktopStore.setActiveDesktop).toHaveBeenCalledTimes(2);
  });

  it('goes nowhere and says why when nothing was opened', async () => {
    refuses('Nothing was opened.');
    expect(await desktopLayouts.open('main', 'dev', false)).toBe('Nothing was opened.');
    expect(desktopStore.setActiveDesktop).not.toHaveBeenCalled();
  });

  it('runs a waiting terminal only with what the daemon answered to Start', async () => {
    refuses('Unknown process');
    expect(await desktopLayouts.start('srv', ['npm', 'run', 'dev'])).toBe('Unknown process');
    expect(desktopStore.remote.startWaiting).not.toHaveBeenCalled();
    answers({ started: true, command: 'npm', args: ['run', 'dev'] });
    expect(await desktopLayouts.start('srv', ['npm', 'run', 'dev'])).toBeNull();
    expect(tryRequest).toHaveBeenLastCalledWith('desktop:startWaiting', { processId: 'srv', waiting: ['npm', 'run', 'dev'] });
    expect(desktopStore.remote.startWaiting).toHaveBeenCalledWith('srv', 'npm', ['run', 'dev']);
  });
});

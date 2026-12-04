// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL widget; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(),
  on: () => () => {},
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));

import { mount, unmount, tick } from 'svelte';
import GitBisectWidget from './GitBisectWidget.svelte';
import { HANG_MS } from '../../../test-setup/test-timeouts';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

afterEach(async () => {
  if (mounted) { await unmount(mounted); mounted = null; }
  host?.remove();
  host = null;
});

/** Bounded poll: a render that never comes fails the test with what it was waiting for. */
async function waitFor(cond: () => boolean, what: string, ms = HANG_MS) {
  const end = Date.now() + ms;
  while (!cond()) {
    if (Date.now() > end) throw new Error(`timed out waiting for ${what}`);
    await tick();
    await new Promise((r) => setTimeout(r, 5));
  }
}

async function settle() {
  for (let i = 0; i < 5; i++) { await tick(); await Promise.resolve(); }
}

function render(props: Record<string, unknown>) {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(GitBisectWidget as never, { target: host, props }) as Record<string, unknown>;
  return host;
}

function button(el: HTMLElement, text: string): HTMLButtonElement {
  const b = [...el.querySelectorAll('button')].find((x) => x.textContent?.trim() === text);
  if (!b) throw new Error(`no button "${text}" in: ${el.textContent}`);
  return b as HTMLButtonElement;
}

const silent = async (..._args: unknown[]) => ({ ok: false as const, error: { message: 'aborted', code: 'aborted' } });

const BAD = 'b'.repeat(40);
const GOOD = 'a'.repeat(40);
const CUR = 'c'.repeat(40);

/** Field names exactly as Start-/Step-GitBisect and Get-GitBisectStatus (GitFunctions.ps1) emit them. */
function psBisect(): Record<string, unknown> {
  return {
    RepoPath: '/repo',
    IsActive: true,
    Status: 'bisecting',
    Current: 'ccccccc',
    Good: [GOOD],
    Bad: BAD,
    StepsRemaining: 3,
    FirstBad: null,
    Log: [
      { Hash: null, Action: 'comment', Message: '# bad: [bbbb] tip' },
      { Hash: BAD, Action: 'bad', Message: 'git bisect bad bbbb' },
      { Hash: GOOD, Action: 'good', Message: 'git bisect good aaaa' }
    ],
    __BeagleWidget: 'gitBisect'
  };
}

/** `git:bisect:*` as GitRpcHandler.BisectStatus answers, camelCased and nested. */
function rpcBisect(state: Record<string, unknown>, log: Array<Record<string, unknown>> = []) {
  return { state: { isActive: true, status: 'bisecting', current: 'ccccccc', good: [GOOD], bad: BAD, stepsRemaining: 2, firstBad: null, ...state }, log };
}

describe('GitBisectWidget', () => {
  it('renders an active bisect from the PowerShell object, log rows included', async () => {
    const el = render({ data: psBisect(), client: { call: vi.fn(silent) } });
    await waitFor(() => !!el.querySelector('.log-entry'), 'the log');
    expect(el.querySelector('.status-value')?.textContent?.trim()).toBe('Bisecting');
    expect(el.querySelector('.current-hash')?.textContent).toBe('ccccccc');
    expect(el.querySelector('.steps-badge')?.textContent).toContain('3');
    // Comments are filtered; the PascalCase Action/Hash are what is shown (they rendered blank).
    expect([...el.querySelectorAll('.log-action')].map((a) => a.textContent)).toEqual(['bad', 'good']);
    expect([...el.querySelectorAll('.log-hash')].map((h) => h.textContent)).toEqual(['bbbbbbbb', 'aaaaaaaa']);
    expect(el.querySelector('.log-action')?.classList.contains('log-bad')).toBe(true);
  });

  it('a restored panel (refill = the nested camelCase RPC reply) shows the bisect in progress', async () => {
    const el = render({
      data: rpcBisect({}, [{ hash: BAD, action: 'bad', message: 'm' }]),
      client: { call: vi.fn(silent) }
    });
    await waitFor(() => !!el.querySelector('.status-value'), 'the active view');
    expect(el.textContent).not.toContain('Start Git Bisect');
    expect(el.querySelector('.log-action')?.textContent).toBe('bad');
  });

  it('Good sends git:bisect:good and applies the post-step state it answers with', async () => {
    const call = vi.fn(async (method: string) => method === 'git:bisect:good'
      ? { ok: true as const, value: rpcBisect({ current: CUR.slice(0, 7), stepsRemaining: 1 }, [{ hash: GOOD, action: 'good', message: 'm' }]) }
      : silent());
    const onData = vi.fn();
    const el = render({ data: psBisect(), client: { call }, onData });
    await waitFor(() => !!el.querySelector('.good-btn'), 'the Good button');
    button(el, 'Good').click();
    await waitFor(() => onData.mock.calls.length === 1, 'onData');
    expect(call).toHaveBeenCalledWith('git:bisect:good', {});
    expect(onData.mock.calls[0][0]).toMatchObject({
      RepoPath: '/repo', IsActive: true, Current: 'ccccccc', StepsRemaining: 1,
      Log: [{ Hash: GOOD, Action: 'good', Message: 'm' }]
    });
    expect(button(el, 'Good').disabled).toBe(false);
  });

  it('a step written back over a restored (nested) payload does not keep the old nested state', async () => {
    const call = vi.fn(async () => ({ ok: true as const, value: rpcBisect({ status: 'found', firstBad: BAD, stepsRemaining: 0 }) }));
    const onData = vi.fn();
    const el = render({ data: rpcBisect({}), client: { call }, onData });
    await waitFor(() => !!el.querySelector('.bad-btn'), 'the Bad button');
    button(el, 'Bad').click();
    await waitFor(() => onData.mock.calls.length === 1, 'onData');
    const next = onData.mock.calls[0][0] as Record<string, unknown>;
    expect(next.state).toBeUndefined();
    expect(next.Status).toBe('found');

    // And the written payload renders as found.
    await unmount(mounted!); mounted = null; host?.remove();
    const el2 = render({ data: next, client: { call: vi.fn(silent) } });
    await waitFor(() => !!el2.querySelector('.result-hash'), 'the result');
    expect(el2.querySelector('.result-hash')?.textContent).toBe(BAD);
    expect(el2.querySelector('.good-btn')).toBeNull();
  });

  it('a failed step is shown and gives the buttons back', async () => {
    const call = vi.fn(async () => ({ ok: true as const, value: { error: 'Git command failed' } }));
    const el = render({ data: psBisect(), client: { call } });
    await waitFor(() => !!el.querySelector('.skip-btn'), 'the Skip button');
    button(el, 'Skip').click();
    await waitFor(() => !!el.querySelector('[role="alert"]'), 'the error');
    expect(el.querySelector('[role="alert"]')?.textContent).toBe('Git command failed');
    expect(button(el, 'Skip').disabled).toBe(false);
  });

  it('inactive: the start form sends both refs; a frozen panel disables it', async () => {
    const call = vi.fn(silent);
    const el = render({ data: { IsActive: false, Status: 'no bisect in progress', Good: [], Log: [] }, client: { call } });
    await waitFor(() => !!el.querySelector('.start-btn'), 'the start form');
    const [badInput, goodInput] = [...el.querySelectorAll('.field-input')] as HTMLInputElement[];
    expect(badInput.value).toBe('HEAD');
    expect((el.querySelector('.start-btn') as HTMLButtonElement).disabled).toBe(true);
    goodInput.value = 'v1.0';
    goodInput.dispatchEvent(new Event('input', { bubbles: true }));
    await settle();
    (el.querySelector('.start-btn') as HTMLButtonElement).click();
    await waitFor(() => call.mock.calls.length === 1, 'git:bisect:start');
    expect(call).toHaveBeenCalledWith('git:bisect:start', { bad: 'HEAD', good: 'v1.0' });
    // An aborted call (frozen under it) is silent and gives the form back.
    await waitFor(() => (el.querySelector('.start-btn') as HTMLButtonElement).textContent?.trim() === 'Start Bisect', 'the form back');

    await unmount(mounted!); mounted = null; host?.remove();
    const frozen = render({ data: { IsActive: false }, client: { call }, connected: false });
    await waitFor(() => !!frozen.querySelector('.start-btn'), 'the start form');
    for (const i of frozen.querySelectorAll('.field-input')) expect((i as HTMLInputElement).disabled).toBe(true);
  });
});

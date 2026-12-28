// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL components; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

import { mount, unmount, tick } from 'svelte';
import type { RpcOutcome } from '$lib/stores/rpc';
import type { MobileTransport } from '../transport';
import { RpcError } from '$lib/stores/rpc';
import { createRunCommand } from '../run-command.svelte';
import { recentCommands } from '../recent-commands.svelte';
import { updateHolds } from '../update-holds';
import RunCommand from './RunCommand.svelte';
import TerminalView from './TerminalView.svelte';

let mounted: Record<string, unknown> | null = null;
beforeEach(() => {
  localStorage.clear();
  recentCommands.clear();
});
afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  document.body.innerHTML = '';
});

async function show(component: unknown, props: Record<string, unknown>) {
  const host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(component as never, { target: host, props }) as Record<string, unknown>;
  await tick();
  return <T extends HTMLElement = HTMLButtonElement>(id: string) => host.querySelector<T>(`[data-testid="${id}"]`);
}
const type = async (box: HTMLInputElement | HTMLTextAreaElement, value: string) => {
  box.value = value;
  box.dispatchEvent(new Event('input', { bubbles: true }));
  await tick();
};

const web = { id: 'local|web', key: 'repo:/w/web', name: 'web', hostKey: 'local', via: null, label: 'web' };
const api = { id: 'host:b|api', key: 'repo:/w/api', name: 'api', hostKey: 'b', via: 'host:b', label: 'api · b' };

type Started = { processId: string } | { refused: string };
function runStore(start: () => Promise<Started> = async () => ({ processId: 'p-1' })) {
  const asked = vi.fn(start);
  const open = vi.fn(() => true);
  return { asked, open, run: createRunCommand({ start: asked, where: () => '', open }) };
}

describe('Run a command', () => {
  it('starts a terminal in the chosen project, and remembers the project and the command', async () => {
    const store = runStore();
    const onrun = vi.fn();
    let q = await show(RunCommand, { store, places: [web, api], canRun: true, onrun });
    expect(q('mobile-run-go')!.disabled).toBe(true);
    const place = q<HTMLSelectElement>('mobile-run-place')!;
    place.value = api.id;
    place.dispatchEvent(new Event('change', { bubbles: true }));
    await type(q<HTMLInputElement>('mobile-run-line')!, 'npm test ');
    q('mobile-run-go')!.click();
    q('mobile-run-go')!.click(); // a second tap while it starts is not a second command
    await vi.waitFor(() => expect(onrun).toHaveBeenCalledTimes(1));
    expect(store.asked).toHaveBeenCalledExactlyOnceWith({ key: api.key, name: 'api', hostKey: 'b', via: 'host:b' });
    expect(store.run.takeLine('p-1')).toBe('npm test');

    unmount(mounted!);
    document.body.innerHTML = '';
    const later = runStore();
    q = await show(RunCommand, { store: later, places: [web, api], canRun: true });
    expect(q<HTMLSelectElement>('mobile-run-place')!.value).toBe(api.id);
    q('mobile-recent-command')!.click();
    await tick();
    expect(q<HTMLInputElement>('mobile-run-line')!.value).toBe('npm test');
    expect(later.asked, 'a recent command ran without Run being tapped').not.toHaveBeenCalled();
  });

  it.each([
    ['a refusal', async (): Promise<Started> => ({ refused: 'That project has no folder on this host' }), /this host\. The command has not run/],
    ['no answer', (): Promise<Started> => Promise.reject(new Error('gone')), /did not answer\. The command has not run/]
  ])('%s keeps the line in the box and says that it has not run', async (_, start, words) => {
    const onrun = vi.fn();
    const q = await show(RunCommand, { store: runStore(start), only: web, canRun: true, onrun });
    expect(q('mobile-run-place')).toBeNull();
    await type(q<HTMLInputElement>('mobile-run-line')!, 'make');
    q('mobile-run-go')!.click();
    await vi.waitFor(() => expect(q('mobile-run-problem')?.textContent).toMatch(words));
    expect(q<HTMLInputElement>('mobile-run-line')!.value).toBe('make');
    expect(q('mobile-run-go')!.disabled).toBe(false);
    expect(onrun).not.toHaveBeenCalled();
  });

  it('a project that cannot be reached any more is named and not replaced by another', async () => {
    const store = runStore();
    store.run.choose([web]);
    store.run.line = 'rm -rf build';
    const q = await show(RunCommand, { store, places: [api], canRun: true });
    expect(q<HTMLSelectElement>('mobile-run-place')!.value).toBe(web.id);
    expect(q('mobile-run-away')?.textContent).toMatch(/web cannot be reached/);
    expect(q('mobile-run-go')!.disabled).toBe(true);
  });

  it('without Full terminal it says where to turn that on, and not before that is known', async () => {
    const onscopes = vi.fn();
    let q = await show(RunCommand, { store: runStore(), places: [web], canRun: null, onscopes });
    expect(onscopes).toHaveBeenCalledTimes(1);
    expect(q('mobile-run-off')).toBeNull();
    expect(q('mobile-run-line')).toBeNull();
    unmount(mounted!);
    q = await show(RunCommand, { store: runStore(), places: [web], canRun: false });
    expect(q('mobile-run-off')?.textContent).toMatch(/Full terminal.*Remote access/s);
    expect(q('mobile-run-line')).toBeNull();
  });
});

describe('the terminal a command was started for', () => {
  type Sent = { method: string; payload: Record<string, unknown> };
  const ok = { ok: true, value: {} } as RpcOutcome<unknown>;
  const refusal = (code: string, payload?: Record<string, unknown>) =>
    ({ ok: false, error: new RpcError(code === 'disconnected' ? 'disconnected' : 'backend', 'screen:inputAny', 'c', code, { code, ...payload }) }) as RpcOutcome<unknown>;
  async function opened(line: string | null, answer: (n: number, payload: Record<string, unknown>) => RpcOutcome<unknown> | Promise<RpcOutcome<unknown>> = () => ok) {
    let inputs = 0;
    const onunrun = vi.fn();
    const sent: Sent[] = [];
    const takeLine = vi.fn(() => line);
    const subs = new Map<string, (p: unknown) => void>();
    const transport: MobileTransport = {
      name: 'dev',
      start: async () => ({ kind: 'ready' }),
      saveFile: async () => ({ name: '', size: 0 }),
      scopes: async () => ['observe', 'respond', 'terminal'],
      request: async <T,>(method: string, payload: Record<string, unknown> = {}) => {
        sent.push({ method, payload });
        if (method === 'screen:inputAny') return (await answer(++inputs, payload)) as RpcOutcome<T>;
        return { ok: true, value: (method === 'screen:watch' ? { watchId: 'w-1' } : {}) as T } as RpcOutcome<T>;
      },
      on: <T,>(t: string, h: (p: T) => void) => (subs.set(t, h as (p: unknown) => void), () => subs.delete(t)),
      onLink: () => () => {},
      linkStatus: () => 'connected'
    };
    const q = await show(TerminalView, {
      transport, target: { processId: 'p-run', sessionManagerId: null, agent: null }, name: 'web',
      scopes: ['observe', 'respond', 'terminal'], onclose: () => {}, takeLine, onunrun
    });
    await vi.waitFor(() => expect(sent.map((s) => s.method)).toContain('screen:watch'));
    let seq = 0;
    const screen = async (...lines: string[]) => {
      subs.get('screen:event')?.({ watchId: 'w-1', event: { type: 'snapshot', cols: 80, rows: 24, lines, seq: ++seq } });
      await vi.waitFor(() => expect(q('terminal-compose')).not.toBeNull());
      await tick();
    };
    const typed = () => sent.filter((s) => s.method === 'screen:inputAny').map((s) => atob(String(s.payload.data)));
    expect(takeLine).toHaveBeenCalledTimes(1);
    const asked = () => sent.filter((s) => s.method === 'screen:inputAny').map((s) => s.payload);
    return { q, screen, typed, asked, onunrun };
  }

  it('gets it once, when its shell shows its prompt; until then it waits in the box', async () => {
    const { q, screen, typed } = await opened('npm test');
    await screen('', '');
    expect(q<HTMLTextAreaElement>('terminal-compose')!.value).toBe('npm test');
    expect(typed()).toEqual([]);

    await screen('~/web $');
    await vi.waitFor(() => expect(typed()).toEqual(['npm test\r']));
    await vi.waitFor(() => expect(q<HTMLTextAreaElement>('terminal-compose')!.value).toBe(''));
    await screen('~/web $ npm test', 'ok');
    await screen('~/web $');
    expect(typed()).toEqual(['npm test\r']);
  });

  it('is not the answer to a question of a start-up file: the session server says when the prompt is there', async () => {
    const { q, screen, typed, asked } = await opened('npm test', (n) => (n < 3 ? refusal(n === 1 ? 'question' : 'not-at-prompt') : ok));
    await screen('Would you like to update? [Y/n]');
    await vi.waitFor(() => expect(typed()).toHaveLength(1));
    expect(q('terminal-waiting')).not.toBeNull();
    expect(q('terminal-status'), 'waiting is no failure').toBeNull();
    await vi.waitFor(() => expect(q<HTMLTextAreaElement>('terminal-compose')!.value).toBe(''), { timeout: 10_000 });
    expect(asked().every((p) => p.atPrompt === true)).toBe(true);
    expect(typed()).toHaveLength(3);
    expect(q('terminal-waiting')).toBeNull();
  }, 20_000);

  it('a prompt that is never recognised leaves the line to the user, and says so', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout'] });
    try {
      const line = 'make';
      const { q, screen, typed, onunrun } = await opened(line, () => refusal('not-at-prompt'));
      await screen('❯');
      await vi.advanceTimersByTimeAsync(60_000);
      expect(q('terminal-unseen')?.textContent).toMatch(/Not run.*tap Send/);
      expect(q('terminal-waiting')).toBeNull();
      expect(q<HTMLTextAreaElement>('terminal-compose')!.value).toBe(line);
      const looks = typed().length;
      await vi.advanceTimersByTimeAsync(60_000);
      expect(typed()).toHaveLength(looks);
      unmount(mounted!);
      mounted = null;
      expect(onunrun, 'given up is not typed').toHaveBeenCalledExactlyOnceWith(line);
    } finally {
      vi.useRealTimers();
    }
  });

  /** A session server that knows the numbers says which key it has. */
  const numbered = (payload: Record<string, unknown>) => {
    const { run, seq } = payload.typed as { run: number; seq: number };
    return { ok: true, value: { typed: { run, through: seq, shows: 'unknown', place: 'shell' } } } as RpcOutcome<unknown>;
  };

  it('sent by hand before the prompt, with the answer lost, it goes again only under its number', async () => {
    const others = updateHolds(); // the page's count: earlier tests left commands in their boxes
    const { q, screen, typed, asked, onunrun } = await opened('git push', (n, p) => (n === 2 ? refusal('disconnected') : numbered(p)));
    await screen('');
    q('terminal-key')!.click();
    await vi.waitFor(() => expect(asked()).toHaveLength(1));
    await vi.waitFor(() => expect(updateHolds() - others, 'the key is answered, the command still in its box').toBe(1));
    q('terminal-send')!.click();
    await vi.waitFor(() => expect(typed().slice(1)).toEqual(['git push\r']));
    await vi.waitFor(() => expect(q<HTMLTextAreaElement>('terminal-compose')!.value, 'it waits in the queue now').toBe(''));
    expect(updateHolds() - others, 'an update would lose what waits').toBe(1);
    await screen('~/web $');
    await vi.waitFor(() => expect(typed().slice(1)).toEqual(['git push\r', 'git push\r']), { timeout: 10_000 });
    const [, first, again] = asked().map((p) => p.typed as { run: number; seq: number; again?: boolean });
    expect(asked().every((p) => p.atPrompt === undefined)).toBe(true);
    expect(again).toMatchObject({ run: first.run, seq: first.seq, again: true });
    await vi.waitFor(() => expect(updateHolds() - others).toBe(0));
    unmount(mounted!);
    mounted = null;
    expect(onunrun, 'the queue has it: it is not offered a second time').not.toHaveBeenCalled();
  }, 20_000);

  it('sent by hand, with the first answer of all lost, it goes again only when the user says so: an older session server would type it twice', async () => {
    const others = updateHolds();
    const { q, screen, typed, asked, onunrun } = await opened('git push', (n) => (n === 1 ? refusal('disconnected') : ok));
    await screen('');
    q('terminal-send')!.click();
    await vi.waitFor(() => expect(q('typing-note')?.dataset.state).toBe('asking'), { timeout: 10_000 });
    await screen('~/web $');
    await new Promise((r) => setTimeout(r, 1500));
    expect(typed()).toEqual(['git push\r']);
    expect(updateHolds() - others, 'an update would lose what waits').toBe(1);
    q('typing-send')!.click(); // the question opened by itself
    await vi.waitFor(() => expect(typed()).toEqual(['git push\r', 'git push\r']));
    expect(asked()[1].typed).not.toHaveProperty('again');
    await vi.waitFor(() => expect(updateHolds() - others).toBe(0));
    unmount(mounted!);
    mounted = null;
    expect(onunrun, 'the queue has it: it is not offered a second time').not.toHaveBeenCalled();
  }, 20_000);

  it('does not overtake keys that still wait', async () => {
    let release = () => {};
    const { q, screen, asked } = await opened('make', (n) => (n === 1 ? new Promise((r) => (release = () => r(ok))) : ok));
    await screen('');
    q('terminal-key')!.click();
    await vi.waitFor(() => expect(asked()).toHaveLength(1));
    await screen('~/web $');
    await new Promise((r) => setTimeout(r, 1500));
    expect(asked()).toHaveLength(1);
    release();
    await vi.waitFor(() => expect(asked()).toHaveLength(2), { timeout: 10_000 });
    expect(asked()[1].atPrompt).toBe(true);
  }, 20_000);

  it('typed by itself with the answer lost, it says that it may have run, and leaves the rest to the user', async () => {
    const { q, screen, typed } = await opened('git push', () => refusal('disconnected'));
    await screen('~/web $');
    await vi.waitFor(() => expect(q('terminal-status')?.textContent).toMatch(/may have run/));
    await new Promise((r) => setTimeout(r, 1500));
    expect(typed()).toHaveLength(1);
  });

  it('refused because a window has the terminal open, it goes in with Type anyway', async () => {
    const { q, screen, asked } = await opened('npm test', (_n, p) => (p.force ? ok : refusal('held', { holderClientId: 'win-1' })));
    await screen('~/web $');
    await vi.waitFor(() => expect(q('terminal-type-anyway')).not.toBeNull());
    q('terminal-type-anyway')!.click();
    await vi.waitFor(() => expect(q<HTMLTextAreaElement>('terminal-compose')!.value).toBe(''));
    expect(asked()).toHaveLength(2);
    expect(asked()[1]).toEqual({ ...asked()[0], force: 'win-1' });
  });

  it.each([
    ['refused because a window has it open', () => refusal('held', { holderClientId: 'win-1' })],
    ['refused by a computer that cannot check', () => refusal('cannot-check')]
  ])('%s and then closed, the line goes back', async (_, answer) => {
    const { q, screen, onunrun } = await opened('make', answer);
    await screen('~/web $');
    await vi.waitFor(() => expect(q('terminal-status')).not.toBeNull());
    unmount(mounted!);
    mounted = null;
    expect(onunrun).toHaveBeenCalledExactlyOnceWith('make');
  });

  it.each([
    ['not at its prompt', () => refusal('not-at-prompt'), 1],
    ['typed after all', () => ok, 0],
    ['no answer', () => refusal('disconnected'), 0]
  ])('closed while it is on its way (%s): it goes back only when it was surely not typed', async (_, answer, times) => {
    let release = () => {};
    const { screen, typed, onunrun } = await opened('make', () => new Promise((r) => (release = () => r(answer()))));
    await screen('~/web $');
    await vi.waitFor(() => expect(typed()).toHaveLength(1));
    unmount(mounted!);
    mounted = null;
    expect(onunrun).not.toHaveBeenCalled();
    release();
    await new Promise((r) => setTimeout(r, 20));
    expect(onunrun).toHaveBeenCalledTimes(times);
  });

  it('while a start-up file asks, it says so and does not offer Send as the way to run it', async () => {
    const { q, screen } = await opened('make', () => refusal('question'));
    await screen('Would you like to update? [Y/n]');
    await vi.waitFor(() => expect(q('terminal-waiting')?.textContent).toMatch(/asking something first/));
    expect(q('terminal-waiting')?.textContent).not.toMatch(/Send/);
  });

  it('closed before the prompt came, the line goes back', async () => {
    const { screen, onunrun, typed } = await opened(' make');
    await screen('');
    unmount(mounted!);
    mounted = null;
    expect(onunrun).toHaveBeenCalledExactlyOnceWith(' make');
    expect(typed()).toEqual([]);
  });

  it('changed before the prompt came, it waits for Send', async () => {
    const { q, screen, typed } = await opened('npm test');
    await screen('');
    await type(q<HTMLTextAreaElement>('terminal-compose')!, 'npm test -- --watch');
    await screen('~/web $');
    expect(typed()).toEqual([]);
    expect(q<HTMLTextAreaElement>('terminal-compose')!.value).toBe('npm test -- --watch');
  });

  it('a plain shell offers the recent commands, into the box; the phone does not correct what is typed there', async () => {
    recentCommands.add('git status');
    const { q, screen, typed } = await opened(null);
    await screen('~/web $');
    q('mobile-recent-command')!.click();
    await tick();
    const box = q<HTMLTextAreaElement>('terminal-compose')!;
    expect(box.value).toBe('git status');
    expect(box.getAttribute('autocapitalize')).toBe('off');
    expect(box.getAttribute('autocorrect')).toBe('off');
    expect(typed()).toEqual([]);
  });
});

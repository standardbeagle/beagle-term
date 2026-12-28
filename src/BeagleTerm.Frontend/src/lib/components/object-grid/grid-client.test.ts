import { describe, it, expect, vi, beforeEach } from 'vitest';

const { store } = vi.hoisted(() => ({
  store: {
    desktops: [] as Array<{ id: string; processes: Array<{ id: string; sessionManagerId: string }> }>,
    get activeDesktop() { return this.desktops[0]; },
    execute: vi.fn(),
    executeOn: vi.fn(() => true),
    setInput: vi.fn(),
    setInputOf: vi.fn()
  }
}));
/** Console `cli` on desktop `here`: its own machine, and `box`, whose shell is `sm-box`. */
const machines = [{ hostKey: 'local', home: true }, { hostKey: 'box', home: false }];
const consoles = vi.hoisted(() => ({ target: 'local', setTarget: vi.fn() }));
vi.mock('$lib/stores/console.svelte', () => ({ consoleStore: {
  machineShellsOf: (id: string) => (id === 'local' ? [{ processId: 'm2', sessionManagerId: 'sm-box', hostKey: 'box' }] : []),
  machinesOf: (p: { id: string }) => (p.id === 'local' ? machines : [{ hostKey: 'far', home: true }]),
  targetOf: (p: { id: string }) => (p.id === 'local' ? machines.find((m) => m.hostKey === consoles.target) : { hostKey: 'far', home: true }),
  setTarget: consoles.setTarget
} }));
const focus = vi.hoisted(() => ({ request: vi.fn() }));
vi.mock('$lib/stores/center-focus.svelte', () => ({ centerFocus: focus }));
vi.mock('$lib/stores/rpc', () => ({ tryRequest: vi.fn() }));
vi.mock('$lib/stores/desktop.svelte', () => ({ desktopStore: store }));

import { prefillInput, runOnProducer } from './grid-client';

const STOP = "Stop-Service -Name 'Spooler'";

beforeEach(() => {
  vi.clearAllMocks();
  consoles.target = 'local';
  consoles.setTarget.mockResolvedValue(null);
  store.desktops = [
    { id: 'here', processes: [{ id: 'local', sessionManagerId: 'sm-local' }] },
    { id: 'there', processes: [{ id: 'remote', sessionManagerId: 'sm-remote' }] }
  ];
});

describe('runOnProducer', () => {
  it('runs on the session that produced the rows, whichever desktop is in front', async () => {
    expect(await runOnProducer('sm-remote', STOP)).toBe(true);
    expect(store.executeOn).toHaveBeenCalledWith({ desktopId: 'there', processId: 'remote' }, STOP, false);
  });

  it('never runs a line made for one machine on the one in front, once its own session is gone', async () => {
    store.desktops = store.desktops.slice(0, 1);
    expect(await runOnProducer('sm-remote', STOP)).toBe(false);
    expect(store.execute).not.toHaveBeenCalled();
    expect(store.executeOn).not.toHaveBeenCalled();
  });

  it('runs a line that names no session in the tab in front', async () => {
    expect(await runOnProducer(undefined, STOP)).toBe(true);
    expect(store.execute).toHaveBeenCalledWith(STOP, false);
  });

  it('runs on a console\'s other machine when the rows came from there', async () => {
    expect(await runOnProducer('sm-box', STOP)).toBe(true);
    expect(store.executeOn).toHaveBeenCalledWith({ desktopId: 'here', processId: 'local', shell: { sessionManagerId: 'sm-box', hostKey: 'box' } }, STOP, false);
  });
});

describe('prefillInput', () => {
  it('points the console at the machine the rows came from before it writes the text', async () => {
    let answer!: (v: null) => void;
    consoles.setTarget.mockImplementation(() => new Promise((r) => { answer = r; }));
    const done = prefillInput('sm-box', '$sel | ');
    await vi.waitFor(() => expect(consoles.setTarget).toHaveBeenCalledWith(expect.objectContaining({ id: 'local' }), 'box', null));
    expect(store.setInputOf).not.toHaveBeenCalled();
    answer(null);
    expect(await done).toBe(true);
    expect(store.setInputOf).toHaveBeenCalledWith('local', '$sel | ');
  });

  it('and back at its own machine when they came from there', async () => {
    consoles.target = 'box';
    expect(await prefillInput('sm-local', '$sel | ')).toBe(true);
    expect(consoles.setTarget).toHaveBeenCalledWith(expect.objectContaining({ id: 'local' }), 'local', null);
  });

  it('writes nothing when the session is gone or the console could not be pointed', async () => {
    expect(await prefillInput('sm-gone', '$sel | ')).toBe(false);
    consoles.setTarget.mockResolvedValue({ message: 'refused' });
    expect(await prefillInput('sm-box', '$sel | ')).toBe(false);
    expect(store.setInput).not.toHaveBeenCalled();
    expect(store.setInputOf).not.toHaveBeenCalled();
  });
});

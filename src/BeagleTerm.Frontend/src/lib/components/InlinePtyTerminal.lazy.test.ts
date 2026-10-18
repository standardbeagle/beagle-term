// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeAll } from 'vitest';

// Mounts the REAL terminal block; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(
    resolve(dirname(packagePath), pkg.module)
  );
});

import { mount, unmount, tick } from 'svelte';

// The bus is stubbed; the process store is real, so early output is buffered and replayed by
// the same code that does it in the app.
const { handlers, mockSend, gate, FakeTerminal } = vi.hoisted(() => {
  let open!: () => void;
  const opened = new Promise<void>((resolve) => { open = resolve; });

  /** Just enough of xterm's surface for InlinePtyTerminal and pty-setup. */
  class FakeTerminal {
    static instances: FakeTerminal[] = [];
    options: Record<string, unknown>;
    element: HTMLElement | undefined;
    cols = 80;
    rows = 24;
    written: string[] = [];
    disposed = false;
    unicode = { activeVersion: '' };
    buffer = { active: { baseY: 0, cursorY: 0, length: 0, getLine: () => undefined } };
    // measureCellDimensions reads the renderer's cell size before falling back to a canvas,
    // which happy-dom cannot measure.
    _core = { _renderService: { dimensions: { css: { cell: { width: 8, height: 16 }, canvas: { height: 64 } } } } };
    constructor(options: Record<string, unknown>) {
      this.options = { ...options };
      FakeTerminal.instances.push(this);
    }
    loadAddon() {}
    attachCustomKeyEventHandler() {}
    open(container: HTMLElement) {
      this.element = document.createElement('div');
      this.element.className = 'xterm';
      container.appendChild(this.element);
    }
    write(data: Uint8Array | string, callback?: () => void) {
      this.written.push(typeof data === 'string' ? data : new TextDecoder().decode(data));
      callback?.();
    }
    writeln(text: string) { this.written.push(`${text}\n`); }
    onData() { return { dispose() {} }; }
    focus() {}
    blur() {}
    resize(cols: number, rows: number) { this.cols = cols; this.rows = rows; }
    refresh() {}
    scrollToTop() {}
    dispose() { this.disposed = true; }
  }
  class Addon {}

  return {
    handlers: new Map<string, Set<(payload: unknown) => void>>(),
    mockSend: vi.fn(),
    gate: { opened, open },
    FakeTerminal: Object.assign(FakeTerminal, { Addon })
  };
});

vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: (type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => handlers.get(type)?.delete(handler);
  },
  onConnectionChange: () => () => {},
  getConnectionStatus: () => 'connected',
  discardQueued: () => {}
}));

// The emulator chunk. Never the real one (AGENTS.md: no unit test may import @xterm/xterm), and
// held back until a test lets it through, so the moment before it lands is observable.
vi.mock('../terminal/xterm', async () => {
  await gate.opened;
  return {
    Terminal: FakeTerminal,
    WebLinksAddon: FakeTerminal.Addon,
    Unicode11Addon: FakeTerminal.Addon,
    UnicodeGraphemesAddon: FakeTerminal.Addon,
    SerializeAddon: FakeTerminal.Addon
  };
});

import InlinePtyTerminal from './InlinePtyTerminal.svelte';
import { processStore } from '$lib/stores/process.svelte';

const mounted: Array<{ instance: Record<string, unknown>; host: HTMLElement }> = [];

beforeAll(() => {
  processStore.initialize();
  // happy-dom lays nothing out; give every element the size of an inline PTY block.
  vi.spyOn(HTMLElement.prototype, 'getBoundingClientRect').mockReturnValue(
    { x: 0, y: 0, top: 0, left: 0, right: 808, bottom: 300, width: 808, height: 300, toJSON: () => ({}) } as DOMRect
  );
});

afterEach(async () => {
  for (const { instance, host } of mounted.splice(0)) {
    await unmount(instance);
    host.remove();
  }
  mockSend.mockClear();
  FakeTerminal.instances.length = 0;
});

function mountBlock(props: Record<string, unknown> = {}) {
  const host = document.createElement('div');
  document.body.appendChild(host);
  const instance = mount(InlinePtyTerminal as never, {
    target: host,
    props: { sessionManagerId: 'sm-1', command: 'htop', executionId: 'exec-1', ...props }
  }) as Record<string, unknown>;
  mounted.push({ instance, host });
  return { instance, host };
}

function deliver(type: string, payload: unknown) {
  for (const h of [...(handlers.get(type) ?? [])]) h(payload);
}

function sent(type: string): Record<string, any>[] {
  return mockSend.mock.calls.filter((c) => c[0] === type).map((c) => c[1]);
}

/** Long enough for the first layout pass to have run, had anything let it (100ms fallback kick). */
async function pastFirstLayout() {
  await new Promise((resolve) => setTimeout(resolve, 200));
  await tick();
}

describe('InlinePtyTerminal with a lazily loaded emulator', () => {
  // Order matters in this describe: the chunk is fetched once per page, so the gate is closed
  // only for the first test.
  it('spawns nothing until the emulator has loaded, and a block unmounted meanwhile never spawns', async () => {
    mountBlock({ executionId: 'exec-live' });
    const gone = mountBlock({ executionId: 'exec-gone' });
    await pastFirstLayout();

    expect(FakeTerminal.instances).toHaveLength(0);
    expect(sent('process:spawn')).toHaveLength(0);

    await unmount(gone.instance);
    mounted.splice(mounted.findIndex((m) => m.instance === gone.instance), 1);
    gone.host.remove();

    gate.open();
    await vi.waitFor(() => expect(sent('process:spawn')).toHaveLength(1));
    await pastFirstLayout();

    // One terminal, one spawn: the unmounted block started neither.
    expect(FakeTerminal.instances).toHaveLength(1);
    expect(sent('process:spawn')).toHaveLength(1);
    // Spawned at the terminal's measured size: (808 - 10px scrollbar) / 8px, 300 / 16px.
    expect(sent('process:spawn')[0]).toMatchObject({ sessionManagerId: 'sm-1', command: 'htop', cols: 99, rows: 18 });
    expect(FakeTerminal.instances[0].cols).toBe(99);
    expect(FakeTerminal.instances[0].rows).toBe(18);
  });

  it('draws output that arrived before the spawn reply, then the live stream, in order', async () => {
    const onSessionCreated = vi.fn();
    mountBlock({ executionId: 'exec-order', onSessionCreated });
    await vi.waitFor(() => expect(sent('process:spawn')).toHaveLength(1));
    const { correlationId } = sent('process:spawn')[0];

    // The daemon notifies as soon as the process writes; process:spawned is still on its way.
    deliver('process:output', { processId: 'proc-1', data: btoa('prompt$ ') });
    deliver('process:spawned', { correlationId, processId: 'proc-1', pid: 42, sessionManagerId: 'sm-1' });
    deliver('process:output', { processId: 'proc-1', data: btoa('ls\r\n') });

    expect(onSessionCreated).toHaveBeenCalledWith('proc-1');
    expect(FakeTerminal.instances[0].written.join('')).toBe('prompt$ ls\r\n');
  });

  it('attaches, rather than spawns, a block that names a running process — after subscribing', async () => {
    mountBlock({ executionId: 'exec-attach', attachSessionId: 'proc-2' });
    await vi.waitFor(() => expect(sent('process:attach')).toHaveLength(1));

    deliver('process:output', { processId: 'proc-2', data: btoa('screen') });

    expect(sent('process:spawn')).toHaveLength(0);
    expect(sent('process:attach')[0]).toMatchObject({ processId: 'proc-2', cols: 99, rows: 18 });
    expect(FakeTerminal.instances[0].written.join('')).toBe('screen');
  });
});

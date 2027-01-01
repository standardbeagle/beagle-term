// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeAll, beforeEach } from 'vitest';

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
vi.mock('svelte/reactivity', async () => {
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte/reactivity')>(resolve(dirname(packagePath), 'src/reactivity/index-client.js'));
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
    _core: { _renderService: { dimensions: unknown } } =
      { _renderService: { dimensions: { css: { cell: { width: 8, height: 16 }, canvas: { height: 64 } } } } };
    /** Set by a test: the next terminal has not measured its cells (a fresh xterm before its first render). */
    static unmeasured = false;
    /** Set by a test: the rows the next terminal's buffer holds, as plain cells. */
    static screen: string[] | null = null;
    /** The rows of `screen`, when the test set them. */
    rowTexts: string[] | null = null;
    renderListeners = new Set<() => void>();
    constructor(options: Record<string, unknown>) {
      this.options = { ...options };
      if (FakeTerminal.unmeasured) this._core = { _renderService: { dimensions: undefined } };
      if (FakeTerminal.screen) {
        const rows = FakeTerminal.screen;
        this.rowTexts = rows;
        const cellOf = (ch: string) => ({
          getWidth: () => 1, getChars: () => ch, getFgColor: () => 0, getBgColor: () => 0,
          isFgRGB: () => false, isBgRGB: () => false, isFgPalette: () => false, isBgPalette: () => false,
          isBold: () => 0, isItalic: () => 0, isDim: () => 0, isUnderline: () => 0,
          isInverse: () => 0, isInvisible: () => 0, isStrikethrough: () => 0,
        });
        (this.buffer as { active: unknown }).active = {
          type: 'normal', baseY: 0, cursorY: 0, length: rows.length,
          getLine: (y: number) => rows[y] === undefined ? undefined : {
            length: rows[y].length, isWrapped: false,
            getCell: (x: number) => cellOf(rows[y][x]),
            translateToString: () => rows[y],
          },
        };
      }
      FakeTerminal.instances.push(this);
    }
    onRender(listener: () => void) {
      this.renderListeners.add(listener);
      return { dispose: () => { this.renderListeners.delete(listener); } };
    }
    /** xterm drew: its cells are measured now. */
    render() {
      this._core = { _renderService: { dimensions: { css: { cell: { width: 8, height: 16 }, canvas: { height: 64 } } } } };
      for (const l of [...this.renderListeners]) l();
    }
    loadAddon(addon: { terminal?: FakeTerminal }) { addon.terminal = this; }
    keyHandler: ((event: KeyboardEvent) => boolean) | undefined;
    blurred = 0;
    attachCustomKeyEventHandler(handler: (event: KeyboardEvent) => boolean) { this.keyHandler = handler; }
    parser = { registerOscHandler() { return { dispose() {} }; }, registerCsiHandler() { return { dispose() {} }; }, registerEscHandler() { return { dispose() {} }; } };
    onTitleChange() { return { dispose() {} }; }
    registerMarker() { return undefined; }
    scrollToLine() {}
    open(container: HTMLElement) {
      this.element = document.createElement('div');
      this.element.className = 'xterm';
      container.appendChild(this.element);
    }
    write(data: Uint8Array | string, callback?: () => void) {
      this.written.push(typeof data === 'string' ? data : new TextDecoder().decode(data));
      callback?.();
    }
    paste(text: string) { this.written.push(`paste:${text}`); }
    writeln(text: string) { this.written.push(`${text}\n`); }
    /** What the user types, to the block. */
    type: (data: string) => void = () => {};
    onData(listener: (data: string) => void) { this.type = listener; return { dispose() {} }; }
    focus() {}
    blur() { this.blurred++; }
    resizeListeners = new Set<() => void>();
    onResize(listener: () => void) {
      this.resizeListeners.add(listener);
      return { dispose: () => { this.resizeListeners.delete(listener); } };
    }
    /** As xterm: told only of a size that changed. */
    resize(cols: number, rows: number) {
      if (cols === this.cols && rows === this.rows) return;
      this.cols = cols;
      this.rows = rows;
      for (const l of [...this.resizeListeners]) l();
    }
    refresh() {}
    scrollToTop() {}
    dispose() { this.disposed = true; }
  }
  class Addon { terminal?: FakeTerminal; }
  /** The screen as replayable bytes: here, everything the terminal was given. */
  class SerializeAddon extends Addon {
    serialize(options?: { range?: { start: number; end: number } }) {
      const rows = this.terminal?.rowTexts;
      if (rows) return rows.slice(options?.range?.start ?? 0, (options?.range?.end ?? rows.length - 1) + 1).join('\r\n');
      return this.terminal?.written.join('') ?? '';
    }
  }

  /** The GPU renderer: counts what is live, so a block's context is seen being handed back. */
  class WebglAddon extends Addon {
    static live = 0;
    constructor() { super(); WebglAddon.live++; }
    onContextLoss() { return { dispose() {} }; }
    dispose() { WebglAddon.live--; }
  }

  return {
    handlers: new Map<string, Set<(payload: unknown) => void>>(),
    mockSend: vi.fn(),
    gate: { opened, open },
    FakeTerminal: Object.assign(FakeTerminal, { Addon, SerializeAddon, WebglAddon })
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
    SerializeAddon: FakeTerminal.SerializeAddon,
    WebglAddon: FakeTerminal.WebglAddon,
    ImageAddon: FakeTerminal.Addon
  };
});

import InlinePtyTerminal from './InlinePtyTerminal.svelte';
import { resetCellSizeForTests } from '$lib/terminal/cell-pixels';
import { processStore } from '$lib/stores/process.svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { terminalFiles } from '$lib/stores/terminal-files.svelte';
import { unreadTyping } from '$lib/stores/unread-typing.svelte';
import type { ExecutionRenderState } from '$lib/types';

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
  FakeTerminal.WebglAddon.live = 0;
});

// happy-dom reports `navigator.webdriver`, which keeps a dev build on the DOM renderer for the E2E
// suite (gpu-renderer.ts); these tests are about the app, so opt in the way a GPU spec would.
(globalThis as { __beagleGpuTerminals?: boolean }).__beagleGpuTerminals = true;

function mountBlock(props: Record<string, unknown> = {}, context?: Map<unknown, unknown>) {
  const host = document.createElement('div');
  document.body.appendChild(host);
  const instance = mount(InlinePtyTerminal as never, {
    target: host,
    context,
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
    deliver('process:spawned', {
      correlationId, processId: 'proc-1', pid: 42, sessionManagerId: 'sm-1', command: 'bash', args: ['-l'], cwd: '/w'
    });
    deliver('process:output', { processId: 'proc-1', data: btoa('ls\r\n') });

    // With what the daemon says it started: the record a restart replays.
    expect(onSessionCreated).toHaveBeenCalledWith('proc-1', { command: 'bash', args: ['-l'], cwd: '/w', sessionManagerId: 'sm-1' });
    expect(FakeTerminal.instances[0].written.join('')).toBe('prompt$ ls\r\n');
  });

  it('attaches, rather than spawns, a block that names a running process — after subscribing', async () => {
    mountBlock({ executionId: 'exec-attach', attachSessionId: 'proc-2' });
    await vi.waitFor(() => expect(sent('process:attach')).toHaveLength(1));

    deliver('process:output', { processId: 'proc-2', data: btoa('screen') });

    expect(sent('process:spawn')).toHaveLength(0);
    expect(sent('process:attach')[0]).toMatchObject({ processId: 'proc-2', cols: 99, rows: 18 });
    // Unfocused, so the output gate coalesces it into the next frame's write (output-gate.ts).
    await vi.waitFor(() => expect(FakeTerminal.instances[0].written.join('')).toBe('screen'));
  });

  // The daemon starts a tile's command once: a second window's spawn is answered with the first one's process.
  it('attaches to the process its spawn is answered with when another window started it', async () => {
    mountBlock({ executionId: 'exec-second' });
    await vi.waitFor(() => expect(sent('process:spawn')).toHaveLength(1));
    const { correlationId } = sent('process:spawn')[0];
    deliver('process:spawned', { correlationId, processId: 'proc-theirs', pid: 7, sessionManagerId: 'sm-1', existing: true });

    expect(sent('process:attach')).toEqual([expect.objectContaining({ processId: 'proc-theirs', sessionManagerId: 'sm-1', cols: 99, rows: 18 })]);
    deliver('process:output', { processId: 'proc-theirs', data: btoa('screen') });
    await vi.waitFor(() => expect(FakeTerminal.instances[0].written.join('')).toBe('screen'));
  });

  it('attaches to nothing when the process another window started has ended', async () => {
    const onSessionExited = vi.fn();
    mountBlock({ executionId: 'exec-over', onSessionExited });
    await vi.waitFor(() => expect(sent('process:spawn')).toHaveLength(1));
    const { correlationId } = sent('process:spawn')[0];
    deliver('process:spawned', { correlationId, processId: 'proc-over', pid: 0, sessionManagerId: 'sm-1', existing: true, ended: { exitCode: 2 } });

    expect(sent('process:attach')).toEqual([]);
    expect(onSessionExited).toHaveBeenCalledWith('proc-over', 2);
  });

  it('draws the last screen of a program that ended while the window was away, and ends once', async () => {
    const onSessionExited = vi.fn();
    mountBlock({ executionId: 'exec-away', attachSessionId: 'proc-away', onSessionExited });
    await vi.waitFor(() => expect(sent('process:attach')).toHaveLength(1));

    deliver('process:attached', { processId: 'proc-away', state: 'Exited' });
    deliver('process:output', { processId: 'proc-away', data: btoa('last line') });
    deliver('process:exited', { processId: 'proc-away', exitCode: 3 });
    // A second attach (a reconnect right after) is answered with the end again.
    deliver('process:exited', { processId: 'proc-away', exitCode: 3 });

    expect(FakeTerminal.instances[0].written.join('')).toContain('last line');
    await vi.waitFor(() => expect(onSessionExited).toHaveBeenCalledWith('proc-away', 3));
    expect(onSessionExited).toHaveBeenCalledTimes(1);
  });

  /**
   * Escape reached no program: the key handler this block gives xterm returned false for it and
   * blurred the terminal, so Claude Code could not be interrupted and vim never left insert mode
   * — in every live terminal, since every one is this component. The global bindings were
   * refused here too, after App's dispatcher had already yielded them, so they reached nobody.
   */
  it('lets Escape and the yielded global bindings through to the program; only the way-out chord is refused', async () => {
    const onBlur = vi.fn();
    mountBlock({ executionId: 'exec-keys', onBlur });
    await vi.waitFor(() => expect(sent('process:spawn')).toHaveLength(1));
    const term = FakeTerminal.instances[0];
    expect(term.keyHandler).toBeTypeOf('function');

    const press = (key: string, mods: Partial<KeyboardEventInit> = {}) =>
      term.keyHandler!(new KeyboardEvent('keydown', { key, ...mods }));

    expect(press('Escape')).toBe(true);
    expect(term.blurred).toBe(0);
    expect(onBlur).not.toHaveBeenCalled();

    expect(press('b', { ctrlKey: true })).toBe(true);
    expect(press('w', { ctrlKey: true })).toBe(true);
    expect(press('ArrowLeft', { ctrlKey: true })).toBe(true);
    expect(press('Tab', { ctrlKey: true, shiftKey: true })).toBe(false);
  });
});

/** Typing the program never read comes back from the daemon (stores/unread-typing.svelte.ts); the block does the asking. */
describe('an inline terminal whose program ended without reading what was typed', () => {
  beforeAll(() => gate.open());
  afterEach(() => unreadTyping.reset());

  async function running(id: string) {
    const { host } = mountBlock({ executionId: `exec-${id}`, command: 'sleep 2' });
    await vi.waitFor(() => expect(sent('process:spawn')).toHaveLength(1));
    const { correlationId } = sent('process:spawn')[0];
    return { host, term: FakeTerminal.instances[0], correlationId, started: () => deliver('process:spawned', { correlationId, processId: id, pid: 1, sessionManagerId: 'sm-1' }) };
  }
  async function answered(value: { text: string; withheld: boolean }, nth = 0) {
    await vi.waitFor(() => expect(sent('process:take-unread')).toHaveLength(nth + 1));
    const { correlationId, processId } = sent('process:take-unread')[nth];
    deliver('process:take-unread:result', { correlationId, processId, ...value });
    await tick();
  }

  it('names the window with each key and asks once at the exit', async () => {
    const block = await running('typed-1');
    block.started();
    block.term.type('ls\r');
    const typist = sent('process:input')[0].typist;
    expect(typist).toEqual(expect.any(String));
    deliver('process:exited', { processId: 'typed-1', exitCode: 0 });
    await answered({ text: 'ls\n', withheld: false });
    expect(sent('process:take-unread')).toEqual([expect.objectContaining({ processId: 'typed-1', typist, sessionManagerId: 'sm-1' })]);
    await vi.waitFor(() => expect(block.host.querySelector('[data-testid="unread-typing-text"]')?.textContent).toBe('ls'));
  });

  it('asks nothing about a program nobody typed into', async () => {
    const block = await running('typed-2');
    block.started();
    deliver('process:exited', { processId: 'typed-2', exitCode: 0 });
    await tick();
    expect(sent('process:take-unread')).toEqual([]);
  });

  it('asks for keys held for a program that was over before its spawn was answered', async () => {
    const block = await running('typed-3');
    block.term.type('ls\r');
    deliver('process:exited', { processId: 'typed-3', exitCode: 0 });
    block.started();
    await answered({ text: '', withheld: true });
    await vi.waitFor(() => expect(block.host.querySelector('[data-testid="unread-typing-withheld"]')).not.toBeNull());
  });

  it('reads a key refused because the program has just exited as its end, not as a lost terminal', async () => {
    const report = vi.spyOn(desktopStore, 'reportInlineAttachFailure');
    const block = await running('typed-4');
    block.started();
    block.term.type('x');
    deliver('process:error', { correlationId: sent('process:input')[0].correlationId, processId: 'typed-4', code: 'process-exited', error: 'Process has exited' });
    await answered({ text: '', withheld: false });
    deliver('process:exited', { processId: 'typed-4', exitCode: 0 });
    await answered({ text: 'x', withheld: false }, 1);
    expect(report).not.toHaveBeenCalled();
  });

  it('says that keys held for a program that never started went nowhere', async () => {
    const block = await running('typed-5');
    block.term.type('secret');
    deliver('process:error', { correlationId: block.correlationId, error: 'not found' });
    await vi.waitFor(() => expect(block.host.querySelector('[data-testid="unread-typing"]')?.textContent).toContain('Some typing was not read'));
    expect(block.host.textContent).not.toContain('secret');
  });
});

/**
 * A completed block has no process to re-attach to, so its remount (a foreground switch, a dock)
 * has only what the store kept. It kept the height and nothing else, and the block came back as
 * an empty box where `git status` had been.
 */
describe('an inline terminal\'s screen across a remount', () => {
  const renderStates = new Map<string, ExecutionRenderState>();

  beforeAll(() => {
    // Opened by the first describe already; opened here too so this one also runs alone.
    gate.open();
  });

  beforeEach(() => {
    renderStates.clear();
    vi.spyOn(desktopStore, 'getExecutionRenderState').mockImplementation((id) => renderStates.get(id));
    vi.spyOn(desktopStore, 'updateExecutionRenderState').mockImplementation((id, update) => {
      renderStates.set(id, { ...renderStates.get(id), ...update });
    });
  });

  afterEach(() => {
    vi.restoreAllMocks();
    // restoreAllMocks also drops beforeAll's layout stub; put it back for the next test.
    vi.spyOn(HTMLElement.prototype, 'getBoundingClientRect').mockReturnValue(
      { x: 0, y: 0, top: 0, left: 0, right: 808, bottom: 300, width: 808, height: 300, toJSON: () => ({}) } as DOMRect
    );
  });

  it('keeps the screen of a terminal that exits', async () => {
    mountBlock({ executionId: 'exec-exits', command: 'git', args: ['--version'] });
    await vi.waitFor(() => expect(sent('process:spawn')).toHaveLength(1));
    const { correlationId } = sent('process:spawn')[0];
    deliver('process:spawned', { correlationId, processId: 'proc-git', pid: 7, sessionManagerId: 'sm-1' });
    deliver('process:output', { processId: 'proc-git', data: btoa('git version 2.35.3\r\n') });
    deliver('process:exited', { processId: 'proc-git', exitCode: 0 });

    await vi.waitFor(() => expect(renderStates.get('exec-exits')?.screen).toBeDefined());
    expect(renderStates.get('exec-exits')).toMatchObject({
      shrunkHeight: expect.stringMatching(/px$/),
      screen: { data: 'git version 2.35.3\r\n', cols: 99 }
    });
  });

  it('draws a live terminal on the GPU and hands the context back when the program exits', async () => {
    mountBlock({ executionId: 'exec-gpu', command: 'git', args: ['--version'] });
    await vi.waitFor(() => expect(sent('process:spawn')).toHaveLength(1));
    expect(FakeTerminal.WebglAddon.live).toBe(1);

    const { correlationId } = sent('process:spawn')[0];
    deliver('process:spawned', { correlationId, processId: 'proc-gpu', pid: 8, sessionManagerId: 'sm-1' });
    deliver('process:exited', { processId: 'proc-gpu', exitCode: 0 });

    // A finished block holds no WebGL context: Chromium keeps only ~16 per page.
    await vi.waitFor(() => expect(renderStates.get('exec-gpu')?.shrunkHeight).toBeDefined());
    expect(FakeTerminal.WebglAddon.live).toBe(0);
  });

  it('a running terminal out of sight gives its context back, and takes one again when seen', async () => {
    const observers: Array<{ cb: IntersectionObserverCallback; targets: Element[] }> = [];
    class FakeObserver {
      private rec: { cb: IntersectionObserverCallback; targets: Element[] };
      constructor(cb: IntersectionObserverCallback) { this.rec = { cb, targets: [] }; observers.push(this.rec); }
      observe(el: Element) { this.rec.targets.push(el); }
      unobserve() {}
      disconnect() { this.rec.targets = []; }
    }
    vi.stubGlobal('IntersectionObserver', FakeObserver);
    const report = (visible: boolean) => {
      for (const o of observers) {
        if (!o.targets.length) continue;
        const size = visible ? 300 : 0;
        o.cb([{ target: o.targets[0], isIntersecting: visible,
          boundingClientRect: { width: size, height: size } } as unknown as IntersectionObserverEntry],
        o as unknown as IntersectionObserver);
      }
    };
    try {
      mountBlock({ executionId: 'exec-gpu-hidden', command: 'htop' });
      await vi.waitFor(() => expect(observers.some((o) => o.targets.length)).toBe(true));
      expect(FakeTerminal.WebglAddon.live).toBe(1);

      vi.useFakeTimers();
      // A background desktop is display:none — no box — which is "not on screen".
      report(false);
      vi.advanceTimersByTime(1000);
      expect(FakeTerminal.WebglAddon.live, 'a quick switch away keeps the context').toBe(1);
      vi.advanceTimersByTime(5000);
      expect(FakeTerminal.WebglAddon.live).toBe(0);

      report(true);
      expect(FakeTerminal.WebglAddon.live).toBe(1);
    } finally {
      vi.useRealTimers();
      vi.unstubAllGlobals();
    }
  });

  it('frees a running terminal\'s context when it is unmounted', async () => {
    const { instance } = mountBlock({ executionId: 'exec-gpu-unmount', command: 'htop' });
    await vi.waitFor(() => expect(FakeTerminal.WebglAddon.live).toBe(1));
    await unmount(instance);
    mounted.splice(mounted.findIndex((m) => m.instance === instance), 1);
    expect(FakeTerminal.WebglAddon.live).toBe(0);
  });

  /** Spawn `htop` and put its full-screen frame up: cursor parked on the last row. */
  async function runHtop(executionId: string) {
    mountBlock({ executionId, command: 'htop' });
    await vi.waitFor(() => expect(sent('process:spawn')).toHaveLength(1));
    const { correlationId } = sent('process:spawn')[0];
    deliver('process:spawned', { correlationId, processId: `proc-${executionId}`, pid: 9, sessionManagerId: 'sm-1' });
    const term = FakeTerminal.instances[0];
    const frame = { translateToString: () => 'F1Help  F2Setup  F10Quit' };
    (term.buffer as { active: unknown }).active =
      { type: 'alternate', baseY: 0, cursorY: 17, length: 18, getLine: () => frame };
    deliver('process:output', { processId: `proc-${executionId}`, data: btoa('\x1b[?1049h...frame...') });
    return term;
  }

  it('collapses an exited full-screen program to what the normal screen holds', async () => {
    const term = await runHtop('exec-htop');
    // q: htop leaves the alternate screen; nothing was ever written to the normal one.
    (term.buffer as { active: unknown }).active =
      { type: 'normal', baseY: 0, cursorY: 0, length: 18, getLine: () => ({ translateToString: () => '' }) };
    deliver('process:exited', { processId: 'proc-exec-htop', exitCode: 0 });

    await vi.waitFor(() => expect(renderStates.get('exec-htop')?.shrunkHeight).toBeDefined());
    // One row, not htop's eighteen: its cursor on the function-key bar is not the normal screen's.
    expect(term.rows).toBe(1);
  });

  it('leaves the alternate screen itself when the program exits without doing so', async () => {
    const term = await runHtop('exec-htop-killed');
    deliver('process:exited', { processId: 'proc-exec-htop-killed', exitCode: 137 });

    await vi.waitFor(() => expect(renderStates.get('exec-htop-killed')?.shrunkHeight).toBeDefined());
    expect(term.written).toContain('\x1b[?1049l');
  });

  it('replays a completed block\'s screen into a read-only terminal, attaching to nothing', async () => {
    renderStates.set('exec-done', {
      shrunkHeight: '18px',
      screen: { data: 'git version 2.35.3\r\n', cols: 120 }
    });

    const { host } = mountBlock({ executionId: 'exec-done', command: 'git', completed: true });

    await vi.waitFor(() => expect(FakeTerminal.instances).toHaveLength(1));
    const term = FakeTerminal.instances[0];
    expect(term.written.join('')).toBe('git version 2.35.3\r\n');
    expect(term.cols).toBe(120);
    expect(term.options.disableStdin).toBe(true);
    // Room for every line the ended terminal held, however many rows it had more than this one.
    expect(term.options.scrollback).toBeGreaterThanOrEqual(2000);
    // A record never streams: restoring a desktop of them must not cost live terminals their contexts.
    expect(FakeTerminal.WebglAddon.live).toBe(0);
    expect(host.querySelector('.inline-pty')?.classList.contains('exited')).toBe(true);
    // The process is gone: nothing is spawned for it, and nothing tries to attach to it.
    await pastFirstLayout();
    expect(sent('process:spawn')).toHaveLength(0);
    expect(sent('process:attach')).toHaveLength(0);
    // The replay is not mistaken for new contents: what was kept is kept.
    expect(renderStates.get('exec-done')?.screen).toEqual({ data: 'git version 2.35.3\r\n', cols: 120 });
  });

  it('keeps the rows with output, not the blank ones below them', async () => {
    FakeTerminal.screen = ['first', '', 'last', '', '', ''];
    renderStates.set('exec-blank-tail', { shrunkHeight: '18px', screen: { data: 'first\r\n\r\nlast', cols: 80 } });
    try {
      mountBlock({ executionId: 'exec-blank-tail', command: 'git', completed: true });

      await vi.waitFor(() => expect(FakeTerminal.instances[0]?.rows).toBe(3));
      // The 21 rows given up are scrollback now, so a full buffer loses nothing (2,000: a replay's own).
      expect(FakeTerminal.instances[0].options.scrollback).toBe(2021);
      expect(renderStates.get('exec-blank-tail')?.screen?.data).toBe('first\r\n\r\nlast');
    } finally {
      FakeTerminal.screen = null;
    }
  });

  it('keeps what a running terminal showed when it is unmounted, for a block that ends meanwhile', async () => {
    const { instance, host } = mountBlock({ executionId: 'exec-running', attachSessionId: 'proc-run' });
    await vi.waitFor(() => expect(sent('process:attach')).toHaveLength(1));
    deliver('process:output', { processId: 'proc-run', data: btoa('building...\r\n') });

    const unmounting = unmount(instance);
    // Never written from inside the teardown itself: a teardown reads `$state` as it was before
    // the batch, so a write there copies a block that was just REMOVED back into the store (a
    // Ctrl+L'd terminal came back live). It lands once the flush is over.
    expect(renderStates.get('exec-running')?.screen).toBeUndefined();
    await unmounting;
    mounted.splice(mounted.findIndex((m) => m.instance === instance), 1);
    host.remove();

    await vi.waitFor(() =>
      expect(renderStates.get('exec-running')?.screen).toEqual({ data: 'building...\r\n', cols: 99, midRun: true })
    );
  });

  it('keeps the height of a full-screen program\'s screen, and replays it at that height', async () => {
    const { instance, host } = mountBlock({ executionId: 'exec-tall', attachSessionId: 'proc-tall' });
    await vi.waitFor(() => expect(sent('process:attach')).toHaveLength(1));
    const live = FakeTerminal.instances[0];
    live.rows = 50;
    (live.buffer.active as { type?: string }).type = 'alternate';
    deliver('process:output', { processId: 'proc-tall', data: btoa('frame') });
    await unmount(instance);
    mounted.splice(mounted.findIndex((m) => m.instance === instance), 1);
    host.remove();
    await vi.waitFor(() => expect(renderStates.get('exec-tall')?.screen).toEqual({ data: 'frame', cols: 99, rows: 50, midRun: true }));

    const resize = vi.spyOn(FakeTerminal.prototype, 'resize');
    try {
      mountBlock({ executionId: 'exec-tall', command: 'htop', completed: true });
      await vi.waitFor(() => expect(FakeTerminal.instances).toHaveLength(2));
      await vi.waitFor(() => expect(FakeTerminal.instances[1].written).toEqual(['frame']));
      expect(resize.mock.calls[0]).toEqual([99, 50]);
    } finally {
      resize.mockRestore();
    }
  });

  it('never makes a full-screen program\'s screen shorter than its cursor\'s row', async () => {
    FakeTerminal.screen = ['title', 'body', '', '', ''];
    renderStates.set('exec-low-cursor', { shrunkHeight: '18px', screen: { data: 'frame', cols: 80, rows: 5 } });
    // The write is what switches a real terminal to the alternate screen.
    const write = vi.spyOn(FakeTerminal.prototype, 'write').mockImplementation(function (this: InstanceType<typeof FakeTerminal>, _data, done) {
      Object.assign(this.buffer.active, { type: 'alternate', cursorY: 4 });
      done?.();
    });
    try {
      mountBlock({ executionId: 'exec-low-cursor', command: 'htop', completed: true });
      await vi.waitFor(() => expect(renderStates.get('exec-low-cursor')?.screen?.rows).toBe(5));
      await vi.waitFor(() => expect(FakeTerminal.instances[0]?.rows).toBe(5));
    } finally {
      write.mockRestore();
      FakeTerminal.screen = null;
    }
  });

  it('shows a completed block as selectable text over its hidden canvas, and the text is what a copy takes', async () => {
    renderStates.set('exec-text', { shrunkHeight: '34px', screen: { data: 'x', cols: 40 } });
    FakeTerminal.screen = ['$ curl https://a.io/x', 'done'];
    try {
      const { host } = mountBlock({ executionId: 'exec-text', command: 'curl', completed: true });
      await vi.waitFor(() => expect(host.querySelector('.pty-text')).not.toBeNull());
      const pre = host.querySelector('.pty-text') as HTMLElement;
      expect(pre.textContent).toBe('$ curl https://a.io/x\ndone');
      expect(pre.querySelector('a')?.getAttribute('href')).toBe('https://a.io/x');
      expect(pre.style.lineHeight).toBe('16px');
      expect(host.querySelector('.pty-container')?.classList.contains('behind-text')).toBe(true);

      // A selection across it and a plain block takes its text from the DOM, not from a registered reader.
      const { composeBlockCopy } = await import('$lib/utils/block-copy');
      const root = document.createElement('div');
      root.innerHTML = '<div data-execution-id="e"><div data-block-header><span class="command"><span class="command-text">curl</span></span></div><div class="content"></div></div>' +
        '<div data-execution-id="f"><div data-block-header><span class="command"><span class="command-text">pwd</span></span></div><div class="content"><pre>/home</pre></div></div>';
      document.body.appendChild(root);
      root.querySelector('.content')!.appendChild(host);
      const walker = document.createTreeWalker(pre, NodeFilter.SHOW_TEXT);
      let first = walker.nextNode();
      while (first && !first.textContent) first = walker.nextNode();
      const r = document.createRange();
      r.setStart(first!, 2); // "curl https://…"
      r.setEndAfter(root.lastElementChild!);
      expect(composeBlockCopy(r, root)).toBe('curl https://a.io/x\ndone\n$ pwd\n/home');
      root.remove();
    } finally {
      FakeTerminal.screen = null;
    }
  });

  it.each([[false, 24], [true, 60]])(
    'a completed block of 60 lines draws its terminal in full only in full screen (full screen: %s)', async (isFullscreen, rows) => {
      renderStates.set('exec-long', { shrunkHeight: '10px', screen: { data: 'x', cols: 40 } });
      FakeTerminal.screen = Array.from({ length: 60 }, (_, i) => `line ${i}`);
      try {
        const { host } = mountBlock({ executionId: 'exec-long', command: 'log', completed: true, isFullscreen });
        await vi.waitFor(() => expect(renderStates.get('exec-long')?.shrunkHeight).not.toBe('10px'));
        expect(FakeTerminal.instances[0].rows).toBe(rows);
        // Out of full screen the text holds every line (its height: pty-finished-text-selection.spec.ts).
        const text = host.querySelector('.pty-text')?.textContent;
        if (isFullscreen) expect(text).toBeUndefined();
        else for (const line of ['line 0', 'line 24', 'line 59']) expect(text).toContain(line);
      } finally {
        FakeTerminal.screen = null;
      }
    });

  it('a link in a finished block\'s text takes its own click and right click, and the text beside it takes neither', async () => {
    const { linkMenu } = await import('$lib/stores/link-open.svelte');
    const show = vi.spyOn(linkMenu, 'show').mockImplementation(() => {});
    const showPath = vi.spyOn(linkMenu, 'showPath').mockImplementation(() => {});
    const outside = vi.fn();
    renderStates.set('exec-click', { shrunkHeight: '10px', screen: { data: 'x', cols: 60 } });
    FakeTerminal.screen = ['see https://a.example/x and src/lib/file.ts now'];
    try {
      const { host } = mountBlock({ executionId: 'exec-click', command: 'log', completed: true });
      await vi.waitFor(() => expect(host.querySelector('.pty-text')).not.toBeNull());
      const pre = host.querySelector<HTMLElement>('.pty-text')!;
      const [address, path] = pre.querySelectorAll('a');
      // Above the mount root: Svelte handles the block's events there, so a listener on it hears them all.
      document.body.addEventListener('contextmenu', outside);
      const press = (el: Element) => {
        const event = new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: 3, clientY: 4 });
        el.dispatchEvent(event);
        return event.defaultPrevented;
      };
      expect(press(address)).toBe(true);
      expect(show.mock.calls[0]?.[0]).toBe('https://a.example/x');
      expect(press(path)).toBe(true);
      expect(JSON.stringify(showPath.mock.calls[0]?.[0])).toContain('src/lib/file.ts');
      expect(showPath.mock.calls[0]?.[3]).toBe(path);
      expect(outside).not.toHaveBeenCalled();
      expect(press(pre)).toBe(false);
      expect(outside).toHaveBeenCalledOnce();

      const click = new MouseEvent('click', { bubbles: true, cancelable: true });
      path.dispatchEvent(click);
      expect(click.defaultPrevented).toBe(true);
    } finally {
      document.body.removeEventListener('contextmenu', outside);
      FakeTerminal.screen = null;
      show.mockRestore();
      showPath.mockRestore();
    }
  });

  it('on a touch display the links button finds the links of the whole finished output, not only of its first rows', async () => {
    const { linkMenu } = await import('$lib/stores/link-open.svelte');
    const pick = vi.spyOn(linkMenu, 'pick').mockImplementation(() => {});
    const media = vi.spyOn(window, 'matchMedia').mockReturnValue({ matches: true, addEventListener() {}, removeEventListener() {} } as never);
    renderStates.set('exec-links', { shrunkHeight: '10px', screen: { data: 'x', cols: 40 } });
    FakeTerminal.screen = Array.from({ length: 60 }, (_, i) => (i === 55 ? 'see https://a.example/late' : `line ${i}`));
    try {
      const { host } = mountBlock({ executionId: 'exec-links', command: 'log', completed: true });
      await vi.waitFor(() => expect(host.querySelector('.pty-text')).not.toBeNull());
      host.querySelector<HTMLElement>('[data-testid="pty-links-button"]')!.click();
      expect(JSON.stringify(pick.mock.calls[0]?.[0])).toContain('https://a.example/late');
    } finally {
      FakeTerminal.screen = null;
      media.mockRestore();
      pick.mockRestore();
    }
  });

  it('a completed block with nothing kept still mounts, as an empty record', async () => {
    mountBlock({ executionId: 'exec-legacy', command: 'git', completed: true });
    await pastFirstLayout();
    expect(FakeTerminal.instances).toHaveLength(0);
    expect(sent('process:spawn')).toHaveLength(0);
  });

  // `bctl branches list` was over before its block was drawn: the block stood there with a tick and nothing in it.
  it('a block whose program ended before it was drawn shows the last screen the daemon kept', async () => {
    const onSessionCreated = vi.fn();
    const onSessionExited = vi.fn();
    const onFocus = vi.fn();
    const foreground = processStore.foregroundProcessId;
    mountBlock({ executionId: 'exec-quick', attachSessionId: 'proc-quick', fromCommand: true, completed: true, onSessionCreated, onSessionExited, onFocus });
    await vi.waitFor(() => expect(sent('process:attach')).toHaveLength(1));

    deliver('process:attached', { processId: 'proc-quick', state: 'Exited' });
    deliver('process:output', { processId: 'proc-quick', data: btoa('feat/search') });
    deliver('process:exited', { processId: 'proc-quick', exitCode: 0 });
    await pastFirstLayout();

    expect(FakeTerminal.instances[0].written.join('')).toBe('feat/search');
    expect(sent('process:spawn')).toHaveLength(0);
    // It ended long ago, and was told so then.
    expect(onSessionCreated).not.toHaveBeenCalled();
    expect(onSessionExited).not.toHaveBeenCalled();
    // And it takes neither the keyboard nor the foreground from what runs.
    expect(onFocus).not.toHaveBeenCalled();
    expect(processStore.foregroundProcessId).toBe(foreground);
  });

  it('such a block stays an empty record when the daemon has no last screen for it', async () => {
    const onSessionExited = vi.fn();
    mountBlock({ executionId: 'exec-forgotten', attachSessionId: 'proc-forgotten', completed: true, onSessionExited });
    await vi.waitFor(() => expect(sent('process:attach')).toHaveLength(1));
    const { correlationId } = sent('process:attach')[0];

    deliver('process:error', { processId: 'proc-forgotten', correlationId, code: 'not-found', error: 'Process not found' });
    await pastFirstLayout();

    expect(FakeTerminal.instances[0].written.join('')).toBe('');
    expect(onSessionExited).not.toHaveBeenCalled();
  });

  // Docked at its first line, then it failed on the dock: its card opened the first line, or nothing, for good.
  describe('a block taken off the screen while its program ran, which ended meanwhile', () => {
    async function endedOffScreen(id: string) {
      const { instance } = mountBlock({ executionId: `exec-${id}`, attachSessionId: `proc-${id}` });
      await vi.waitFor(() => expect(sent('process:attach')).toHaveLength(1));
      deliver('process:attached', { processId: `proc-${id}`, state: 'Running' });
      deliver('process:output', { processId: `proc-${id}`, data: btoa('first line') });
      await unmount(instance);
      mounted.splice(mounted.findIndex((m) => m.instance === instance), 1);
      await tick();
      mockSend.mockClear();
      FakeTerminal.instances.length = 0;
      const again = mountBlock({ executionId: `exec-${id}`, attachSessionId: `proc-${id}`, completed: true });
      await vi.waitFor(() => expect(sent('process:attach')).toHaveLength(1));
      return again.instance;
    }

    it('shows the last screen the daemon kept, not the one it was taken away with', async () => {
      await endedOffScreen('docked');
      deliver('process:attached', { processId: 'proc-docked', state: 'Exited' });
      deliver('process:output', { processId: 'proc-docked', data: btoa('2 failed, 46 passed') });
      deliver('process:exited', { processId: 'proc-docked', exitCode: 1 });

      await vi.waitFor(() => expect(renderStates.get('exec-docked')?.screen).toEqual(
        expect.objectContaining({ data: '2 failed, 46 passed' })));
      expect(FakeTerminal.instances[0].written.join('')).toBe('2 failed, 46 passed');
      // That one is final: drawn again without asking.
      expect(renderStates.get('exec-docked')?.screen?.midRun).toBeUndefined();
    });

    it('shows the screen it was taken away with when the daemon has none', async () => {
      await endedOffScreen('old');
      const { correlationId } = sent('process:attach')[0];
      deliver('process:error', { processId: 'proc-old', correlationId, code: 'not-found', error: 'Process not found' });
      await pastFirstLayout();
      expect(FakeTerminal.instances[0].written.join('')).toBe('first line');
    });

    it('keeps that screen when it is taken away again before the daemon answered', async () => {
      const instance = await endedOffScreen('hasty');
      await unmount(instance);
      mounted.splice(mounted.findIndex((m) => m.instance === instance), 1);
      await tick();
      expect(renderStates.get('exec-hasty')?.screen).toEqual(expect.objectContaining({ data: 'first line', midRun: true }));
    });
  });
});

describe('an inline terminal with no box on screen', () => {
  const measured = (width: number, height: number) => vi.spyOn(HTMLElement.prototype, 'getBoundingClientRect').mockReturnValue(
    { x: 0, y: 0, top: 0, left: 0, right: width, bottom: height, width, height, toJSON: () => ({}) } as DOMRect);
  let size = { width: 0, height: 0 };
  const observers = new Set<{ report(): void }>();
  /** The box every element has from now on, reported to whoever observes one, as the browser does. */
  const box = (width: number, height: number) => {
    size = { width, height };
    const spy = measured(width, height);
    for (const observer of [...observers]) observer.report();
    return spy;
  };
  beforeEach(() => {
    size = { width: 0, height: 0 };
    measured(0, 0);
    vi.stubGlobal('ResizeObserver', class {
      constructor(private callback: (entries: unknown[]) => void) {}
      report() { this.callback([{ contentRect: size }]); }
      observe() { observers.add(this); queueMicrotask(() => { if (observers.has(this)) this.report(); }); }
      unobserve() {}
      disconnect() { observers.delete(this); }
    });
  });
  afterEach(() => {
    vi.unstubAllGlobals();
    observers.clear();
    measured(808, 300);
  });

  it('does not measure itself again until the browser reports a box, and has its size by the end of that report', async () => {
    mountBlock({ executionId: 'exec-unseen-idle', attachSessionId: 'proc-idle' });
    await vi.waitFor(() => expect(observers.size).toBeGreaterThan(0));
    await pastFirstLayout();
    const spy = measured(0, 0);
    spy.mockClear();
    await new Promise((resolve) => setTimeout(resolve, 600));
    expect(spy).not.toHaveBeenCalled();
    box(808, 300);
    // At once, so before this frame is painted.
    expect(FakeTerminal.instances.at(-1)).toMatchObject({ cols: 99, rows: 18 });
  });

  it('starts its program all the same, and tells it the real size once it is seen', async () => {
    mountBlock({ executionId: 'exec-unseen' });
    await vi.waitFor(() => expect(sent('process:spawn')).toHaveLength(1), { timeout: 3000 });
    const { correlationId, cols, rows } = sent('process:spawn')[0];
    expect({ cols, rows }).toEqual({ cols: 120, rows: 32 });
    // What it draws before it is seen is parsed at the size it draws for.
    expect(FakeTerminal.instances.at(-1)).toMatchObject({ cols: 120, rows: 32 });
    deliver('process:spawned', { correlationId, processId: 'proc-unseen', pid: 9, sessionManagerId: 'sm-1' });
    await tick();
    mockSend.mockClear();

    box(808, 300);
    await vi.waitFor(() => expect(sent('process:resize')).toEqual([
      expect.objectContaining({ processId: 'proc-unseen', cols: 99, rows: 18 })]));
    expect(FakeTerminal.instances.at(-1)).toMatchObject({ cols: 99, rows: 18 });
    await pastFirstLayout();
    // Neither a second program nor an attach to its own.
    expect(sent('process:spawn')).toHaveLength(0);
    expect(sent('process:attach')).toHaveLength(0);
  });

  it('seen before its spawn is answered, tells the program the real size with the answer', async () => {
    mountBlock({ executionId: 'exec-unseen-early' });
    await vi.waitFor(() => expect(sent('process:spawn')).toHaveLength(1), { timeout: 3000 });
    const { correlationId } = sent('process:spawn')[0];
    box(808, 300);
    await vi.waitFor(() => expect(FakeTerminal.instances.at(-1)!.cols).toBe(99));
    expect(sent('process:resize')).toHaveLength(0);
    deliver('process:spawned', { correlationId, processId: 'proc-early', pid: 9, sessionManagerId: 'sm-1' });
    await tick();
    expect(sent('process:resize')).toEqual([expect.objectContaining({ processId: 'proc-early', cols: 99, rows: 18 })]);
    expect(sent('process:spawn')).toHaveLength(1);
  });

  it('a request that failed while it waited to be seen is not sent again', async () => {
    let failed!: (message: string) => void;
    const spy = vi.spyOn(desktopStore, 'onInlineSpawnFailed').mockImplementation((_id, listener) => { failed = listener; return () => {}; });
    mountBlock({ executionId: 'exec-unseen-refused' });
    await vi.waitFor(() => expect(failed).toBeTypeOf('function'));
    failed('no');
    await new Promise((resolve) => setTimeout(resolve, 900));
    expect(sent('process:spawn')).toHaveLength(0);
    spy.mockRestore();
  });

  it('a request sent again under a new id tells the program the real size with its answer', async () => {
    let resent!: (correlationId: string) => void;
    const spy = vi.spyOn(desktopStore, 'onInlineSpawnResent').mockImplementation((_id, listener) => { resent = listener; return () => {}; });
    mountBlock({ executionId: 'exec-unseen-resent' });
    await vi.waitFor(() => expect(resent).toBeTypeOf('function'));
    resent('corr-again');
    // It may be answered and draw before it is seen.
    expect(FakeTerminal.instances.at(-1)).toMatchObject({ cols: 120, rows: 32 });
    box(808, 300);
    await vi.waitFor(() => expect(FakeTerminal.instances.at(-1)!.cols).toBe(99));
    deliver('process:spawned', { correlationId: 'corr-again', processId: 'proc-again', pid: 9, sessionManagerId: 'sm-1' });
    await tick();
    expect(sent('process:resize')).toEqual([expect.objectContaining({ processId: 'proc-again', cols: 99, rows: 18 })]);
    expect(sent('process:spawn')).toHaveLength(0);
    spy.mockRestore();
  });

  it('follows a pane dragged right after it is first seen', async () => {
    mountBlock({ executionId: 'exec-unseen-drag' });
    await vi.waitFor(() => expect(sent('process:spawn')).toHaveLength(1), { timeout: 3000 });
    const before = observers.size;
    deliver('process:spawned', { correlationId: sent('process:spawn')[0].correlationId, processId: 'proc-drag', pid: 9, sessionManagerId: 'sm-1' });
    await vi.waitFor(() => expect(observers.size).toBeGreaterThan(before), { timeout: 4000 });
    box(808, 300);
    await vi.waitFor(() => expect(sent('process:resize').at(-1)).toMatchObject({ cols: 99 }));
    box(1010, 300);
    await vi.waitFor(() => expect(sent('process:resize').at(-1)).toMatchObject({ processId: 'proc-drag', cols: 125 }));
  });

  // A pane an agent splits off attaches to a program this page did not start. Its attach named the host and its resizes
  // did not, so they went to this computer's daemon and the program kept the size it was attached with.
  it('tells a program this page did not start its new size on the host its attach named', async () => {
    box(808, 300);
    mountBlock({ executionId: 'exec-foreign', attachSessionId: 'proc-foreign', sessionManagerId: 'sm-remote' });
    await vi.waitFor(() => expect(sent('process:attach')).toEqual([
      expect.objectContaining({ processId: 'proc-foreign', sessionManagerId: 'sm-remote', cols: 99 })]));
    box(1010, 300);
    await vi.waitFor(() => expect(sent('process:resize')).toEqual([
      expect.objectContaining({ processId: 'proc-foreign', sessionManagerId: 'sm-remote', cols: 125, rows: 18 })]), { timeout: 4000 });
  });

  it('follows its box from the start: a pane still being laid out is not left at its first size', async () => {
    box(808, 300);
    mountBlock({ executionId: 'exec-early-box', attachSessionId: 'proc-early-box' });
    await vi.waitFor(() => expect(sent('process:attach')).toHaveLength(1));
    box(1010, 300);
    await vi.waitFor(() => expect(sent('process:resize').at(-1)).toMatchObject({ cols: 125 }), { timeout: 600 });
    expect(FakeTerminal.instances.at(-1)).toMatchObject({ cols: 125, rows: 18 });
  });

  it('an attach answered with another size than it has now is told the size again, and only then', async () => {
    box(808, 300);
    mountBlock({ executionId: 'exec-overtaken', attachSessionId: 'proc-overtaken' });
    await vi.waitFor(() => expect(sent('process:attach')).toHaveLength(1));
    deliver('process:attached', { processId: 'proc-overtaken', state: 'Running', cols: 99, rows: 18 });
    expect(sent('process:resize')).toHaveLength(0);
    box(1010, 300);
    await vi.waitFor(() => expect(sent('process:resize')).toHaveLength(1), { timeout: 4000 });
    mockSend.mockClear();
    // The resize was handled before the attach it followed, which then applied its older size.
    deliver('process:attached', { processId: 'proc-other', state: 'Running', cols: 99, rows: 18 });
    expect(sent('process:resize')).toHaveLength(0);
    deliver('process:attached', { processId: 'proc-overtaken', state: 'Running', cols: 99, rows: 18 });
    expect(sent('process:resize')).toEqual([expect.objectContaining({ processId: 'proc-overtaken', cols: 125, rows: 18 })]);
  });

  it('a size it took while its program was starting is told once the program is there', async () => {
    const shows: Array<() => void> = [];
    const desktop = { isActive: true, onHide: () => () => {}, onShow: (cb: () => void) => { shows.push(cb); return () => {}; } };
    box(808, 300);
    mountBlock({ executionId: 'exec-shown-starting' }, new Map([['desktop-lifecycle', desktop]]));
    await vi.waitFor(() => expect(sent('process:spawn')).toEqual([expect.objectContaining({ cols: 99 })]));
    box(1010, 300);
    shows[0]();
    expect(FakeTerminal.instances.at(-1)!.cols).toBe(125);
    deliver('process:spawned', { correlationId: sent('process:spawn')[0].correlationId, processId: 'proc-shown', pid: 9, sessionManagerId: 'sm-1' });
    await vi.waitFor(() => expect(sent('process:resize').at(-1)).toMatchObject({ processId: 'proc-shown', cols: 125 }), { timeout: 4000 });
  });

  it('attaches to nothing until it is seen: the program runs already', async () => {
    mountBlock({ executionId: 'exec-unseen-attach', attachSessionId: 'proc-runs' });
    await new Promise((resolve) => setTimeout(resolve, 800));
    expect(sent('process:spawn')).toHaveLength(0);
    expect(sent('process:attach')).toHaveLength(0);
    box(808, 300);
    await vi.waitFor(() => expect(sent('process:attach')).toHaveLength(1));
  });

  // Switching to its desktop fits it at once, before the browser reports the box.
  it.each(['the browser reports its box', 'its desktop is shown'])('out of sight long enough to lose the GPU, it is measured with the GPU\'s cells and asks again whether it is in view: %s', async (how) => {
    const shows: Array<() => void> = [];
    const desktop = { isActive: true, onHide: () => () => {}, onShow: (cb: () => void) => { shows.push(cb); return () => {}; } };
    const seen: Array<{ cb: IntersectionObserverCallback; asked: number }> = [];
    vi.stubGlobal('IntersectionObserver', class {
      private rec: { cb: IntersectionObserverCallback; asked: number };
      constructor(cb: IntersectionObserverCallback) { this.rec = { cb, asked: 0 }; seen.push(this.rec); }
      observe() { this.rec.asked++; }
      unobserve() {}
      disconnect() {}
    });
    const inView = (isIntersecting: boolean, side: number) => {
      for (const o of seen) o.cb([{ isIntersecting, boundingClientRect: { width: side, height: side } } as IntersectionObserverEntry], {} as IntersectionObserver);
    };
    mountBlock({ executionId: 'exec-unseen-gpu', attachSessionId: 'proc-gpu-unseen' }, new Map([['desktop-lifecycle', desktop]]));
    await vi.waitFor(() => expect(observers.size).toBeGreaterThan(1));
    await pastFirstLayout();
    vi.useFakeTimers();
    try {
      inView(false, 0);
      vi.advanceTimersByTime(6000);
      expect(FakeTerminal.WebglAddon.live).toBe(0);
      const asked = seen.map((o) => o.asked);
      const terminal = FakeTerminal.instances.at(-1)!;
      const live: number[] = [];
      const resize = terminal.resize.bind(terminal);
      terminal.resize = (cols, rows) => { live.push(FakeTerminal.WebglAddon.live); resize(cols, rows); };
      if (how === 'its desktop is shown') {
        measured(808, 300);
        expect(shows).toHaveLength(1);
        shows[0]();
      } else box(808, 300);
      expect(live).toEqual([1]);
      expect(seen.some((o, i) => o.asked > asked[i])).toBe(true);
      // Scrolled out all the same: the context goes back.
      inView(false, 300);
      vi.advanceTimersByTime(6000);
      expect(FakeTerminal.WebglAddon.live).toBe(0);
    } finally {
      vi.useRealTimers();
    }
  });

  it('unmounted while it waits, it stops watching and asks for nothing', async () => {
    const { instance } = mountBlock({ executionId: 'exec-unseen-gone', attachSessionId: 'proc-gone' });
    await vi.waitFor(() => expect(observers.size).toBeGreaterThan(1));
    await pastFirstLayout();
    await unmount(instance);
    mounted.splice(mounted.findIndex((m) => m.instance === instance), 1);
    expect(observers.size).toBe(0);
    box(808, 300);
    await pastFirstLayout();
    expect(sent('process:attach')).toHaveLength(0);
  });

  it('a program that ended before it was seen is not told a size', async () => {
    mountBlock({ executionId: 'exec-unseen-ended' });
    await vi.waitFor(() => expect(sent('process:spawn')).toHaveLength(1), { timeout: 3000 });
    deliver('process:spawned', { correlationId: sent('process:spawn')[0].correlationId, processId: 'proc-ended', pid: 9, sessionManagerId: 'sm-1' });
    deliver('process:exited', { processId: 'proc-ended', exitCode: 0 });
    await tick();
    mockSend.mockClear();
    box(808, 300);
    await pastFirstLayout();
    expect(sent('process:resize')).toHaveLength(0);
    expect(sent('process:spawn')).toHaveLength(0);
  });

  it('given its box while a font loads, it is measured once the font is there', async () => {
    let loaded!: () => void;
    const fonts = { status: 'loaded', ready: new Promise<void>((resolve) => { loaded = resolve; }) };
    const before = Object.getOwnPropertyDescriptor(document, 'fonts');
    Object.defineProperty(document, 'fonts', { configurable: true, value: fonts });
    try {
      mountBlock({ executionId: 'exec-unseen-font', attachSessionId: 'proc-font' });
      await vi.waitFor(() => expect(observers.size).toBeGreaterThan(1));
      await pastFirstLayout();
      fonts.status = 'loading';
      box(808, 300);
      await pastFirstLayout();
      expect(sent('process:attach')).toHaveLength(0);
      fonts.status = 'loaded';
      loaded();
      await vi.waitFor(() => expect(sent('process:attach')).toHaveLength(1));
      expect(sent('process:attach')[0]).toMatchObject({ cols: 99, rows: 18 });
    } finally {
      if (before) Object.defineProperty(document, 'fonts', before);
      else delete (document as unknown as { fonts?: unknown }).fonts;
    }
  });
});

it('a new terminal font fits the terminal on screen again and tells its program', async () => {
  const { typographyStore } = await import('$lib/theme/typography.svelte');
  const size = typographyStore.current.terminalSize;
  mountBlock({ executionId: 'exec-font' });
  await vi.waitFor(() => expect(sent('process:spawn')).toHaveLength(1));
  deliver('process:spawned', { correlationId: sent('process:spawn')[0].correlationId, processId: 'proc-refont', pid: 9, sessionManagerId: 'sm-1' });
  await tick();
  mockSend.mockClear();
  const terminal = FakeTerminal.instances.at(-1)!;
  terminal._core = { _renderService: { dimensions: { css: { cell: { width: 10, height: 20 }, canvas: { height: 64 } } } } };
  try {
    typographyStore.update({ terminalSize: size + 4 });
    await tick();
    expect(terminal).toMatchObject({ cols: 79, rows: 15 });
    expect(sent('process:resize')).toEqual([expect.objectContaining({ processId: 'proc-refont', cols: 79, rows: 15 })]);
  } finally {
    typographyStore.update({ terminalSize: size });
  }
});

describe('an inline terminal whose first fit had to estimate the cell size', () => {
  afterEach(() => {
    FakeTerminal.unmeasured = false;
    vi.restoreAllMocks();
    vi.spyOn(HTMLElement.prototype, 'getBoundingClientRect').mockReturnValue(
      { x: 0, y: 0, top: 0, left: 0, right: 808, bottom: 300, width: 808, height: 300, toJSON: () => ({}) } as DOMRect
    );
  });

  it('fits again once xterm has drawn, and tells the PTY the width that is on screen', async () => {
    // Before its first render xterm has no cell size, and the canvas estimate of a `W` runs narrow
    // (7.9px where xterm draws 8px on this screen): the estimate's fit has one column too many.
    FakeTerminal.unmeasured = true;
    vi.spyOn(HTMLCanvasElement.prototype, 'getContext').mockReturnValue(
      { font: '', measureText: () => ({ width: 7.9 }) } as unknown as CanvasRenderingContext2D);

    mountBlock({ executionId: 'exec-estimate' });
    await vi.waitFor(() => expect(sent('process:spawn')).toHaveLength(1));
    const { correlationId, cols } = sent('process:spawn')[0];
    expect(cols).toBe(101); // floor(798 / 7.9): the estimate, too wide for the pane
    deliver('process:spawned', { correlationId, processId: 'proc-est', pid: 9, sessionManagerId: 'sm-1' });
    await tick();
    expect(sent('process:resize')).toHaveLength(0);

    const term = FakeTerminal.instances.at(-1)!;
    term.render();
    await tick();
    expect(term.cols).toBe(99);
    expect(sent('process:resize')).toEqual([expect.objectContaining({ processId: 'proc-est', cols: 99 })]);

    // Once: a measured fit leaves nothing listening for the next render.
    term.render();
    expect(sent('process:resize')).toHaveLength(1);
    expect(term.renderListeners.size).toBe(0);
  });
});

describe('the size of a cell, which a program draws pictures by', () => {
  beforeEach(() => resetCellSizeForTests());
  afterEach(() => { FakeTerminal.unmeasured = false; });

  it('goes with the program from its start', async () => {
    mountBlock({ executionId: 'exec-cells' });
    await vi.waitFor(() => expect(sent('process:spawn')).toHaveLength(1));
    expect(sent('process:spawn')[0]).toMatchObject({ cellWidth: 8, cellHeight: 16 });
  });

  it('is the one its first fit measured, which a reload measures again', async () => {
    // xterm's DOM renderer rounds the width to the whole row: after a fit the same font measures a hair different.
    const resize = FakeTerminal.prototype.resize;
    const spy = vi.spyOn(FakeTerminal.prototype, 'resize').mockImplementation(function (this: InstanceType<typeof FakeTerminal>, ...grid: Parameters<typeof resize>) {
      resize.apply(this, grid);
      this._core = { _renderService: { dimensions: { css: { cell: { width: 8.02, height: 16 }, canvas: { height: 64 } } } } };
    });
    try {
      mountBlock({ executionId: 'exec-cells-fit' });
      await vi.waitFor(() => expect(sent('process:spawn')).toHaveLength(1));
      expect(FakeTerminal.instances.at(-1)!._core).toMatchObject({ _renderService: { dimensions: { css: { cell: { width: 8.02 } } } } });
      expect(sent('process:spawn')[0]).toMatchObject({ cellWidth: 8, cellHeight: 16 });
    } finally {
      spy.mockRestore();
    }
  });

  it('follows once it is known, also when the grid stays the same', async () => {
    FakeTerminal.unmeasured = true;
    // An estimate that happens to be right.
    const context = vi.spyOn(HTMLCanvasElement.prototype, 'getContext').mockReturnValue(
      { font: '', measureText: () => ({ width: 8 }) } as unknown as CanvasRenderingContext2D);
    try {
      mountBlock({ executionId: 'exec-cells-late' });
      await vi.waitFor(() => expect(sent('process:spawn')).toHaveLength(1));
      const { correlationId, cols, cellWidth } = sent('process:spawn')[0];
      expect(cellWidth).toBeUndefined();
      const term = FakeTerminal.instances.at(-1)!;
      deliver('process:spawned', { correlationId, processId: 'proc-cells-late', pid: 9, sessionManagerId: 'sm-1' });
      await tick();
      expect(sent('process:resize')).toHaveLength(0);

      term.render();
      await tick();
      expect(sent('process:resize')).toEqual([
        expect.objectContaining({ processId: 'proc-cells-late', cols, cellWidth: 8, cellHeight: 16 })]);
      term.render();
      expect(sent('process:resize')).toHaveLength(1);
    } finally {
      context.mockRestore();
    }
  });

  it('is told with the answer when it became known while the start was on its way', async () => {
    FakeTerminal.unmeasured = true;
    const context = vi.spyOn(HTMLCanvasElement.prototype, 'getContext').mockReturnValue(
      { font: '', measureText: () => ({ width: 8 }) } as unknown as CanvasRenderingContext2D);
    try {
      mountBlock({ executionId: 'exec-cells-between' });
      await vi.waitFor(() => expect(sent('process:spawn')).toHaveLength(1));
      FakeTerminal.instances.at(-1)!.render();
      deliver('process:spawned', { correlationId: sent('process:spawn')[0].correlationId, processId: 'proc-cells-between', pid: 9, sessionManagerId: 'sm-1' });
      await tick();
      expect(sent('process:resize')).toEqual([
        expect.objectContaining({ processId: 'proc-cells-between', cellWidth: 8, cellHeight: 16 })]);
    } finally {
      context.mockRestore();
    }
  });
});

describe('files for a terminal that is attached again', () => {
  afterEach(() => {
    vi.useRealTimers();
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
    vi.spyOn(HTMLElement.prototype, 'getBoundingClientRect').mockReturnValue(
      { x: 0, y: 0, top: 0, left: 0, right: 808, bottom: 300, width: 808, height: 300, toJSON: () => ({}) } as DOMRect);
    FakeTerminal.screen = null;
  });

  it('are pasted once its screen is painted: only then does it know that its program takes pastes', async () => {
    const shown = vi.spyOn(terminalFiles, 'shown');
    FakeTerminal.screen = ['> ready'];
    mountBlock({ executionId: 'exec-files', attachSessionId: 'proc-files' });
    await vi.waitFor(() => expect(sent('process:attach')).toHaveLength(1));
    await tick();
    expect(shown).not.toHaveBeenCalled();

    deliver('process:output', { processId: 'proc-files', data: btoa('> ready') });
    await vi.waitFor(() => expect(shown).toHaveBeenCalledWith('proc-files', expect.any(Function)));
    shown.mock.calls[0][1]('/h/a ');
    expect(FakeTerminal.instances.at(-1)!.written.join('')).toBe('> readypaste:/h/a ');
  });

  it('are pasted into a program that draws nothing when the wait for its paint is over', async () => {
    const shown = vi.spyOn(terminalFiles, 'shown');
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
    mountBlock({ executionId: 'exec-blank' });
    await vi.advanceTimersByTimeAsync(1000);
    expect(sent('process:spawn')).toHaveLength(1);
    deliver('process:spawned', { correlationId: sent('process:spawn')[0].correlationId, processId: 'proc-blank', pid: 9, sessionManagerId: 'sm-1' });
    await tick();
    expect(shown).not.toHaveBeenCalled();
    // Still blank, it asks the daemon for its screen, and the wait for the first drawing ends before the answer.
    await vi.advanceTimersByTimeAsync(5000);
    expect(sent('process:attach')).toHaveLength(1);
    expect(shown).not.toHaveBeenCalled();
    deliver('process:output', { processId: 'proc-blank', data: btoa('\x1bc') });
    await tick();
    expect(shown).toHaveBeenCalledWith('proc-blank', expect.any(Function));
  });

  it('wait for the paint of a terminal that had no box for longer than that wait', async () => {
    const shown = vi.spyOn(terminalFiles, 'shown');
    const box = vi.spyOn(HTMLElement.prototype, 'getBoundingClientRect').mockReturnValue(
      { x: 0, y: 0, top: 0, left: 0, right: 0, bottom: 0, width: 0, height: 0, toJSON: () => ({}) } as DOMRect);
    const observers: ((entries: { contentRect: { width: number; height: number } }[]) => void)[] = [];
    vi.stubGlobal('ResizeObserver', class {
      constructor(report: (typeof observers)[number]) { observers.push(report); }
      observe() {}
      unobserve() {}
      disconnect() {}
    });
    FakeTerminal.screen = ['> ready'];
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
    mountBlock({ executionId: 'exec-parked', attachSessionId: 'proc-parked' });
    await vi.advanceTimersByTimeAsync(5000);

    box.mockReturnValue({ x: 0, y: 0, top: 0, left: 0, right: 808, bottom: 300, width: 808, height: 300, toJSON: () => ({}) } as DOMRect);
    for (const report of [...observers]) report([{ contentRect: { width: 808, height: 300 } }]);
    await vi.advanceTimersByTimeAsync(200);
    expect(sent('process:attach')).toHaveLength(1);
    expect(shown).not.toHaveBeenCalled();
    deliver('process:output', { processId: 'proc-parked', data: btoa('> ready') });
    await vi.advanceTimersByTimeAsync(200);
    await tick();
    expect(shown).toHaveBeenCalledWith('proc-parked', expect.any(Function));
  });

  it('are given up when its host says that it no longer runs', async () => {
    const ended = vi.spyOn(terminalFiles, 'ended');
    mountBlock({ executionId: 'exec-lost', attachSessionId: 'proc-lost' });
    await vi.waitFor(() => expect(sent('process:attach')).toHaveLength(1));
    deliver('process:error', { correlationId: sent('process:attach')[0].correlationId, processId: 'proc-lost', code: 'not-found', error: 'not found' });
    expect(ended).toHaveBeenCalledWith('proc-lost');
  });
});

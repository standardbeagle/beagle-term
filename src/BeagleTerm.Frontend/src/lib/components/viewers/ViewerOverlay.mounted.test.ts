// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL viewer components; force Svelte's client build (see file-editor.test.ts).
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

// The bus is stubbed; rpc.ts (the layer under test) is real, so correlation ids, abort and
// subscription cleanup are exercised for real.
const { handlers, mockSend } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn()
}));
vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: (type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => handlers.get(type)?.delete(handler);
  },
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));

// The viewer must take its owner from props. If it reaches for the active session instead, this
// poisoned value shows up on the wire.
vi.mock('$lib/stores/desktop.svelte', () => ({
  desktopStore: { activeSessionId: 'ACTIVE-TAB-SESSION' }
}));

import ViewerOverlay from './ViewerOverlay.svelte';
import TreeViewer from './TreeViewer.svelte';

let host: HTMLElement;
let mounted: Record<string, unknown> | null = null;

function mountIn(component: never, props: Record<string, unknown>): HTMLElement {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(component, { target: host, props }) as Record<string, unknown>;
  return host;
}

function destroy() {
  if (mounted) { void unmount(mounted); mounted = null; }
}

afterEach(() => {
  destroy();
  host?.remove();
  handlers.clear();
  mockSend.mockReset();
});

function deliver(type: string, payload: unknown) {
  for (const h of [...(handlers.get(type) ?? [])]) h(payload);
}

function sentRequest(method: string): Record<string, any> {
  const call = mockSend.mock.calls.find((c) => c[0] === method);
  expect(call, `${method} was sent`).toBeTruthy();
  return call![1];
}

async function settle() {
  await tick();
  await Promise.resolve();
  await tick();
}

describe('ViewerOverlay (mounted)', () => {
  const onClose = vi.fn();
  const onCacheChange = vi.fn();

  beforeEach(() => {
    onClose.mockReset();
    onCacheChange.mockReset();
  });

  it('asks about the file through its owner session, with a correlation id', async () => {
    mountIn(ViewerOverlay as never, {
      filePath: '/srv/notes.txt', sessionId: 'owner-sm', cache: null, onCacheChange, onClose
    });
    await settle();
    const req = sentRequest('view:open');
    expect(req.sessionId).toBe('owner-sm');
    expect(req.sessionId).not.toBe('ACTIVE-TAB-SESSION');
    expect(typeof req.correlationId).toBe('string');
    expect(req.correlationId).not.toBe('');
  });

  it('ignores replies that are not its own, even for the same path', async () => {
    const el = mountIn(ViewerOverlay as never, {
      filePath: '/srv/notes.txt', sessionId: 'owner-sm', cache: null, onCacheChange, onClose
    });
    await settle();
    const { correlationId } = sentRequest('view:open');

    // Another viewer's answer for the same path, and an id-less broadcast.
    deliver('view:info', { path: '/srv/notes.txt', exists: true, viewerType: 'text', mimeType: 'text/plain', correlationId: 'someone-else' });
    deliver('view:info', { path: '/srv/notes.txt', exists: true, viewerType: 'text', mimeType: 'text/plain' });
    await settle();
    expect(el.querySelector('iframe')).toBeNull();
    expect(el.querySelector('.loading-state')).not.toBeNull();

    deliver('view:info', { path: '/srv/notes.txt', exists: true, viewerType: 'text', mimeType: 'text/plain', correlationId });
    await settle();
    expect(el.querySelector('iframe')).not.toBeNull();
  });

  it('renders the preview in an empty sandbox pointing at the owner session file', async () => {
    const el = mountIn(ViewerOverlay as never, {
      filePath: '/srv/page.html', sessionId: 'owner-sm', cache: null, onCacheChange, onClose
    });
    await settle();
    const { correlationId } = sentRequest('view:open');
    deliver('view:info', { path: '/srv/page.html', exists: true, viewerType: 'text', mimeType: 'text/html', correlationId });
    await settle();

    const frame = el.querySelector('iframe')!;
    expect(frame.getAttribute('sandbox')).toBe('');
    expect(frame.getAttribute('src')).toContain('session=owner-sm');
    expect(onCacheChange).toHaveBeenCalledTimes(1);
  });

  it('plays video from the media server when the backend offers one', async () => {
    const el = mountIn(ViewerOverlay as never, {
      filePath: '/srv/clip.mkv', sessionId: 'owner-sm', cache: null, onCacheChange, onClose
    });
    await settle();
    const { correlationId } = sentRequest('view:open');
    deliver('view:info', {
      path: '/srv/clip.mkv', exists: true, viewerType: 'media', mimeType: 'video/x-matroska', correlationId,
      mediaUrl: 'http://127.0.0.1:5555/m/tok/session-file?path=%2Fsrv%2Fclip.mkv&session=owner-sm'
    });
    await settle();

    expect(el.querySelector('iframe')!.getAttribute('src')).toBe(
      'http://127.0.0.1:5555/m/tok/session-file?path=%2Fsrv%2Fclip.mkv&session=owner-sm');
  });

  it('falls back to the page route for media when the backend gives no media URL', async () => {
    const el = mountIn(ViewerOverlay as never, {
      filePath: '/srv/clip.mp4', sessionId: 'owner-sm', cache: null, onCacheChange, onClose
    });
    await settle();
    const { correlationId } = sentRequest('view:open');
    deliver('view:info', {
      path: '/srv/clip.mp4', exists: true, viewerType: 'media', mimeType: 'video/mp4', correlationId, mediaUrl: null
    });
    await settle();

    expect(el.querySelector('iframe')!.getAttribute('src')).toContain('/session-file?');
  });

  it('leaves no subscription behind and applies nothing after destroy', async () => {
    mountIn(ViewerOverlay as never, {
      filePath: '/srv/notes.txt', sessionId: 'owner-sm', cache: null, onCacheChange, onClose
    });
    await settle();
    const { correlationId } = sentRequest('view:open');
    expect([...handlers.values()].some((s) => s.size > 0)).toBe(true);

    destroy();
    await settle();
    expect([...handlers.values()].every((s) => s.size === 0)).toBe(true);

    deliver('view:info', { path: '/srv/notes.txt', exists: true, viewerType: 'text', mimeType: 'text/plain', correlationId });
    await settle();
    expect(onCacheChange).not.toHaveBeenCalled();
    expect(onClose).not.toHaveBeenCalled();
  });

  /**
   * The Escape listener is on `window`, and every desktop's overlay stack stays mounted while
   * hidden. Unscoped, one Escape closed the viewer on every desktop and fired from any input.
   */
  describe('Escape scoping', () => {
    const props = () => ({
      filePath: '/srv/notes.txt', sessionId: 'owner-sm', cache: null, onCacheChange, onClose
    });
    const escape = (target: EventTarget) =>
      target.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));

    it('closes on Escape when nothing else is focused', async () => {
      mountIn(ViewerOverlay as never, props());
      await settle();
      escape(document.body);
      expect(onClose).toHaveBeenCalledTimes(1);
    });

    it('does not close a viewer on a desktop that is not the active one', async () => {
      host = document.createElement('div');
      document.body.appendChild(host);
      mounted = mount(ViewerOverlay as never, {
        target: host,
        props: props(),
        context: new Map([[
          'desktop-lifecycle',
          { isActive: false, onHide: () => () => {}, onShow: () => () => {} }
        ]])
      }) as Record<string, unknown>;
      await settle();
      escape(document.body);
      expect(onClose).not.toHaveBeenCalled();
    });

    it('does not close while another layer of its desktop is on top', async () => {
      mountIn(ViewerOverlay as never, { ...props(), topmost: false });
      await settle();
      escape(document.body);
      expect(onClose).not.toHaveBeenCalled();
    });

    it('ignores Escape typed into an input outside its own stack', async () => {
      mountIn(ViewerOverlay as never, props());
      await settle();
      const elsewhere = document.createElement('input');
      document.body.appendChild(elsewhere);
      try {
        escape(elsewhere);
        expect(onClose).not.toHaveBeenCalled();
      } finally {
        elsewhere.remove();
      }
    });

    it('ignores an Escape something closer to the key already handled', async () => {
      const el = mountIn(ViewerOverlay as never, props());
      await settle();
      const inner = el.querySelector('.viewer-overlay')!;
      inner.addEventListener('keydown', (e) => e.preventDefault(), { once: true });
      escape(inner);
      expect(onClose).not.toHaveBeenCalled();

      escape(inner);
      expect(onClose).toHaveBeenCalledTimes(1);
    });
  });

  it('shows the backend error from a correlated reply', async () => {
    const el = mountIn(ViewerOverlay as never, {
      filePath: '/srv/gone.txt', sessionId: 'owner-sm', cache: null, onCacheChange, onClose
    });
    await settle();
    const { correlationId } = sentRequest('view:open');
    deliver('view:info', { path: '/srv/gone.txt', exists: false, error: 'File not found', correlationId });
    await settle();
    expect(el.querySelector('.error-message')?.textContent).toBe('File not found');
  });
});

describe('TreeViewer (mounted)', () => {
  it('reads through its owner session and aborts on destroy', async () => {
    const onCacheChange = vi.fn();
    mountIn(TreeViewer as never, {
      filePath: '/srv/data.json', sessionId: 'owner-sm', cache: null, onCacheChange
    });
    await settle();
    const req = sentRequest('view:readFile');
    expect(req.sessionId).toBe('owner-sm');
    expect(req.correlationId).toBeTruthy();
    expect([...handlers.values()].some((s) => s.size > 0)).toBe(true);

    destroy();
    await settle();
    expect([...handlers.values()].every((s) => s.size === 0)).toBe(true);

    deliver('view:fileContent', { path: '/srv/data.json', content: '{}', correlationId: req.correlationId });
    await settle();
    expect(onCacheChange).not.toHaveBeenCalled();
  });

  it('ignores a content reply for the same path with another correlation id', async () => {
    const el = mountIn(TreeViewer as never, {
      filePath: '/srv/data.json', sessionId: 'owner-sm', cache: null, onCacheChange: vi.fn()
    });
    await settle();
    const req = sentRequest('view:readFile');
    deliver('view:fileContent', { path: '/srv/data.json', content: '{"a":1}', correlationId: 'other' });
    await settle();
    expect(el.textContent).not.toContain('"a"');

    deliver('view:fileContent', { path: '/srv/data.json', content: '{"a":1}', correlationId: req.correlationId });
    await settle();
    expect(el.textContent).toContain('a');
  });
});

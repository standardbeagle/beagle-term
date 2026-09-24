import { beforeEach, describe, expect, it, vi } from 'vitest';
import stack from '../components/OverlayStack.svelte?raw';

const { desktopStore, send } = vi.hoisted(() => ({
  desktopStore: {
    desktops: [{ id: 'a', foregroundProcessId: 'pa', processes: [
      { id: 'pa', sessionManagerId: 'host-a', sessionId: 'session-a' },
      { id: 'pb', sessionManagerId: 'host-b', sessionId: 'session-b' }
    ] }],
    activeDesktopId: 'a', detachedDesktops: [],
    takePendingAgentRestores: () => [], takePendingOverlayRestores: () => []
  },
  send: vi.fn()
}));
vi.mock('./desktop.svelte', () => ({ desktopStore }));
vi.mock('./messages', () => ({ send }));
vi.mock('$lib/stores/session-manager.svelte', () => ({
  sessionManagerStore: { getSessionManager: vi.fn() }
}));
vi.mock('svelte', async () => ({
  ...await vi.importActual<typeof import('svelte')>('svelte'), setContext: vi.fn()
}));

import { createOverlayManager } from './overlay-manager.svelte';

beforeEach(() => {
  send.mockClear();
  desktopStore.activeDesktopId = 'a';
  desktopStore.desktops[0].foregroundProcessId = 'pa';
});

describe('editor owner binding', () => {
  it('renders FileEditor with the owning process session, never the active session', () => {
    const editor = stack.match(/<FileEditor\b[\s\S]*?\/>/)?.[0];
    expect(editor).toContain('sessionId={editorSessionId}');
    expect(editor).not.toContain('activeSessionId');
    expect(stack).toContain('p.id === overlay.editorOwnerProcessId');
  });

  it('keeps the opening process in draft and save records after focus changes', () => {
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('a');
    manager.openEditor(overlay, '/same.txt');
    desktopStore.desktops[0].foregroundProcessId = 'pb';
    desktopStore.activeDesktopId = 'another-desktop';
    manager.updateEditorBuffer(overlay, 'saved', false);
    expect(overlay.editorOwnerProcessId).toBe('pa');
    expect(send.mock.lastCall?.[1]).toMatchObject({ ownerProcessId: 'pa', payload: { path: '/same.txt' } });
  });

  it('uses the command origin, not the foreground process when its event arrives', () => {
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('a');
    desktopStore.desktops[0].foregroundProcessId = 'pb';
    manager.handlePtyRequest(overlay, { type: 'edit', args: ['/same.txt'], sessionManagerId: 'host-a' });
    expect(overlay.editorOwnerProcessId).toBe('pa');
  });

  it('restores the durable owner and draft, and does not guess for old unbound records', () => {
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('a');
    desktopStore.desktops[0].foregroundProcessId = 'pb';
    manager.openEditor(overlay, '/same.txt', { ownerProcessId: 'pa', draft: 'unsaved' });
    expect(overlay.editorOwnerProcessId).toBe('pa');
    expect(overlay.editorContent).toBe('unsaved');
    expect(send.mock.lastCall?.[1]).toMatchObject({ ownerProcessId: 'pa', payload: { draft: 'unsaved' } });
    manager.openEditor(overlay, '/same.txt', { ownerProcessId: null, draft: 'old draft' });
    expect(overlay.editorOwnerProcessId).toBeNull();
    expect(overlay.editorContent).toBe('old draft');
  });

  it('does not carry a buffer to the same path on a different host', () => {
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('a');
    manager.openEditor(overlay, '/same.txt', { ownerProcessId: 'pa', draft: 'host a' });
    manager.openEditor(overlay, '/same.txt', { ownerProcessId: 'pb' });
    expect(overlay.editorContent).toBeNull();
    expect(overlay.editorDirty).toBe(false);
  });
});

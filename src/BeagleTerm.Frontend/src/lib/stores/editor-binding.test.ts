import { beforeEach, describe, expect, it, vi } from 'vitest';
import stack from '../components/OverlayStack.svelte?raw';

const { desktopStore, send } = vi.hoisted(() => ({
  desktopStore: {
    desktops: [{ id: 'a', foregroundProcessId: 'pa', processes: [
      { id: 'pa', sessionManagerId: 'host-a', sessionId: 'session-a' },
      { id: 'pb', sessionManagerId: 'host-b', sessionId: 'session-b' }
    ] }],
    activeDesktopId: 'a', detachedDesktops: [],
    takePendingAgentRestores: () => [], takeEndedAgents: () => [], takeOwnersBack: () => [], takePendingOverlayRestores: () => []
  },
  send: vi.fn()
}));
vi.mock('./desktop.svelte', () => ({ desktopStore }));
// discardQueued: a request() this file leaves pending times out after the file ends, and under
// the vmThreads pool that timer fires inside whichever test file the worker runs next.
vi.mock('./messages', () => ({ send, on: vi.fn(() => () => {}), onConnectionChange: vi.fn(() => () => {}), discardQueued: vi.fn(), getConnectionStatus: () => 'connected' }));
vi.mock('$lib/stores/session-manager.svelte', () => ({
  sessionManagerStore: { getSessionManager: vi.fn() }
}));
vi.mock('svelte', async () => ({
  ...await vi.importActual<typeof import('svelte')>('svelte'), setContext: vi.fn()
}));

import { createOverlayManager, databaseSessionResolver } from './overlay-manager.svelte';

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

  it('records the Program Edit round the editor answers with its row, so a reload reopens it bound', async () => {
    const { editRounds } = await import('./edit-rounds.svelte');
    editRounds.reset();
    editRounds.restore('a', '/round.md', { postId: 'post-9', hostKey: 'local', roundId: 'e_x', path: '/round.md', saved: true });
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('a');
    manager.openEditor(overlay, '/round.md', { ownerProcessId: 'pa' });
    expect(send.mock.lastCall?.[1]).toMatchObject({
      kind: 'editor', payload: { path: '/round.md', round: { postId: 'post-9', hostKey: 'local', roundId: 'e_x', saved: true } }
    });
    manager.openEditor(overlay, '/plain.md', { ownerProcessId: 'pa' });
    expect((send.mock.lastCall?.[1] as { payload: Record<string, unknown> }).payload.round).toBeUndefined();
    editRounds.reset();
  });

  it('ends the round when the user opens another file over it, or its program waits for good', async () => {
    const { editRounds } = await import('./edit-rounds.svelte');
    editRounds.reset();
    const answered = vi.fn(async () => null);
    editRounds.useAnswerer(answered);
    editRounds.restore('a', '/round.md', { postId: 'post-9', hostKey: 'local', roundId: 'e_x', path: '/round.md', saved: false });
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('a');
    manager.openEditor(overlay, '/round.md', { ownerProcessId: 'pa' });
    expect(answered).not.toHaveBeenCalled();

    manager.openEditor(overlay, '/plain.md', { ownerProcessId: 'pa' });

    expect(answered).toHaveBeenCalledTimes(1);
    expect(answered).toHaveBeenCalledWith(expect.objectContaining({ roundId: 'e_x' }), expect.anything());
    editRounds.reset();
  });

  it('a round for the same path on another host is not ended by the file it replaces', async () => {
    const { editRounds } = await import('./edit-rounds.svelte');
    editRounds.reset();
    const answered = vi.fn(async () => null);
    editRounds.useAnswerer(answered);
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('a');
    manager.openEditor(overlay, '/etc/hosts', { ownerProcessId: 'pa' });
    // As editRounds.open does: linked first, so that the row the editor records carries it.
    editRounds.restore('a', '/etc/hosts', { postId: 'post-9', hostKey: 'host-b', roundId: 'e_x', path: '/etc/hosts', saved: false });

    manager.openEditor(overlay, '/etc/hosts', { ownerProcessId: 'pb', forRound: true });

    expect(answered).not.toHaveBeenCalled();
    expect(editRounds.answers('a', '/etc/hosts')).toBe(true);
    editRounds.reset();
  });

  it('keeps the unsaved edits of one path on two hosts apart', () => {
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('a');
    manager.openEditor(overlay, '/x', { ownerProcessId: 'pa' });
    manager.updateEditorBuffer(overlay, 'typed on a', true);
    manager.openEditor(overlay, '/x', { ownerProcessId: 'pb' });
    expect(overlay.editorDirty).toBe(false);
    manager.updateEditorBuffer(overlay, 'typed on b', true);
    manager.openEditor(overlay, '/x', { ownerProcessId: 'pa' });
    expect(overlay.editorContent).toBe('typed on a');
    manager.openEditor(overlay, '/x', { ownerProcessId: 'pb' });
    expect(overlay.editorContent).toBe('typed on b');
  });

  it('an editor whose process is gone keeps its edits for the host they were made on', () => {
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('a');
    const identity = { resolvedPath: '/x', baseVersion: 'v1', textEncoding: 'utf-8', newline: 'lf', hostKey: 'host-a' };
    manager.openEditor(overlay, '/x', { ownerProcessId: 'gone', identity });
    manager.updateEditorBuffer(overlay, 'typed on a', true);
    manager.openEditor(overlay, '/x', { ownerProcessId: 'pb' });
    expect(overlay.editorContent).toBeNull();
    manager.openEditor(overlay, '/x', { ownerProcessId: 'pa' });
    expect(overlay.editorContent).toBe('typed on a');
  });

  it('the same file opened again through its gone process stays, and the program waiting for it still waits', async () => {
    const { editRounds } = await import('./edit-rounds.svelte');
    editRounds.reset();
    const answered = vi.fn(async () => null);
    editRounds.useAnswerer(answered);
    editRounds.restore('a', '/x', { postId: 'post-9', hostKey: 'host-a', roundId: 'e_x', path: '/x', saved: false });
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('a');
    const identity = { resolvedPath: '/x', baseVersion: 'v1', textEncoding: 'utf-8', newline: 'lf', hostKey: 'host-a' };
    manager.openEditor(overlay, '/x', { ownerProcessId: 'gone', identity });
    manager.updateEditorBuffer(overlay, 'typed', true);
    manager.openEditor(overlay, '/x', { ownerProcessId: 'gone' });
    expect(answered).not.toHaveBeenCalled();
    expect(overlay.editorContent).toBe('typed');
    expect(overlay.editorDirty).toBe(true);
    editRounds.reset();
  });

  it('asked without a host, never picks one of two hosts\' drafts', () => {
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('a');
    for (const owner of ['pa', 'pb']) {
      manager.openEditor(overlay, '/x', { ownerProcessId: owner });
      manager.updateEditorBuffer(overlay, `typed through ${owner}`, true);
    }
    manager.openEditor(overlay, '/y', { ownerProcessId: 'pa' });
    manager.openEditor(overlay, '/x', { ownerProcessId: 'gone' });
    expect(overlay.editorContent).toBeNull();
    manager.openEditor(overlay, '/x', { ownerProcessId: 'pb' });
    expect(overlay.editorContent).toBe('typed through pb');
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

describe('database browser owner binding', () => {
  it('binds to the process holding the session and follows it across a reconnect', () => {
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('a');
    manager.openDatabase(overlay, '/data/app.db', { sessionManagerId: 'host-b' });
    const target = overlay.database!;
    expect(target).toMatchObject({ ownerProcessId: 'pb', desktopId: 'a', sessionManagerId: 'host-b' });

    const resolve = databaseSessionResolver(target);
    const pb = desktopStore.desktops[0].processes[1];
    pb.sessionManagerId = 'host-b-reconnected';
    try {
      expect(resolve()).toBe('host-b-reconnected');
      // Still answers after the overlay is closed: db:close runs on unmount, after this clears.
      manager.closeDatabase(overlay);
      expect(resolve()).toBe('host-b-reconnected');
    } finally {
      pb.sessionManagerId = 'host-b';
    }
  });

  it('takes the foreground process when no session is named, and none for an explicit local one', () => {
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('a');
    manager.openDatabase(overlay, '/data/app.db');
    expect(overlay.database).toMatchObject({ ownerProcessId: 'pa', sessionManagerId: 'host-a' });

    manager.openDatabase(overlay, 'C:\\app.db', { sessionManagerId: null });
    expect(overlay.database).toMatchObject({ ownerProcessId: null, sessionManagerId: null });
    expect(databaseSessionResolver(overlay.database!)()).toBeNull();
  });

  it('falls back to the captured id when the owner process is gone', () => {
    const resolve = databaseSessionResolver({
      path: '/x.db', sessionManagerId: 'captured', ownerProcessId: 'no-such-process', desktopId: 'a'
    });
    expect(resolve()).toBe('captured');
  });
});

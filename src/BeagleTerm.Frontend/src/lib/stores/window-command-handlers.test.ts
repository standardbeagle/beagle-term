import { describe, expect, it, vi } from 'vitest';
import type { Desktop, DesktopProcess } from '$lib/types/desktop';
import type { AgentChatSlot } from './desktop-overlay.svelte';
import type { EditorController } from '$lib/utils/editor-file';
import {
  createWindowCommandDomains, locateProcess, pickByIdOrPath, sessionOnHost, targetDesktop,
  type WindowCommandDeps, type WindowOverlay, type WindowPanel
} from './window-command-handlers';
import { runWindowCall, WindowCommandError, type WindowCallContext } from './window-calls';

// --- Fakes ---------------------------------------------------------------------------------------

type Host = string;
const proc = (id: string, host: Host, over: Partial<DesktopProcess> = {}): DesktopProcess & { host: Host } =>
  ({ id, type: 'powershell', name: id, command: id, state: 'running', startedAt: '', sessionManagerId: `sm-${id}`, sessionId: `ps-${id}`, host, ...over }) as DesktopProcess & { host: Host };
const desk = (id: string, name: string, processes: DesktopProcess[], fg: string | null = null): Desktop =>
  ({ id, name, processes, foregroundProcessId: fg ?? processes[0]?.id ?? null, outputStream: [], createdAt: '' }) as unknown as Desktop;

function fakeOverlay(): WindowOverlay & { chats: AgentChatSlot[] } {
  const chats: AgentChatSlot[] = [];
  return {
    editingFilePath: null, editorOwnerProcessId: null, editorContent: null, editorDirty: false, editorIdentity: null,
    viewerFilePath: null, viewerOwnerProcessId: null,
    chats,
    allChats: () => chats,
    closeChat: vi.fn((_k, id: string) => { const i = chats.findIndex((c) => c.id === id); if (i >= 0) chats.splice(i, 1); }),
    selectChat: vi.fn()
  } as unknown as WindowOverlay & { chats: AgentChatSlot[] };
}

function setup() {
  const desktops = [
    desk('d1', 'Main', [proc('a', 'local'), proc('w', 'wsl:Ubuntu'), proc('agent1', 'local', { type: 'agent', sessionManagerId: undefined })]),
    desk('d2', 'Remote', [proc('s', 'me@box:22', { daemonProcessId: 'proc-s' })]),
    desk('d3', 'main', [])
  ];
  const overlays = new Map<string, ReturnType<typeof fakeOverlay>>();
  const ensure = (id: string) => overlays.get(id) ?? (overlays.set(id, fakeOverlay()), overlays.get(id)!);
  const panels = new Map<string, WindowPanel[]>();
  const controllers = new Map<WindowOverlay, EditorController>();
  let dockVisible = false;
  let slotCounter = 0;
  const deps: WindowCommandDeps = {
    desktops: () => desktops,
    activeDesktopId: () => 'd1',
    hostOf: (p) => (p as DesktopProcess & { host: Host }).host,
    sessionManagerOfDaemonProcess: (id) => (id === 'inline-1' ? 'sm-w' : undefined),
    repoOf: (p) => (p.id === 'a' ? '/repo/a' : null),
    overlayOf: (id) => overlays.get(id),
    ensureOverlay: ensure,
    overlays: {
      openEditor: vi.fn((o, path, opts) => {
        const ov = o as ReturnType<typeof fakeOverlay>;
        ov.editingFilePath = path;
        ov.editorOwnerProcessId = opts.ownerProcessId;
      }),
      closeEditor: vi.fn((o) => { (o as ReturnType<typeof fakeOverlay>).editingFilePath = null; }),
      updateEditorBuffer: vi.fn((o, content, dirty) => {
        const ov = o as ReturnType<typeof fakeOverlay>;
        ov.editorContent = content;
        ov.editorDirty = dirty;
      }),
      editorController: (o) => controllers.get(o),
      openViewer: vi.fn((o, path, opts) => {
        const ov = o as ReturnType<typeof fakeOverlay>;
        ov.viewerFilePath = path;
        ov.viewerOwnerProcessId = opts.ownerProcessId;
      }),
      closeViewer: vi.fn((o) => { (o as ReturnType<typeof fakeOverlay>).viewerFilePath = null; }),
      handlePtyRequest: vi.fn((o, event) => {
        const kind = event.type;
        (o as ReturnType<typeof fakeOverlay>).chats.push({
          id: `slot-${++slotCounter}`, kind, ownerProcessId: 'a', processId: `agentproc-${slotCounter}`,
          session: { sessionId: null }, restarting: false
        } as unknown as AgentChatSlot);
      })
    },
    panels: {
      panelsFor: (d) => panels.get(d) ?? [],
      open: vi.fn((d, kind, target) => {
        const p: WindowPanel = { id: `panel-${kind}`, kind, target, connected: true, data: { x: 1 } };
        panels.set(d, [...(panels.get(d) ?? []), p]);
        return p;
      }),
      refresh: vi.fn((d, id) => {
        const p = (panels.get(d) ?? []).find((x) => x.id === id);
        return !p ? 'not-found' : p.connected ? 'ok' : 'frozen';
      }),
      close: vi.fn((d, id) => { panels.set(d, (panels.get(d) ?? []).filter((p) => p.id !== id)); }),
      openHttp: vi.fn((_d, _sm, request) =>
        (request as { url?: string }).url ? { id: 'panel-http-1' } : null)
    },
    panelKinds: {
      kinds: [{ kind: 'gitStatus', title: 'git status' }, { kind: 'gitBlame', title: 'git blame' }],
      opensBare: (k) => k === 'gitStatus'
    },
    browsers: { panelsFor: (d) => (d === 'd1' ? [{ id: 'browser-1', url: 'http://x', title: 'X' }] : []) },
    dock: {
      dockedFor: (d) => (d === 'd2' ? ['s'] : []),
      columnsFor: () => [{ id: 'main', type: 'preview' as const }, { id: 'icons', type: 'compact' as const }],
      columnOf: () => 'main',
      moveToColumn: vi.fn(),
      get visible() { return dockVisible; },
      open: vi.fn(() => { dockVisible = true; }),
      toggleVisible: vi.fn(() => { dockVisible = !dockVisible; })
    },
    chatState: () => 'ready',
    focus: vi.fn(() => true)
  };
  const domains = createWindowCommandDomains(deps);
  const call = (domain: string, cmd: string, args: Record<string, unknown> = {}, ctx: Partial<WindowCallContext> = {}) =>
    runWindowCall(domains, { correlationId: 'c', domain, cmd, args, host: ctx.host ?? 'local', callerProcessId: ctx.callerProcessId ?? null });
  return { deps, desktops, overlays, ensure, panels, controllers, call };
}

const ctx = (over: Partial<WindowCallContext> = {}): WindowCallContext => ({ host: 'local', callerProcessId: null, ...over });

// --- Resolution ----------------------------------------------------------------------------------

describe('target resolution', () => {
  it('locates a process by id, daemon id, or the terminal an inline PTY runs under', () => {
    const { deps } = setup();
    expect(locateProcess(deps, 'a')?.process.id).toBe('a');
    expect(locateProcess(deps, 'proc-s')?.desktop.id).toBe('d2');
    expect(locateProcess(deps, 'inline-1')?.process.id).toBe('w');
    expect(locateProcess(deps, '')).toBeUndefined();
    expect(locateProcess(deps, null)).toBeUndefined();
    expect(locateProcess(deps, 'zzz')).toBeUndefined();
  });

  it('picks the desktop: resolved id, exact id (names are resolved by the backend); else the caller, else the active one', () => {
    const { deps } = setup();
    expect(targetDesktop(deps, { desktopId: 'd2' }, ctx()).id).toBe('d2');
    expect(targetDesktop(deps, { desktop: 'd2' }, ctx()).id).toBe('d2');
    expect(() => targetDesktop(deps, { desktop: 'Remote' }, ctx())).toThrow(expect.objectContaining({ reason: 'not-found' }));
    expect(() => targetDesktop(deps, { desktop: 'nope' }, ctx())).toThrow(expect.objectContaining({ reason: 'not-found' }));
    expect(targetDesktop(deps, {}, ctx({ callerProcessId: 'proc-s' })).id).toBe('d2');
    expect(targetDesktop(deps, {}, ctx()).id).toBe('d1');
  });

  it('opens paths through a session on the calling host', () => {
    const { deps, desktops } = setup();
    const [d1, d2] = desktops;
    expect(sessionOnHost(deps, d1, {}, ctx()).id).toBe('a');
    expect(sessionOnHost(deps, d1, {}, ctx({ host: 'wsl:Ubuntu' })).id).toBe('w');
    // The caller's own terminal wins when it is on the host and the desktop.
    expect(sessionOnHost(deps, d1, {}, ctx({ host: 'wsl:Ubuntu', callerProcessId: 'inline-1' })).id).toBe('w');
    // A caller on another desktop does not pull the binding off the target desktop.
    expect(sessionOnHost(deps, d1, {}, ctx({ host: 'local', callerProcessId: 'proc-s' })).id).toBe('a');
    expect(() => sessionOnHost(deps, d2, {}, ctx())).toThrow(expect.objectContaining({ reason: 'not-found', detail: 'no session on that host' }));
    expect(() => sessionOnHost(deps, d1, { process: 'w' }, ctx())).toThrow(expect.objectContaining({ reason: 'not-found' }));
    expect(sessionOnHost(deps, d1, { process: 'w' }, ctx({ host: 'wsl:Ubuntu' })).id).toBe('w');
  });

  it('looks up by exact id, exact path, then a unique suffix', () => {
    const items = [
      { id: 'editor:d1', paths: ['/home/a/src/x.ts'] },
      { id: 'editor:d2', paths: ['/home/b/src/x.ts'] },
      { id: 'editor:d3', paths: ['/srv/y.ts'] }
    ];
    expect(pickByIdOrPath(items, 'editor:d2', 'editor').id).toBe('editor:d2');
    expect(pickByIdOrPath(items, '/srv/y.ts', 'editor').id).toBe('editor:d3');
    expect(pickByIdOrPath(items, 'y.ts', 'editor').id).toBe('editor:d3');
    expect(pickByIdOrPath(items, 'a/src/x.ts', 'editor').id).toBe('editor:d1');
    expect(() => pickByIdOrPath(items, 'src/x.ts', 'editor')).toThrow(WindowCommandError);
    expect(() => pickByIdOrPath(items, 'src/x.ts', 'editor')).toThrow(expect.objectContaining({ reason: 'ambiguous' }));
    expect(() => pickByIdOrPath(items, '.ts', 'editor')).toThrow(expect.objectContaining({ reason: 'not-found' }));
  });
});

// --- Editor --------------------------------------------------------------------------------------

describe('editor', () => {
  it('opens on the calling host, beside the caller, and lists it', async () => {
    const t = setup();
    expect(await t.call('editor', 'open', { path: '/etc/hosts', line: 3 }, { host: 'wsl:Ubuntu' }))
      .toEqual({ correlationId: 'c', ok: true, result: { id: 'editor:d1', path: '/etc/hosts', desktop: 'd1' } });
    expect(t.deps.overlays.openEditor).toHaveBeenCalledWith(t.overlays.get('d1'), '/etc/hosts', { ownerProcessId: 'w', line: 3, column: undefined, focus: false });
    expect(await t.call('editor', 'list')).toMatchObject({
      result: { editors: [{ id: 'editor:d1', path: '/etc/hosts', desktop: 'd1', dirty: false, host: 'wsl:Ubuntu' }] }
    });
  });

  it('needs a path, and a session on the host', async () => {
    const t = setup();
    expect(await t.call('editor', 'open', {})).toMatchObject({ ok: false, reason: 'invalid' });
    expect(await t.call('editor', 'open', { path: '/x', desktop: 'Remote' })).toMatchObject({ ok: false, reason: 'not-found' });
  });

  it('refuses to open another file over unsaved changes, and reopens the same one', async () => {
    const t = setup();
    await t.call('editor', 'open', { path: '/a.txt' });
    const ov = t.overlays.get('d1')!;
    ov.editorDirty = true;
    expect(await t.call('editor', 'open', { path: '/b.txt' })).toMatchObject({ ok: false, reason: 'dirty' });
    expect(await t.call('editor', 'open', { path: '/a.txt' }, { host: 'wsl:Ubuntu' })).toMatchObject({ ok: false, reason: 'dirty' });
    expect(await t.call('editor', 'open', { path: '/a.txt' })).toMatchObject({ ok: true });
  });

  it('refuses to end an edit another program waits for: only the user does that', async () => {
    const t = setup();
    await t.call('editor', 'open', { path: '/round.txt' });
    t.deps.answersRound = (desktopId, path) => desktopId === 'd1' && path === '/round.txt';
    expect(await t.call('editor', 'open', { path: '/b.txt' })).toMatchObject({ ok: false, reason: 'busy' });
    expect(await t.call('editor', 'open', { path: '/round.txt' })).toMatchObject({ ok: true });
    expect(await t.call('editor', 'close', { id: 'editor:d1' })).toMatchObject({ ok: false, reason: 'busy' });
    expect(t.overlays.get('d1')!.editingFilePath).toBe('/round.txt');
  });

  it('after Save As it names, finds and guards the new file, never the one the editor was opened on', async () => {
    const t = setup();
    await t.call('editor', 'open', { path: '/a.txt' });
    const ov = t.overlays.get('d1')!;
    ov.editorIdentity = { resolvedPath: '/b.txt', baseVersion: null, textEncoding: null, newline: null, savedAs: true };
    ov.editorDirty = true;
    expect(await t.call('editor', 'write', { path: '/a.txt', text: 'for a' })).toMatchObject({ ok: false, reason: 'not-found' });
    expect(await t.call('editor', 'write', { path: '/b.txt', text: 'for b' })).toMatchObject({ ok: true });
    expect(await t.call('editor', 'list')).toMatchObject({ result: { editors: [{ path: '/b.txt' }] } });
    expect(await t.call('editor', 'open', { path: '/a.txt' })).toMatchObject({ ok: false, reason: 'dirty' });
  });

  it('after Save As, opening the new file by its name does not end the edit another program waits for', async () => {
    const t = setup();
    await t.call('editor', 'open', { path: '/a.txt' });
    t.overlays.get('d1')!.editorIdentity = { resolvedPath: '/b.txt', baseVersion: null, textEncoding: null, newline: null, savedAs: true };
    t.deps.answersRound = (_desktop, path) => path === '/a.txt';
    expect(await t.call('editor', 'open', { path: '/b.txt' })).toMatchObject({ ok: false, reason: 'busy' });
    expect(await t.call('editor', 'close', { path: '/b.txt' })).toMatchObject({ ok: false, reason: 'busy' });
    expect(await t.call('editor', 'open', { path: '/a.txt' })).toMatchObject({ ok: true });
  });

  it('reads the buffer, and says so when nothing is loaded yet', async () => {
    const t = setup();
    await t.call('editor', 'open', { path: '/a.txt' });
    expect(await t.call('editor', 'read', { path: 'a.txt' })).toMatchObject({ ok: false, reason: 'busy' });
    t.overlays.get('d1')!.editorContent = 'hello';
    expect(await t.call('editor', 'read', { id: 'editor:d1' })).toMatchObject({
      ok: true, result: { id: 'editor:d1', path: '/a.txt', dirty: false, text: 'hello' }
    });
    expect(await t.call('editor', 'read', {})).toMatchObject({ ok: false, reason: 'invalid' });
    expect(await t.call('editor', 'read', { path: 'zzz' })).toMatchObject({ ok: false, reason: 'not-found' });
  });

  it('writes through the mounted editor, else into the draft', async () => {
    const t = setup();
    await t.call('editor', 'open', { path: '/a.txt' });
    const ov = t.overlays.get('d1')!;
    expect(await t.call('editor', 'write', { id: 'editor:d1', text: 'draft' })).toMatchObject({ ok: true, result: { id: 'editor:d1', dirty: true } });
    expect(t.deps.overlays.updateEditorBuffer).toHaveBeenCalledWith(ov, 'draft', true);
    const replace = vi.fn(() => ({ ok: true as const }));
    t.controllers.set(ov, { replace, save: vi.fn() });
    expect(await t.call('editor', 'write', { id: 'editor:d1', text: 'live' })).toMatchObject({ ok: true });
    expect(replace).toHaveBeenCalledWith('live');
    t.controllers.set(ov, { replace: () => ({ ok: false, reason: 'refused', detail: 'read-only' }), save: vi.fn() });
    expect(await t.call('editor', 'write', { id: 'editor:d1', text: 'x' })).toMatchObject({ ok: false, reason: 'refused', detail: 'read-only' });
    expect(await t.call('editor', 'write', { id: 'editor:d1' })).toMatchObject({ ok: false, reason: 'invalid' });
  });

  it('saves only through the mounted editor, passing its outcome on', async () => {
    const t = setup();
    await t.call('editor', 'open', { path: '/a.txt' });
    const ov = t.overlays.get('d1')!;
    expect(await t.call('editor', 'save', { id: 'editor:d1' })).toMatchObject({ ok: false, reason: 'refused' });
    t.controllers.set(ov, { replace: vi.fn(), save: async () => ({ ok: true }) });
    expect(await t.call('editor', 'save', { id: 'editor:d1' })).toEqual({ correlationId: 'c', ok: true, result: { id: 'editor:d1', saved: true } });
    t.controllers.set(ov, { replace: vi.fn(), save: async () => ({ ok: false, reason: 'refused', detail: 'conflict' }) });
    expect(await t.call('editor', 'save', { id: 'editor:d1' })).toMatchObject({ ok: false, reason: 'refused', detail: 'conflict' });
  });

  it('never closes over unsaved text: dirty, and discard is refused', async () => {
    const t = setup();
    await t.call('editor', 'open', { path: '/a.txt' });
    const ov = t.overlays.get('d1')!;
    ov.editorDirty = true;
    expect(await t.call('editor', 'close', { id: 'editor:d1' })).toMatchObject({ ok: false, reason: 'dirty' });
    expect(await t.call('editor', 'close', { id: 'editor:d1', discard: true })).toMatchObject({ ok: false, reason: 'refused', detail: 'close it in the window' });
    expect(t.deps.overlays.closeEditor).not.toHaveBeenCalled();
    ov.editorDirty = false;
    expect(await t.call('editor', 'close', { path: '/a.txt' })).toMatchObject({ ok: true, result: { id: 'editor:d1', closed: true } });
    expect(t.deps.overlays.closeEditor).toHaveBeenCalledWith(ov);
  });
});

// --- Viewer --------------------------------------------------------------------------------------

describe('viewer', () => {
  it('opens on the host, lists and closes', async () => {
    const t = setup();
    expect(await t.call('viewer', 'open', { path: '/r.md' }, { host: 'me@box:22', callerProcessId: 'proc-s' }))
      .toMatchObject({ ok: true, result: { id: 'viewer:d2', path: '/r.md', desktop: 'd2' } });
    expect(t.deps.overlays.openViewer).toHaveBeenCalledWith(t.overlays.get('d2'), '/r.md', { ownerProcessId: 's', hostKey: 'me@box:22', focus: false });
    expect(await t.call('viewer', 'list')).toMatchObject({ result: { viewers: [{ id: 'viewer:d2', path: '/r.md', desktop: 'd2' }] } });
    expect(await t.call('viewer', 'close', { path: 'r.md' })).toMatchObject({ ok: true, result: { id: 'viewer:d2', closed: true } });
    expect(await t.call('viewer', 'close', { id: 'viewer:d2' })).toMatchObject({ ok: false, reason: 'not-found' });
  });

  it('with panel: true opens a pane beside the caller\'s terminal, lists it and closes it by id or path', async () => {
    const t = setup();
    const d2 = t.desktops.find((d) => d.id === 'd2')!;
    t.deps.viewerPanels = {
      open: vi.fn((_desktopId: string, path: string, opts: { owner: string }) => {
        d2.processes.push(proc('viewer-1', 'me@box:22', { type: 'viewer', command: path, viewerOwnerProcessId: opts.owner, sessionManagerId: undefined }));
        return 'viewer-1';
      }),
      close: vi.fn((_d: string, id: string) => { d2.processes.splice(d2.processes.findIndex((p) => p.id === id), 1); })
    };
    const domains = createWindowCommandDomains(t.deps);
    const call = (cmd: string, args: Record<string, unknown>, c: Partial<WindowCallContext> = {}) =>
      runWindowCall(domains, { correlationId: 'c', domain: 'viewer', cmd, args, host: c.host ?? 'local', callerProcessId: c.callerProcessId ?? null });

    expect(await call('open', { path: '/clips', panel: true }, { host: 'me@box:22', callerProcessId: 'proc-s' }))
      .toMatchObject({ ok: true, result: { id: 'viewer-1', path: '/clips', desktop: 'd2', panel: true } });
    // The panel records the CALLER's host (the daemon that took the call), not one re-derived later.
    expect(t.deps.viewerPanels.open).toHaveBeenCalledWith('d2', '/clips', { owner: 's', beside: 's', hostKey: 'me@box:22' });
    expect(t.deps.overlays.openViewer).not.toHaveBeenCalled();
    expect(await call('list', {})).toMatchObject({ result: { viewers: [{ id: 'viewer-1', path: '/clips', desktop: 'd2', panel: true }] } });
    expect(await call('close', { path: 'clips' })).toMatchObject({ ok: true, result: { id: 'viewer-1', closed: true } });
    expect(t.deps.viewerPanels.close).toHaveBeenCalledWith('d2', 'viewer-1');
  });

  it('a panel flag that is not a boolean is refused, never read as an overlay', async () => {
    // An agent sent `panel: "true"`; the window opened the overlay and answered `viewer:<desktop>`.
    const t = setup();
    t.deps.viewerPanels = { open: vi.fn(() => 'viewer-1'), close: vi.fn() };
    expect(await t.call('viewer', 'open', { path: '/clips', panel: 'true' }, { host: 'me@box:22', callerProcessId: 'proc-s' }))
      .toMatchObject({ ok: false, reason: 'invalid' });
    expect(t.deps.overlays.openViewer).not.toHaveBeenCalled();
    expect(t.deps.viewerPanels.open).not.toHaveBeenCalled();
  });

  it('with panel: true in a window that has no viewer panels is unsupported, not an overlay', async () => {
    const t = setup();
    expect(await t.call('viewer', 'open', { path: '/r.mp4', panel: true }, { host: 'me@box:22', callerProcessId: 'proc-s' }))
      .toMatchObject({ ok: false, reason: 'unsupported' });
    expect(t.deps.overlays.openViewer).not.toHaveBeenCalled();
  });
});

// --- Panel ---------------------------------------------------------------------------------------

describe('panel', () => {
  it('lists the kinds', async () => {
    const t = setup();
    expect(await t.call('panel', 'kinds')).toMatchObject({
      result: { kinds: [{ kind: 'gitStatus', label: 'git status', needsRepo: true, opens: true }, { kind: 'gitBlame', opens: false }] }
    });
  });

  it('opens on the session repo by default, and on a named repo', async () => {
    const t = setup();
    expect(await t.call('panel', 'open', { kind: 'gitStatus' })).toMatchObject({
      ok: true, result: { id: 'panel-gitStatus', kind: 'gitStatus', repo: '/repo/a', desktop: 'd1' }
    });
    expect(t.deps.panels.open).toHaveBeenCalledWith('d1', 'gitStatus', { sessionManagerId: 'sm-a', repoPath: '/repo/a' }, null, 'a');
    expect(await t.call('panel', 'open', { kind: 'gitStatus' }, { host: 'wsl:Ubuntu' })).toMatchObject({ ok: false, reason: 'invalid' });
    expect(await t.call('panel', 'open', { kind: 'gitStatus', repo: '/w' }, { host: 'wsl:Ubuntu' })).toMatchObject({ ok: true, result: { repo: '/w' } });
  });

  it('refuses unknown kinds and kinds that need arguments', async () => {
    const t = setup();
    expect(await t.call('panel', 'open', { kind: 'nope' })).toMatchObject({ ok: false, reason: 'invalid' });
    expect(await t.call('panel', 'open', { kind: 'gitBlame' })).toMatchObject({ ok: false, reason: 'unsupported' });
  });

  it('lists, reads, refreshes and closes', async () => {
    const t = setup();
    await t.call('panel', 'open', { kind: 'gitStatus' });
    expect(await t.call('panel', 'list')).toMatchObject({ result: { panels: [{ id: 'panel-gitStatus', kind: 'gitStatus', repo: '/repo/a', desktop: 'd1', frozen: false }] } });
    expect(await t.call('panel', 'read', { id: 'panel-gitStatus' })).toMatchObject({ result: { data: { x: 1 } } });
    expect(await t.call('panel', 'refresh', { id: 'panel-gitStatus' })).toMatchObject({ ok: true, result: { refreshed: true } });
    t.panels.get('d1')![0].connected = false;
    expect(await t.call('panel', 'refresh', { id: 'panel-gitStatus' })).toMatchObject({ ok: false, reason: 'refused' });
    expect(await t.call('panel', 'close', { id: 'panel-gitStatus' })).toMatchObject({ ok: true, result: { closed: true } });
    expect(await t.call('panel', 'read', { id: 'panel-gitStatus' })).toMatchObject({ ok: false, reason: 'not-found' });
  });
});

// --- Chat ----------------------------------------------------------------------------------------

describe('chat', () => {
  it('opens through the same path as typing the command, on the host session', async () => {
    const t = setup();
    expect(await t.call('chat', 'open', { kind: 'acp', agent: 'copilot' }, { host: 'wsl:Ubuntu' })).toMatchObject({
      ok: true, result: { id: 'slot-1', kind: 'acp', desktop: 'd1' }
    });
    expect(t.deps.overlays.handlePtyRequest).toHaveBeenCalledWith(t.overlays.get('d1'), {
      type: 'acp', args: [], command: 'copilot', sessionManagerId: 'sm-w', openedByCaller: true
    }, { focus: false });
    expect(await t.call('chat', 'open', { kind: 'gpt' })).toMatchObject({ ok: false, reason: 'invalid' });
  });

  it('passes a requested permission level to the chat, with the host’s consent stamp', async () => {
    const t = setup();
    expect(await t.call('chat', 'open', { kind: 'acp', agent: 'agy', permission: 'accept-edits' })).toMatchObject({ ok: true });
    expect(t.deps.overlays.handlePtyRequest).toHaveBeenLastCalledWith(t.overlays.get('d1'),
      expect.objectContaining({ type: 'acp', command: 'agy', permission: 'accept-edits', openedByCaller: true }), { focus: false });
    expect(await t.call('chat', 'open', { kind: 'acp', agent: 'agy', permission: 'allow-all', permissionConsent: 'user' }))
      .toMatchObject({ ok: true });
    expect(t.deps.overlays.handlePtyRequest).toHaveBeenLastCalledWith(t.overlays.get('d1'),
      expect.not.objectContaining({ openedByCaller: true }), { focus: false });
  });

  it('refuses Allow all the user did not consent to, rather than opening at another level', async () => {
    const t = setup();
    expect(await t.call('chat', 'open', { kind: 'acp', agent: 'agy', permission: 'allow-all' }))
      .toMatchObject({ ok: false, reason: 'refused' });
    expect(await t.call('chat', 'open', { kind: 'claude', permission: 'ask' })).toMatchObject({ ok: false, reason: 'invalid' });
    expect(t.deps.overlays.handlePtyRequest).not.toHaveBeenCalled();
  });

  // Every built-in ACP agent, and a full command line, reaches the chat as its command: an agent
  // named through the window API must start that agent, never the default one.
  it.each(['copilot', 'agy', 'opencode', 'codex', 'cursor', 'agy acp'])('opens the acp agent %s it was asked for', async (agent) => {
    const t = setup();
    expect(await t.call('chat', 'open', { kind: 'acp', agent })).toMatchObject({
      ok: true, result: { id: 'slot-1', kind: 'acp', agent }
    });
    expect(t.deps.overlays.handlePtyRequest).toHaveBeenCalledWith(t.overlays.get('d1'),
      expect.objectContaining({ type: 'acp', command: agent }), { focus: false });
  });

  it('says when no agent was named and the default one starts', async () => {
    const t = setup();
    expect(await t.call('chat', 'open', { kind: 'acp' })).toMatchObject({ ok: true, result: { agent: 'default' } });
    expect(t.deps.overlays.handlePtyRequest).toHaveBeenCalledWith(t.overlays.get('d1'),
      expect.objectContaining({ type: 'acp', command: undefined }), { focus: false });
    // `command` is the older name of `agent`.
    expect(await t.call('chat', 'open', { kind: 'acp', command: 'agy' })).toMatchObject({ ok: true, result: { agent: 'agy' } });
  });

  it('no longer opens a copilot chat: Copilot CLI is the acp agent `copilot`', async () => {
    const t = setup();
    expect(await t.call('chat', 'open', { kind: 'copilot' })).toMatchObject({ ok: false, reason: 'invalid' });
    expect(t.deps.overlays.handlePtyRequest).not.toHaveBeenCalled();
  });

  it('lists and closes', async () => {
    const t = setup();
    await t.call('chat', 'open', { kind: 'claude' });
    expect(await t.call('chat', 'list')).toMatchObject({ result: { chats: [{ id: 'slot-1', kind: 'claude', desktop: 'd1', owner: 'a', state: 'ready' }] } });
    expect(await t.call('chat', 'close', { id: 'slot-1' })).toMatchObject({ ok: true, result: { id: 'slot-1', closed: true } });
    expect(t.overlays.get('d1')!.closeChat).toHaveBeenCalledWith('claude', 'slot-1');
    expect(await t.call('chat', 'close', { id: 'slot-1' })).toMatchObject({ ok: false, reason: 'not-found' });
  });
});

// --- Overlay and dock ----------------------------------------------------------------------------

describe('overlay and dock', () => {
  it('lists everything over a desktop and focuses one', async () => {
    const t = setup();
    await t.call('editor', 'open', { path: '/a.txt' });
    await t.call('chat', 'open', { kind: 'acp' });
    const r = await t.call('overlay', 'list');
    expect(r.ok && (r.result as { overlays: { type: string }[] }).overlays.map((o) => o.type).sort())
      .toEqual(['browser', 'chat', 'dock', 'editor']);
    expect(await t.call('overlay', 'list', { desktop: 'd2' })).toMatchObject({ result: { overlays: [{ id: 's', type: 'dock', label: 's', desktop: 'd2' }] } });
    expect(await t.call('overlay', 'focus', { id: 'slot-1' })).toMatchObject({ ok: true, result: { id: 'slot-1', focused: true } });
    expect(t.deps.focus).toHaveBeenCalledWith('d1', 'agentproc-1');
    expect(t.overlays.get('d1')!.selectChat).toHaveBeenCalledWith('acp', 'slot-1');
    expect(await t.call('overlay', 'focus', { id: 'nope' })).toMatchObject({ ok: false, reason: 'not-found' });
  });

  it('does not select a chat when the window only lit the tab', async () => {
    const t = setup();
    await t.call('chat', 'open', { kind: 'acp' });
    (t.deps.focus as ReturnType<typeof vi.fn>).mockReturnValue(false);
    expect(await t.call('overlay', 'focus', { id: 'slot-1' })).toMatchObject({ ok: true, result: { focused: false } });
    expect(t.overlays.get('d1')!.selectChat).not.toHaveBeenCalled();
  });

  it('moves a terminal to a dock column named by id, position or type', async () => {
    const t = setup();
    expect(await t.call('dock', 'move', { process: 'proc-s', column: 'compact' }))
      .toMatchObject({ result: { processId: 's', desktop: 'd2', column: 'icons', type: 'compact' } });
    expect(t.deps.dock.moveToColumn).toHaveBeenCalledWith('d2', 's', 'icons');
    expect(await t.call('dock', 'move', { process: 's', column: '9' })).toMatchObject({ ok: false, reason: 'not-found' });
  });

  it('lists the dock and shows and hides it', async () => {
    const t = setup();
    expect(await t.call('dock', 'list')).toMatchObject({
      result: { docked: [{ processId: 's', daemonProcessId: 'proc-s', desktop: 'd2', label: 's', column: 'main' }], visible: false }
    });
    expect(await t.call('dock', 'show')).toMatchObject({ result: { visible: true } });
    expect(await t.call('dock', 'show')).toMatchObject({ result: { visible: true } });
    expect(await t.call('dock', 'hide')).toMatchObject({ result: { visible: false } });
    expect(await t.call('dock', 'hide')).toMatchObject({ result: { visible: false } });
    expect(t.deps.dock.toggleVisible).toHaveBeenCalledTimes(1);
  });
});

// --- The window itself (the backend's screenshot asks the page to show a desktop) ----------------

describe('window', () => {
  it('shows a desktop by the focus rule and says which one was showing', async () => {
    const t = setup();
    expect(await t.call('window', 'show', { desktopId: 'd2' })).toMatchObject({ ok: true, result: { shown: true, previous: 'd1' } });
    expect(t.deps.focus).toHaveBeenCalledWith('d2');
  });

  it('needs no switch for the desktop already showing, and reports a switch the focus rule refused', async () => {
    const t = setup();
    (t.deps.focus as ReturnType<typeof vi.fn>).mockReturnValue(false);
    expect(await t.call('window', 'show', { desktopId: 'd1' })).toMatchObject({ result: { shown: true, previous: 'd1' } });
    expect(t.deps.focus).not.toHaveBeenCalled();
    expect(await t.call('window', 'show', { desktopId: 'd2' })).toMatchObject({ result: { shown: false, previous: 'd1' } });
  });

  it('refuses an unknown desktop, and screenshot (the backend answers it)', async () => {
    const t = setup();
    expect(await t.call('window', 'show', { desktopId: 'nope' })).toMatchObject({ ok: false, reason: 'not-found' });
    expect(await t.call('window', 'show', {})).toMatchObject({ ok: false, reason: 'invalid' });
    expect(await t.call('window', 'screenshot', {})).toMatchObject({ ok: false, reason: 'unsupported' });
  });
});

describe('panel http (bctl http)', () => {
  const request = { method: 'POST', url: 'https://x.test/a', headers: [{ name: 'A', value: 'b', enabled: true }] };

  it('opens the definition the daemon parsed beside the caller, on the caller host', async () => {
    const t = setup();
    expect(await t.call('panel', 'http', { request }, { callerProcessId: 'proc-s', host: 'me@box:22' })).toMatchObject({
      ok: true, result: { id: 'panel-http-1', kind: 'httpRequest', desktop: 'd2' }
    });
    expect(t.deps.panels.openHttp).toHaveBeenCalledWith('d2', 'sm-s', request, null, 's');
  });

  it('hands over a response the daemon already got (--send)', async () => {
    const t = setup();
    const response = { status: 200, body: 'ok' };
    await t.call('panel', 'http', { request, response });
    expect(t.deps.panels.openHttp).toHaveBeenCalledWith('d1', 'sm-a', request, response, 'a');
  });

  it('refuses a missing or unusable definition', async () => {
    const t = setup();
    expect(await t.call('panel', 'http', {})).toMatchObject({ ok: false, reason: 'invalid' });
    expect(await t.call('panel', 'http', { request: { url: '' } })).toMatchObject({ ok: false, reason: 'invalid' });
  });
});

// @vitest-environment happy-dom
import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

// Mounts the REAL components; force Svelte's client build (see GitStatusWidget.mounted.test.ts) so
// the store's flushSync and the components' reactivity actually run.
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

vi.mock('svelte/reactivity', async () => {
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte/reactivity')>(resolve(dirname(packagePath), 'src/reactivity/index-client.js'));
});

const { handlers, mockSend } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn()
}));

vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: (type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => { handlers.get(type)?.delete(handler); };
  },
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));

vi.mock('$lib/stores/capabilities.svelte', () => ({
  capabilityRegistry: { isAvailable: () => true }
}));

// "Serve ▸" (docs/features/serve.md): the host's serve:detect answer, per path; every other request is the real rpc.
const serveAnswers = vi.hoisted(() => new Map<string, unknown>());
// UI actions (docs/features/ui-actions.md): the host's action:list answer per folder, and the runs asked for.
const actionAnswers = vi.hoisted(() => new Map<string, unknown>());
const actionCalls = vi.hoisted(() => [] as Array<[string, Record<string, unknown>]>);
vi.mock('$lib/stores/rpc', async (importOriginal) => {
  const actual = await importOriginal<typeof import('$lib/stores/rpc')>();
  return {
    ...actual,
    tryRequest: (method: string, payload: Record<string, unknown>, options?: unknown) => {
      if (method === 'action:list' || method === 'action:run') {
        actionCalls.push([method, payload]);
        if (method === 'action:run') return Promise.resolve({ ok: true, value: { runId: 'r1', processId: 'p-run' } });
        const listed = actionAnswers.get(payload.path as string);
        return Promise.resolve(listed ? { ok: true, value: { daemonInstanceId: 'd1', actions: listed } } : { ok: false, error: { message: 'no' } });
      }
      if (method !== 'serve:detect') return actual.tryRequest(method, payload, options as never);
      const answer = serveAnswers.get(payload.path as string);
      return Promise.resolve(answer ? { ok: true, value: answer } : { ok: false, error: { message: 'No such file or folder' } });
    }
  };
});
vi.mock('$lib/stores/desktop.svelte', () => ({
  desktopStore: { desktops: [], activeDesktopId: 'd1', createPtyProcess: vi.fn(() => 'tile'), setActiveDesktop: vi.fn(), foregroundProcess: vi.fn(),
    placeOfSession: () => ({ desktopId: 'd1', processId: 'p1' }), consoleOfSession: () => ({ desktopId: 'd1', processId: 'p1' }),
    addSystemInfo: vi.fn(), addSystemError: vi.fn() }
}));
/** How the tree's session is connected; unset is a session the window does not know. */
const connection = vi.hoisted(() => ({ kind: undefined as string | undefined }));
vi.mock('$lib/stores/session-manager.svelte', () => ({
  sessionManagerStore: { getSessionManager: () => (connection.kind ? { connectionKind: connection.kind } : undefined) }
}));
const opened = vi.hoisted(() => [] as unknown[][]);
vi.mock('$lib/stores/overlay-manager.svelte', () => ({
  getOverlayManager: () => ({
    activeOverlay: { id: 'd1' },
    openViewer: (_: unknown, ...args: unknown[]) => opened.push(['view', ...args]),
    openEditor: (_: unknown, ...args: unknown[]) => opened.push(['edit', ...args])
  })
}));
const picked = vi.hoisted(() => ({ paths: [] as string[], kinds: [] as string[] }));
vi.mock('$lib/utils/pick-local-paths', () => ({
  pickLocalPaths: (kind: string) => { picked.kinds.push(kind); return Promise.resolve({ ok: true, paths: picked.paths }); }
}));
const dropped = vi.hoisted(() => [] as string[]);
vi.mock('$lib/utils/drop-upload', async (importOriginal) => ({
  ...await importOriginal<typeof import('$lib/utils/drop-upload')>(),
  uploadDropped: (_: unknown, targetDir: string) => { dropped.push(targetDir); return Promise.resolve({ ok: true, entry: {} }); }
}));
vi.mock('$lib/stores/notifications.svelte', () => ({ notificationStore: { showToast: vi.fn(), toasts: [] } }));
vi.mock('$lib/stores/browser-open', () => ({ openPage: vi.fn() }));

import { mount, unmount, tick } from 'svelte';
import { SvelteMap } from 'svelte/reactivity';
import FileTree from './FileTree.svelte';
import FileTreeNode from './FileTreeNode.svelte';
import { fileTreeStore, type FileTreeEntry } from '$lib/stores/filetree.svelte';
import { serveStore } from '$lib/stores/serve.svelte';
import { uiActionsStore } from '$lib/stores/ui-actions.svelte';
import { ObjectRowActions } from './object-row-actions.svelte';

const SM = 'sm-1';
const ROOT = '/home/user/project';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

function emit(type: string, payload: unknown) {
  handlers.get(type)?.forEach((h) => h(payload));
}

function sends(type: string): Array<Record<string, unknown>> {
  return mockSend.mock.calls.filter(([t]) => t === type).map(([, p]) => p as Record<string, unknown>);
}

/** Answer the most recent filetree:list request. */
function answerLastList(opts: { entries?: FileTreeEntry[]; error?: string | null }) {
  const req = sends('filetree:list').at(-1)!;
  emit('filetree:listResult', {
    correlationId: req.correlationId,
    sessionManagerId: req.sessionManagerId,
    path: req.path,
    entries: opts.entries ?? [],
    truncated: false,
    error: opts.error ?? null
  });
}

async function settle() {
  for (let i = 0; i < 5; i++) { await tick(); await Promise.resolve(); }
}

function mountInto(component: unknown, props: Record<string, unknown>) {
  host = document.createElement('div');
  document.body.appendChild(host);
  // Set on the props given, not on a copy: a test passes a getter that must stay live.
  if (component === FileTreeNode) props.actions = new ObjectRowActions(() => SM);
  mounted = mount(component as never, { target: host, props }) as Record<string, unknown>;
}

beforeEach(() => {
  handlers.clear();
  mockSend.mockClear();
  fileTreeStore.cleanup();
  fileTreeStore.initialize();
});

afterEach(async () => {
  if (mounted) { await unmount(mounted); mounted = null; }
  host?.remove();
  host = null;
  fileTreeStore.cleanup();
  // A folder's menu asks the host what it can serve; each test starts from its own answer.
  serveAnswers.clear();
  serveStore.invalidate(SM, `${ROOT}/src`);
  actionAnswers.clear();
  actionCalls.length = 0;
  uiActionsStore.reset();
  connection.kind = undefined;
  opened.length = 0;
  dropped.length = 0;
  picked.paths = [];
  picked.kinds.length = 0;
});

const fileA: FileTreeEntry = { name: 'a.txt', path: `${ROOT}/a.txt`, kind: 'file', size: 1, mtime: '' };

describe('FileTree root listing failures', () => {
  it('a root listing lost to a disconnect shows the error and a Retry, and does not watch', async () => {
    mountInto(FileTree, { sessionManagerId: SM, rootPath: ROOT });
    await settle();
    expect(sends('filetree:list')).toHaveLength(1);

    emit('sm:disconnected', { sessionManagerId: SM });
    await settle();

    const alert = host!.querySelector('[role="alert"]');
    expect(alert?.textContent).toContain('session disconnected');
    expect(host!.querySelector('[data-testid="filetree-root-retry"]')).toBeTruthy();
    expect(host!.textContent).not.toContain('Loading');
    // A directory that never listed is not watched, and the failure is not retried in a loop.
    expect(sends('filetree:watch')).toHaveLength(0);
    expect(sends('filetree:list')).toHaveLength(1);

    // Retry lists again; a successful answer renders the tree and starts the watch.
    (host!.querySelector('[data-testid="filetree-root-retry"]') as HTMLButtonElement).click();
    await settle();
    expect(sends('filetree:list')).toHaveLength(2);
    answerLastList({ entries: [fileA] });
    await settle();

    expect(host!.textContent).toContain('a.txt');
    expect(host!.querySelector('[data-testid="filetree-root-retry"]')).toBeNull();
    expect(sends('filetree:watch')).toHaveLength(1);
  });

  it('an error reply for the root shows its message with a Retry', async () => {
    mountInto(FileTree, { sessionManagerId: SM, rootPath: ROOT });
    await settle();
    answerLastList({ error: 'Access denied' });
    await settle();

    expect(host!.querySelector('[role="alert"]')?.textContent).toContain('Access denied');
    expect(host!.querySelector('[data-testid="filetree-root-retry"]')).toBeTruthy();
    expect(sends('filetree:watch')).toHaveLength(0);
    expect(sends('filetree:list')).toHaveLength(1);
  });
});

describe('FileTree root listing refused', () => {
  it('shows the error and a Retry though an error reply carries no path', async () => {
    mountInto(FileTree, { sessionManagerId: SM, rootPath: ROOT });
    await settle();
    // Exactly what FileTreeMessageHandler.SendError sends.
    emit('filetree:listResult', {
      correlationId: sends('filetree:list').at(-1)!.correlationId, sessionManagerId: SM, error: 'No session bridge available'
    });
    await settle();
    expect(host!.querySelector('[role="alert"]')?.textContent).toContain('No session bridge available');
    expect(host!.querySelector('[data-testid="filetree-root-retry"]')).toBeTruthy();
  });
});

describe('FileTree root listing cancelled by another view', () => {
  it('asks again when a view watching the same folder closes while this tree is still loading it', async () => {
    // A Git panel on the same repository.
    fileTreeStore.watch(SM, ROOT);
    mountInto(FileTree, { sessionManagerId: SM, rootPath: ROOT });
    await settle();
    const before = sends('filetree:list').length;

    fileTreeStore.unwatch(SM, ROOT);
    await settle();
    expect(sends('filetree:list')).toHaveLength(before + 1);
    answerLastList({ entries: [fileA] });
    await settle();
    expect(host!.textContent).toContain('a.txt');
  });
});

describe('FileTreeNode torn down while the page has more to draw', () => {
  const dirOf = (name: string): FileTreeEntry => ({ name, path: `${ROOT}/${name}`, kind: 'dir', size: 0, mtime: '' });
  const fileIn = (dir: string, name: string): FileTreeEntry => ({ name, path: `${ROOT}/${dir}/${name}`, kind: 'file', size: 1, mtime: '' });

  // A terminal opened beside the tree redraws the desktop: the old tree goes while the new one is still to be drawn. The
  // cleanup of a folder's row forced that drawing inside the teardown, where no row can be made, and the window ended.
  for (const listed of [true, false]) {
    it(`leaves the rest of the page to be drawn after it (${listed ? 'an open folder' : 'a folder still loading'})`, async () => {
      // A row whose folder changes to one that is already listed: new rows to draw, not drawn yet.
      const shown = new SvelteMap([['row', dirOf('empty')]]);
      mountInto(FileTreeNode, { sessionManagerId: SM, get entry() { return shown.get('row')!; }, level: 0 });
      await settle();
      (host!.querySelector('.row') as HTMLButtonElement).click();
      await settle();
      answerLastList({ entries: [] });
      await settle();
      void fileTreeStore.list(SM, `${ROOT}/docs`);
      answerLastList({ entries: [fileIn('docs', 'guide.md')] });
      await settle();

      const going = document.createElement('div');
      document.body.appendChild(going);
      const old = mount(FileTreeNode as never, { target: going, props: { sessionManagerId: SM, entry: dirOf('src'), level: 0, actions: new ObjectRowActions(() => SM) } });
      await settle();
      (going.querySelector('.row') as HTMLButtonElement).click();
      await settle();
      if (listed) { answerLastList({ entries: [fileIn('src', 'main.ts')] }); await settle(); }

      shown.set('row', dirOf('docs'));
      expect(() => void unmount(old)).not.toThrow();
      await settle();
      going.remove();

      expect(host!.textContent).toContain('guide.md');
      expect(fileTreeStore.isWatched(SM, `${ROOT}/src`)).toBe(false);
      expect(fileTreeStore.getEntries(SM, `${ROOT}/src`)).toBeUndefined();
    });
  }

  it('an open folder that is deleted on the host leaves the tree, and the new listing stays', async () => {
    mountInto(FileTree, { sessionManagerId: SM, rootPath: ROOT });
    await settle();
    answerLastList({ entries: [dirOf('src'), fileA] });
    await settle();
    (host!.querySelector('.node .row') as HTMLButtonElement).click();
    await settle();
    answerLastList({ entries: [fileIn('src', 'main.ts')] });
    await settle();
    expect(host!.textContent).toContain('main.ts');

    void fileTreeStore.list(SM, ROOT);
    answerLastList({ entries: [fileA] });
    await settle();
    expect(host!.textContent).not.toContain('src');
    expect(fileTreeStore.getEntries(SM, ROOT)).toEqual([fileA]);
    expect(fileTreeStore.isWatched(SM, `${ROOT}/src`)).toBe(false);
  });
});

describe('FileTreeNode expand failures', () => {
  const dir: FileTreeEntry = { name: 'src', path: `${ROOT}/src`, kind: 'dir', size: 0, mtime: '' };

  it('a failed expand shows the error with a Retry and does not watch the directory', async () => {
    mountInto(FileTreeNode, { sessionManagerId: SM, entry: dir, level: 0 });
    await settle();
    (host!.querySelector('.row') as HTMLButtonElement).click();
    await settle();
    expect(sends('filetree:list')).toHaveLength(1);

    answerLastList({ error: 'Permission denied' });
    await settle();

    expect(host!.querySelector('[role="alert"]')?.textContent).toContain('Permission denied');
    expect(host!.querySelector('[data-testid="filetree-node-retry"]')).toBeTruthy();
    expect(sends('filetree:watch')).toHaveLength(0);

    (host!.querySelector('[data-testid="filetree-node-retry"]') as HTMLButtonElement).click();
    await settle();
    expect(sends('filetree:list')).toHaveLength(2);
    answerLastList({ entries: [{ ...fileA, path: `${ROOT}/src/a.txt` }] });
    await settle();

    expect(host!.textContent).toContain('a.txt');
    expect(host!.querySelector('[data-testid="filetree-node-retry"]')).toBeNull();
    expect(sends('filetree:watch')).toHaveLength(1);
  });

  it('an expand that times out shows the error instead of an empty open folder', async () => {
    vi.useFakeTimers();
    try {
      mountInto(FileTreeNode, { sessionManagerId: SM, entry: dir, level: 0 });
      await settle();
      (host!.querySelector('.row') as HTMLButtonElement).click();
      await settle();
      vi.advanceTimersByTime(15_000);
      await settle();

      expect(host!.querySelector('[role="alert"]')?.textContent).toContain('timed out');
      expect(host!.querySelector('[data-testid="filetree-node-retry"]')).toBeTruthy();
      expect(sends('filetree:watch')).toHaveLength(0);
    } finally {
      vi.useRealTimers();
    }
  });
});

describe('FileTreeNode folder menu', () => {
  const dir: FileTreeEntry = { name: 'src', path: `${ROOT}/src`, kind: 'dir', size: 0, mtime: '' };

  it('right-clicking a folder offers Download folder, which asks for that folder from that session', async () => {
    mountInto(FileTreeNode, { sessionManagerId: SM, entry: dir, level: 0 });
    await settle();
    host!.querySelector('.row')!.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: 10, clientY: 10 }));
    await settle();

    const item = document.querySelector('[data-testid="filetree-download-folder"]') as HTMLButtonElement | null;
    expect(item?.textContent).toContain('Download folder');
    item!.click();
    await settle();

    expect(sends('transfer:downloadTree')).toEqual([
      expect.objectContaining({ path: `${ROOT}/src`, sessionManagerId: SM })
    ]);
    expect(document.querySelector('[data-testid="filetree-download-folder"]')).toBeNull();
  });

  it('a web-app folder offers Serve ▸, which lists the commands its host found and the command each runs', async () => {
    serveAnswers.set(`${ROOT}/src`, {
      path: `${ROOT}/src`, directory: `${ROOT}/src`, isDirectory: true, static: null, notes: [],
      commands: [{ id: 'package.json:dev', label: 'dev', source: 'package.json', command: 'pnpm', args: ['dev'],
        display: 'pnpm dev', title: 'pnpm dev · src', serveLike: true, running: null }]
    });
    mountInto(FileTreeNode, { sessionManagerId: SM, entry: dir, level: 0 });
    await settle();
    host!.querySelector('.row')!.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: 10, clientY: 10 }));
    await settle();

    const serve = document.querySelector('[data-testid="filetree-serve"]') as HTMLButtonElement | null;
    expect(serve?.textContent).toContain('Serve ▸');
    serve!.click();
    await settle();

    expect(document.querySelector('[data-testid="filetree-download-folder"]')).toBeNull();
    const items = [...document.querySelectorAll('.context-menu[aria-label="Serve"] .context-menu-item')].map((b) => b.textContent?.trim());
    expect(items).toEqual(['dev  —  pnpm dev']);
  });

  it('a folder the host cannot serve has no Serve ▸', async () => {
    mountInto(FileTreeNode, { sessionManagerId: SM, entry: dir, level: 0 });
    await settle();
    host!.querySelector('.row')!.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: 10, clientY: 10 }));
    await settle();
    expect(document.querySelector('[data-testid="filetree-download-folder"]')).not.toBeNull();
    expect(document.querySelector('[data-testid="filetree-serve"]')).toBeNull();
  });

  it('a page file offers Serve ▸ from its own menu, which lists the static server its host found', async () => {
    const page: FileTreeEntry = { name: 'index.html', path: `${ROOT}/index.html`, kind: 'file', size: 10, mtime: '' };
    serveStore.invalidate(SM, page.path);
    serveAnswers.set(page.path, {
      path: page.path, directory: ROOT, isDirectory: false, notes: [], commands: [],
      static: { id: 'static', label: 'static', command: 'python3', args: ['-m', 'http.server', '8123'], display: 'python3 -m http.server 8123',
        title: 'Static server', port: 8123, url: 'http://127.0.0.1:8123/index.html', running: null }
    });
    mountInto(FileTreeNode, { sessionManagerId: SM, entry: page, level: 0 });
    await settle();
    const row = host!.querySelector('.row') as HTMLButtonElement;
    expect(row.disabled).toBe(false);
    row.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: 10, clientY: 10 }));
    await settle();

    expect(document.querySelector('.context-menu[aria-label="File actions"]')).not.toBeNull();
    expect(document.querySelector('[data-testid="filetree-download-folder"]')).toBeNull();
    const serve = document.querySelector('[data-testid="filetree-serve"]') as HTMLButtonElement | null;
    expect(serve?.textContent).toContain('Serve ▸');
    serve!.click();
    await settle();
    expect(document.querySelector('.context-menu[aria-label="Serve"]')).not.toBeNull();
  });

  it('a folder\'s menu gains the actions its host says apply there, after the window\'s own items, and runs one there', async () => {
    actionAnswers.set(`${ROOT}/src`, [
      { id: 'lint', title: 'Lint here', description: 'Run the linter', targets: ['folder'], when: 'any', source: 'terminal',
        ownerName: 'claude', applicable: true },
      { id: 'rm-wt', title: 'Remove this worktree', targets: ['folder'], when: 'worktree', source: 'bundled', applicable: false },
      { id: 'pal', title: 'Palette only', targets: ['palette'], when: 'any', source: 'installed' }
    ]);
    // The host's list, as it arrives when the host links: what makes a folder worth asking about.
    uiActionsStore.changed({ sessionManagerId: SM, daemonInstanceId: 'd1', actions: actionAnswers.get(`${ROOT}/src`) });
    mountInto(FileTreeNode, { sessionManagerId: SM, entry: dir, level: 0 });
    await settle();
    host!.querySelector('.row')!.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: 10, clientY: 10 }));
    await settle();

    expect(actionCalls).toEqual([['action:list', { sessionManagerId: SM, target: 'folder', path: `${ROOT}/src` }]]);
    const labels = [...document.querySelectorAll('.context-menu[aria-label="Folder actions"] .context-menu-item')].map((b) => b.textContent?.trim());
    expect(labels).toEqual(['Download folder', 'Lint here']);
    const lint = document.querySelector('[data-testid="ui-action-item"]') as HTMLButtonElement;
    expect(lint.title).toBe('Run the linter — from claude');
    expect(lint.classList.contains('separated')).toBe(true);
    lint.click();
    await settle();
    expect(actionCalls.at(-1)).toEqual(['action:run', { sessionManagerId: SM, id: 'lint', context: { path: `${ROOT}/src`, desktopId: 'd1' } }]);
  });

  it('a file\'s menu asks for no actions', async () => {
    uiActionsStore.changed({ sessionManagerId: SM, daemonInstanceId: 'd1', actions: [
      { id: 'lint', title: 'Lint here', targets: ['folder'], when: 'any', source: 'installed' }
    ] });
    mountInto(FileTreeNode, { sessionManagerId: SM, entry: fileA, level: 0 });
    await settle();
    host!.querySelector('.row')!.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: 10, clientY: 10 }));
    await settle();
    expect(actionCalls).toEqual([]);
    expect(document.querySelector('[data-testid="ui-action-item"]')).toBeNull();
  });

  it('Enter on a focused file row opens its menu at the row ', async () => {
    mountInto(FileTreeNode, { sessionManagerId: SM, entry: fileA, level: 0 });
    await settle();
    const row = host!.querySelector('.row') as HTMLButtonElement;
    row.focus();
    expect(document.activeElement).toBe(row);
    // A keyboard activation is a click with no pointer position.
    row.click();
    await settle();
    const item = document.querySelector('[data-testid="filetree-download-file"]') as HTMLButtonElement | null;
    expect(item?.textContent).toContain('Download file');
    expect(document.querySelector('[data-testid="filetree-serve"]')).toBeNull();
    item!.click();
    await settle();
    expect(sends('transfer:download')).toEqual([expect.objectContaining({ path: fileA.path, sessionManagerId: SM })]);
  });
});

describe('What a row does on its host', () => {
  const dir: FileTreeEntry = { name: 'src', path: `${ROOT}/src`, kind: 'dir', size: 0, mtime: '' };

  async function openMenuOf(entry: FileTreeEntry) {
    mountInto(FileTreeNode, { sessionManagerId: SM, entry });
    await settle();
    host!.querySelector('.row')!.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: 10, clientY: 10 }));
    await settle();
  }

  function menuItem(id: string): HTMLButtonElement | null {
    return document.querySelector(`[data-testid="${id}"]`);
  }

  it.each(['view', 'edit'] as const)('a file\'s %s opens that file for the process of the tree\'s session', async (how) => {
    await openMenuOf(fileA);
    menuItem(`filetree-${how}`)!.click();
    await settle();
    expect(opened).toEqual([[how, fileA.path, { ownerProcessId: 'p1', fromViewer: false }]]);
    expect(menuItem(`filetree-${how}`)).toBeNull();
  });

  it.each(['files', 'folder'] as const)('Upload %s on a remote folder sends what was picked into that folder', async (what) => {
    connection.kind = 'ssh';
    picked.paths = ['C:\\pictures\\mug.png'];
    await openMenuOf(dir);
    menuItem(`filetree-upload-${what}`)!.click();
    await settle();
    expect(picked.kinds).toEqual([what === 'files' ? 'files' : 'folders']);
    expect(sends('transfer:uploadTree')).toEqual([
      expect.objectContaining({ localPaths: picked.paths, targetDir: dir.path, sessionManagerId: SM })
    ]);
  });

  it('a folder on this computer offers no upload', async () => {
    connection.kind = 'local';
    await openMenuOf(dir);
    expect(menuItem('filetree-download-folder')).not.toBeNull();
    expect(menuItem('filetree-upload-files')).toBeNull();
  });

  /** A drag event that carries files, as the browser makes one. */
  function drag(type: string, at: Element, types = ['Files']): Event {
    const event = new Event(type, { bubbles: true, cancelable: true });
    const file = new File(['x'], 'mug.png');
    Object.defineProperty(event, 'dataTransfer', { value: {
      types, files: [file], dropEffect: 'none',
      items: [{ kind: 'file', getAsFile: () => file, webkitGetAsEntry: () => null }]
    } });
    at.dispatchEvent(event);
    return event;
  }

  it('files dropped on a folder go into it, on a file beside it, and elsewhere into the folder the tree shows', async () => {
    connection.kind = 'ssh';
    mountInto(FileTree, { sessionManagerId: SM, rootPath: ROOT });
    await settle();
    answerLastList({ entries: [dir, { ...fileA, path: `${ROOT}/a.txt` }] });
    await settle();
    const tree = host!.querySelector('.filetree')!;
    const [folderRow, fileRow] = [...host!.querySelectorAll('.row')];

    drag('dragover', folderRow);
    await settle();
    expect(folderRow.classList.contains('drop-into')).toBe(true);
    expect(tree.classList.contains('drop-into')).toBe(false);

    for (const at of [folderRow, fileRow, tree]) {
      expect(drag('drop', at).defaultPrevented).toBe(true);
      await settle();
    }
    expect(dropped).toEqual([dir.path, ROOT, ROOT]);
    expect(folderRow.classList.contains('drop-into')).toBe(false);
  });

  it('something dragged that is not a file is left alone', async () => {
    connection.kind = 'ssh';
    mountInto(FileTree, { sessionManagerId: SM, rootPath: ROOT });
    await settle();
    expect(drag('drop', host!.querySelector('.filetree')!, ['text/plain']).defaultPrevented).toBe(false);
    expect(dropped).toEqual([]);
  });
});

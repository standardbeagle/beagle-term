// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL editor; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const { handlers, mockSend, mockLoadProfiles, store } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn(),
  mockLoadProfiles: vi.fn(async () => {}),
  /** What the mocked store answers; set before `open()` (it is not reactive). */
  store: {
    profiles: [] as Array<Record<string, unknown>>,
    createProfile: vi.fn(),
    updateProfile: vi.fn(),
    deleteProfile: vi.fn()
  }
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
vi.mock('$lib/stores/session.svelte', () => ({
  sessionStore: {
    get profiles() { return store.profiles; },
    get profilesByKind() {
      const byKind: Record<string, unknown[]> = {};
      for (const p of store.profiles) (byKind[p.transportKind as string] ??= []).push(p);
      return byKind;
    },
    loadProfiles: (...a: unknown[]) => mockLoadProfiles(...(a as [])),
    createProfile: (...a: unknown[]) => store.createProfile(...a),
    updateProfile: (...a: unknown[]) => store.updateProfile(...a),
    deleteProfile: (...a: unknown[]) => store.deleteProfile(...a),
    detectWslDistros: vi.fn(async () => []),
    detectWsl: vi.fn(async () => ({ distros: [], message: null })),
    detectDockerContainers: vi.fn(async () => [])
  }
}));

import { mount, unmount, tick } from 'svelte';
import ConnectionEditor from './ConnectionEditor.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

function deliver(type: string, payload: unknown) {
  for (const h of [...(handlers.get(type) ?? [])]) h(payload);
}

async function settle() {
  for (let i = 0; i < 4; i++) { await tick(); await Promise.resolve(); }
}

function importButton(): HTMLButtonElement {
  return [...host!.querySelectorAll('button')].find((b) =>
    /Import SSH|Importing/.test(b.textContent ?? '')) as HTMLButtonElement;
}

function importRequestId(): string {
  const call = mockSend.mock.calls.findLast(([type]) => type === 'profile:import-ssh');
  return (call![1] as { correlationId: string }).correlationId;
}

async function open() {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(ConnectionEditor as never, { target: host, props: { onClose: vi.fn() } }) as Record<string, unknown>;
  await settle();
}

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
  handlers.clear();
  mockSend.mockClear();
  mockLoadProfiles.mockClear();
  store.profiles = [];
  store.createProfile.mockReset();
  store.updateProfile.mockReset();
  store.deleteProfile.mockReset();
  vi.useRealTimers();
});

describe('ConnectionEditor keyboard', () => {
  it('opened over a terminal being typed in, it has the keyboard, and Escape closes it', async () => {
    const terminal = document.body.appendChild(document.createElement('textarea'));
    terminal.focus();
    const onClose = vi.fn();
    host = document.body.appendChild(document.createElement('div'));
    mounted = mount(ConnectionEditor as never, { target: host, props: { onClose } } as never) as Record<string, unknown>;
    await settle();
    expect(host.contains(document.activeElement)).toBe(true);

    document.activeElement!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
    expect(onClose).toHaveBeenCalled();
    terminal.remove();
  });

  it('keeps the keyboard while an import runs, though its button is disabled', async () => {
    await open();
    importButton().focus();
    importButton().click();
    await settle();
    expect(importButton().disabled).toBe(true);
    expect(document.activeElement?.getAttribute('role')).toBe('dialog');
  });
});

describe('ConnectionEditor SSH import', () => {
  it('stays "Importing..." until the import actually answers, however long that takes', async () => {
    vi.useFakeTimers();
    await open();
    importButton().click();
    await settle();
    expect(importButton().textContent).toContain('Importing...');
    expect(importButton().disabled).toBe(true);

    // Well past the old fixed 2s timer, with progress ticks keeping the request alive.
    for (let i = 0; i < 3; i++) {
      await vi.advanceTimersByTimeAsync(2_000);
      deliver('rpc:progress', { correlationId: importRequestId() });
    }
    await settle();
    expect(importButton().textContent).toContain('Importing...');

    deliver('profile:list:result', { correlationId: importRequestId(), profiles: [] });
    await settle();
    expect(importButton().textContent).toContain('Import SSH');
    expect(importButton().disabled).toBe(false);
    expect(mockLoadProfiles).toHaveBeenCalledTimes(1);
    expect(host!.querySelector('.import-error')).toBeNull();
  });

  it('shows the failure and re-enables the button when the import fails', async () => {
    await open();
    importButton().click();
    await settle();

    deliver('profile:error', { correlationId: importRequestId(), error: 'cannot read ~/.ssh/config' });
    await settle();

    expect(importButton().textContent).toContain('Import SSH');
    expect(importButton().disabled).toBe(false);
    expect(host!.querySelector('.import-error')?.textContent).toContain('cannot read ~/.ssh/config');
    expect(mockLoadProfiles).not.toHaveBeenCalled();
  });

  it('clears a previous failure when the import is retried', async () => {
    await open();
    importButton().click();
    await settle();
    deliver('profile:error', { correlationId: importRequestId(), error: 'boom' });
    await settle();
    expect(host!.querySelector('.import-error')).not.toBeNull();

    importButton().click();
    await settle();
    expect(host!.querySelector('.import-error')).toBeNull();
  });
});

function button(label: RegExp): HTMLButtonElement | undefined {
  return [...host!.querySelectorAll('button')].find((b) => label.test(b.textContent ?? '')) as
    HTMLButtonElement | undefined;
}

function input(id: string): HTMLInputElement {
  return host!.querySelector(`#${id}`) as HTMLInputElement;
}

async function type(id: string, value: string) {
  const el = input(id);
  el.value = value;
  el.dispatchEvent(new Event('input', { bubbles: true }));
  await settle();
}

async function fillNewSshProfile() {
  button(/\+ Add/)!.click();
  await settle();
  await type('ce-name', 'Build box');
  await type('ce-hostname', 'build.example.test');
}

function result(): HTMLElement | null {
  return host!.querySelector('.test-result:not(.import-error)');
}

function deferred<T>() {
  let resolve!: (v: T) => void;
  const promise = new Promise<T>((r) => { resolve = r; });
  return { promise, resolve };
}

describe('ConnectionEditor save', () => {
  it('a refused save keeps every field as typed, still dirty, with the reason in the form', async () => {
    store.createProfile.mockResolvedValue({
      ok: false,
      error: { code: 'backend', message: 'The request failed on the backend (SqliteException). See the diagnostic log for details.' }
    });
    await open();
    await fillNewSshProfile();

    button(/^Save$/)!.click();
    await settle();

    expect(result()?.getAttribute('role')).toBe('alert');
    expect(result()?.textContent).toContain('Not saved:');
    expect(result()?.textContent).toContain('SqliteException');
    expect(result()?.textContent).not.toContain('Saved');
    expect(input('ce-name').value).toBe('Build box');
    expect(input('ce-hostname').value).toBe('build.example.test');
    // Still dirty: Cancel can discard the edits and Save can try again.
    expect(button(/^Cancel$/)!.disabled).toBe(false);
    expect(button(/^Save$/)!.disabled).toBe(false);
  });

  it('shows "Saving..." until the backend answers, and "Saved" only once it confirms', async () => {
    const reply = deferred<unknown>();
    store.createProfile.mockReturnValue(reply.promise);
    await open();
    await fillNewSshProfile();

    button(/^Save$/)!.click();
    await settle();
    expect(button(/Saving/)?.disabled).toBe(true);
    expect(result()).toBeNull();

    const created = { id: 'p-new', name: 'Build box', transportKind: 'ssh', hostname: 'build.example.test', sortOrder: 0 };
    store.profiles = [created];
    reply.resolve({ ok: true, value: created });
    await settle();

    expect(result()?.textContent).toContain('Saved');
    expect(store.createProfile).toHaveBeenCalledWith(
      expect.objectContaining({ name: 'Build box', hostname: 'build.example.test', transportKind: 'ssh' }),
      expect.objectContaining({ signal: expect.any(AbortSignal) }));
    // Never sends the import-only provenance field.
    expect(store.createProfile.mock.calls[0][0]).not.toHaveProperty('sshConfigHost');

    // The created profile is now the one being edited: the next save updates it.
    store.updateProfile.mockResolvedValue({ ok: true, value: { ...created, name: 'Renamed' } });
    await type('ce-name', 'Renamed');
    button(/^Save$/)!.click();
    await settle();
    expect(store.updateProfile).toHaveBeenCalledWith('p-new', expect.objectContaining({ name: 'Renamed' }), expect.anything());
    expect(store.createProfile).toHaveBeenCalledTimes(1);
  });

  it('a Mosh profile has the fields of the SSH sign-in it starts with', async () => {
    store.profiles = [{ id: 'p-m', name: 'Build box', transportKind: 'mosh', hostname: 'build.example.test', port: 22, authMethod: 'agent', sortOrder: 0 }];
    store.updateProfile.mockReturnValue(new Promise(() => {}));
    await open();

    expect(host!.querySelector('[data-testid="mosh-about"]')?.textContent).toContain('UDP');
    await type('ce-hostname', 'other.example.test');
    button(/^Save$/)!.click();
    await settle();
    expect(store.updateProfile).toHaveBeenCalledWith('p-m',
      expect.objectContaining({ transportKind: 'mosh', hostname: 'other.example.test', port: 22, authMethod: 'agent' }), expect.anything());
  });

  it('closing the editor under a pending save shows nothing and abandons it', async () => {
    let signal: AbortSignal | undefined;
    store.createProfile.mockImplementation((_p: unknown, opts: { signal: AbortSignal }) => {
      signal = opts.signal;
      return new Promise(() => {});
    });
    await open();
    await fillNewSshProfile();
    button(/^Save$/)!.click();
    await settle();

    unmount(mounted!);
    mounted = null;
    expect(signal?.aborted).toBe(true);
  });

  it('requires a hostname, the same rule the backend applies — an alias goes in that field', async () => {
    await open();
    button(/\+ Add/)!.click();
    await settle();
    await type('ce-name', 'Alias only');

    button(/^Save$/)!.click();
    await settle();
    expect(result()?.textContent).toContain('Hostname is required');
    expect(store.createProfile).not.toHaveBeenCalled();
    // There is no editable SSH Config Host field to fill instead.
    expect(input('ce-sshhost')).toBeNull();
  });
});

describe('ConnectionEditor checks', () => {
  it('names the field check for what it is, and never claims a connection worked', async () => {
    await open();
    await fillNewSshProfile();
    expect(button(/^Test$/)).toBeUndefined();

    button(/Check fields/)!.click();
    await settle();
    expect(result()?.textContent).toContain('not tested');
    expect(result()?.textContent).not.toContain('Configuration valid');
  });

  it('does not offer Docker for a new profile', async () => {
    await open();
    button(/\+ Add/)!.click();
    await settle();
    const options = [...host!.querySelectorAll<HTMLOptionElement>('#ce-kind option')].map((o) => o.value);
    expect(options).toEqual(['ssh', 'mosh', 'wsl', 'psremote']);
  });

  it('an existing Docker profile says why it cannot connect', async () => {
    store.profiles = [{ id: 'p-d', name: 'box', transportKind: 'docker', container: 'box', sortOrder: 0 }];
    await open();
    expect(host!.querySelector('.docker-notice')?.textContent).toContain('cannot be opened yet');
    const kind = host!.querySelector<HTMLOptionElement>('#ce-kind option[value="docker"]');
    expect(kind?.disabled).toBe(true);
  });
});

describe('ConnectionEditor imported profiles', () => {
  it('a name too long for the list can be read in full on its row', async () => {
    const name = 'staging-database-replica-with-a-long-name';
    store.profiles = [{ id: 'p-long', name, transportKind: 'ssh', hostname: '10.20.30.40', sortOrder: 0 }];
    await open();

    expect(host!.querySelector('.profile-list-item')?.getAttribute('title')).toBe(name);
  });

  it('shows an imported profile read-only, with where to change it, and offers no Save or Delete', async () => {
    store.profiles = [{
      id: 'p-imp', name: 'box', transportKind: 'ssh', hostname: '10.20.30.40', sshConfigHost: 'box', sortOrder: 0
    }];
    await open();

    expect(host!.querySelector('.imported-notice')?.textContent).toContain('~/.ssh/config');
    expect(input('ce-sshhost').value).toBe('box');
    expect(input('ce-sshhost').readOnly).toBe(true);
    expect((host!.querySelector('fieldset.form-grid') as HTMLFieldSetElement).disabled).toBe(true);
    expect(button(/^Save$/)).toBeUndefined();
    expect(button(/Delete/)).toBeUndefined();
  });
});

describe('ConnectionEditor delete', () => {
  it('a refused delete keeps the profile selected and says why', async () => {
    store.profiles = [{ id: 'p-1', name: 'Build box', transportKind: 'ssh', hostname: 'build', sortOrder: 0 }];
    store.deleteProfile.mockResolvedValue({ ok: false, error: { code: 'timeout', message: 'profile:delete: no reply' } });
    await open();

    button(/Delete/)!.click();
    await settle();
    button(/Confirm Delete/)!.click();
    await settle();

    expect(store.deleteProfile).toHaveBeenCalledWith('p-1', expect.anything());
    expect(result()?.textContent).toContain('Not deleted:');
    expect(input('ce-name').value).toBe('Build box');
  });
});

describe('ConnectionEditor: another connection chosen while one is being saved', () => {
  const other = { id: 'b', name: 'other', transportKind: 'ssh', hostname: 'other.example', port: 22, username: 'me', authMethod: 'agent' };
  const button = (text: string) => [...host!.querySelectorAll('button')].find((b) => b.textContent?.trim() === text) as HTMLButtonElement;
  const nameField = () => [...host!.querySelectorAll<HTMLInputElement>('.edit-panel input')].find((i) => i.value === 'other' || i.value === 'edited')!;
  function type(input: HTMLInputElement, value: string) {
    input.value = value;
    input.dispatchEvent(new Event('input', { bubbles: true }));
  }

  /** A new connection's Save is out; the user goes to `other`, then the answer comes. */
  async function saveNewThenChooseOther(answer: unknown) {
    store.profiles = [other];
    let reply!: (v: unknown) => void;
    store.createProfile.mockImplementation(() => new Promise((r) => { reply = r; }));
    host = document.body.appendChild(document.createElement('div'));
    mounted = mount(ConnectionEditor as never, {
      target: host, props: { onClose: vi.fn(), draft: { name: 'fresh', transportKind: 'ssh', hostname: 'fresh.example' } }
    } as never) as Record<string, unknown>;
    await settle();
    button('Save').click();
    await settle();
    expect(store.createProfile).toHaveBeenCalledTimes(1);
    host.querySelector<HTMLButtonElement>('.profile-list-item')!.click();
    await settle();
    reply(answer);
    await settle();
  }

  it('the next Save writes to the connection on screen, not over the new one', async () => {
    await saveNewThenChooseOther({ ok: true, value: { id: 'fresh-id' } });
    expect(host!.querySelector('.profile-list-item.selected')?.textContent).toContain('other');
    store.updateProfile.mockResolvedValue({ ok: true, value: other });
    type(nameField(), 'edited');
    await settle();
    button('Save').click();
    await settle();
    expect(store.updateProfile).toHaveBeenCalledTimes(1);
    expect(store.updateProfile.mock.calls[0][0]).toBe('b');
  });

  it('away and back to the connection being saved, it shows what was saved', async () => {
    const mine = { ...other, id: 'a', name: 'mine' };
    store.profiles = [mine, other];
    let reply!: (v: unknown) => void;
    store.updateProfile.mockImplementation(() => new Promise((r) => { reply = r; }));
    host = document.body.appendChild(document.createElement('div'));
    mounted = mount(ConnectionEditor as never, { target: host, props: { onClose: vi.fn() } } as never) as Record<string, unknown>;
    await settle();
    const row = (name: string) => [...host!.querySelectorAll<HTMLButtonElement>('.profile-list-item')].find((b) => b.textContent!.includes(name))!;
    const field = () => host!.querySelector<HTMLInputElement>('#ce-name')!;
    row('mine').click();
    await settle();
    type(field(), 'renamed');
    await settle();
    button('Save').click();
    await settle();
    row('other').click();
    await settle();
    row('mine').click();
    await settle();
    expect(field().value).toBe('mine');
    reply({ ok: true, value: { ...mine, name: 'renamed' } });
    await settle();
    expect(field().value).toBe('renamed');
  });

  it('a refusal names the connection it is about', async () => {
    await saveNewThenChooseOther({ ok: false, error: { code: 'error', message: 'the disk is full' } });
    expect(host!.querySelector('.edit-panel')?.textContent).toContain('fresh was not saved: the disk is full');
  });
});

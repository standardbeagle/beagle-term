// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL widget; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(),
  on: () => () => {},
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));

import { mount, unmount, tick } from 'svelte';
import GitHistoryWidget from './GitHistoryWidget.svelte';
import { HANG_MS } from '../../../test-setup/test-timeouts';

if (typeof globalThis.ResizeObserver === 'undefined') {
  globalThis.ResizeObserver = class { observe() {} unobserve() {} disconnect() {} } as unknown as typeof ResizeObserver;
}

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

afterEach(async () => {
  if (mounted) { await unmount(mounted); mounted = null; }
  host?.remove();
  host = null;
});

/** Bounded poll: a render that never comes fails the test with what it was waiting for. */
async function waitFor(cond: () => boolean, what: string, ms = HANG_MS) {
  const end = Date.now() + ms;
  while (!cond()) {
    if (Date.now() > end) throw new Error(`timed out waiting for ${what}`);
    await tick();
    await new Promise((r) => setTimeout(r, 5));
  }
}

const [A, B, C] = ['a', 'b', 'c'].map((x) => x.repeat(40));
interface Version { name: string; steps: string[][]; dropped: string[]; messages?: { hash: string; text: string }[] }

/** A host that keeps drafts as the real one does: an edit on an older state is refused. */
function fakeHost() {
  const state = { version: 0, at: 0, versions: [] as Version[] };
  let release: (() => void) | null = null;
  const h = {
    state,
    calls: [] as string[],
    failNext: false,
    /** Hold every answer until `go`. */
    hold() { const gate = new Promise<void>((r) => { release = r; }); h.gate = gate; },
    go() { h.gate = null; release?.(); },
    gate: null as Promise<void> | null,
    save(v: Version) { state.versions = [...state.versions.slice(0, state.at), v]; state.at = state.versions.length; state.version++; },
    draft: () => ({ version: state.version, at: state.at, versions: state.versions.map((v) => v.name), gone: 0 }),
    preview() {
      const now: Omit<Version, 'name'> = state.at ? state.versions[state.at - 1] : { steps: [[A], [B], [C]], dropped: [] };
      return {
        branch: 'feature', onto: 'main', mergeBase: '0'.repeat(40), newOnBase: 1, commitCount: 3, files: [], fileCount: 0,
        rows: [[A, 'Add filter'], [B, 'Sort list'], [C, 'Explain it']].map(([hash, subject]) => ({
          hash, subject, message: `${subject}\n\nWhy.`, author: 'A', outcome: now.dropped.includes(hash) ? 'dropped' : 'replayed', conflictFiles: [], branches: [], onRemote: false,
        })),
        steps: now.steps, messages: now.messages, draft: h.draft(),
      };
    },
    async call(method: string, p: Record<string, any>) {
      h.calls.push(method);
      await h.gate;
      if (h.failNext) { h.failNext = false; return { ok: false, error: { code: 'x', message: 'Git command failed' } }; }
      if (method === 'git:historyPreview') return { ok: true, value: h.preview() };
      const accepted = p.version === state.version;
      if (accepted && method === 'git:historyEdit') h.save({ name: p.name, steps: p.steps, dropped: p.dropped, messages: p.messages });
      else if (accepted) { state.at = p.at; state.version++; }
      return { ok: true, value: { accepted, draft: h.draft() } };
    },
  };
  return h;
}

function render(h: ReturnType<typeof fakeHost>) {
  host = document.createElement('div');
  document.body.appendChild(host);
  const props = $state({ data: h.preview() as Record<string, unknown>, client: { call: h.call }, onData: (d: Record<string, unknown>) => { props.data = d; } });
  mounted = mount(GitHistoryWidget as never, { target: host, props }) as Record<string, unknown>;
}

const after = () => [...host!.querySelectorAll<HTMLElement>('[data-side=after]')];
const subjects = () => after().map((r) => r.querySelector('.subject')!.textContent);
const settled = async () => {
  // The edit itself has to be on the page before its result can be waited for.
  await tick();
  await waitFor(() => !host!.textContent!.toLowerCase().includes('working it out'), 'the result');
};
const button = (name: string) => [...host!.querySelectorAll('button')].find((b) => b.textContent!.trim() === name)!;
const press = (key: string, extra: KeyboardEventInit = {}) =>
  document.activeElement!.dispatchEvent(new KeyboardEvent('keydown', { key, bubbles: true, cancelable: true, ...extra }));

describe('editing in GitHistoryWidget', () => {
  it('moves, folds and drops from the keyboard, and stays on the commit', async () => {
    const h = fakeHost();
    render(h);
    after()[0].focus();
    press('j', { altKey: true, code: 'KeyJ' });
    await tick(); await tick();
    expect(subjects()).toEqual(['Sort list', 'Explain it', 'Add filter']);
    expect((document.activeElement as HTMLElement).dataset.hash).toBe(C);
    press('f');
    await tick(); await tick();
    expect(subjects()).toEqual(['Sort list', 'Add filter']);
    expect((document.activeElement as HTMLElement).dataset.hash).toBe(A);
    press('k');
    await tick(); await tick();
    press('d');
    await settled();
    expect(subjects()).toEqual(['Add filter']);
    expect(host!.querySelector('h3')!.textContent).toBe('3 commits become 1 on top of main');
    expect(h.state.versions.at(-1)).toMatchObject({ steps: [[A, C]], dropped: [B] });
    expect(h.state.versions.map((v) => v.name)).toEqual(['Moved “Explain it” down', 'Folded “Explain it” into “Add filter”', 'Dropped “Sort list”']);
  });

  it('shows an edit before the host answers, and asks for one result for several edits', async () => {
    const h = fakeHost();
    render(h);
    h.hold();
    after()[0].focus();
    press('j', { altKey: true, code: 'KeyJ' });
    await tick(); await tick();
    press('j', { altKey: true, code: 'KeyJ' });
    await tick(); await tick();
    expect(subjects()).toEqual(['Sort list', 'Add filter', 'Explain it']);
    expect(after()[0].textContent).toContain('working it out');
    h.go();
    await settled();
    expect(h.calls).toEqual(['git:historyEdit', 'git:historyEdit', 'git:historyPreview']);
    expect(after()[0].textContent).toContain('no conflict');
  });

  it('goes back and forward, and to any version, without losing what was undone', async () => {
    const h = fakeHost();
    render(h);
    after()[2].click();
    await tick();
    button('Drop').click();
    await settled();
    expect(subjects()).toEqual(['Explain it', 'Sort list']);
    after()[0].focus();
    press('z', { ctrlKey: true });
    await settled();
    expect(subjects()).toHaveLength(3);
    press('Z', { ctrlKey: true, shiftKey: true });
    await settled();
    expect(subjects()).toHaveLength(2);
    button('As it is now').click();
    await settled();
    expect(subjects()).toHaveLength(3);
    expect(button('Redo').disabled).toBe(false);
  });

  it('puts a dropped commit back from the left side', async () => {
    const h = fakeHost();
    h.save({ name: 'x', steps: [[C], [A]], dropped: [B] });
    render(h);
    host!.querySelector<HTMLElement>(`[data-side=before][data-hash="${B}"]`)!.click();
    await tick();
    button('Put back').click();
    await settled();
    expect(subjects()).toEqual(['Sort list', 'Add filter', 'Explain it']);
  });

  it('shows the other window\'s draft when that was first, and puts mine on it only when asked', async () => {
    const h = fakeHost();
    render(h);
    h.save({ name: 'theirs', steps: [[A], [B]], dropped: [C] });
    after()[0].focus();
    press('j', { altKey: true, code: 'KeyJ' });
    await waitFor(() => host!.textContent!.includes('another window'), 'the notice');
    await settled();
    expect(subjects()).toEqual(['Sort list', 'Add filter']);
    expect(h.state.versions).toHaveLength(1);
    button('Use mine instead').click();
    await settled();
    expect(subjects()).toEqual(['Sort list', 'Explain it', 'Add filter']);
    expect(h.state.versions).toHaveLength(2);
    expect(host!.textContent).not.toContain('another window');
  });

  it('says so when an edit was not saved, and shows what the host has', async () => {
    const h = fakeHost();
    render(h);
    h.failNext = true;
    after()[0].focus();
    press('d');
    await waitFor(() => !!host!.querySelector('[role=alert]'), 'the error');
    await settled();
    expect(host!.textContent).toContain('Git command failed');
    expect(subjects()).toHaveLength(3);
  });

  const textarea = () => host!.querySelector('textarea');
  const type = (text: string) => { textarea()!.value = text; textarea()!.dispatchEvent(new Event('input', { bubbles: true })); };

  it('writes a new message, and leaves the letters to its text field', async () => {
    const h = fakeHost();
    render(h);
    after()[0].focus();
    press('r');
    await tick(); await tick();
    expect(document.activeElement).toBe(textarea());
    expect(textarea()!.value).toBe('Explain it\n\nWhy.');
    press('d');
    type('Explain the filter\n\nBecause.\n');
    press('Enter', { ctrlKey: true });
    await settled();
    expect(textarea()).toBeNull();
    expect(subjects()[0]).toBe('Explain the filter');
    expect(after()[0].textContent).toContain('new message');
    expect((document.activeElement as HTMLElement).dataset.hash).toBe(C);
    expect(h.state.versions).toMatchObject([{ name: 'New message for “Explain it”', messages: [{ hash: C, text: 'Explain the filter\n\nBecause.' }] }]);
  });

  it('keeps what is being written when another commit is chosen, and drops it only on Cancel', async () => {
    const h = fakeHost();
    render(h);
    after()[0].focus();
    press('r');
    await tick(); await tick();
    type('Half a mess');
    after()[1].click();
    press('r');
    await tick(); await tick();
    expect(textarea()!.value).toBe('Half a mess');
    press('Escape');
    await tick();
    expect(textarea()).toBeNull();
    expect(h.calls).toEqual([]);
  });

  it('offers a written message again when the host did not save it', async () => {
    const h = fakeHost();
    render(h);
    after()[0].focus();
    press('r');
    await tick(); await tick();
    type('Precious');
    h.failNext = true;
    press('Enter', { ctrlKey: true });
    await waitFor(() => !!button('Try again'), 'the offer');
    await settled();
    button('Try again').click();
    await settled();
    expect(subjects()[0]).toBe('Precious');
    expect(host!.querySelector('[role=alert]')).toBeNull();
  });

  it('folds with both messages, and into any commit that is chosen', async () => {
    const h = fakeHost();
    render(h);
    after()[0].focus();
    press('s');
    await settled();
    expect(h.state.versions.at(-1)).toMatchObject({ steps: [[A], [B, C]], messages: [{ hash: B, text: 'Sort list\n\nWhy.\n\nExplain it\n\nWhy.' }] });
    press('z', { ctrlKey: true });
    await settled();

    after()[0].focus();
    press('F', { shiftKey: true });
    await tick(); await tick();
    expect(host!.textContent).toContain('into which commit?');
    press('d');
    press('Enter');
    press('Escape');
    await tick(); await tick();
    expect(host!.textContent).not.toContain('into which commit?');
    expect(subjects()).toHaveLength(3);

    press('F', { shiftKey: true });
    await tick(); await tick();
    press('j'); await tick(); await tick();
    press('j'); await tick(); await tick();
    press('Enter');
    await settled();
    expect(h.state.versions.at(-1)).toMatchObject({ name: 'Folded “Explain it” into “Add filter”', steps: [[A, C], [B]], messages: [] });
    expect((document.activeElement as HTMLElement).dataset.hash).toBe(A);
  });

  /** happy-dom lays nothing out: give each row the place the real ones have. */
  function dragRow(from: number, y: number, end: () => void) {
    after().forEach((r, i) => { r.getBoundingClientRect = () => ({ top: i * 54, height: 48 }) as DOMRect; });
    const pointer = (type: string, at: number) =>
      new PointerEvent(type, { bubbles: true, cancelable: true, button: 0, pointerId: 1, pointerType: 'mouse', clientX: 5, clientY: at });
    after()[from].dispatchEvent(pointer('pointerdown', from * 54 + 24));
    window.dispatchEvent(pointer('pointermove', y));
    end();
    return () => window.dispatchEvent(pointer('pointerup', y));
  }

  it('moves a commit by dragging it, as one edit, and not at all on Escape', async () => {
    const h = fakeHost();
    render(h);
    let release = dragRow(0, 140, () => {});
    await tick();
    expect(host!.querySelector('.drop-line')).not.toBeNull();
    release();
    await settled();
    expect(subjects()).toEqual(['Sort list', 'Add filter', 'Explain it']);
    expect(h.state.versions.map((v) => v.name)).toEqual(['Moved “Explain it”']);

    release = dragRow(2, 1, () => window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' })));
    release();
    await tick();
    expect(host!.querySelector('.drop-line')).toBeNull();
    expect(h.state.versions).toHaveLength(1);
  });

  it('leaves the keys to the text field', async () => {
    const h = fakeHost();
    render(h);
    host!.querySelector('input')!.focus();
    press('d');
    press('z', { ctrlKey: true });
    await tick();
    expect(h.calls.filter((c) => c !== 'git:branches')).toEqual([]);
  });
});

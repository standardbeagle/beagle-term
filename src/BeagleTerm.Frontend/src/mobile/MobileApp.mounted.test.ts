// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL shell; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

import { mount, unmount, tick } from 'svelte';
import { RpcError, type RpcOutcome } from '$lib/stores/rpc';
import type { MobileTransport, SessionState } from './transport';
// The app loads this page when an interview is shown. Loaded here first: on a busy machine its first load took over 5 s,
// which the first test to show one then spent out of its own time.
import '$lib/components/surfaces/interview/InterviewSurface.svelte';
import MobileApp from './MobileApp.svelte';
import { pageIsIdle, type UpdateEnv } from './app-update';
import { shownIn } from '../test-setup/program-page';

/** The update check with nothing newer behind it (the browser's would fetch `/m/version`). */
const noUpdates: UpdateEnv = {
  ownBuild: () => null,
  hostBuild: async () => null,
  registration: async () => null,
  isIdle: () => true,
  reload: () => {},
  now: () => Date.now(),
  session: null,
  local: null
};

const now = new Date().toISOString();
const asked = {
  id: 'n-ask',
  projectKey: 'repo:demo',
  projectName: 'demo',
  kind: 'update',
  title: 'Ship the migration?',
  state: 'open',
  answerable: true,
  createdAt: now,
  updatedAt: now,
  from: { processId: 'p-claude', agent: 'claude', name: 'claude' },
  surface: {
    id: 'rv-1',
    kind: 'markdown',
    data: { markdown: 'Ship the migration?' },
    actions: [
      { id: 'approve', label: 'Approve', style: 'primary', effect: { type: 'event' } },
      { id: 'reject', label: 'Reject', effect: { type: 'event' } }
    ]
  }
};

function transport(session: SessionState, sent: Array<[string, Record<string, unknown>]>,
  overrides: Record<string, (payload: Record<string, unknown>) => unknown> = {}): MobileTransport {
  return {
    name: 'dev',
    start: async () => session,
    request: async <T,>(method: string, payload: Record<string, unknown> = {}): Promise<RpcOutcome<T>> => {
      sent.push([method, payload]);
      if (overrides[method]) return { ok: true, value: overrides[method](payload) as T };
      if (method === 'post:list') return { ok: true, value: { sessionManagerId: 'sm-1', posts: [asked] } as T };
      if (method === 'process:listActivity')
        return { ok: true, value: { processes: [{ processId: 'p-shell', sessionManagerId: 'sm-1', state: 'idle', title: 'bash in demo',
          project: { key: 'repo:demo', name: 'demo' } }] } as T };
      if (method === 'project:list')
        return { ok: true, value: { projects: [{ key: 'repo:web', name: 'web', lastActive: new Date().toISOString() }] } as T };
      if (method === 'post:answer') {
        const done = { ...asked, state: 'answered', answerable: false, answer: { actionId: 'approve', label: 'Approve', via: 'event', at: new Date().toISOString() } };
        return { ok: true, value: { post: done } as T };
      }
      return { ok: true, value: {} as T };
    },
    on: () => () => {},
    onLink: () => () => {},
    linkStatus: () => 'connected',
    saveFile: async () => ({ name: '', size: 0 }),
    scopes: async () => ['observe', 'respond']
  };
}

let mounted: Record<string, unknown> | null = null;

async function render(t: MobileTransport, updates: UpdateEnv = noUpdates): Promise<HTMLElement> {
  const host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(MobileApp as never, { target: host, props: { transport: t, updates } }) as Record<string, unknown>;
  await vi.waitFor(async () => {
    await tick();
    if (!host.querySelector('[data-testid="mobile-section-needs"], [data-testid="mobile-gate"]')) throw new Error('not yet');
  });
  return host;
}

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  document.body.innerHTML = '';
});

describe('MobileApp', () => {
  it('a tap on its way when a question above goes, or another comes in above, never answers the one under the finger', async () => {
    const at = (minute: number) => new Date(Date.parse('2026-12-01T09:00:00Z') + minute * 60_000).toISOString();
    const ask = (id: string, minute: number, over: Record<string, unknown> = {}) => ({
      ...asked, id, title: `Ship ${id}?`, createdAt: at(minute), updatedAt: at(minute), from: { ...asked.from, processId: `p-${id}` },
      surface: { ...asked.surface, id: `rv-${id}` }, ...over
    });
    const closed = { state: 'answered', answerable: false, answer: { actionId: 'approve', label: 'Approve', via: 'event', at: now } };
    const sent: Array<[string, Record<string, unknown>]> = [];
    const heard = new Map<string, (payload: unknown) => void>();
    const t = transport({ kind: 'ready' }, sent, {
      'post:list': () => ({ sessionManagerId: 'sm-1', posts: [ask('q1', 1), ask('q2', 2)] }),
      'post:answer': (p) => ({ post: ask(p.id as string, 0, closed) })
    });
    t.on = ((type: string, h: (payload: unknown) => void) => { heard.set(type, h); return () => {}; }) as typeof t.on;
    const host = await render(t);
    const row = (id: string) => host.querySelector(`[data-testid="mobile-section-needs"] [data-surface-id="rv-${id}"]`);
    const approve = (id: string) => [...row(id)!.querySelectorAll('button')].find((b) => b.textContent?.trim() === 'Approve')!;
    const answered = () => sent.filter(([m]) => m === 'post:answer').map(([, p]) => p.id);
    await vi.waitFor(() => expect(row('q2')).not.toBeNull());
    vi.useFakeTimers();
    try {
      heard.get('post:changed')!({ sessionManagerId: 'sm-1', post: ask('q1', 1, closed) });
      await tick();
      expect(row('q1')).toBeNull();
      approve('q2').click();
      await tick();
      expect(answered()).toEqual([]);
      expect(host.querySelector('[data-testid="question-changed"]')!.textContent).toContain('just changed');

      vi.advanceTimersByTime(701);
      approve('q2').click();
      expect(answered()).toEqual(['q2']);
    } finally {
      vi.useRealTimers();
    }
  });

  it('a question that comes in above is only spoken of when a tap was dropped for it', async () => {
    const ask = (id: string, minute: number) => {
      const at = new Date(Date.parse('2026-12-01T09:00:00Z') + minute * 60_000).toISOString();
      return { ...asked, id, title: `Ship ${id}?`, createdAt: at, updatedAt: at, from: { ...asked.from, processId: `p-${id}` }, surface: { ...asked.surface, id: `rv-${id}` } };
    };
    const sent: Array<[string, Record<string, unknown>]> = [];
    const heard = new Map<string, (payload: unknown) => void>();
    const t = transport({ kind: 'ready' }, sent, { 'post:list': () => ({ sessionManagerId: 'sm-1', posts: [ask('q2', 2)] }) });
    t.on = ((type: string, h: (payload: unknown) => void) => { heard.set(type, h); return () => {}; }) as typeof t.on;
    const host = await render(t);
    const row = (id: string) => host.querySelector(`[data-testid="mobile-section-needs"] [data-surface-id="rv-${id}"]`);
    const said = () => host.querySelector('[data-testid="question-changed"]')!.textContent;
    await vi.waitFor(() => expect(row('q2')).not.toBeNull());
    vi.useFakeTimers();
    try {
      heard.get('post:changed')!({ sessionManagerId: 'sm-1', post: ask('q1', 1) });
      await tick();
      expect(row('q1')!.compareDocumentPosition(row('q2')!) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
      expect(said()).toBe('');
      [...row('q2')!.querySelectorAll('button')].find((b) => b.textContent?.trim() === 'Approve')!.click();
      await tick();
      expect(sent.some(([m]) => m === 'post:answer')).toBe(false);
      expect(said()).toContain('just changed');
    } finally {
      vi.useRealTimers();
    }
  });

  it('shows an agent’s question under Needs you; a tap answers it and it moves to Done', async () => {
    const sent: Array<[string, Record<string, unknown>]> = [];
    const host = await render(transport({ kind: 'ready' }, sent));
    const needs = host.querySelector('[data-testid="mobile-section-needs"]')!;
    await vi.waitFor(() => expect(needs.querySelector('[data-surface-id="rv-1"]')).not.toBeNull());
    expect(needs.textContent).toContain('Ship the migration?');

    const approve = [...needs.querySelectorAll('button')].find((b) => b.textContent?.trim() === 'Approve')!;
    approve.click();

    await vi.waitFor(async () => {
      await tick();
      expect(host.querySelector('[data-testid="mobile-section-done"] [data-surface-id="rv-1"]')).not.toBeNull();
    });
    expect(host.querySelector('[data-testid="mobile-section-needs"] [data-surface-id="rv-1"]')).toBeNull();
    expect(host.querySelector('[data-testid="mobile-answered"]')?.textContent).toContain('Approve');
    expect(sent.find(([m]) => m === 'post:answer')?.[1]).toEqual({ sessionManagerId: 'sm-1', id: 'n-ask', actionId: 'approve', seen: expect.any(String), answerId: expect.stringMatching(/^d-[0-9a-f]{32}$/) });
  });

  it('shows the page a question is about in the whole screen with the question under it, and going back keeps what was chosen', async () => {
    const html = '<!doctype html><title>Backlog</title><h1>Two layouts</h1>';
    const page = { hash: 'f'.repeat(64), bytes: html.length };
    const about = { ...asked, id: 'n-page', title: 'Which layout?', surface: undefined, hasHtml: true, page,
      question: { options: [{ id: 'board', label: 'Board' }, { id: 'list', label: 'List' }], recommended: ['board'], multiple: false, freeText: true } };
    const other = { ...asked, id: 'n-other', title: 'Ship it?' };
    const sent: Array<[string, Record<string, unknown>]> = [];
    const heard = new Map<string, (payload: unknown) => void>();
    const t = transport({ kind: 'ready' }, sent, {
      'post:list': () => ({ sessionManagerId: 'sm-1', posts: [about, other] }),
      'page:read': () => ({ hash: page.hash, offset: 0, bytes: page.bytes, data: btoa(html) })
    });
    t.on = ((type: string, h: (payload: unknown) => void) => { heard.set(type, h); return () => {}; }) as typeof t.on;
    const host = await render(t);
    const read = await vi.waitFor(async () => {
      await tick();
      const el = host.querySelector<HTMLButtonElement>('[data-testid="mobile-open-page"]');
      if (!el) throw new Error('not yet');
      return el;
    });
    expect(sent.some(([m]) => m === 'page:read')).toBe(false); // fetched when it is read, not with the list
    read.click();
    await vi.waitFor(async () => {
      await tick();
      expect(shownIn(host.querySelector('[data-testid="page-reader"] iframe'))).toContain('Two layouts');
    }, { timeout: 10_000 });
    const list = () => [...host.querySelectorAll<HTMLButtonElement>('[data-testid="mobile-section-needs"] [role="radio"]')].filter((b) => b.textContent?.includes('List'));
    expect(list()).toHaveLength(1); // asked in one place at a time
    expect(list()[0].closest('[data-testid="page-below"]')).not.toBeNull();
    // Another question goes by itself: nothing moved under the finger, over the whole screen.
    heard.get('post:changed')!({ sessionManagerId: 'sm-1', post: { ...other, state: 'answered', answerable: false, answer: { actionId: 'approve', label: 'Approve', via: 'event', at: now } } });
    await tick();
    expect(host.querySelector('[data-testid="question-changed"]')!.textContent).toContain('just changed');
    list()[0].click();
    await tick();
    expect(list()[0].getAttribute('aria-checked')).toBe('true');
    // Its own question is asked anew: a tap on its way was meant for the one before, and the page can still be left.
    heard.get('post:changed')!({ sessionManagerId: 'sm-1', post: { ...about, postedAt: new Date().toISOString(), updatedAt: new Date().toISOString() } });
    await tick();
    list()[0].click();
    await tick();
    expect(list()[0].getAttribute('aria-checked')).toBe('false');
    const back = () => host.querySelector<HTMLButtonElement>('[data-testid="page-full"]')!;
    const enterOn = (el: HTMLElement) => {
      el.focus();
      return el.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true }));
    };
    expect(enterOn(list()[0])).toBe(false);
    expect(enterOn(back())).toBe(true);
    back().click();
    await vi.waitFor(async () => {
      await tick();
      expect(host.querySelector('[data-testid="page-reader"]')).toBeNull();
    });
    await new Promise((r) => setTimeout(r, 750));
    host.querySelector<HTMLButtonElement>('[data-testid="mobile-open-page"]')!.click();
    await vi.waitFor(async () => {
      await tick();
      expect(host.querySelector('[data-testid="page-reader"] iframe')).not.toBeNull();
    });
    list()[0].click();
    await tick();
    expect(list()[0].getAttribute('aria-checked')).toBe('true');
    back().click();
    await vi.waitFor(async () => {
      await tick();
      expect(host.querySelector('[data-testid="page-reader"]')).toBeNull();
    });
    expect(list().map((b) => b.getAttribute('aria-checked'))).toEqual(['true']);
    expect(sent.some(([m]) => /answer|dismiss/.test(m))).toBe(false);
    expect(host.querySelector('[data-testid="mobile-section-needs"]')!.textContent).toContain('Board');
  });

  it('answers a program’s questions with their own fields, sends nothing the user did not choose, and shows the answers after', async () => {
    const at = new Date().toISOString();
    const questions = [
      { id: 'when', kind: 'choice', prompt: 'When?', freeText: true, min: 1, max: 1, recommended: ['now'],
        options: [{ id: 'now', label: 'Now' }, { id: 'late', label: 'Tonight' }] },
      { id: 'why', kind: 'text', prompt: 'Why?', required: false }
    ];
    const program = { ...asked, id: 'n-round', title: 'Two questions', surface: undefined,
      round: { protocol: 'question', id: 'q_1', state: 'open', app: 'deployer', questions } };
    const sent: Array<[string, Record<string, unknown>]> = [];
    const host = await render(transport({ kind: 'ready' }, sent, {
      'post:list': () => ({ sessionManagerId: 'sm-1', posts: [program] }),
      'post:answer': (p) => ({ post: { ...program, state: 'answered', answerable: false, updatedAt: at,
        round: { ...program.round, state: 'answered' }, answer: { actionId: 'answer', values: p.answers, via: 'protocol', at } } })
    }));
    const row = await vi.waitFor(async () => {
      await tick();
      const el = host.querySelector<HTMLElement>('[data-testid="mobile-section-needs"] [data-testid="mobile-round"]');
      if (!el) throw new Error('not yet');
      return el;
    });
    expect(host.textContent).not.toContain('Answer this one on your computer');
    expect(row.querySelector('[aria-checked="true"]')).toBeNull();
    // Only the question the program can do without says so; Send waits for the other alone.
    expect(row.querySelector('[data-question="why"] [data-testid="optional-mark"]')?.textContent).toBe('Optional');
    expect(row.querySelector('[data-question="when"] legend [data-testid="optional-mark"]')).toBeNull();
    const send = row.querySelector<HTMLButtonElement>('[data-testid="mobile-round-send"]')!;
    expect(send.disabled).toBe(true);
    row.querySelector<HTMLButtonElement>('[data-option="late"]')!.click();
    await tick();
    const words = row.querySelector<HTMLTextAreaElement>('[data-question="when"] [data-testid="post-round-text"]')!;
    words.value = 'after ten';
    words.dispatchEvent(new Event('input', { bubbles: true }));
    await vi.waitFor(async () => {
      await tick();
      expect(send.disabled).toBe(false);
    }, { timeout: 3000 });
    send.click();
    await vi.waitFor(async () => {
      await tick();
      expect(host.querySelector('[data-testid="mobile-section-done"] [data-testid="mobile-round"]')).not.toBeNull();
    });
    expect(sent.find(([m]) => m === 'post:answer')?.[1]).toEqual({ sessionManagerId: 'sm-1', id: 'n-round', seen: now, answers: { when: { choices: ['late'], text: 'after ten' } } });
    const done = host.querySelector('[data-testid="mobile-section-done"] [data-testid="mobile-round"]')!;
    expect([...done.querySelectorAll('[data-testid="post-round-answer"]')].map((e) => e.textContent)).toEqual(['Tonight — after ten', 'Left empty']);
    expect(done.querySelector('[data-testid="post-round-unsent"]')).toBeNull();
  });

  it.each(['read', 'told on sending'])('keeps words in sight that were written here when a round is answered somewhere else (%s)', async (how) => {
    const program = { ...asked, id: 'n-lost', title: 'Why?', surface: undefined,
      round: { protocol: 'question', id: 'q_2', state: 'open', questions: [{ id: 'why', kind: 'text', prompt: 'Why?' }] } };
    let post: Record<string, unknown> = program;
    const base = transport({ kind: 'ready' }, [], {
      'post:list': () => ({ sessionManagerId: 'sm-1', posts: [post] }), 'post:get': () => ({ post })
    });
    const host = await render({ ...base, request: async <T,>(method: string, payload?: Record<string, unknown>) =>
      method === 'post:answer'
        ? { ok: false, error: new RpcError('backend', method, 'c', 'Already answered in the window', { code: 'answered' }) } as RpcOutcome<T>
        : base.request<T>(method, payload) });
    const field = await vi.waitFor(async () => {
      await tick();
      const el = host.querySelector<HTMLInputElement>('[data-testid="post-round-text"]');
      if (!el) throw new Error('not yet');
      return el;
    });
    field.value = 'the long story';
    field.dispatchEvent(new Event('input', { bubbles: true }));
    const at = new Date().toISOString();
    post = { ...program, state: 'answered', answerable: false, updatedAt: at, round: { ...program.round, state: 'answered' },
      answer: { actionId: 'answer', values: { why: { choices: [], text: 'short' } }, via: 'protocol', at } };
    const send = host.querySelector<HTMLButtonElement>('[data-testid="mobile-round-send"]')!;
    if (how === 'read') host.querySelector<HTMLButtonElement>('[aria-label="Refresh"]')!.click();
    else {
      await vi.waitFor(async () => { await tick(); expect(send.disabled).toBe(false); }, { timeout: 3000 });
      send.click();
    }
    await vi.waitFor(async () => {
      await tick();
      expect(host.querySelector('[data-testid="post-round-answer"]')?.textContent).toBe('short');
    });
    expect(host.querySelector('[data-testid="post-round-unsent"]')?.textContent).toContain('the long story');
  });

  it('says so when an interview round was answered somewhere else first', async () => {
    const iv = { ...asked, id: 'n-iv2', title: 'Importer', surface: { id: 'iv-2', kind: 'frame', actions: [],
      data: { app: 'beagle-interview/1', status: 'asking', round: 1, title: 'Importer',
        questions: [{ id: 'store', title: 'Which name?', kind: 'text' }] } } };
    const taken = { ...iv, state: 'answered', answerable: false, answer: { actionId: 'answer', values: { round: 1, sid: 'other' }, via: 'event', at: new Date().toISOString() } };
    const base = transport({ kind: 'ready' }, [], { 'post:list': () => ({ sessionManagerId: 'sm-1', posts: [iv] }), 'post:get': () => ({ post: taken }) });
    const host = await render({ ...base, request: async <T,>(method: string, payload?: Record<string, unknown>) =>
      method === 'post:answer'
        ? { ok: false, error: new RpcError('backend', method, 'c', 'Already answered in the window', { code: 'answered' }) } as RpcOutcome<T>
        : base.request<T>(method, payload) });
    const act = await vi.waitFor(async () => {
      await tick();
      const el = host.querySelector<HTMLTextAreaElement>('[data-testid="interview-own-words"]');
      if (!el) throw new Error('not yet');
      return el;
    }, { timeout: 5000 });
    act.value = 'mine';
    act.dispatchEvent(new Event('input', { bubbles: true }));
    await tick();
    [...host.querySelectorAll('button')].find((b) => b.textContent?.trim() === 'Send only my words')!.click();
    await vi.waitFor(async () => {
      await tick();
      expect(host.textContent).not.toContain('Send only my words');
    });
    expect(host.textContent).not.toContain('Waiting for the agent');
  });

  it('answers an agent’s interview round with the window’s own page, words alone included', async () => {
    const iv = { ...asked, id: 'n-iv', title: 'Importer', surface: { id: 'iv-1', kind: 'frame', actions: [],
      data: { app: 'beagle-interview/1', status: 'asking', round: 1, title: 'Importer',
        questions: [{ id: 'store', title: 'Where does it keep its log?', kind: 'choice', options: [{ id: 'db', label: 'SQLite' }, { id: 'files', label: 'Files' }] }] } } };
    const sent: Array<[string, Record<string, unknown>]> = [];
    const host = await render(transport({ kind: 'ready' }, sent, { 'post:list': () => ({ sessionManagerId: 'sm-1', posts: [iv] }) }));
    const words = await vi.waitFor(async () => {
      await tick();
      const el = host.querySelector<HTMLTextAreaElement>('[data-testid="mobile-interview"] [data-testid="interview-own-words"]');
      if (!el) throw new Error('not yet');
      return el;
    }, { timeout: 5000 });
    expect(host.textContent).not.toContain('Answer this one on your computer');
    words.value = 'it needs no log';
    words.dispatchEvent(new Event('input', { bubbles: true }));
    await tick();
    [...host.querySelectorAll('button')].find((b) => b.textContent?.trim() === 'Send only my words')!.click();
    await vi.waitFor(() => expect(sent.find(([m]) => m === 'post:answer')?.[1]).toMatchObject({
      sessionManagerId: 'sm-1', id: 'n-iv', actionId: 'answer', values: { round: 1, note: 'it needs no log', answers: { store: { skipped: true } } }
    }));
  });

  it('still sends a program’s edit to the computer', async () => {
    const edit = { ...asked, title: 'Edit the notes', surface: undefined, round: { protocol: 'edit', id: 'e_1', state: 'open', path: '/work/notes.md' } };
    const host = await render(transport({ kind: 'ready' }, [], { 'post:list': () => ({ sessionManagerId: 'sm-1', posts: [edit] }) }));
    await vi.waitFor(async () => {
      await tick();
      expect(host.textContent).toContain('Answer this one on your computer');
    });
    expect(host.querySelector('[data-testid="mobile-round"]')).toBeNull();
  });

  it('beside options, the field for the user’s own words says it is optional; with nothing to choose it is the answer', async () => {
    const choose = { ...asked, id: 'n-choose', title: 'Which one?', surface: undefined, question: { options: [{ id: 'a', label: 'This' }], multiple: false, freeText: true } };
    const words = { ...asked, id: 'n-words', title: 'What is it called?', surface: undefined, question: { options: [], multiple: false, freeText: true } };
    const host = await render(transport({ kind: 'ready' }, [], { 'post:list': () => ({ sessionManagerId: 'sm-1', posts: [choose, words] }) }));
    const replies = await vi.waitFor(async () => {
      await tick();
      const found = [...host.querySelectorAll<HTMLElement>('[data-testid="mobile-section-needs"] label.reply')];
      if (found.length < 2) throw new Error('not yet');
      return found;
    });
    const marked = replies.filter((r) => r.querySelector('[data-testid="optional-mark"]'));
    expect(marked).toHaveLength(1);
    expect(marked[0].textContent).toContain('Something else, or anything to add');
  });

  it('clears a Done row with its ✕ (post:dismiss on its host), and Clear all clears the section', async () => {
    const sent: Array<[string, Record<string, unknown>]> = [];
    const host = await render(transport({ kind: 'ready' }, sent));
    const needs = host.querySelector('[data-testid="mobile-section-needs"]')!;
    await vi.waitFor(() => expect(needs.querySelector('[data-surface-id="rv-1"]')).not.toBeNull());
    // A question still waiting has its Clear button too (≥44px in CSS).
    expect(needs.querySelector('[data-testid="mobile-dismiss"]')?.getAttribute('aria-label')).toBe('Clear');
    expect(needs.querySelector('[data-testid="mobile-clear-all"]')).not.toBeNull();

    [...needs.querySelectorAll('button')].find((b) => b.textContent?.trim() === 'Approve')!.click();
    const done = host.querySelector('[data-testid="mobile-section-done"]')!;
    await vi.waitFor(async () => {
      await tick();
      expect(done.querySelector('[data-surface-id="rv-1"]')).not.toBeNull();
    });
    expect(done.querySelector('[data-testid="mobile-clear-all"]')).not.toBeNull();

    (done.querySelector('[data-surface-id="rv-1"] [data-testid="mobile-dismiss"]') as HTMLButtonElement).click();
    await vi.waitFor(async () => {
      await tick();
      expect(done.querySelector('[data-surface-id="rv-1"]')).toBeNull();
    });
    expect(sent.filter(([m]) => m === 'post:dismiss').map(([, p]) => p)).toEqual([{ sessionManagerId: 'sm-1', ids: ['n-ask'], versions: { 'n-ask': now }, closed: true }]);
    expect(done.querySelector('[data-testid="mobile-clear-all"]')).toBeNull();
  });

  it('lists a message that wants something done and asks nothing under To review, and its ✕ puts it away on its host', async () => {
    const todo = {
      id: 'n-todo', projectKey: 'host:', projectName: 'This computer', kind: 'action', title: 'Look at the new pictures', state: 'open',
      needsYou: false, answerable: false, createdAt: now, updatedAt: now, from: { processId: null, agent: 'claude', name: 'claude' }
    };
    const sent: Array<[string, Record<string, unknown>]> = [];
    const host = await render(transport({ kind: 'ready' }, sent, { 'post:list': () => ({ sessionManagerId: 'sm-1', posts: [todo] }) }));
    const section = () => host.querySelector('[data-testid="mobile-section-review"]');
    await vi.waitFor(async () => {
      await tick();
      expect(section()?.textContent).toContain('Look at the new pictures');
    });
    expect(section()!.querySelector('h2')?.textContent).toContain('To review');
    expect(host.querySelector('[data-testid="mobile-section-needs"] [data-testid="mobile-row"]')).toBeNull();

    section()!.querySelector<HTMLButtonElement>('[data-testid="mobile-dismiss"]')!.click();
    await vi.waitFor(async () => {
      await tick();
      expect(section()).toBeNull();
    });
    expect(sent.filter(([m]) => m === 'post:dismiss').map(([, p]) => p)).toEqual([{ sessionManagerId: 'sm-1', ids: ['n-todo'], versions: { 'n-todo': now } }]);
  });

  it('To review has one button for all that only informs, with its count and an Undo', async () => {
    const news = (id: string) => ({
      id, projectKey: 'host:', projectName: 'This computer', kind: 'update', demand: 'outcome', severity: 'error', title: `The service ${id} was added`, state: 'open',
      needsYou: false, answerable: false, createdAt: now, updatedAt: now, from: { processId: null, agent: null, name: 'BeagleTerm' }
    });
    const host = await render(transport({ kind: 'ready' }, [], { 'post:list': () => ({ sessionManagerId: 'sm-1', posts: [news('a'), news('b')] }) }));
    const all = () => host.querySelector<HTMLButtonElement>('[data-testid="mobile-section-review"] [data-testid="mobile-dismiss-all"]');
    await vi.waitFor(async () => {
      await tick();
      expect(all()?.textContent?.trim()).toBe('Dismiss all 2');
    });
    expect(host.querySelector('[data-testid="mobile-section-review"] [data-testid="mobile-clear-all"]')).toBeNull();
    all()!.click();
    await tick();
    expect(host.querySelector('[data-testid="mobile-section-review"]')).toBeNull();
    host.querySelector<HTMLButtonElement>('[data-testid="mobile-undo"]')!.click();
    await tick();
    expect(all()?.textContent?.trim()).toBe('Dismiss all 2');
  });

  it('shows the words of a reply its terminal ended before hearing, and how the notice closed', async () => {
    const notice = { ...asked, kind: 'action', demand: 'decide', title: 'Over its booking', surface: undefined, replyable: true };
    const at = new Date().toISOString();
    const t = transport({ kind: 'ready' }, [], {
      'post:list': () => ({ sessionManagerId: 'sm-1', posts: [notice] }),
      'post:get': () => ({ post: { ...notice, replyable: false, answerable: false, updatedAt: at, readAt: at, resolved: { reason: 'poster-gone', at } } })
    });
    const request = t.request;
    t.request = (async (method: string, payload?: Record<string, unknown>) => method === 'post:answer'
      ? { ok: false, error: new RpcError('backend', method, 'c', 'The terminal that asked has ended', { code: 'poster-gone' }) }
      : request(method, payload)) as MobileTransport['request'];
    const host = await render(t);
    const box = await vi.waitFor(async () => {
      await tick();
      const el = host.querySelector<HTMLTextAreaElement>('[data-testid="mobile-section-needs"] textarea');
      if (!el) throw new Error('not yet');
      return el;
    });
    box.value = 'until six';
    box.dispatchEvent(new Event('input'));
    await tick();
    host.querySelector<HTMLButtonElement>('[data-testid="mobile-send"]')!.click();
    await vi.waitFor(async () => {
      await tick();
      expect(host.querySelector('[data-testid="mobile-section-done"] [data-testid="mobile-unsent"]')?.textContent).toContain('until six');
    });
    expect(host.querySelector('[data-testid="mobile-answered"]')?.textContent).toContain('Its terminal ended');
    expect(host.querySelector('[data-testid="mobile-section-needs"] [data-testid="mobile-row"]')).toBeNull();
  });

  it('a question that was put off is under Snoozed, and takes its answer there', async () => {
    const sent: Array<[string, Record<string, unknown>]> = [];
    const off = {
      ...asked, kind: 'action', title: 'Which one?', surface: undefined, cleared: true, needsYou: false, readAt: now, snoozable: true,
      question: { options: [{ id: 'yes', label: 'Yes' }, { id: 'no', label: 'No' }], recommended: ['yes'], multiple: false, freeText: true },
      snoozedUntil: new Date(Date.now() + 3_600_000).toISOString()
    };
    const host = await render(transport({ kind: 'ready' }, sent, { 'post:list': () => ({ sessionManagerId: 'sm-1', posts: [off] }) }));
    const row = await vi.waitFor(async () => {
      await tick();
      const el = host.querySelector<HTMLElement>('[data-testid="mobile-section-snoozed"] [data-testid="mobile-row"]');
      if (!el) throw new Error('not yet');
      return el;
    });
    expect(host.querySelector('[data-testid="mobile-section-needs"] [data-testid="mobile-row"]')).toBeNull();
    expect(row.querySelector('[data-testid="snooze-wake"]')).not.toBeNull();
    [...row.querySelectorAll<HTMLButtonElement>('[role="radio"]')].find((b) => b.textContent?.startsWith('No'))!.click();
    await tick();
    row.querySelector<HTMLButtonElement>('[data-testid="mobile-send"]')!.click();
    await vi.waitFor(() => expect(sent.filter(([m]) => m === 'post:answer').map(([, p]) => p)).toEqual([expect.objectContaining({ id: 'n-ask', choices: ['no'] })]));
  });

  it('says to pair the phone, and asks nothing of the host, when the session is not a paired device', async () => {
    const sent: Array<[string, Record<string, unknown>]> = [];
    const host = await render(transport({ kind: 'unpaired', message: 'This phone is not paired.' }, sent));
    const gate = host.querySelector('[data-testid="mobile-gate"]')!;
    expect(gate.getAttribute('data-gate')).toBe('unpaired');
    expect(gate.textContent).toContain('This phone is not paired.');
    expect(sent).toEqual([]);
  });

  it('says so when a part of the page did not load, and Try again starts it', async () => {
    const t = transport({ kind: 'ready' }, []);
    let tries = 0;
    const start = async (): Promise<SessionState> => {
      if (++tries === 1) throw new Error('Failed to fetch dynamically imported module');
      return { kind: 'ready' };
    };
    const quiet = vi.spyOn(console, 'error').mockImplementation(() => {});
    const host = await render({ ...t, start });
    quiet.mockRestore();
    const gate = host.querySelector('[data-testid="mobile-gate"]')!;
    expect(gate.textContent).toContain('did not load completely');
    gate.querySelector('button')!.click();
    await vi.waitFor(async () => {
      await tick();
      expect(host.querySelector('[data-surface-id="rv-1"]')).not.toBeNull();
    });
  });

  it('Refresh (the header button) re-lists every host', async () => {
    const sent: Array<[string, Record<string, unknown>]> = [];
    const host = await render(transport({ kind: 'ready' }, sent));
    await vi.waitFor(() => expect(host.querySelector('[data-surface-id="rv-1"]')).not.toBeNull());
    const listsBefore = sent.filter(([m]) => m === 'post:list').length;
    (host.querySelector('[data-testid="mobile-refresh"]') as HTMLButtonElement).click();
    await vi.waitFor(() => expect(sent.filter(([m]) => m === 'post:list').length).toBeGreaterThan(listsBefore));
    expect(sent.some(([m]) => m === 'process:listActivity')).toBe(true);
  });

  it("a terminal's card holds what it is doing in full, for a pointer and for a screen reader", async () => {
    const doing = 'Comparing the restored invoices of every region with the ledger before the switch to the new database';
    const host = await render(transport({ kind: 'ready' }, [], {
      'process:listActivity': () => ({ processes: [{ processId: 'p-long', sessionManagerId: 'sm-1', state: 'working', name: 'Nightly check',
        nameSource: 'user', agent: 'claude', status: doing, project: { key: 'repo:demo', name: 'demo' } }] })
    }));
    (host.querySelector('[data-testid="mobile-tab-terminals"]') as HTMLButtonElement).click();
    const card = await vi.waitFor(async () => {
      await tick();
      const el = host.querySelector('[data-testid="mobile-terminal-card"][data-process-id="p-long"]');
      expect(el).not.toBeNull();
      return el!;
    });
    expect(card.querySelector<HTMLElement>('[data-testid="mobile-card-task"]')?.title).toBe(doing);
    expect(host.querySelector(`#${card.getAttribute('aria-describedby')}`)?.textContent).toBe(doing);
  });

  it('says how long a terminal has stood as it does, not how long this page has been open', async () => {
    const threeHours = Date.now() - 3 * 3600_000;
    const host = await render(transport({ kind: 'ready' }, [], {
      'process:listActivity': () => ({ processes: [{ processId: 'p-agent', sessionManagerId: 'sm-1', state: 'idle', stateSince: threeHours,
        agent: 'claude', name: 'Nightly check', nameSource: 'user', project: { key: 'repo:demo', name: 'demo' } }] })
    }));
    (host.querySelector('[data-testid="mobile-tab-terminals"]') as HTMLButtonElement).click();
    const card = await vi.waitFor(async () => {
      await tick();
      const el = host.querySelector('[data-testid="mobile-terminal-card"][data-process-id="p-agent"]');
      expect(el).not.toBeNull();
      return el!;
    });
    expect(card.textContent).toMatch(/\b3 ?h\b/);
    expect(card.textContent).not.toContain('just now');
  });

  it('the Terminals tab lists every terminal by project — an idle shell too — and offers a new one where none runs', async () => {
    const sent: Array<[string, Record<string, unknown>]> = [];
    const host = await render(transport({ kind: 'ready' }, sent));
    (host.querySelector('[data-testid="mobile-tab-terminals"]') as HTMLButtonElement).click();
    await vi.waitFor(() => expect(host.querySelector('[data-testid="mobile-terminals-by-project"]')).not.toBeNull());
    (host.querySelector('[data-testid="mobile-terminals-by-project"]') as HTMLButtonElement).click();
    await tick();
    await vi.waitFor(async () => {
      await tick();
      expect(host.querySelector('[data-testid="mobile-terminal-card"][data-process-id="p-shell"]')).not.toBeNull();
    });
    const card = host.querySelector('[data-testid="mobile-terminal-card"]')!;
    expect(card.getAttribute('data-state')).toBe('ready');
    // Headed by where it works: a shell's own title (`bash in demo`) is not a name (docs/design/terminal-names.md).
    expect(card.querySelector('[data-testid="mobile-card-name"]')?.textContent).toBe('demo');
    expect(card.querySelector('[data-testid="mobile-terminal-state"]')?.textContent).toContain('Idle');
    const web = host.querySelector('[data-testid="mobile-project"][data-project="repo:web"]')!;
    (web.querySelector('[data-testid="mobile-new-terminal"]') as HTMLButtonElement).click();
    await vi.waitFor(() => expect(sent.find(([m]) => m === 'process:spawnInProject')?.[1]).toEqual({ project: 'repo:web' }));
  });

  it('the Chats tab turns agent chats on with Face ID, and then lists them', async () => {
    const sent: Array<[string, Record<string, unknown>]> = [];
    const scopes = ['observe', 'respond'];
    const approvals = {
      status: async () => scopes.includes('approve')
        ? { state: 'ready', registered: true, approve: true } : { state: 'not-allowed', registered: true, approve: false },
      turnOn: async (scope: string) => (scopes.push(scope), null)
    };
    const host = document.createElement('div');
    document.body.appendChild(host);
    const paired: MobileTransport = { ...transport({ kind: 'ready' }, sent, { 'chat:list': () => ({ chats: [] }) }), name: 'paired', scopes: async () => [...scopes] };
    const push = { register: async () => {}, onFocusRequest: () => () => {}, clearShown: async () => {} };
    mounted = mount(MobileApp as never, { target: host, props: { transport: paired, updates: noUpdates, approvals, push } }) as Record<string, unknown>;
    const button = (id: string) => vi.waitFor(async () => {
      await tick();
      const el = host.querySelector<HTMLButtonElement>(`[data-testid="${id}"]`);
      expect(el).not.toBeNull();
      return el!;
    });
    (await button('mobile-tab-chats')).click();
    await button('mobile-chats-off');
    expect(host.querySelector('[data-testid="mobile-chats-turn-on"]')).toBeNull();
    // Approve is turned on at the computer; the user looks at the phone again.
    scopes.push('approve');
    document.dispatchEvent(new Event('visibilitychange'));
    const on = await button('mobile-chats-turn-on');
    expect(sent.some(([m]) => m === 'chat:list')).toBe(false);
    on.click();
    await vi.waitFor(async () => {
      await tick();
      expect(host.querySelector('[data-testid="mobile-chats-off"]')).toBeNull();
      expect(sent.some(([m]) => m === 'chat:list')).toBe(true);
    });
  });

  it('settings live in a drawer: ☰ opens it, a quick reply added there is kept, the scrim closes it', async () => {
    localStorage.removeItem('beagle.mobile.quickReplies');
    const host = await render(transport({ kind: 'ready' }, []));
    expect(host.querySelector('[data-testid="mobile-drawer"]')).toBeNull();
    (host.querySelector('[data-testid="mobile-menu"]') as HTMLButtonElement).click();
    await tick();
    const drawer = host.querySelector('[data-testid="mobile-drawer"]')!;
    expect([...drawer.querySelectorAll('[data-testid="mobile-quick-reply-list"] li')].map((li) => li.textContent?.replace('✕', '').trim()))
      .toEqual(['continue', 'yes', 'stop']);
    const input = drawer.querySelector('[data-testid="mobile-quick-reply-input"]') as HTMLInputElement;
    input.value = 'run the tests';
    input.dispatchEvent(new Event('input', { bubbles: true }));
    await tick();
    (drawer.querySelector('[data-testid="mobile-quick-reply-add"]') as HTMLButtonElement).click();
    await tick();
    expect(JSON.parse(localStorage.getItem('beagle.mobile.quickReplies')!)).toEqual(['continue', 'yes', 'stop', 'run the tests']);
    (host.querySelector('[data-testid="mobile-drawer-scrim"]') as HTMLElement).click();
    await tick();
    expect(host.querySelector('[data-testid="mobile-drawer"]')).toBeNull();
  });

  it('a newer build named by the host waits under a draft, shows only a dot, and loads once the draft is gone', async () => {
    let hello: ((p: unknown) => void) | null = null;
    const t = transport({ kind: 'ready' }, []);
    t.on = ((type: string, h: (p: unknown) => void) => {
      if (type === 'web:hello') hello = h;
      return () => {};
    }) as MobileTransport['on'];
    const reloads: Array<string | null> = [];
    const host = await render(t, {
      ...noUpdates,
      ownBuild: () => '/assets/mobile-AAAA1111.js',
      hostBuild: async () => ({ build: '/assets/mobile-AAAA1111.js', builtAt: '2026-12-11T10:00:00Z' }),
      isIdle: () => pageIsIdle(document, 0, true),
      reload: (bust) => void reloads.push(bust)
    });
    (host.querySelector('[data-testid="mobile-menu"]') as HTMLButtonElement).click();
    await tick();
    await vi.waitFor(() => expect(host.querySelector('[data-testid="mobile-build-own"]')?.textContent).toBe('AAAA1111'));
    expect(host.querySelector('[data-testid="mobile-build-host"]')).toBeNull();

    const input = host.querySelector('[data-testid="mobile-quick-reply-input"]') as HTMLInputElement;
    input.value = 'half typed';
    input.dispatchEvent(new Event('input', { bubbles: true }));
    expect(hello).not.toBeNull();
    hello!({ build: '/assets/mobile-BBBB2222.js', builtAt: '2026-12-11T12:00:00Z' });
    await tick();
    expect(reloads).toEqual([]);
    expect(host.querySelector('[data-testid="mobile-refresh"]')!.getAttribute('data-update')).toBe('ready');
    expect(host.querySelector('[data-testid="mobile-build-host"]')?.textContent).toBe('BBBB2222');
    expect(host.querySelector('[role="dialog"][aria-label="Update"], .modal')).toBeNull();

    input.value = '';
    input.dispatchEvent(new Event('input', { bubbles: true }));
    await vi.waitFor(() => expect(reloads).toEqual([null]));
  });

  it('the main actions are a bottom bar; a project opens in a sheet whose sections are tabs', async () => {
    const sent: Array<[string, Record<string, unknown>]> = [];
    const host = await render(transport({ kind: 'ready' }, sent));
    const dock = host.querySelector('[data-testid="mobile-dock"]')!;
    expect([...dock.querySelectorAll('button')].map((b) => b.textContent?.trim())).toEqual(
      expect.arrayContaining([expect.stringContaining('Inbox'), 'Terminals', 'Projects', 'Settings'])
    );
    (dock.querySelector('[data-testid="mobile-tab-terminals"]') as HTMLButtonElement).click();
    await vi.waitFor(() => expect(host.querySelector('[data-testid="mobile-terminals-by-project"]')).not.toBeNull());
    (host.querySelector('[data-testid="mobile-terminals-by-project"]') as HTMLButtonElement).click();
    await tick();
    await vi.waitFor(async () => {
      await tick();
      expect(host.querySelector('[data-testid="mobile-project-open"]')).not.toBeNull();
    });
    (host.querySelector('[data-testid="mobile-project-open"]') as HTMLButtonElement).click();
    await tick();
    const sheet = host.querySelector('[data-testid="mobile-project-screen"]')!;
    expect(sheet.getAttribute('aria-label')).toBe('demo');
    expect([...sheet.querySelectorAll('[data-testid="mobile-project-tabs-tab"]')].map((t) => t.textContent)).toEqual(['Terminals', 'Messages', 'Summary']);
    expect(sheet.querySelector('[data-testid="mobile-terminal-card"][data-process-id="p-shell"]')).not.toBeNull();
    // The summary is there, and not asked for while its tab is swiped away.
    expect(sheet.querySelector('[data-testid="mobile-project-summary"]')).not.toBeNull();
    expect(sent.some(([m]) => m === 'project:summary')).toBe(false);
    (sheet.querySelector('[data-testid="mobile-project-screen-close"]') as HTMLButtonElement).click();
    await tick();
    expect(host.querySelector('[data-testid="mobile-project-screen"]')).toBeNull();
  });

  it('the Summary tab asks the project’s host, shows the six sections as cards, and a turn opens its terminal', async () => {
    const { fixtureReply } = await import('$lib/components/project/project-fixtures');
    const sent: Array<[string, Record<string, unknown>]> = [];
    const host = await render(transport({ kind: 'ready' }, sent, {
      'process:listActivity': () => ({ processes: [{ processId: 'claude-1', sessionManagerId: 'sm-1', state: 'working', agent: 'claude',
        title: 'claude in web', project: { key: 'origin:github.com/acme/web', name: 'web' } }] }),
      'project:list': () => ({ projects: [] }),
      'project:summary': () => fixtureReply()
    }));
    (host.querySelector('[data-testid="mobile-tab-terminals"]') as HTMLButtonElement).click();
    await vi.waitFor(() => expect(host.querySelector('[data-testid="mobile-terminals-by-project"]')).not.toBeNull());
    (host.querySelector('[data-testid="mobile-terminals-by-project"]') as HTMLButtonElement).click();
    await tick();
    await vi.waitFor(async () => {
      await tick();
      expect(host.querySelector('[data-testid="mobile-project-open"]')).not.toBeNull();
    });
    (host.querySelector('[data-testid="mobile-project-open"]') as HTMLButtonElement).click();
    await tick();
    const sheet = host.querySelector('[data-testid="mobile-project-screen"]')!;
    const summaryTab = [...sheet.querySelectorAll('[data-testid="mobile-project-tabs-tab"]')].find((t) => t.textContent === 'Summary') as HTMLButtonElement;
    summaryTab.click();
    await vi.waitFor(async () => {
      await tick();
      expect(sheet.querySelector('[data-testid="mobile-summary-prompts"]')).not.toBeNull();
    });
    expect(sent.filter(([m]) => m === 'project:summary').map(([, p]) => p)[0])
      .toEqual({ hostKey: 'local', key: 'origin:github.com/acme/web' });
    // One ask per poll, never an answer-driven loop (the effect once re-ran on its own `loading` state).
    const asks = sent.filter(([m]) => m === 'project:summary').length;
    await new Promise((r) => setTimeout(r, 300));
    expect(sent.filter(([m]) => m === 'project:summary').length).toBe(asks);
    expect(asks).toBe(1);
    for (const id of ['timing', 'agents', 'resources', 'checks', 'features', 'prompts'])
      expect(sheet.querySelector(`[data-testid="mobile-summary-${id}"]`), id).not.toBeNull();
    expect([...sheet.querySelectorAll('[data-testid="mobile-summary-terminal"]')].map((b) => b.getAttribute('data-process-id')))
      .toEqual(['claude-1', 'sh-1']);
    // The user's own prompt, on their own phone (the web host relays as their remote window).
    const turn = sheet.querySelector('[data-testid="mobile-summary-turn"][data-turn-id="turn-1"]')!;
    expect(turn.textContent).toContain('fix the login bug');
    (turn.querySelector('button[aria-expanded]') as HTMLButtonElement).click();
    await tick();
    expect(turn.querySelector('[data-testid="mobile-summary-turn-detail"]')?.textContent).toContain('/w/web/login.ts');
    (turn.querySelector('[data-testid="mobile-summary-turn-jump"]') as HTMLButtonElement).click();
    await vi.waitFor(async () => {
      await tick();
      expect(host.querySelector('[data-testid="terminal-view"][data-process-id="claude-1"]')).not.toBeNull();
    });
    expect(host.querySelector('[data-testid="mobile-project-screen"]')).toBeNull();
  });

  it('the Summary tab leads with what the project waits on the user for, and a tap opens that terminal', async () => {
    const { fixtureReply, NOW } = await import('$lib/components/project/project-fixtures');
    const reply = structuredClone(fixtureReply()) as { hosts: Array<{ summary: { projects: Array<{ terminals: Array<Record<string, unknown>> }> } }> };
    Object.assign(reply.hosts[0].summary.projects[0].terminals[0], {
      state: 'needs-input', stateSinceMs: NOW - 360_000,
      why: { level: 'needs-you', rank: 0, headline: 'Waiting on you', detail: 'Trust this folder?', ageStyle: 'headline', ageFrom: NOW - 360_000 }
    });
    const host = await render(transport({ kind: 'ready' }, [], {
      'process:listActivity': () => ({ processes: [{ processId: 'claude-1', sessionManagerId: 'sm-1', state: 'needs-input', agent: 'claude',
        evidence: 'Trust this folder?', project: { key: 'origin:github.com/acme/web', name: 'web' } }] }),
      'project:list': () => ({ projects: [] }),
      'project:summary': () => reply
    }));
    (host.querySelector('[data-testid="mobile-tab-terminals"]') as HTMLButtonElement).click();
    await vi.waitFor(() => expect(host.querySelector('[data-testid="mobile-terminals-by-project"]')).not.toBeNull());
    (host.querySelector('[data-testid="mobile-terminals-by-project"]') as HTMLButtonElement).click();
    await vi.waitFor(async () => {
      await tick();
      expect(host.querySelector('[data-testid="mobile-project-open"]')).not.toBeNull();
    });
    (host.querySelector('[data-testid="mobile-project-open"]') as HTMLButtonElement).click();
    await tick();
    const sheet = host.querySelector('[data-testid="mobile-project-screen"]')!;
    ([...sheet.querySelectorAll('[data-testid="mobile-project-tabs-tab"]')].find((t) => t.textContent === 'Summary') as HTMLButtonElement).click();
    await vi.waitFor(async () => {
      await tick();
      expect(sheet.querySelector('[data-testid="mobile-summary-ask"]')).not.toBeNull();
    });
    expect(sheet.querySelector('[data-testid="mobile-project-summary"] .card')?.getAttribute('data-testid')).toBe('mobile-summary-waiting');
    const ask = sheet.querySelector('[data-testid="mobile-summary-ask"]') as HTMLButtonElement;
    expect(ask.textContent).toContain('Trust this folder?');
    expect(ask.textContent).toContain('Open its terminal');
    expect(sheet.querySelector('[data-testid="prompt-choice"]')).toBeNull();
    ask.click();
    await vi.waitFor(async () => {
      await tick();
      expect(host.querySelector('[data-testid="terminal-view"][data-process-id="claude-1"]')).not.toBeNull();
    });
  });

  it('a terminal the phone does not list stays put and says so', async () => {
    const { fixtureReply } = await import('$lib/components/project/project-fixtures');
    const host = await render(transport({ kind: 'ready' }, [], {
      'process:listActivity': () => ({ processes: [{ processId: 'claude-1', sessionManagerId: 'sm-1', state: 'working', agent: 'claude',
        project: { key: 'origin:github.com/acme/web', name: 'web' } }] }),
      'project:list': () => ({ projects: [] }),
      'project:summary': () => fixtureReply()
    }));
    (host.querySelector('[data-testid="mobile-tab-terminals"]') as HTMLButtonElement).click();
    await vi.waitFor(() => expect(host.querySelector('[data-testid="mobile-terminals-by-project"]')).not.toBeNull());
    (host.querySelector('[data-testid="mobile-terminals-by-project"]') as HTMLButtonElement).click();
    await tick();
    await vi.waitFor(async () => {
      await tick();
      expect(host.querySelector('[data-testid="mobile-project-open"]')).not.toBeNull();
    });
    (host.querySelector('[data-testid="mobile-project-open"]') as HTMLButtonElement).click();
    await tick();
    const sheet = host.querySelector('[data-testid="mobile-project-screen"]')!;
    ([...sheet.querySelectorAll('[data-testid="mobile-project-tabs-tab"]')].find((t) => t.textContent === 'Summary') as HTMLButtonElement).click();
    await vi.waitFor(async () => {
      await tick();
      expect(sheet.querySelector('[data-testid="mobile-summary-terminal"][data-process-id="sh-1"]')).not.toBeNull();
    });
    (sheet.querySelector('[data-testid="mobile-summary-terminal"][data-process-id="sh-1"]') as HTMLButtonElement).click();
    await tick();
    expect(host.querySelector('[data-testid="mobile-project-screen"]')).not.toBeNull();
    expect(sheet.querySelector('[data-testid="mobile-summary-agents"] [role="status"]')?.textContent).toContain('does not list');
  });
});


describe('back after an update', () => {
  const row = (processId: string) => ({ processId, sessionManagerId: 'sm-1', state: 'idle', title: `${processId} in demo`,
    project: { key: 'repo:demo', name: 'demo' } });
  /** The page as it comes back from an update's reload with `late` open before it; `late` is listed when told. */
  async function cameBack() {
    const kept = new Map([['beagle.mobile.resume', JSON.stringify({ view: 'terminals', opened: 'late', scrollTop: 0 })]]);
    const session = { getItem: (k: string) => kept.get(k) ?? null, setItem: (k: string, v: string) => void kept.set(k, v),
      removeItem: (k: string) => void kept.delete(k) };
    const listed = [row('near')];
    const t = transport({ kind: 'ready' }, [], { 'process:listActivity': () => ({ processes: [...listed] }) });
    const host = document.createElement('div');
    document.body.appendChild(host);
    mounted = mount(MobileApp as never, { target: host, props: { transport: t, updates: { ...noUpdates, session } } }) as Record<string, unknown>;
    const cards = () => host.querySelectorAll<HTMLElement>('[data-testid="mobile-terminal-card"]');
    await vi.waitFor(() => expect(cards()).toHaveLength(1));
    const press = async (id: string) => { host.querySelector<HTMLElement>(`[data-testid="${id}"]`)!.click(); await tick(); };
    const listLate = async () => {
      listed.push(row('late'));
      await press('mobile-refresh');
      await vi.waitFor(() => expect(host.querySelector('[data-testid="mobile-refresh"]')!.hasAttribute('data-refreshing')).toBe(false));
      await tick();
    };
    const shown = () => host.querySelector('[data-testid="terminal-view"]')?.getAttribute('data-process-id') ?? null;
    return { cards, press, listLate, shown };
  }

  it('shows the terminal that was open, once it is listed', async () => {
    const page = await cameBack();
    expect(page.shown()).toBeNull();
    await page.listLate();
    await vi.waitFor(() => expect(page.shown()).toBe('late'));
  });

  it('leaves the user in the terminal they opened meanwhile, and does not pull them back after they close it', async () => {
    const page = await cameBack();
    page.cards()[0].click();
    await tick();
    expect(page.shown()).toBe('near');
    await page.listLate();
    expect(page.shown()).toBe('near');
    await page.press('terminal-back');
    expect(page.shown()).toBeNull();
    expect(page.cards()).toHaveLength(2);
  });

  it('stays on the list the user went to', async () => {
    const page = await cameBack();
    await page.press('mobile-tab-inbox');
    await page.listLate();
    expect(page.shown()).toBeNull();
  });
});

describe('a terminal started from a project’s sheet on a slow host', () => {
  async function asked() {
    let started!: () => void;
    const answered = new Promise<void>((r) => (started = r));
    const t = transport({ kind: 'ready' }, [], {
      'process:listActivity': () => ({ processes: ['api', 'web'].map((name) => ({ processId: `sh-${name}`, sessionManagerId: 'sm-1',
        state: 'idle', title: `bash in ${name}`, project: { key: `repo:${name}`, name } })) }),
      'project:list': () => ({ projects: [] }),
      'process:spawnInProject': () => ({ processId: 'p-new', sessionManagerId: 'sm-1' })
    });
    const request = t.request;
    t.request = (async (method: string, payload?: Record<string, unknown>) => {
      if (method === 'process:spawnInProject') await answered;
      return request(method, payload);
    }) as typeof t.request;
    const host = await render(t);
    const press = async (selector: string) => { host.querySelector<HTMLElement>(selector)!.click(); await tick(); };
    const open = async (name: string) => {
      const heading = `[data-project="repo:${name}"] [data-testid="mobile-project-open"]`;
      await vi.waitFor(async () => { await tick(); expect(host.querySelector(heading)).not.toBeNull(); });
      await press(heading);
    };
    await press('[data-testid="mobile-tab-terminals"]');
    await vi.waitFor(() => expect(host.querySelector('[data-testid="mobile-terminals-by-project"]')).not.toBeNull());
    await press('[data-testid="mobile-terminals-by-project"]');
    await open('api');
    await press('[data-testid="mobile-project-new-terminal"]');
    return { host, press, open, sheet: () => host.querySelector('[data-testid="mobile-project-screen"]'),
      answer: async () => { started(); await new Promise((r) => setTimeout(r)); await tick(); } };
  }

  it('comes up in place of the sheet', async () => {
    const page = await asked();
    await page.answer();
    expect(page.host.querySelector('[data-testid="terminal-view"]')?.getAttribute('data-process-id')).toBe('p-new');
    await page.press('[data-testid="terminal-back"]');
    expect(page.sheet()).toBeNull();
  });

  it('leaves the project the user went on to where it is', async () => {
    const page = await asked();
    await page.press('[data-testid="mobile-project-screen-close"]');
    await page.open('web');
    await page.answer();
    expect(page.host.querySelector('[data-testid="terminal-view"]')).toBeNull();
    expect(page.sheet()?.textContent).toContain('web');
  });
});

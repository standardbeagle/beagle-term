import { describe, it, expect, vi, beforeEach } from 'vitest';

vi.mock('$lib/stores/messages', () => ({ on: () => () => {}, send: vi.fn(), onConnectionChange: () => () => {}, discardQueued: () => {} }));
vi.mock('$lib/stores/process.svelte', () => ({ processStore: {} }));
vi.mock('$lib/stores/desktop.svelte', () => ({ desktopStore: {} }));
vi.mock('$lib/stores/center-focus.svelte', () => ({ centerFocus: {} }));

import { MAX_EDITED } from '$lib/terminal/typing-queue';
import { createUnreadTyping, MAX_UNREAD_ENTRIES, TYPIST } from './unread-typing.svelte';

type Answer = { text: string; withheld: boolean } | null;

let boxes: Map<string, string>;
let asked: Array<{ processId: string; typist: string; manager?: string; answer: (a: Answer) => void }>;
let focused: string[];
let exits: (processId: string) => void;
let store: ReturnType<typeof createUnreadTyping>;

const settle = async () => { for (let i = 0; i < 6; i++) await Promise.resolve(); };
const typedIn = (over: Partial<Parameters<typeof store.noteTyped>[0]> = {}) =>
  store.noteTyped({ processId: 'p1', executionId: 'e1', ownerProcessId: 'shell', sessionManagerId: 'sm', program: 'sleep', ...over });
const answer = async (i: number, a: Answer) => { asked[i].answer(a); await settle(); };
const text = (t: string): Answer => ({ text: t, withheld: false });

beforeEach(() => {
  boxes = new Map([['shell', '']]);
  asked = [];
  focused = [];
  store = createUnreadTyping({
    take: (processId, typist, manager) => new Promise((resolve) => asked.push({ processId, typist, manager, answer: resolve })),
    boxOf: (id) => boxes.get(id) ?? null,
    setBox: (id, value) => { boxes.set(id, value); },
    focusBox: (id) => { focused.push(id); },
    onExited: (heard) => { exits = heard; }
  });
});

describe('typing a program never read', () => {
  it('goes into the empty command box, without its last Enter', async () => {
    typedIn();
    exits('p1');
    expect(asked).toMatchObject([{ processId: 'p1', typist: TYPIST, manager: 'sm' }]);
    await answer(0, text('echo next-line\n'));
    expect(boxes.get('shell')).toBe('echo next-line');
    expect(store.lineOf('e1')).toBeUndefined();
  });

  it('a text too long for a text box is offered to be copied', async () => {
    typedIn();
    exits('p1');
    const long = 'x'.repeat(MAX_EDITED + 1);
    await answer(0, text(long));
    expect(boxes.get('shell')).toBe('');
    const line = store.lineOf('e1')!;
    expect(line.text.length).toBe(long.length);
    expect(store.canPut(line)).toBe(false);
  });

  it('keeps several lines as lines in the box', async () => {
    typedIn();
    exits('p1');
    await answer(0, text('one\ntwo\nthr'));
    expect(boxes.get('shell')).toBe('one\ntwo\nthr');
  });

  it('leaves a box that held something alone, even if it was emptied since', async () => {
    boxes.set('shell', 'git st');
    typedIn();
    exits('p1');
    boxes.set('shell', '');
    await answer(0, text('ls\n'));
    expect(boxes.get('shell')).toBe('');
    expect(store.lineOf('e1')).toMatchObject({ text: 'ls', program: 'sleep', withheld: false });
  });

  it('leaves a box the user typed in before the answer came alone', async () => {
    typedIn();
    exits('p1');
    boxes.set('shell', 'g');
    await answer(0, text('ls\n'));
    expect(boxes.get('shell')).toBe('g');
    expect(store.lineOf('e1')?.text).toBe('ls');
  });

  it('is offered in the block where the pane has no command box, or there is no pane', async () => {
    typedIn({ ownerProcessId: 'tile' });
    typedIn({ processId: 'p2', executionId: 'e2', ownerProcessId: null });
    exits('p1');
    exits('p2');
    await answer(0, text('a'));
    await answer(1, text('b'));
    expect(store.canPut(store.lineOf('e1')!)).toBe(false);
    expect(store.canPut(store.lineOf('e2')!)).toBe(false);
    store.put('e1');
    expect(store.lineOf('e1')?.text).toBe('a');
  });

  it('says that something was withheld and nothing about it, beside text that may be shown', async () => {
    typedIn();
    exits('p1');
    await answer(0, { text: '', withheld: true });
    expect(store.lineOf('e1')).toEqual({ program: 'sleep', text: '', withheld: true, ownerProcessId: 'shell' });
    expect(boxes.get('shell')).toBe('');

    typedIn({ processId: 'p2', executionId: 'e2' });
    exits('p2');
    await answer(1, { text: 'ls\n', withheld: true });
    expect(boxes.get('shell')).toBe('ls');
    expect(store.lineOf('e2')).toMatchObject({ text: '', withheld: true });
  });

  it('shows nothing when all of it was read, or the daemon could not be asked', async () => {
    typedIn();
    typedIn({ processId: 'p2', executionId: 'e2' });
    exits('p1');
    exits('p2');
    await answer(0, text(''));
    await answer(1, null);
    expect(store.lineOf('e1')).toBeUndefined();
    expect(store.lineOf('e2')).toBeUndefined();
  });
});

describe('when the daemon is asked', () => {
  it('asks nothing about a program nobody typed into', () => {
    typedIn();
    exits('other');
    store.ended('other', true);
    expect(asked).toHaveLength(0);
  });

  it('asks once for an exit heard twice', async () => {
    typedIn();
    exits('p1');
    store.ended('p1', true);
    expect(asked).toHaveLength(1);
    await answer(0, text('ls\n'));
    store.ended('p1', true);
    exits('p1');
    expect(asked).toHaveLength(1);
  });

  it('asks again at the exit when a refused key asked too early', async () => {
    typedIn();
    store.ended('p1', false);
    await answer(0, text(''));
    exits('p1');
    expect(asked).toHaveLength(2);
    await answer(1, text('ls'));
    expect(boxes.get('shell')).toBe('ls');
  });

  it('asks again when the exit is reported while the early question is still open', async () => {
    typedIn();
    store.ended('p1', false);
    exits('p1');
    expect(asked).toHaveLength(1);
    await answer(0, text(''));
    expect(asked).toHaveLength(2);
    await answer(1, text('ls'));
    expect(boxes.get('shell')).toBe('ls');
  });

  it('does not ask again once an early question brought the text', async () => {
    typedIn();
    store.ended('p1', false);
    exits('p1');
    await answer(0, text('ls'));
    exits('p1');
    expect(asked).toHaveLength(1);
    expect(boxes.get('shell')).toBe('ls');
  });

  it('forgets the oldest program past its bound', () => {
    for (let i = 0; i <= MAX_UNREAD_ENTRIES; i++) typedIn({ processId: `p${i}`, executionId: `e${i}` });
    exits('p0');
    expect(asked).toHaveLength(0);
    exits('p1');
    expect(asked).toHaveLength(1);
  });
});

describe('the line in the block', () => {
  const offered = async (typed: string, withheld = false) => {
    boxes.set('shell', 'git st');
    typedIn();
    exits('p1');
    await answer(0, { text: typed, withheld });
  };

  it('"Put in command box" adds the text after what is there and gives the box the keyboard', async () => {
    await offered('one\ntwo\n');
    store.put('e1');
    expect(boxes.get('shell')).toBe('git st one\ntwo');
    expect(focused).toEqual(['shell']);
    expect(store.lineOf('e1')).toBeUndefined();
  });

  it('keeps saying that something was withheld after the text was put', async () => {
    await offered('ls\n', true);
    store.put('e1');
    expect(store.lineOf('e1')).toMatchObject({ text: '', withheld: true });
  });

  it('closes in one press', async () => {
    await offered('ls');
    store.close('e1');
    expect(store.lineOf('e1')).toBeUndefined();
    expect(boxes.get('shell')).toBe('git st');
  });

  it('tells of keys held for a program that never started, without showing them', () => {
    store.neverSent({ executionId: 'e1', ownerProcessId: 'shell', program: 'nope' });
    expect(store.lineOf('e1')).toEqual({ program: 'nope', text: '', withheld: true, ownerProcessId: 'shell' });
  });
});

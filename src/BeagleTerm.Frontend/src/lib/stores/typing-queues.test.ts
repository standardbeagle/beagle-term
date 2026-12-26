import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

vi.mock('$lib/stores/messages', () => ({
  on: () => () => {}, send: vi.fn(), onConnectionChange: () => () => {}, discardQueued: () => {}, getConnectionStatus: () => 'connected'
}));
vi.mock('$lib/stores/process.svelte', () => ({ processStore: {} }));
vi.mock('$lib/stores/unread-typing.svelte', () => ({ TYPIST: 'page', unreadTyping: {} }));

import { createTypingQueues, type InputRefusal } from './typing-queues.svelte';
import { MAX_SENT, type LeftOver, type TypedNumber, type TypingStand } from '$lib/terminal/typing-queue';

/** Claude Code's terminal: the session server takes each key at once, the program shows it when the test says so. */
function rig() {
  let connected = true;
  let n = 0;
  const sent: { id: string; data: string; typed: TypedNumber }[] = [];
  const asked: ((a: { stand: TypingStand } | { code: string | undefined }) => void)[] = [];
  const kept: { processId: string; left: LeftOver }[] = [];
  const verdicts: InputRefusal[] = [];
  const queues = createTypingQueues({
    now: () => Date.now(),
    connected: () => connected,
    send: (_p, data, typed) => {
      const id = `c${++n}`;
      sent.push({ id, data, typed });
      return id;
    },
    ask: () => new Promise((r) => asked.push(r)),
    kept: (processId, left) => kept.push({ processId, left })
  });
  const block = { program: 'claude', manager: () => 'sm', refused: (r: InputRefusal) => { verdicts.push(r); } };
  const stand = (over: Partial<TypingStand> = {}): { stand: TypingStand } => ({ stand: { shows: 'box', place: '7.runs', at: null, shown: null, ...over } });
  const settle = async () => { for (let i = 0; i < 5; i++) await Promise.resolve(); };
  return {
    queues, sent, asked, kept, verdicts, block, settle, stand,
    answer: async (a: Parameters<(typeof asked)[number]>[0]) => { asked.shift()?.(a); await settle(); },
    take: (i: number) => queues.answered('p1', sent[i].id, { run: sent[i].typed.run, through: sent[i].typed.seq, shows: 'box', place: '7.runs' }),
    show: (i: number) => queues.shown('p1', { run: sent[i].typed.run, through: sent[i].typed.seq, shows: 'box', place: '7.runs', at: null }),
    link: (up: boolean) => { connected = up; queues.pageLink(up); }
  };
}

describe('the typing queues of the window', () => {
  beforeEach(() => { vi.useFakeTimers(); });
  afterEach(() => { vi.useRealTimers(); });

  it('says nothing at normal speed, and that claude is late when it reads late', async () => {
    const t = rig();
    t.queues.bind('p1', t.block);
    await t.answer(t.stand());
    t.queues.type('p1', 'h');
    t.take(0);
    t.show(0);
    vi.advanceTimersByTime(1_000);
    expect(t.queues.viewOf('p1')).toBeUndefined();

    t.queues.type('p1', 'i');
    t.take(1); // the session server has it: that is not "seen"
    vi.advanceTimersByTime(400);
    expect(t.queues.viewOf('p1')).toMatchObject({ programLate: true, taken: 1, program: 'claude', pieces: [{ text: 'i' }] });
    t.show(1);
    vi.advanceTimersByTime(600);
    expect(t.queues.viewOf('p1')).toBeUndefined();
    t.queues.reset();
  });

  it('passes the terminal\'s reply on while the program is late, and drops it only behind a lost link', async () => {
    const t = rig();
    t.queues.bind('p1', t.block);
    await t.answer(t.stand());
    t.queues.type('p1', 'a');
    t.take(0);
    vi.advanceTimersByTime(2_100);
    t.queues.type('p1', 'b');
    expect(t.queues.viewOf('p1')).toMatchObject({ programLate: true, waiting: 1 });
    const [cursor, click] = ['\x1b[4;18R', '\x1b[<0;3;4M'];
    expect(t.queues.dropsReport('p1', cursor)).toBe(false);
    expect(t.queues.dropsReport('p1', click)).toBe(true);
    t.link(false);
    expect(t.queues.dropsReport('p1', cursor)).toBe(true);
    t.queues.reset();
  });

  it('asks how the terminal stands when a word it waits for was missed', async () => {
    const t = rig();
    t.queues.bind('p1', t.block);
    await t.answer(t.stand());
    t.queues.type('p1', 'x');
    t.take(0);
    vi.advanceTimersByTime(2_100);
    expect(t.asked).toHaveLength(1);
    await t.answer(t.stand({ shown: { run: t.sent[0].typed.run, through: 1 } }));
    vi.advanceTimersByTime(600);
    expect(t.queues.viewOf('p1')).toBeUndefined();
    t.queues.reset();
  });

  it('keeps keys while the page is away, also when the block goes, and sends them once it is back', async () => {
    const t = rig();
    const unbind = t.queues.bind('p1', t.block);
    await t.answer(t.stand());
    t.link(false);
    t.queues.type('p1', 'ab');
    vi.advanceTimersByTime(300);
    unbind();
    expect(t.queues.viewOf('p1')).toMatchObject({ state: 'waiting', waiting: 2, program: 'claude' });
    expect(t.sent).toHaveLength(0);
    t.link(true);
    await t.answer(t.stand());
    expect(t.sent.map((s) => s.data)).toEqual(['ab']);
    t.queues.reset();
  });

  it('letters stop showing when somebody else\u2019s key changed what typing shows', async () => {
    const t = rig();
    t.queues.bind('p1', t.block);
    await t.answer(t.stand());
    t.queues.type('p1', 'hun');
    vi.advanceTimersByTime(400);
    expect(t.queues.viewOf('p1')!.pieces).toEqual([{ text: 'hun' }]);
    // Its numbers may be the same as this page's. They say nothing about these keys.
    const { run, seq } = t.sent[0].typed;
    t.queues.shown('p1', { run, through: seq, shows: 'hidden', place: '7.runs', at: null }, 'phone');
    t.queues.type('p1', 'ter2');
    vi.advanceTimersByTime(100);
    expect(t.queues.viewOf('p1')).toMatchObject({ sent: 7, pieces: [{ hidden: 7 }], revealable: false });
    t.queues.reset();
  });

  it('after a takeover or a reconnect letters need a new proof, also while an old question is under way', async () => {
    const t = rig();
    t.queues.bind('p1', t.block);
    await t.answer(t.stand());
    t.queues.reattached('p1');
    t.queues.reattached('p1');
    t.queues.type('p1', 'hunter2');
    vi.advanceTimersByTime(400);
    expect(t.queues.viewOf('p1')!.pieces).toEqual([{ hidden: 7 }]);
    await t.answer(t.stand());
    t.queues.type('p1', 'x');
    vi.advanceTimersByTime(100);
    expect(t.queues.viewOf('p1')!.pieces).toEqual([{ hidden: 7 }, { text: 'x' }]);
    t.queues.reset();
  });

  it('once the page\u2019s own link is back, letters need a new proof', async () => {
    const t = rig();
    t.queues.bind('p1', t.block);
    await t.answer(t.stand());
    t.link(false);
    t.link(true);
    t.queues.type('p1', 'hunter2');
    vi.advanceTimersByTime(400);
    expect(t.queues.viewOf('p1')!.pieces).toEqual([{ hidden: 7 }]);
    t.queues.reset();
  });

  it('a window that loses the terminal shows no letter, whatever it hears, until it is attached again', async () => {
    const t = rig();
    t.queues.bind('p1', t.block);
    await t.answer(t.stand());
    t.queues.type('p1', 'hun');
    vi.advanceTimersByTime(400);
    expect(t.queues.viewOf('p1')!.pieces).toEqual([{ text: 'hun' }]);
    t.queues.lost('p1');
    t.queues.showLetters('p1', true);
    expect(t.queues.viewOf('p1')).toMatchObject({ pieces: [{ hidden: 3 }], asked: null, revealable: false });
    // An answer that was on its way, and then the paint of the window's own takeover, before the word that it is attached.
    t.take(0);
    t.queues.reattached('p1');
    const unshown = t.stand({ shown: { run: t.sent[0].typed.run, through: 0 } });
    await t.answer(unshown);
    t.queues.type('p1', 'ter2');
    expect(t.queues.viewOf('p1')).toMatchObject({ pieces: [{ hidden: 7 }], asked: null });
    t.queues.attached('p1');
    await t.answer(unshown);
    t.queues.type('p1', 'x');
    vi.advanceTimersByTime(100);
    expect(t.queues.viewOf('p1')!.pieces).toEqual([{ hidden: 7 }, { text: 'x' }]);
    t.queues.reset();
  });

  it('a refusal reaches the block, and a program that is over leaves its text to the pane', async () => {
    const t = rig();
    t.queues.bind('p1', t.block);
    await t.answer(t.stand());
    t.queues.type('p1', 'a');
    t.link(false);
    t.queues.type('p1', 'bc');
    t.queues.refused({ error: 'gone', code: 'process-exited', correlationId: t.sent[0].id });
    expect(t.verdicts).toHaveLength(1);
    expect(t.kept).toEqual([{ processId: 'p1', left: { text: 'abc', withheld: false } }]);
    expect(t.queues.viewOf('p1')).toBeUndefined();
    t.queues.refused({ error: 'someone else’s', correlationId: 'other' });
    expect(t.verdicts).toHaveLength(1);
    t.queues.reset();
  });

  it('a refusal about the keys is the note\u2019s, and not the pane\u2019s', async () => {
    for (const code of [undefined, 'typed-elsewhere', 'refused', 'delivery-uncertain', 'not-connected']) {
      const t = rig();
      t.queues.bind('p1', t.block);
      await t.answer(t.stand());
      t.queues.type('p1', 'a');
      t.queues.refused({ error: 'no', code, correlationId: t.sent[0].id });
      expect(t.verdicts).toHaveLength(0);
      vi.advanceTimersByTime(300);
      expect(t.queues.viewOf('p1')?.visible).toBe(true);
      t.queues.reset();
    }
  });

  it('a line typed right after a question was answered on its card is meant for the program that goes on', async () => {
    const t = rig();
    t.queues.bind('p1', t.block);
    t.queues.asks('p1', '1');
    await t.answer(t.stand({ place: '7.asks1f' }));
    await t.answer(t.stand({ place: '7.asks1f' }));
    t.queues.asks('p1', null);
    await t.answer(t.stand({ place: '7.runs' }));
    const line = 'x'.repeat(MAX_SENT + 156);
    for (const key of line) t.queues.type('p1', key);
    expect(t.sent).toHaveLength(MAX_SENT);
    for (let i = 0; i < t.sent.length; i++) t.take(i);
    expect(t.sent.map((s) => s.data).join('')).toBe(line);
    expect(new Set(t.sent.slice(MAX_SENT).map((s) => s.typed.place))).toEqual(new Set(['7.runs']));
    t.queues.reset();
  });

  it('asks how the terminal stands once for each question that begins or ends, and once more when an ask was out', async () => {
    const t = rig();
    t.queues.bind('p1', t.block);
    t.queues.asks('p1', '1');
    t.queues.asks('p1', null);
    expect(t.asked).toHaveLength(1);
    await t.answer(t.stand());
    expect(t.asked).toHaveLength(1);
    await t.answer(t.stand());
    expect(t.asked).toHaveLength(0);
    t.queues.asks('p1', null);
    expect(t.asked).toHaveLength(0);
    for (const question of ['2', '3', null]) {
      t.queues.asks('p1', question);
      expect(t.asked).toHaveLength(1);
      await t.answer(t.stand());
      expect(t.asked).toHaveLength(0);
    }
    t.queues.asks('p2', '1');
    expect(t.asked).toHaveLength(0);
    t.queues.reset();
  });

  it.each([
    ['the page\u2019s link was away', (t: ReturnType<typeof rig>) => { t.link(false); t.link(true); }],
    ['the terminal was attached again', (t: ReturnType<typeof rig>) => t.queues.reattached('p1')]
  ])('the end of a question whose beginning was missed is heard: %s', async (_name, missed) => {
    const t = rig();
    t.queues.bind('p1', t.block);
    t.queues.asks('p1', null);
    await t.answer(t.stand());
    await t.answer(t.stand());
    missed(t);
    await t.answer(t.stand({ place: '7.asks1f' }));
    expect(t.asked).toHaveLength(0);
    t.queues.asks('p1', null);
    expect(t.asked).toHaveLength(1);
    await t.answer(t.stand({ place: '7.runs' }));
    for (const key of 'x'.repeat(MAX_SENT + 156)) t.queues.type('p1', key);
    for (let i = 0; i < t.sent.length; i++) t.take(i);
    expect(new Set(t.sent.slice(MAX_SENT).map((s) => s.typed.place))).toEqual(new Set(['7.runs']));
    t.queues.reset();
  });

  it('asks again at the next word when an ask had no answer, also when the word is the same', async () => {
    const t = rig();
    t.queues.bind('p1', t.block);
    await t.answer(t.stand());
    t.queues.asks('p1', null);
    await t.answer({ code: 'timeout' });
    expect(t.asked).toHaveLength(0);
    t.queues.asks('p1', null);
    expect(t.asked).toHaveLength(1);
    t.queues.reset();
  });

  it('never asks again and again once all is quiet', async () => {
    const t = rig();
    t.queues.bind('p1', t.block);
    await t.answer({ code: 'not-connected' });
    vi.advanceTimersByTime(60_000);
    expect(t.asked).toHaveLength(0);
    expect(vi.getTimerCount()).toBe(0);
  });
});

/**
 * The queue against a link that can be held at any point and a session server that keeps numbers as TypedKeys.cs does.
 * tests/Statewalk/models/checked/typing-queue.kdl is the same rule as a model; typed-once.kdl drives the real session server.
 */
import { describe, expect, it } from 'vitest';
import {
  ASK_AFTER_MS, createTypingQueue, HOLD_MS, lettersOf, LINGER_MS, MAX_EDITED, MAX_SENT, MAX_SHOW_MS, MAX_SHOWN, saidByTerminal, SHOW_MS, SLOW_MS, type TypedAnswer, type TypedNumber
} from './typing-queue';

/** Longer than anything here was once allowed to be. */
const LONG = 180_000;

type Program = 'shell' | 'password' | 'editor';
/** Without a number: the window asks how the terminal stands. */
interface Frame { data: string; typed?: TypedNumber }

/** A terminal at the far end of a link whose frames and answers move only when the test says so. */
function rig(opts: { numbers?: boolean; deaf?: boolean } = {}) {
  let now = 1_000_000;
  let up = true;
  let program: Program = 'shell';
  /** What the page was last told is in front, and so what the user types at. */
  let known: Program = 'shell';
  let has = { run: 0, through: 0 };
  let toHost: Frame[] = [];
  let toPage: (() => void)[] = [];
  /** The program has read and drawn no key behind this one. It draws at once unless it is held. */
  let drawn = { run: 0, through: 0 };
  let held = false;
  /** Words on somebody else's key that are still on their way to the page. */
  let unheard = 0;
  /** `led`: it stands behind an Enter in the same input, so the program that Enter leads to has it. */
  const got: { data: string; by: Program; led: boolean }[] = [];
  const sent: { data: string; typed: TypedNumber }[] = [];

  const queue = createTypingQueue({
    now: () => now,
    send(data, typed) {
      if (!up) return false;
      toHost.push({ data, typed });
      sent.push({ data, typed });
      return true;
    }
  });
  const shows = () => (program === 'password' ? 'hidden' : program === 'shell' ? 'shown' : 'unknown');

  function draw() {
    if (drawn.run === has.run && drawn.through === has.through) return;
    drawn = { ...has };
    const told = { ...has, shows: shows(), place: program } as const;
    if (up) toPage.push(() => { known = told.place; queue.shown(told); });
  }

  /** Enter: a shell starts what asks for a password, and the password brings the shell back. */
  const enter = () => { program = program === 'shell' ? 'password' : 'shell'; };

  function take({ data, typed }: Frame) {
    if (!typed) {
      const stand = { shows: shows(), place: program, shown: has.run ? { run: has.run, through: drawn.run === has.run ? drawn.through : 0 } : null } as const;
      toPage.push(() => { known = stand.place; queue.standsAt(stand); });
      return;
    }
    const through = typed.run === has.run ? has.through : 0;
    const refuse = (code: string) => toPage.push(() => queue.refusedBy(typed, code, through));
    const answer = (a: TypedAnswer & { place: Program }) => toPage.push(() => {
      // The queue takes no word from the answer to a run it gave up.
      if (a.run === sent.at(-1)!.typed.run) known = a.place;
      queue.answered(a);
    });
    if (opts.numbers !== false) {
      if (typed.run < has.run) return refuse('typed-closed');
      if (typed.seq <= through) return answer({ run: typed.run, through, shows: shows(), place: program });
      if (typed.seq > through + 1) return refuse('typed-gap');
    }
    if (typed.place !== undefined && typed.place !== program) return refuse('typed-elsewhere');
    has = { run: typed.run, through: typed.seq };
    const acts = data.includes('\r');
    for (const [i, line] of data.match(/[^\r]*\r|[^\r]+$/g)!.entries()) {
      got.push({ data: line, by: program, led: i > 0 });
      if (line.endsWith('\r')) enter();
    }
    answer({ run: typed.run, through: typed.seq, shows: acts ? 'unknown' : shows(), place: program });
    if (!held) draw();
  }

  return {
    queue, got, sent,
    typed: () => got.map((g) => g.data).join(''),
    pass: (ms: number) => { now += ms; },
    deliver: () => { const f = toHost.shift(); if (f) take(f); return !!f; },
    hear: () => { const a = toPage.shift(); a?.(); return !!a; },
    settle() { while (this.deliver() || this.hear()); },
    drop() { up = false; toHost = []; toPage = []; unheard = 0; queue.linkDown(); },
    back() { up = true; if (!opts.deaf) queue.repainted(); queue.linkBack(); toHost.push({ data: '' }); },
    hold() { held = true; },
    letGo() { held = false; draw(); },
    become(next: Program) { program = next; },
    /**
     * The same, and the session server says so. It does before the program's output while keys are pending there or letters may
     * show, and within TypedEchoWatch.Every of it otherwise; what is typed in that moment counts as typed at the program before.
     */
    front(next: Program) {
      program = next;
      const told = { run: 0, through: 0, shows: shows(), place: program } as const;
      if (up) toPage.push(() => { known = told.place; queue.shown(told); });
    },
    rest() { known = program; queue.standsAt({ shows: shows(), place: program }); },
    /** An agent, or a phone, presses Enter here. The session server says what typing shows now before it sends what the program prints. */
    another() {
      enter();
      const told = { run: 0, through: 0, shows: shows(), place: program } as const;
      if (!up || opts.deaf) return;
      unheard++;
      toPage.push(() => { unheard--; known = told.place; queue.shown(told); });
    },
    /** What the page has on its screen is the program's, or is about to be painted anew. */
    current: () => up && !unheard,
    program: () => program,
    known: () => known
  };
}

describe('typing queue', () => {
  it('a link that always takes long is not late with every key, and one that stalls is', () => {
    let now = 1_000_000;
    let typed: TypedNumber = { run: 0, seq: 0 };
    const queue = createTypingQueue({ now: () => now, send: (_, t) => { typed = t; return true; } });
    const key = (ms: number) => {
      queue.type('a');
      now += ms;
      const { visible } = queue.view();
      queue.answered({ run: typed.run, through: typed.seq, shows: 'shown', place: 'shell' });
      queue.shown({ run: typed.run, through: typed.seq, shows: 'shown', place: 'shell' });
      now += LINGER_MS + 1;
      queue.view();
      now += LINGER_MS + 1;
      return visible;
    };
    expect(key(300)).toBe(true); // nothing is known of the link yet
    expect(key(300)).toBe(false);
    expect(key(620)).toBe(true);
    expect(key(300)).toBe(false);
    // Quick once: it is a quick link, and slow answers are late again.
    expect(key(20)).toBe(false);
    expect(key(300)).toBe(true);
    // However slow it is, the user is told in the end.
    for (let i = 0; i < 8; i++) key(1_900);
    expect(key(MAX_SHOW_MS)).toBe(true);
  });

  describe('letters drawn ahead on a slow link', () => {
    /** A shell at its prompt whose answers take `ms`. Each typed key is under its own number. */
    function far(ms = 300) {
      let now = 1_000_000;
      let last: TypedNumber = { run: 0, seq: 0 };
      const queue = createTypingQueue({ now: () => now, send: (_, t) => { last = t; return true; } });
      const at = (col: number, before = '$ ') => ({ row: 0, col, left: 0, cols: 80, rows: 24, before, box: false });
      const answer = (through = last.seq, shows: TypedAnswer['shows'] = 'shown') =>
        queue.answered({ run: last.run, through, shows, place: 'shell' });
      let newest = 2;
      const show = (through: number, col: number | null, shows: TypedAnswer['shows'] = 'shown') => {
        newest = col ?? newest;
        queue.shown({ run: last.run, through, shows, place: 'shell', at: shows === 'shown' && col !== null ? at(col) : null });
      };
      queue.standsAt({ shows: 'shown', place: 'shell', at: at(2) });
      queue.type('a');
      now += ms;
      answer();
      show(1, 3);
      /** From the newest place on. */
      const ahead = () => queue.ahead()?.from.find((f) => f.at.col === newest)?.text ?? null;
      const later = (by: number) => { now += by; };
      return { queue, at, answer, show, ahead, later, type: (keys: string) => { for (const k of keys) queue.type(k); }, seq: () => last.seq };
    }

    it('draws them at once, and lets go of each as the program shows it', () => {
      const t = far();
      t.later(1_000);
      expect(t.queue.ahead()).toEqual({ from: [{ at: t.at(3), text: '' }], all: true, passing: false });
      t.type('bcd');
      expect(t.queue.ahead()).toEqual({ from: [{ at: t.at(3), text: 'bcd' }], all: true, passing: false });
      t.answer(2);
      expect(t.ahead()).toBe('bcd');
      t.show(2, 4);
      // The window's screen may be behind that word, for a moment.
      expect(t.queue.ahead()).toEqual({ from: [{ at: t.at(4), text: 'cd' }, { at: t.at(3), text: 'bcd' }], all: true, passing: true });
      t.later(1_000);
      expect(t.queue.ahead()).toEqual({ from: [{ at: t.at(4), text: 'cd' }], all: true, passing: false });
    });

    it('learns how slow the link is from the word that a key was shown, when that overtakes its answer', () => {
      let [now, typed] = [1_000_000, { run: 0, seq: 0 } as TypedNumber];
      const queue = createTypingQueue({ now: () => now, send: (_, t) => { typed = t; return true; } });
      const stand = { shows: 'shown', place: 'shell' } as const;
      queue.standsAt({ ...stand, at: { row: 0, col: 2, left: 0, cols: 80, rows: 24, before: '$ ', box: false } });
      queue.type('a');
      now += 300;
      queue.shown({ run: typed.run, through: 1, ...stand, at: { row: 0, col: 3, left: 0, cols: 80, rows: 24, before: '$ a', box: false } });
      queue.answered({ run: typed.run, through: 1, ...stand });
      queue.type('b');
      expect(queue.ahead()?.from[0].text).toBe('b');
    });

    it('believes the word that a key was shown, and not the older answer to that key behind it', () => {
      const t = far();
      t.type('\x15');
      t.show(2, 2);
      t.answer(2, 'unknown');
      t.type('g');
      expect(t.ahead()).toBe('g');
    });

    it('does not take back that a program hides typing for an answer from before', () => {
      const t = far();
      t.type('s\r');
      t.show(3, null, 'hidden');
      t.answer(2, 'shown');
      t.type('x');
      expect(t.ahead()).toBeNull();
      expect(t.queue.view().pieces).toEqual([{ hidden: 1 }]);
    });

    it('goes on from the last place while a suggestion stands behind the cursor', () => {
      const t = far();
      t.type('gi');
      t.show(2, null);
      t.later(5_000);
      t.type('t');
      expect(t.queue.ahead()).toEqual({ from: [{ at: t.at(3), text: 'git' }], all: true, passing: false });
    });

    it('starts anew behind an Enter that was shown, and after a word on somebody else\'s key', () => {
      const t = far();
      t.type('b\r');
      t.show(3, 2);
      expect(t.queue.ahead()!.from).toEqual([{ at: t.at(2), text: '' }]);
      t.type('c');
      t.queue.shown({ run: 0, through: 0, shows: 'shown', place: 'shell', at: t.at(6, '$ xyz') });
      expect(t.queue.ahead()!.from).toEqual([{ at: t.at(6, '$ xyz'), text: 'c' }]);
    });

    it('draws nothing on a quick link, and does not come and go where the two meet', () => {
      const quick = far(SLOW_MS - 1);
      quick.type('b');
      expect(quick.ahead()).toBeNull();
      const edge = far(SLOW_MS);
      edge.type('b');
      expect(edge.ahead()).toBe('b');
      edge.answer(); // at once, and so is the next
      edge.type('c');
      edge.answer();
      expect(edge.ahead()).toBeNull();
    });

    it('a Backspace takes a drawn letter, and one that is not drawn stays the program\'s to take', () => {
      const t = far();
      t.type('bx\x7fc');
      expect(t.ahead()).toBe('bc');
      t.type('\x7f\x7f\x7f');
      expect(t.ahead()).toBeNull();
    });

    it('keeps the letters in front of a key that acts, and draws none behind it', () => {
      for (const key of ['\r', '\t', '\x1b[A', '\x15']) {
        const t = far();
        t.type('ls');
        t.queue.type(key);
        t.type('hunter2');
        expect(t.ahead()).toBe('ls');
        expect(t.queue.ahead()!.all).toBe(false);
        t.show(3, 5); // the two letters
        expect(t.ahead()).toBe('');
      }
    });

    it('stops at what is not one cell wide', () => {
      for (const wide of ['漢', 'e\u0301', '👍', '\u00ad']) {
        const t = far();
        t.type('ab');
        t.queue.type(wide);
        t.type('c');
        expect(t.ahead()).toBe(wide.startsWith('e') ? 'abe' : 'ab');
      }
    });

    it('never draws a password typed before its prompt has come, whatever of it the terminal still shows', () => {
      const t = far();
      t.type('sudo x\r');
      t.type('hunter2');
      expect(t.ahead()).toBe('sudo x');
      const enter = t.seq() - 7;
      // The terminal itself shows the first letters: nobody knows yet what reads them.
      t.show(enter, 0, 'unknown');
      expect(t.ahead()).toBeNull();
      t.show(enter + 3, 0, 'unknown');
      t.type('4');
      expect(t.ahead()).toBeNull();
      t.show(enter + 3, 0, 'hidden');
      t.type('5');
      expect(t.ahead()).toBeNull();
    });

    it('takes back at once what typing no longer shows, or another window has', () => {
      for (const shows of ['hidden', 'other', 'unknown'] as const) {
        const t = far();
        t.type('dw');
        expect(t.ahead()).toBe('dw');
        t.show(2, 3, shows);
        expect(t.ahead()).toBeNull();
      }
      const t = far();
      t.type('dw');
      t.queue.unheld();
      expect(t.queue.ahead()).toBeNull();
    });

    it('draws nothing for a session server that does not say what typing shows', () => {
      const queue = createTypingQueue({ now: () => 1_000_000, send: () => true });
      queue.type('a');
      queue.answered(null);
      queue.type('b');
      expect(queue.ahead()).toBeNull();
    });
  });

  it('at normal speed every key goes at once, by itself, and nothing shows', () => {
    const t = rig();
    for (const key of 'git status') {
      t.queue.type(key);
      t.pass(SHOW_MS - 1);
      expect(t.queue.view().visible).toBe(false);
      t.settle();
    }
    expect(t.got.map((g) => g.data)).toEqual([...'git status']);
    expect(t.queue.view()).toMatchObject({ visible: false, state: 'idle' });
  });

  it('says so when an answer is late, and does not flicker when it comes', () => {
    const t = rig();
    t.rest();
    t.queue.type('ls');
    t.pass(SHOW_MS);
    expect(t.queue.view()).toMatchObject({ visible: true, state: 'sent', sent: 2, waiting: 0, pieces: [{ text: 'ls' }] });
    t.settle();
    expect(t.queue.view()).toMatchObject({ visible: true, state: 'idle' });
    t.pass(LINGER_MS);
    expect(t.queue.view().visible).toBe(false);
  });

  it('keeps what is typed behind a silent link, and sends it in order once it speaks', () => {
    const t = rig();
    t.queue.type('a');
    t.pass(HOLD_MS);
    t.queue.type('b');
    t.queue.type('c');
    expect(t.queue.view()).toMatchObject({ state: 'waiting', sent: 1, waiting: 2 });
    expect(t.sent).toHaveLength(1);
    t.settle();
    expect(t.typed()).toBe('abc');
  });

  it('types a key once whose answer was lost with the link, and then what waited', () => {
    const t = rig();
    t.rest();
    t.queue.type('a');
    t.deliver();
    t.drop();
    t.queue.type('b');
    t.back();
    t.settle();
    expect(t.typed()).toBe('ab');
    expect(t.queue.view().state).toBe('idle');
  });

  it('a key an upgrade did nothing with goes again without a question, but only that once', () => {
    const sent: TypedNumber[] = [];
    const queue = createTypingQueue({ now: () => 1_000_000, send: (_, typed) => { sent.push(typed); return true; } });
    queue.type('a');
    queue.refusedBy(sent[0], 'upgrading');
    queue.linkBack();
    expect(sent.map((s) => [s.seq, s.again ?? false])).toEqual([[1, false], [1, true]]);
    // Its answer is lost, and nothing has said yet that the session server knows the numbers.
    queue.linkDown();
    queue.linkBack();
    expect(sent).toHaveLength(2);
    expect(queue.view()).toMatchObject({ state: 'asking', why: 'unknown', mayBeTyped: true });
  });

  it('an upgrade that refused one key says nothing about the unanswered one before it', () => {
    const sent: TypedNumber[] = [];
    const queue = createTypingQueue({ now: () => 1_000_000, send: (_, typed) => { sent.push(typed); return true; } });
    queue.type('a');
    queue.type('b');
    queue.refusedBy(sent[1], 'upgrading');
    queue.linkBack();
    expect(sent).toHaveLength(2);
    expect(queue.view()).toMatchObject({ state: 'asking', why: 'unknown', mayBeTyped: true });
  });

  it('types a key once that never arrived', () => {
    const t = rig();
    t.rest();
    t.queue.type('a');
    t.drop();
    t.back();
    t.settle();
    expect(t.typed()).toBe('a');
  });

  it('asks before it types into a program the keys were not meant for, and keeps them', () => {
    const t = rig();
    t.rest();
    t.drop();
    t.queue.type('rm build.log\r');
    t.become('editor');
    t.back();
    t.settle();
    expect(t.typed()).toBe('');
    expect(t.queue.view()).toMatchObject({ state: 'asking', why: 'elsewhere', mayBeTyped: false });
    t.queue.sendAnyway();
    t.settle();
    expect(t.got).toEqual([{ data: 'rm build.log\r', by: 'editor', led: false }]);
  });

  it('asks after a long time away, also about a key that was on its way', () => {
    const t = rig();
    t.rest();
    t.queue.type('y');
    t.drop();
    t.pass(ASK_AFTER_MS);
    t.back();
    t.settle();
    expect(t.typed()).toBe('');
    expect(t.queue.view()).toMatchObject({ state: 'asking', why: 'long', waiting: 1 });
  });

  it('a key that did arrive before a long time away is not asked about', () => {
    const t = rig();
    t.rest();
    t.queue.type('y');
    t.deliver();
    t.drop();
    t.pass(ASK_AFTER_MS);
    t.back();
    t.settle();
    expect(t.typed()).toBe('y');
    expect(t.queue.view().state).toBe('idle');
  });

  it('never sends again to a session server that knows no numbers', () => {
    const t = rig({ numbers: false });
    t.queue.type('a');
    t.drop();
    t.back();
    t.settle();
    expect(t.typed()).toBe('');
    expect(t.queue.view()).toMatchObject({ state: 'asking', why: 'unknown', mayBeTyped: true });
  });

  it('Ctrl+C passes what waits and throws it away', () => {
    const t = rig();
    t.queue.type('a');
    t.pass(HOLD_MS);
    t.queue.type('bcd');
    t.queue.type('\x03');
    expect(t.sent.map((f) => f.data)).toEqual(['a', '\x03']);
    expect(t.queue.view().waiting).toBe(0);
  });

  it('what Ctrl+C threw away comes back once, and goes out only when the user says so', () => {
    const t = rig();
    t.become('editor');
    t.queue.type('a');
    t.pass(HOLD_MS);
    t.queue.type('a long prompt');
    t.queue.type('\x03');
    t.queue.type('\x03');
    t.settle();
    t.pass(LINGER_MS);
    expect(t.queue.view()).toMatchObject({ visible: true, state: 'idle', thrown: 13 });
    expect(t.queue.bringBack()).toBe(true);
    t.settle();
    expect(t.typed()).toBe('a\x03\x03');
    expect(t.queue.view()).toMatchObject({ state: 'asking', why: 'broughtBack', waiting: 13, thrown: 0 });
    expect(t.queue.bringBack()).toBe(false);
    t.queue.sendAnyway();
    t.settle();
    expect(t.typed()).toBe('a\x03\x03a long prompt');
  });

  it('says nothing of what was thrown away as if it had arrived', () => {
    const t = rig();
    t.become('password');
    t.rest();
    t.drop();
    t.queue.type('hunter2');
    t.pass(SHOW_MS);
    expect(t.queue.view().visible).toBe(true);
    t.queue.discard();
    expect(t.queue.view()).toMatchObject({ visible: false, state: 'idle', thrown: 0 });
  });

  it('an Undo with nothing to bring back changes nothing of a text being changed', () => {
    const t = rig();
    t.rest();
    t.drop();
    t.queue.type('kept');
    expect(t.queue.edit()).toBe('kept');
    t.queue.drafted('');
    expect(t.queue.bringBack()).toBe(false);
    t.queue.edited(null);
    expect(t.queue.view().waiting).toBe(4);
  });

  it('does not keep a password that was thrown away', () => {
    const t = rig();
    t.become('password');
    t.rest();
    t.drop();
    t.queue.type('hunter2');
    t.queue.discard();
    expect(t.queue.view().thrown).toBe(0);
    expect(t.queue.bringBack()).toBe(false);
  });

  it('a terminal opened again on the same program loses no key to the numbers of the first', () => {
    const numbers: TypedNumber[] = [];
    for (let i = 0; i < 2; i++) createTypingQueue({ now: () => 0, send: (_, typed) => !!numbers.push(typed) }).type('a');
    expect(numbers[1].run).toBeGreaterThan(numbers[0].run);
  });

  it('Esc is a key like any other', () => {
    const t = rig();
    t.queue.type('\x1b');
    t.settle();
    expect(t.typed()).toBe('\x1b');
  });

  it('shows no letter typed after an Enter until the shell is proven to be back', () => {
    const t = rig();
    t.rest();
    t.queue.type('sudo ls\r');
    t.queue.type('hunter2');
    t.pass(SHOW_MS);
    expect(t.queue.view().pieces).toEqual([{ text: 'sudo ls\r' }, { hidden: 7 }]);
    t.deliver();
    t.hear();
    t.hear();
    expect(t.queue.view().pieces).toEqual([{ hidden: 7 }]);
  });

  // The first case: the link and the session server are fine, and Claude Code reads and redraws late.
  it('waits for the program to show a key, and not for the session server to have it', () => {
    const t = rig();
    t.rest();
    t.hold();
    t.queue.type('fix');
    t.settle();
    t.pass(SHOW_MS);
    expect(t.queue.view()).toMatchObject({ visible: true, state: 'taken', programLate: true, taken: 3, sent: 0, pieces: [{ text: 'fix' }] });
    t.letGo();
    t.settle();
    expect(t.queue.view()).toMatchObject({ visible: true, state: 'idle', taken: 0 });
    t.pass(LINGER_MS);
    expect(t.queue.view().visible).toBe(false);
  });

  it('keeps here what is typed at a program that is late, so it can be changed, and sends it in order', () => {
    const t = rig();
    t.rest();
    t.hold();
    t.queue.type('a');
    t.settle();
    t.pass(HOLD_MS);
    t.queue.type('bx');
    expect(t.queue.view()).toMatchObject({ state: 'waiting', programLate: true, taken: 1, waiting: 2, editable: true });
    expect(t.queue.edit()).toBe('bx');
    t.letGo();
    t.settle();
    expect(t.typed()).toBe('a');
    t.queue.edited('bc');
    t.settle();
    expect(t.typed()).toBe('abc');
  });

  it('a late program is waited for without a question, however long it takes', () => {
    const t = rig();
    t.rest();
    t.hold();
    t.queue.type('a');
    t.settle();
    t.pass(HOLD_MS);
    t.queue.type('b');
    t.pass(ASK_AFTER_MS * 3);
    t.letGo();
    t.settle();
    expect(t.typed()).toBe('ab');
  });

  it('hears that a key was shown before it hears that it arrived', () => {
    const t = rig();
    t.queue.type('a');
    t.queue.shown({ run: t.sent[0].typed.run, through: 1, shows: 'shown', place: 'shell' });
    t.queue.answered({ run: t.sent[0].typed.run, through: 1, shows: 'shown', place: 'shell' });
    expect(t.queue.view()).toMatchObject({ state: 'idle', taken: 0, sent: 0 });
  });

  it('after a lost link learns from the terminal what was shown meanwhile', () => {
    const t = rig();
    t.rest();
    t.hold();
    t.queue.type('a');
    t.settle();
    t.drop();
    t.letGo();
    t.back();
    expect(t.queue.view().taken).toBe(1);
    t.settle();
    expect(t.queue.view().state).toBe('idle');
  });

  it('letters behind a new line in an agent\u2019s box still show, and behind its Enter do not', () => {
    const t = rig();
    t.queue.standsAt({ shows: 'box', place: 'agent' });
    for (const key of ['a', '\n', 'b', '\x1b\r', 'c', '\x1b[200~d\re\x1b[201~', 'f', '\r', 'g']) t.queue.type(key);
    expect(t.queue.view().pieces.map((p) => ('text' in p ? lettersOf(p.text).text : 'hidden' in p ? p.hidden : p))).toEqual(['a\nb\ncd\nef\u23ce', 1]);
  });

  it('counts keys and not characters, and never what the terminal says by itself', () => {
    const t = rig();
    t.drop();
    for (const key of ['\x1b[A', '\x1b[1;5C', '\x1bb', 'x', '\x1b[200~ab\x1b[201~']) t.queue.type(key);
    expect(t.queue.view().waiting).toBe(6);
    expect(['\x1b[I', '\x1b[<35;10;4M', '\x1b[?1;2c', '\x1b[12;4R'].every(saidByTerminal)).toBe(true);
    expect(['\x1b[A', '\x1b', 'I', '\x1b[I\r'].some(saidByTerminal)).toBe(false);
  });

  it('shows on request what it only counted, but never a password', () => {
    const t = rig();
    t.become('editor');
    t.rest();
    t.drop();
    t.queue.type('ihi');
    expect(t.queue.view()).toMatchObject({ pieces: [{ hidden: 3 }], revealable: true });
    t.queue.ask(true);
    expect(t.queue.view()).toMatchObject({ pieces: [{ hidden: 3 }], asked: [{ text: 'ihi' }] });
    // The next key is counted again: the answer was about those that were there.
    t.queue.type('x');
    expect(t.queue.view().asked).toEqual([{ text: 'ihi' }, { hidden: 1 }]);
    t.queue.ask(false);
    expect(t.queue.view().asked).toBeNull();
    const p = rig();
    p.become('password');
    p.rest();
    p.drop();
    p.queue.type('hunter2');
    expect(p.queue.view()).toMatchObject({ revealable: false, editable: false });
    p.queue.ask(true);
    expect([p.queue.view().asked, p.queue.edit()]).toEqual([null, null]);
  });

  // "/exit", Enter, "sudo -i", Enter, a password: all of it typed at an agent that has read none of it.
  it('shows no letter typed behind an Enter that nobody has answered, though the box still stands', () => {
    const t = rig();
    t.queue.standsAt({ shows: 'box', place: 'agent' });
    t.queue.type('/exit\r');
    const { run } = t.sent[0].typed;
    t.queue.answered({ run, through: 1, shows: 'box', place: 'agent' });
    t.queue.type('s');
    t.queue.answered({ run, through: 2, shows: 'box', place: 'agent' });
    t.queue.type('hunter2');
    t.queue.shown({ run, through: 0, shows: 'box', place: 'agent' });
    t.queue.type('x');
    expect(t.queue.view().pieces).toEqual([{ text: '/exit\r' }, { hidden: 9 }]);
  });

  it('keeps to itself what was typed before the program was known to hide it', () => {
    const t = rig();
    t.become('editor');
    t.rest();
    t.queue.type('a');
    const { run } = t.sent[0].typed;
    t.pass(HOLD_MS);
    t.queue.type('hunter2');
    expect(t.queue.view()).toMatchObject({ editable: true, revealable: true });
    t.queue.discard();
    expect(t.queue.view().thrown).toBe(7);
    t.queue.type('hunter3');
    t.queue.shown({ run, through: 0, shows: 'hidden', place: 'editor' });
    // The password was given, and the next program hides nothing.
    t.queue.shown({ run, through: 0, shows: 'unknown', place: 'editor' });
    expect(t.queue.view()).toMatchObject({ waiting: 7, thrown: 0, editable: false, revealable: false });
    t.queue.ask(true);
    expect([t.queue.edit(), t.queue.view().asked, t.queue.bringBack()]).toEqual([null, null, false]);
    t.queue.discard();
    expect(t.queue.view().thrown).toBe(0);
  });

  it('shows no letter typed after somebody else\u2019s Enter, and takes back the ones that came before the word of it', () => {
    for (const shows of ['hidden', 'unknown'] as const) {
      const t = rig();
      t.rest();
      t.queue.type('hun');
      expect(t.queue.view().pieces).toEqual([{ text: 'hun' }]);
      t.queue.shown({ run: 0, through: 0, shows, place: 'shell' });
      t.queue.type('ter2');
      expect(t.queue.view()).toMatchObject({ pieces: [{ hidden: 7 }], revealable: shows === 'unknown' });
    }
  });

  it('a password typed before the word of it comes back through nothing', () => {
    const t = rig();
    t.rest();
    t.queue.type('a');
    t.pass(HOLD_MS);
    t.queue.type('hunter2');
    expect(t.queue.view().pieces).toEqual([{ text: 'ahunter2' }]);
    t.queue.discard();
    t.queue.type('hunter2');
    expect(t.queue.edit()).toBe('hunter2');
    t.queue.shown({ run: 0, through: 0, shows: 'hidden', place: 'shell' });
    expect(t.queue.view()).toMatchObject({ state: 'asking', why: 'elsewhere', pieces: [{ hidden: 8 }], editable: false, revealable: false, thrown: 0 });
    expect(t.queue.bringBack()).toBe(false);
    t.queue.programEnded();
    expect(t.queue.leftOver()).toEqual({ text: '', withheld: true });
  });

  it('what was typed at a screen that could not change keeps its letters', () => {
    const t = rig();
    t.rest();
    t.drop();
    t.queue.type('make');
    t.become('editor');
    t.back();
    // The word that somebody started something may have been lost with the link, and the new screen comes before the answer.
    t.queue.type('hunter2');
    expect(t.queue.view().pieces).toEqual([{ text: 'make' }, { hidden: 7 }]);
    t.settle();
    expect(t.queue.view()).toMatchObject({ why: 'elsewhere', pieces: [{ text: 'make' }, { hidden: 7 }] });
    t.queue.shown({ run: 0, through: 0, shows: 'hidden', place: 'password' });
    expect(t.queue.view()).toMatchObject({ pieces: [{ hidden: 11 }], editable: false, revealable: false });
  });

  it('takes the letters back when an agent\u2019s box shows something else for them, and keeps them while it is half drawn', () => {
    const t = rig();
    t.queue.standsAt({ shows: 'box', place: 'shell' });
    t.queue.type('hunter2');
    t.queue.shown({ run: 0, through: 0, shows: 'unknown', place: 'shell' });
    expect(t.queue.view().pieces).toEqual([{ text: 'hunter2' }]);
    t.queue.shown({ run: 0, through: 0, shows: 'other', place: 'shell' });
    t.queue.type('x');
    expect(t.queue.view().pieces).toEqual([{ hidden: 8 }]);

    const away = rig();
    away.queue.standsAt({ shows: 'box', place: 'shell' });
    away.drop();
    away.queue.type('hunter2');
    expect(away.queue.view().pieces).toEqual([{ text: 'hunter2' }]);
    away.queue.shown({ run: 0, through: 0, shows: 'other', place: 'shell' });
    expect(away.queue.view().pieces).toEqual([{ hidden: 7 }]);
  });

  it('another window takes the terminal: an open Edit closes, keeps its text and sends nothing', () => {
    const t = rig();
    t.queue.standsAt({ shows: 'box', place: 'shell' });
    t.drop();
    t.queue.type('abc');
    expect(t.queue.edit()).toBe('abc');
    t.queue.drafted('abcd');
    t.queue.unheld();
    expect(t.queue.view()).toMatchObject({ pieces: [{ hidden: 4 }], editable: false });
    expect(t.queue.edit()).toBeNull();
    t.queue.heldAgain();
    expect(t.queue.edit()).toBe('abcd');
    t.queue.drafted('');
    t.queue.unheld();
    t.queue.heldAgain();
    expect(t.queue.edit()).toBe('abcd');
  });

  it('text changed after the proof ended does not show as letters', () => {
    const t = rig();
    t.queue.standsAt({ shows: 'box', place: 'shell' });
    t.drop();
    t.queue.type('abc');
    expect(t.queue.edit()).toBe('abc');
    t.queue.repainted();
    t.queue.drafted('abcd');
    expect(t.queue.view().pieces).toEqual([{ hidden: 4 }]);
  });

  it('shows no letter behind an Enter inside one input, in changed text, or in text brought back', () => {
    const t = rig();
    t.rest();
    t.queue.type('sudo ls\rhunter2');
    expect(t.queue.view().pieces).toEqual([{ text: 'sudo ls\r' }, { hidden: 7 }]);

    const u = rig();
    u.rest();
    u.drop();
    u.queue.type('ls');
    u.queue.edit();
    u.queue.edited('sudo ls\nhunter2');
    u.queue.type('x');
    expect(u.queue.view().pieces).toEqual([{ text: 'sudo ls\r' }, { hidden: 8 }]);

    const v = rig();
    v.rest();
    v.drop();
    v.queue.type('sudo ls\r');
    v.queue.discard();
    v.rest();
    v.queue.bringBack();
    v.queue.type('hunter2');
    expect(v.queue.view().pieces).toEqual([{ text: 'sudo ls\r' }, { hidden: 7 }]);
  });

  it('forgets that letters were asked for once another program is in front', () => {
    const t = rig();
    t.become('editor');
    t.rest();
    t.queue.type('ab');
    t.queue.ask(true);
    t.queue.shown({ run: 0, through: 0, shows: 'unknown', place: 'other' });
    expect(t.queue.view()).toMatchObject({ asked: null, pieces: [{ hidden: 2 }] });
  });

  it('changed text sends no line that sent nothing before', () => {
    const cases = [
      ['a\nb\r', 'a\nbc\n', 'a\nbc\r'],
      ['\x1b[200~a\rb\x1b[201~', 'a\nc', '\x1b[200~a\rc\x1b[201~'],
      ['a\rb', 'a\nc', 'a\rc']
    ];
    for (const [typed, changed, goes] of cases) {
      const t = rig();
      t.queue.standsAt({ shows: 'box', place: 'shell' });
      t.drop();
      t.queue.type(typed);
      t.queue.edit();
      t.queue.edited(changed);
      t.back();
      t.settle();
      if (t.queue.view().state === 'asking') t.queue.sendAnyway();
      t.settle();
      expect(t.typed()).toBe(goes);
    }
  });

  it('a key that overtook another goes again in its turn, whichever answer comes first', () => {
    for (const gapFirst of [true, false]) {
      const t = rig();
      t.rest();
      t.queue.type('a');
      t.queue.type('\x03');
      const [a, c] = t.sent.map((s) => s.typed);
      const words = [() => t.queue.refusedBy(c, 'typed-gap', 0), () => t.queue.answered({ run: a.run, through: 1, shows: 'shown', place: 'shell' })];
      for (const word of gapFirst ? words : words.reverse()) word();
      expect(t.sent.map((s) => [s.data, s.typed.seq])).toEqual([['a', 1], ['\x03', 2], ['\x03', 2]]);
      expect(t.queue.view().state).not.toBe('asking');
    }
  });

  it('asks when a key in front was lost on the way, and does not try for ever', () => {
    const t = rig();
    t.queue.type('a');
    t.queue.type('b');
    const [, b] = t.sent.map((s) => s.typed);
    t.queue.answered({ run: b.run, through: 1 });
    for (let i = 0; i < 20 && t.queue.view().state !== 'asking'; i++) t.queue.refusedBy(b, 'typed-gap', 0);
    expect(t.queue.view()).toMatchObject({ state: 'asking', why: 'unknown', waiting: 1 });
    expect(t.sent.length).toBeLessThan(10);
  });

  it('goes on by itself with a session server that began again, and asks only about what was sent twice', () => {
    const t = rig();
    t.rest();
    t.queue.type('a');
    t.settle();
    t.queue.type('b');
    t.queue.type('c');
    const [, b, c] = t.sent.map((s) => s.typed);
    t.queue.refusedBy(b, 'typed-unknown');
    t.queue.refusedBy(c, 'typed-unknown');
    expect(t.sent.slice(3).map((s) => [s.data, s.typed.seq, s.typed.again])).toEqual([['b', 1, undefined], ['c', 2, undefined]]);
    expect(t.queue.view().state).toBe('sent');
    t.drop();
    t.back();
    const again = t.sent.at(-2)!.typed;
    expect(again).toMatchObject({ seq: 1, again: true });
    t.queue.refusedBy(again, 'typed-unknown');
    expect(t.queue.view()).toMatchObject({ state: 'asking', why: 'unknown', mayBeTyped: true, waiting: 2 });
  });

  it('keys typed at a second program do not go to the first with what waited for that', () => {
    const t = rig();
    t.rest();
    t.queue.type('a');
    t.pass(HOLD_MS);
    t.queue.type('b');
    t.front('editor');
    t.hear();
    t.queue.type('c');
    expect(t.queue.view()).toMatchObject({ state: 'asking', why: 'elsewhere', waiting: 2 });
    t.front('shell');
    t.settle();
    expect(t.typed()).toBe('a');
    t.queue.sendAnyway();
    t.settle();
    expect(t.typed()).toBe('abc');
  });

  it.each([['done', 'b!'], ['emptied and put back', null]])('nor when the second one is typed at while the text is being changed: %s', (_, text) => {
    const t = rig();
    t.rest();
    t.queue.type('a');
    t.pass(HOLD_MS);
    t.queue.type('b');
    expect(t.queue.edit()).toBe('b');
    if (text === null) t.queue.drafted('');
    t.front('editor');
    t.hear();
    t.queue.type('c');
    t.queue.edited(text);
    expect(t.queue.view()).toMatchObject({ state: 'asking', why: 'elsewhere' });
    t.front('shell');
    t.settle();
    expect(t.typed()).toBe('a');
    t.queue.sendAnyway();
    t.settle();
    expect(t.typed()).toBe(`a${text ?? 'b'}c`);
  });

  it('what waited for one program and was lost on its way does not go again to another', () => {
    const t = rig();
    t.rest();
    t.queue.type('a');
    t.pass(HOLD_MS);
    t.queue.type('b');
    t.front('editor');
    t.deliver();
    while (t.hear());
    // 'b' goes out under the shell's name while the page knows that the editor is in front, and is lost.
    expect(t.sent.at(-1)).toMatchObject({ data: 'b', typed: { place: 'shell' } });
    t.drop();
    t.back();
    t.settle();
    expect(t.typed()).toBe('a');
    expect(t.queue.view()).toMatchObject({ state: 'asking', why: 'elsewhere', waiting: 1 });
  });

  describe('an edit that ends by itself keeps the text the user had emptied', () => {
    const emptied = () => {
      const t = rig();
      t.rest();
      t.queue.type('x');
      t.drop();
      t.queue.type('abc');
      t.queue.edit();
      t.queue.drafted('');
      return t;
    };
    it('its program ends', () => {
      const t = emptied();
      t.queue.programEnded();
      expect(t.queue.view()).toMatchObject({ state: 'asking', why: 'ended', waiting: 4 });
    });
    it('what was on its way is given up', () => {
      const t = emptied();
      t.back();
      t.queue.refusedBy(t.sent.at(-1)!.typed, 'delivery-uncertain');
      expect(t.queue.view()).toMatchObject({ state: 'asking', why: 'unknown', waiting: 4 });
    });
    it('its program hides what is typed', () => {
      const t = emptied();
      t.queue.standsAt({ shows: 'hidden', place: 'password' });
      expect(t.queue.view()).toMatchObject({ state: 'asking', why: 'elsewhere', waiting: 3 });
    });
    it('Ctrl+C throws it away, and Undo brings it back', () => {
      const t = emptied();
      t.queue.type('\x03');
      expect(t.queue.view().thrown).toBe(3);
      expect(t.queue.bringBack()).toBe(true);
      expect(t.queue.view()).toMatchObject({ why: 'broughtBack', waiting: 4 });
    });
  });

  it('a long paste while the text is being changed stands whole behind it', () => {
    const t = rig();
    t.rest();
    t.drop();
    t.queue.type('ab');
    t.queue.edit();
    t.queue.type('x'.repeat(LONG));
    t.queue.edited('abc');
    expect(t.queue.view()).toMatchObject({ state: 'waiting', why: null, waiting: LONG + 3 });
    t.back();
    t.settle();
    expect(t.typed()).toBe('abc' + 'x'.repeat(LONG));
  });

  it('letters the user asked for are not shown again by themselves after another window had the terminal', () => {
    const t = rig();
    t.drop();
    t.queue.type('abc');
    t.queue.ask(true);
    expect(t.queue.view().asked).toEqual([{ text: 'abc' }]);
    t.queue.edit();
    t.queue.drafted('');
    t.queue.unheld();
    t.queue.heldAgain();
    expect(t.queue.view()).toMatchObject({ asked: null, pieces: [{ hidden: 3 }] });
  });

  it('a key sent again after a lost link that overtakes another keeps the name of its program', () => {
    const t = rig();
    t.rest();
    t.queue.type('a');
    t.queue.type('b');
    t.drop();
    t.back();
    const [a, b] = t.sent.slice(-2).map((s) => s.typed);
    t.queue.refusedBy(b, 'typed-gap', 0);
    t.queue.answered({ run: a.run, through: a.seq, shows: 'shown', place: 'shell' });
    expect(t.sent.at(-1)).toMatchObject({ data: 'b', typed: { again: true, place: 'shell' } });
    expect(t.sent).toHaveLength(5);
  });

  it('a late refusal of a run that was given up says nothing about the keys since', () => {
    const t = rig();
    t.queue.type('a');
    const old = t.sent[0].typed;
    t.queue.programEnded();
    t.queue.type('b');
    t.queue.refusedBy(old, 'typed-closed');
    expect(t.queue.view()).toMatchObject({ state: 'sent', sent: 1, waiting: 0 });
  });

  it('Backspace takes letters back, also ones that are on the screen', () => {
    expect(lettersOf('ab\x7f\x7f\x7f\x7fc')).toEqual({ text: 'c', erased: 2 });
  });

  it('a control key reads as a terminal writes it, an arrow as one key, and Backspace takes back all of it', () => {
    expect(lettersOf('a\x03')).toEqual({ text: 'a^C', erased: 0 });
    expect(lettersOf('a\x1b[A')).toEqual({ text: 'a^[', erased: 0 });
    expect(lettersOf('a\x03\x7f')).toEqual({ text: 'a', erased: 0 });
  });

  describe('a long paste', () => {
    const lines = 'one line of it 😀\r'.repeat(LONG / 18);
    const paste = `\x1b[200~${lines}\x1b[201~`;
    const letters = Array.from(lines).length;

    it('is kept whole while the link is away, and goes as one input, so that its first line starts nothing in front of the rest', () => {
      const t = rig();
      t.rest();
      t.drop();
      t.queue.type(paste);
      t.queue.type('q');
      expect(t.queue.view()).toMatchObject({ state: 'waiting', why: null, waiting: letters + 1 });
      t.back();
      expect(t.sent.map((s) => s.data)).toEqual([paste, 'q']);
    });

    it('without paste marks stays one input at a shell, whose first line may start another program', () => {
      const t = rig();
      t.rest();
      t.drop();
      t.queue.type('w');
      t.queue.type(lines);
      expect(t.queue.view().pieces).toEqual([{ text: 'wone line of it 😀\r' }, { hidden: letters - 17 }]);
      t.back();
      expect(t.sent.map((s) => s.data)).toEqual(['w', lines]);
    });

    it('in parts: what is typed behind one with an Enter in it is not shown, even when the paste it came from starts nothing', () => {
      let run = 0;
      const sent: string[] = [];
      const queue = createTypingQueue({
        now: () => 0, maxSent: 1, maxInput: 512, untilTaken: true,
        send: (data, typed) => { sent.push(data); run = typed.run; return true; }
      });
      queue.standsAt({ shows: 'box', place: 'claude' });
      queue.type(`\x1b[200~${'x'.repeat(600)}\rsudo id\r\x1b[201~`);
      queue.answered({ run, through: 1, shows: 'box', place: 'claude' });
      // The agent has ended, and the user sends the rest to the shell.
      queue.refusedBy({ run, seq: 2 }, 'typed-elsewhere', 1);
      queue.sendAnyway();
      queue.standsAt({ shows: 'shown', place: 'shell' });
      queue.type('hunter2');
      expect(queue.view().pieces.some((p) => 'text' in p && p.text.includes('hunter2'))).toBe(false);
    });

    it.each([['a character', MAX_SHOWN - 1, '😀'], ['a paste mark', MAX_SHOWN - 3, '\x1b[200~ab\x1b[201~']])('is not shown with %s cut in two', (_, before, last) => {
      const t = rig();
      t.queue.standsAt({ shows: 'box', place: 'claude' });
      t.drop();
      t.queue.type('x'.repeat(before));
      t.queue.type(last);
      expect(t.queue.view().pieces).toEqual([{ text: 'x'.repeat(before) }, { more: last === '😀' ? 1 : 2 }]);
    });

    it('that just fits is shown whole, with no rest to count', () => {
      const t = rig();
      t.queue.standsAt({ shows: 'box', place: 'claude' });
      t.drop();
      const text = `\x1b[200~${'x'.repeat(MAX_SHOWN - 6)}`;
      t.queue.type(`${text}\x1b[201~`);
      expect(t.queue.view().pieces).toEqual([{ text }]);
    });

    it('is thrown away by Ctrl+C, which goes at once', () => {
      const t = rig();
      t.rest();
      t.hold();
      t.queue.type('a');
      t.settle();
      t.pass(HOLD_MS);
      t.queue.type(paste);
      t.queue.type('\x03');
      expect(t.sent.map((s) => s.data)).toEqual(['a', '\x03']);
      expect(t.queue.view()).toMatchObject({ waiting: 0, thrown: letters });
    });

    it('is given back whole when its program is over', () => {
      const t = rig();
      t.queue.standsAt({ shows: 'box', place: 'claude' });
      t.drop();
      t.queue.type(paste);
      t.queue.programEnded();
      expect(t.queue.leftOver()).toEqual({ text: lines.replace(/\r/g, '\n'), withheld: false });
    });

    it('is kept whole behind a program that is late', () => {
      const t = rig();
      t.rest();
      t.hold();
      t.queue.type('a');
      t.settle();
      t.pass(HOLD_MS);
      t.queue.type(paste);
      expect(t.queue.view()).toMatchObject({ state: 'waiting', waiting: letters });
      t.letGo();
      t.settle();
      expect(t.sent.map((s) => s.data)).toEqual(['a', paste]);
    });

    it('is shown up to a length, the rest is a number, and the user can still throw it away and bring it back', () => {
      const t = rig();
      t.queue.standsAt({ shows: 'box', place: 'claude' });
      t.drop();
      t.queue.type(paste);
      const shown = t.queue.view().pieces;
      expect(shown).toHaveLength(2);
      const text = (shown[0] as { text: string }).text;
      expect(text.length).toBeLessThanOrEqual(MAX_SHOWN);
      expect(paste.startsWith(text)).toBe(true);
      expect(Array.from(text.replace('\x1b[200~', '')).length + (shown[1] as { more: number }).more).toBe(letters);
      // Its lines are lines, though the end of the paste is not in what is shown.
      expect(lettersOf(text).text).not.toContain('\u23ce');
      expect(t.queue.view().editable).toBe(false);
      t.queue.discard();
      expect(t.queue.view().thrown).toBe(letters);
      expect(t.queue.bringBack()).toBe(true);
      expect(t.queue.view().waiting).toBe(letters);
    });

    it('is a number only where its letters may not show', () => {
      const t = rig();
      t.become('password');
      t.rest();
      t.drop();
      t.queue.type(paste);
      expect(t.queue.view().pieces).toEqual([{ hidden: letters }]);
    });

    it('can be changed as text up to a length', () => {
      const t = rig();
      t.rest();
      t.drop();
      t.queue.type('x'.repeat(MAX_EDITED));
      expect(t.queue.view().editable).toBe(true);
      t.queue.type('y');
      expect(t.queue.view().editable).toBe(false);
      expect(t.queue.edit()).toBeNull();
    });

    it('goes in parts where the way there asks for it, never cut inside a character or a key', () => {
      const sent: string[] = [];
      let run = 0;
      const queue = createTypingQueue({
        now: () => 0, maxSent: 1, maxInput: 16, untilTaken: true,
        send: (data, typed) => { sent.push(data); run = typed.run; return true; }
      });
      queue.type(`x${paste}\x1b[A`);
      for (let seq = 1; seq <= sent.length; seq++) queue.answered({ run, through: seq });
      expect(sent.join('')).toBe(`x${paste}\x1b[A`);
      expect(sent.every((s) => s.length <= 16 && !/[\ud800-\udbff]$|^[\udc00-\udfff]/.test(s))).toBe(true);
      // eslint-disable-next-line no-control-regex
      expect(sent.some((s) => /\x1b(\[(20?[01]?)?)?$/.test(s))).toBe(false);
      expect(queue.view().state).toBe('idle');
    });
  });

  it('has a limit on its way, too, and loses nothing at it', () => {
    const t = rig();
    const text = 'k'.repeat(MAX_SENT * 3);
    for (const key of text) t.queue.type(key);
    expect(t.sent).toHaveLength(MAX_SENT);
    t.settle();
    expect(t.typed()).toBe(text);
  });

  it('keeps what never left when the program ends', () => {
    const t = rig();
    t.rest();
    t.queue.type('a');
    t.pass(HOLD_MS);
    t.queue.type('next');
    t.queue.programEnded();
    expect(t.queue.view()).toMatchObject({ state: 'asking', why: 'ended', sent: 0, waiting: 4 });
    t.queue.discard();
    expect(t.queue.view()).toMatchObject({ state: 'idle', thrown: 4 });
  });
});

/** Every key is another character, so where each one is can be read off. */
function walk(steps: Iterable<number>, faulty: { numbers?: boolean; deaf?: boolean } = {}): string | null {
  const t = rig(faulty);
  t.rest();
  let next = 0x4e00;
  /** `for`: what was in front then. `at`: what the page knew to be, so what the user typed it at. `blind`: typed before the page could know that somebody else's Enter had started something. */
  const typed: { key: string; for: Program; at: Program; drops: number; blind: boolean; behind: boolean }[] = [];
  let anothers = false;
  const key = (behindEnter = false) => {
    const k = String.fromCharCode(next++);
    const goesTo = (p: Program) => (!behindEnter ? p : p === 'shell' ? 'password' : 'shell');
    typed.push({ key: k, for: goesTo(t.program()), at: goesTo(t.known()), drops, blind: anothers && !t.current(), behind: behindEnter });
    return k;
  };
  let discards = 0;
  let forgot = false;
  let broughtBack = false;
  const seen = new Set<string>();
  const allowed = new Set<string>();
  let drops = 0;
  let checked = 0;
  let named = 0;
  /** What the user adds to the text they are changing. */
  let more = '';
  let away = false;
  /** Text thrown away is dropped, on purpose, once it may be a password. */
  let thrown = 0;
  const dropped = () => {
    const now = t.queue.view().thrown;
    if (now < thrown) forgot = true;
    thrown = now;
  };

  for (const step of steps) {
    switch (step) {
      case 0: case 1: t.queue.type(key() + (step ? '\r' : '')); break;
      case 2: t.deliver(); break;
      case 3: t.hear(); break;
      case 4: if (!away) { t.drop(); away = true; drops++; } break;
      case 5: if (away) { t.back(); away = false; } break;
      case 6: t.pass(HOLD_MS); t.queue.tick(); break;
      case 7: t.front('editor'); break;
      case 8:
        if (t.queue.view().state === 'asking' && t.queue.view().why !== 'editing') { for (const k of typed) allowed.add(k.key); t.queue.sendAnyway(); }
        break;
      case 9: {
        const { waiting } = t.queue.view();
        if (waiting) discards++;
        t.queue.discard();
        // A password is not kept, on purpose.
        if (waiting > t.queue.view().thrown) forgot = true;
        break;
      }
      case 10: t.pass(ASK_AFTER_MS); break;
      case 11: if (t.queue.bringBack()) { broughtBack = true; thrown = 0; } break;
      case 12: t.hold(); break;
      case 13: t.letGo(); break;
      case 14: t.another(); anothers = true; break;
      case 15: t.queue.type(`${key()}\r${key(true)}`); break;
      case 16: {
        const open = t.queue.view().why === 'editing';
        const text = t.queue.edit();
        if (text === null) break;
        if (!open) {
          more = String.fromCharCode(next++);
          break;
        }
        typed.push({ key: more, for: t.program(), at: t.known(), drops, blind: false, behind: false });
        allowed.add(more);
        t.queue.edited(`${text}\n${more}`);
        break;
      }
      case 17: t.queue.edited(null); break;
    }
    dropped();
    for (const p of t.queue.view().pieces) if ('text' in p) for (const c of p.text) seen.add(c);

    const got = t.typed().replaceAll('\r', '');
    if (new Set(got).size !== got.length) return `typed twice: ${steps}`;
    if (!broughtBack && [...got].some((c, i) => i > 0 && c < got[i - 1])) return `out of order: ${steps}`;
    for (; named < t.sent.length; named++) {
      const { data, typed: { place } } = t.sent[named];
      if (place !== 'shell' && place !== 'password' && place !== 'editor') continue;
      const other = typed.some((k) => !k.behind && k.at !== place && data.includes(k.key) && !allowed.has(k.key));
      if (other) return `under another program's name: ${steps}`;
    }
    for (; checked < t.got.length; checked++) {
      const { data, by, led } = t.got[checked];
      for (const c of data.replaceAll('\r', '')) {
        const k = typed.find((x) => x.key === c)!;
        // What was typed at the shell before somebody else's Enter is no secret, wherever it ends up.
        if (by === 'password' && seen.has(c) && (!anothers || (k.for === 'password' && !k.blind))) return `a secret was shown: ${steps}`;
        if (by !== k.at && !led && k.drops < drops && !allowed.has(c)) return `into the wrong program: ${steps}`;
      }
    }
  }
  // Nothing vanishes: with the link back and the user's yes, every key they did not throw away has arrived.
  t.queue.edited(null);
  if (away) t.back();
  t.letGo();
  for (let i = 0; i < 60; i++) {
    t.settle();
    t.pass(HOLD_MS);
    t.queue.tick();
    if (t.queue.view().state === 'asking') t.queue.sendAnyway();
  }
  dropped();
  // One thing thrown away comes back; an earlier one is gone, as the user threw away another since.
  if (discards > 1 || forgot) return null;
  if (t.queue.bringBack()) {
    t.queue.sendAnyway();
    for (let i = 0; i < 60; i++) t.settle();
  }
  const missing = typed.map((k) => k.key).filter((k) => !t.typed().includes(k));
  if (missing.length) return `lost ${missing.length}: ${steps}`;
  return t.queue.view().state === 'idle' ? null : `still ${t.queue.view().state}: ${steps}`;
}

/** The fault with as few steps as show it. */
function shortest(steps: number[], fault: string, faulty = {}): string {
  const kind = fault.split(':')[0];
  for (let i = 0; i < steps.length; i++) {
    const less = steps.toSpliced(i, 1);
    const same = walk(less, faulty);
    if (same?.split(':')[0] === kind) return shortest(less, same, faulty);
  }
  return fault;
}

describe('typing queue, walked', () => {
  const ACTIONS = 18;

  it('every sequence of four steps loses, doubles, reorders, misdirects and shows nothing', () => {
    const faults: string[] = [];
    for (let n = 0; n < ACTIONS ** 4 && faults.length < 3; n++) {
      const steps = [0, 1, 2, 3].map((d) => Math.floor(n / ACTIONS ** d) % ACTIONS);
      const fault = walk(steps);
      if (fault) faults.push(fault);
    }
    expect(faults).toEqual([]);
  });

  const random = (seed: number) => () => (seed = (seed * 48271) % 2147483647) / 2147483647;
  const long = (seed: number) => {
    const next = random(seed);
    return Array.from({ length: 40 }, () => Math.floor(next() * ACTIONS));
  };

  it('nor do long ones', () => {
    const faults: string[] = [];
    for (let seed = 1; seed <= 3_000 && faults.length < 3; seed++) {
      const fault = walk(long(seed));
      if (fault) faults.push(shortest(long(seed), fault));
    }
    expect(faults).toEqual([]);
  });

  it('the walk sees a session server that keeps no numbers type a key twice', () => {
    const faults = Array.from({ length: 300 }, (_, i) => walk(long(i + 1), { numbers: false })).filter(Boolean);
    expect(faults.some((f) => f!.startsWith('typed twice'))).toBe(true);
  });

  it('the walk sees a page that is not told of somebody else\u2019s Enter show a secret', () => {
    const faults = Array.from({ length: 300 }, (_, i) => walk(long(i + 1), { deaf: true })).filter(Boolean);
    expect(faults.some((f) => f!.startsWith('a secret was shown'))).toBe(true);
  });

  it('a text being changed keeps what is typed meanwhile behind it, and can be put back', () => {
    const t = rig();
    t.rest();
    t.drop();
    t.queue.type('git psuh');
    expect(t.queue.edit()).toBe('git psuh');
    t.queue.type('\r');
    t.queue.drafted('git pus');
    // The view may go and come back: the draft is the queue's.
    expect(t.queue.edit()).toBe('git pus');
    t.back();
    t.settle();
    expect(t.typed()).toBe('');
    t.queue.edited('git push');
    t.settle();
    expect(t.typed()).toBe('git push\r');

    const u = rig();
    u.rest();
    u.drop();
    u.queue.type('ls');
    u.queue.edit();
    u.queue.drafted('');
    u.queue.edited(null);
    u.back();
    u.settle();
    expect(u.typed()).toBe('ls');
  });

  it('gives back what waited for a program that is over, but no hidden input', () => {
    const t = rig();
    t.rest();
    t.drop();
    t.queue.type('ls -la');
    t.queue.type('\x7f');
    t.queue.type('\r');
    t.queue.type('hunter2');
    t.queue.programEnded();
    // What follows an Enter may answer a password prompt.
    expect(t.queue.leftOver()).toEqual({ text: 'ls -l\n', withheld: true });
    expect(t.queue.view()).toMatchObject({ waiting: 0, thrown: 0 });
    expect(t.queue.leftOver()).toBeNull();
  });

  it('one at a time and in parts where the way there asks for it', () => {
    const sent: string[] = [];
    let run = 0;
    const queue = createTypingQueue({
      now: () => 0, maxSent: 1, maxInput: 4, untilTaken: true,
      send: (data, typed) => { sent.push(data); run = typed.run; return true; }
    });
    queue.type('abcdefghij');
    queue.type('k');
    expect(sent).toEqual(['abcd']);
    for (let seq = 1; seq <= 3; seq++) queue.answered({ run, through: seq });
    expect(sent).toEqual(['abcd', 'efgh', 'ijk']);
    expect(queue.view().state).toBe('idle');
  });
});

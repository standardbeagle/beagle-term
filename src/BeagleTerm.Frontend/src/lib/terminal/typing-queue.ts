/**
 * What the user typed into a terminal and its program has not been given yet: the one owner of when a key goes out, when it
 * waits, when it is sent again and when the user is asked.
 *
 * Each input is numbered (run, seq). The session server writes a number once and in order (`TypedKeys.cs`), and answers it.
 * So a key whose answer never came is sent again under its own number: it can be neither lost nor typed twice. The places
 * a key can be:
 *
 * - `sent`     on its way, no answer yet. It cannot be taken back.
 *              One that overtook another (Ctrl+C passes the queue, and a phone's requests may swap) goes again in its turn.
 * - `taken`    the terminal has it and its program has not shown it yet (`TypedEcho.cs` says when it has): a program on a host
 *              short of CPU reads and redraws late. It cannot be taken back either.
 * - `waiting`  still here: the link is away, or nothing has been answered or shown for {@link HOLD_MS}. It goes only to
 *              the program it was typed for.
 * - `asking`   still here, and it does not leave without the user: the program it was meant for has ended or is no longer in
 *              front, the wait was long, or nobody can tell whether some of it was typed already.
 * - `thrown`   thrown away by the user or by Ctrl+C, which an agent's input box takes for "clear" as a shell does. The last such
 *              text can be brought back once; it then waits for the user's word. A password is not kept for that.
 * - gone       shown by its program.
 *
 * Letters may be shown only if they were typed while the session server had proven that the shell was reading a command line, or
 * an agent it knows its input box (it alone decides that), and no key in front of them could have started something else. That
 * holds for one input with an Enter in it, for changed text and for text brought back, too. Everything else is a count, which is
 * always safe. Once the program is known to hide what is typed, nothing that is still on its way is shown again.
 *
 * Pure: clock and sending are injected, nothing is logged, and the text never leaves this object except through `send`,
 * `view().pieces`.
 */

/** Not shown by the program this long: the user is told. On a link that always takes long, later ({@link MAX_SHOW_MS}). */
export const SHOW_MS = 250;
/** However slow the link is, the user is told by then. */
export const MAX_SHOW_MS = 1_000;
/** So many answers are looked at for what the link takes. When nothing holds it up, that is the quickest of them. */
const ANSWERS_KEPT = 8;
/** On a link whose answers usually take this long, letters are drawn as they are typed; until they usually take less than {@link QUICK_MS}. */
export const SLOW_MS = 40;
export const QUICK_MS = 25;
/** Shown at least this long after the last key was answered, so a link that comes and goes does not flicker. */
export const LINGER_MS = 400;
/** Not shown this long: what is typed next stays here, where it can still be taken back. */
export const HOLD_MS = 2_000;
/** Kept longer than this behind a lost link, the keys are not sent without asking. */
export const ASK_AFTER_MS = 30_000;
/** Inputs on their way at once; well under the session server's own 256. */
export const MAX_SENT = 64;
/**
 * Keys that waited go out together, up to this many characters. A longer input stays one, as it is when nothing waits: cut, the
 * rest of a paste would stand behind its own first line, and that may start another program.
 */
const CHUNK = 1_024;
/** The longest input in characters. As UTF-8 in base64 it still fits in one message to BeagleTerm (72 MB); a longer one goes in parts. */
const MAX_INPUT = 16 * 1024 * 1024;
/** Letters the view shows. What is kept has no limit, and the rest of it is counted ({@link TypedPiece}). */
export const MAX_SHOWN = 4_096;
/** What waits may be changed as text up to this length: a text box is slow with more, and so is each key in it. */
export const MAX_EDITED = 100_000;
/** No key is longer. */
const LONGEST_KEY = 8;
/** So often may one input overtake another before nobody believes that it will arrive in its turn. */
const MAX_OVERTAKES = 5;
/** A place no program is ever in: the session server then says whether it has the key, and never types it. */
const NOWHERE = '?';

const CTRL_C = '\x03';
/* eslint-disable no-control-regex */
/** Anything that acts instead of adding a letter; Backspace only takes one back. */
const ACTS = /[\x00-\x07\x09-\x1f]/;
/** In an agent's box these make a new line and submit nothing: Ctrl+J, Alt+Enter, Shift+Enter, and all of a paste. */
const BOX_LINES = /\x1b\[200~[\s\S]*?\x1b\[201~|\x1b\r|\x1b\[13;2u|\n/g;
const PASTE = /\x1b\[200~([\s\S]*?)\x1b\[201~/g;
/** The same, also one whose end is not there: only its first letters are shown. */
const PASTE_BEGUN = /\x1b\[200~([\s\S]*?)(?:\x1b\[201~|$)/g;
const PASTE_MARKS = /\x1b\[20[01]~/g;
/** One key that is more than one character: an arrow, Alt+letter, F5. */
const LONG_KEY = /\x1b(?:\[[\d;?<>]*[ -/]*[@-~]|O.|[\s\S])/g;
/** Backspace, and what is written as two characters (^C). */
const EDITS = /[\x00-\x09\x0b-\x1f\x7f]/;
/** Keys that are neither text nor an Enter or a Backspace. */
const NO_TEXT = /[\x00-\x07\x09\x0b\x0c\x0e-\x1f]/;
/** A paste, one key, or one character: what acts as one. */
const TOKENS = new RegExp(`${PASTE.source}|${LONG_KEY.source}|[\\s\\S]`, 'g');
/** What a terminal says by itself: its focus, its mouse, answers to queries. */
const SAID = /^(?:\x1b\[[IO]|\x1b\[<[\d;]*[Mm]|\x1b\[M[\s\S]{3}|\x1b\[[?>]?[\d;]*[cRn]|\x1b\[\?[\d;]*\$?[uy]|\x1b[P\]][^\x07\x1b]*(?:\x07|\x1b\\))+$/;
/* eslint-enable no-control-regex */

/** Not one letter of one cell, nor a Backspace: nothing is drawn ahead from here on. */
// eslint-disable-next-line no-control-regex
const NOT_AHEAD = /[^\x08\x20-\x7f\u00a1-\u00ac\u00ae-\u02ff\u0370-\u0482\u048a-\u052f]/;
/** More than this is no typing. */
const MAX_AHEAD = 256;
/** The screen follows the word on it at once, or a round trip later when it was lost on the way. */
const PASSING_MS = 1_000;
const FROMS_KEPT = 8;

/** Nobody typed this: it is never counted, kept or sent again. */
export const saidByTerminal = (data: string) => SAID.test(data);

/** Where it shows: `shown` on the shell's line, `box` in the input box of an agent. `other`: that box shows something else for it. */
export type Shows = 'shown' | 'box' | 'hidden' | 'other' | 'unknown';
export type AskWhy = 'editing' | 'broughtBack' | 'ended' | 'elsewhere' | 'long' | 'away' | 'unknown' | 'refused';

export interface TypedNumber { run: number; seq: number; again?: true; place?: string }
export interface TypedAnswer { run: number; through: number; shows?: Shows; place?: string | null }
/** Where the next letter would appear on the program's screen (`TypingPoint`). `before`: what its row shows up to there. */
export interface TypingPoint { row: number; col: number; left: number; cols: number; rows: number; before: string; box: boolean }
/** How far the program has shown them (`process:typed`). */
export interface TypedShown extends TypedAnswer { at?: TypingPoint | null }
/** The terminal as it stands (`process:typing`). `shown`: how far this page's keys were shown, null when none of them waits. */
export interface TypingStand { shows: Shows; place: string | null; at?: TypingPoint | null; shown?: { run: number; through: number } | null }

/** Letters that may be shown, or only how many there are. `more`: letters that may be shown and are too many for it. */
export type TypedPiece = { text: string } | { hidden: number } | { more: number };

export interface TypingQueueView {
  /** There is something to say: keys are late or waiting, or the user is asked. */
  visible: boolean;
  state: 'idle' | 'taken' | 'sent' | 'waiting' | 'asking';
  /** It is the program that is late, and not the link. */
  programLate: boolean;
  why: AskWhy | null;
  /** Keys the terminal has and its program has not shown, keys sent without an answer, and keys still here. */
  taken: number;
  sent: number;
  waiting: number;
  /** When the oldest of them was typed. */
  since: number | null;
  pieces: TypedPiece[];
  /** The same with the letters the user asked to see ({@link TypingQueue.ask}); null when they asked for none. Not for the cursor. */
  asked: TypedPiece[] | null;
  /** Where the letters belong, while that is known. */
  at: TypingPoint | null;
  /** What waits may be changed as text. */
  editable: boolean;
  /** The user may ask to see all of it ({@link TypingQueue.ask}). */
  revealable: boolean;
  /** Some of the kept text may have been typed already. */
  mayBeTyped: boolean;
  /** Characters thrown away last, which {@link TypingQueue.bringBack} returns. The note offers it while there are any. */
  thrown: number;
  /** How often text was thrown away, also text that can't be brought back. */
  discards: number;
}

export interface TypingQueueDeps {
  now(): number;
  /** Hands one input to the link. False: the link is away and nothing left. */
  send(data: string, typed: TypedNumber): boolean;
  /** Inputs on their way at once. One where the way there may swap two (a phone). */
  maxSent?: number;
  /** The longest input the way there takes, in characters; a longer one goes in parts. */
  maxInput?: number;
  /** Nobody will tell this page what the program has shown (a phone): a key is done once the terminal has it. */
  untilTaken?: boolean;
}

/**
 * Letters to draw before their program shows them: `text` is all that was typed since the next letter went to `at`. The newest place comes
 * first; an earlier one holds while the window's screen is behind the word on it. `all`: nothing else is on its way. `passing`: some of
 * it ends with time.
 */
export interface TypingAhead { from: { at: TypingPoint; text: string }[]; all: boolean; passing: boolean }

/** What was kept for a program that is over. `withheld`: some of it may have been hidden input and is not in `text`. */
export interface LeftOver { text: string; withheld: boolean }

/**
 * Runs are counted for the whole page, as the session server knows the page by one name (`TYPIST`): a terminal's second queue
 * that began at run 1 again would have its first keys answered as typed before, and lose them. One queue a terminal at a time.
 */
let runs = 0;

/**
 * `open`: its letters may show, as they were typed at a proven place, in an agent's `box` or at the shell. `secret`: its program may
 * have been the one that hides what is typed. `asked`: the user has asked to see it. `away`: typed while the link was away.
 * `input`: the pieces of one input have the same, and leave together. `keys` and `acts` are read off `data` once ({@link pieceOf}): it may be a paste of many megabytes, and the view is made ten times a second.
 */
interface Piece { readonly data: string; readonly keys: number; readonly acts: boolean; open: boolean; box: boolean; secret: boolean; asked: boolean; away: boolean; at: number; input: number }
/** `guard`: the only place it may be typed into. `early`: it came before the one in front of it, and goes again once that one is there. */
interface Sent { seq: number; pieces: Piece[]; sentAt: number; place: string | null; guard: string | null; again: boolean; early: boolean; overtook: number; undone?: boolean }

/** Keys, not characters: an arrow is one, a paste is as many as its letters. */
function count(s: string): number {
  const keys = s.replace(PASTE_MARKS, '').replace(LONG_KEY, '.');
  let n = keys.length;
  for (let i = 1; i < keys.length; i++) if (isPair(keys, i)) { n--; i++; }
  return n;
}
/** The two halves of one character stand on both sides of `at`. */
const isPair = (s: string, at: number) =>
  s.charCodeAt(at) >= 0xdc00 && s.charCodeAt(at) <= 0xdfff && s.charCodeAt(at - 1) >= 0xd800 && s.charCodeAt(at - 1) <= 0xdbff;
const acts = (data: string, box: boolean) => ACTS.test(box ? data.replace(BOX_LINES, '') : data);
const pieceOf = (data: string, as: Omit<Piece, 'data' | 'keys' | 'acts'>): Piece => ({ ...as, data, keys: count(data), acts: acts(data, as.box) });
/** It may start something else, so what is behind it is typed at nobody knows what. */
const starts = (p: Piece) => p.acts;
/** The length of what is typed up to and with the first key that acts. */
function throughAct(data: string, box: boolean): number {
  if (!acts(data, box)) return data.length;
  let length = 0;
  for (const [token] of data.matchAll(TOKENS)) {
    length += token.length;
    if (acts(token, box)) break;
  }
  return length;
}
const textOf = (pieces: Piece[]) => pieces.map((p) => p.data).join('');
const keysIn = (pieces: Piece[]) => pieces.reduce((n, p) => n + p.keys, 0);
const lengthOf = (pieces: Piece[]) => pieces.reduce((n, p) => n + p.data.length, 0);

export function createTypingQueue(deps: TypingQueueDeps) {
  const maxSent = deps.maxSent ?? MAX_SENT;
  const maxInput = deps.maxInput ?? MAX_INPUT;
  let run = ++runs;
  let lastSeq = 0;
  let sent: Sent[] = [];
  let taken: Sent[] = [];
  /** The last key of this run its program has shown. It may be told before the answer to that key. */
  let shownThrough = 0;
  /** The last key of this run the terminal has. */
  let arrivedThrough = 0;
  let at: TypingPoint | null = null;
  /** Why it asked before the user began to change the text. */
  let whyBefore: AskWhy | null = null;
  /** What the user began to change, and how many of `waiting`, from the front, stand for it now. */
  let asItWas: Piece[] = [];
  let changing = 0;
  let waiting: Piece[] = [];
  let inputs = 0;
  let thrown: Piece[] = [];
  let discards = 0;
  let why: AskWhy | null = null;
  let mayBeTyped = false;
  let linkUp = true;
  /** The session server knows the numbers. False for an older one, and until it has shown it: then nothing is sent again. */
  let numbered = false;
  let shows: Shows = 'unknown';
  let place: string | null = null;
  /** Another window has the terminal: whether its program hides what is typed is not told here. */
  let elsewhere = false;
  /** `meantFor`: the program in front when the first was typed, the only one they go to. `wasAway`: the link was lost meanwhile. */
  let wasAway = false;
  let meantFor: string | null = null;
  let late = false;
  /** How long the last answers took. */
  let took: number[] = [];
  /** Twice what the link takes anyway: a far host is not late with every key. */
  const lateAfter = () => (took.length ? Math.min(MAX_SHOW_MS, Math.max(SHOW_MS, 2 * Math.min(...took))) : SHOW_MS);
  /** The usual answer takes long enough to be seen. */
  let slow = false;
  /** Places the next letter went to, the newest last, and what the program has shown since each. */
  let froms: { at: TypingPoint; typed: string; until: number }[] = [];
  let lingerUntil = 0;

  function put(pieces: Piece[], guard: string | null): boolean {
    const seq = lastSeq + 1;
    if (!deps.send(textOf(pieces), { run, seq, ...(guard ? { place: guard } : {}) })) {
      linkDown();
      return false;
    }
    lastSeq = seq;
    sent.push({ seq, pieces, sentAt: deps.now(), place, guard, again: false, early: false, overtook: 0 });
    return true;
  }

  /** Under its own number: the session server types it if it has not. */
  function putAgain(s: Sent, guard: string | null): boolean {
    if (!deps.send(textOf(s.pieces), { run, seq: s.seq, again: true, ...(guard === null ? {} : { place: guard }) })) {
      linkDown();
      return false;
    }
    [s.sentAt, s.again, s.early, s.undone] = [deps.now(), true, false, false];
    return true;
  }

  /** The user is asked, once they are done with what they are changing. */
  function question(reason: AskWhy) {
    if (why === 'editing') whyBefore ??= reason;
    else why ??= reason;
  }

  function keep(piece: Piece) {
    // A field emptied while it is changed still stands for what waited.
    if (!waiting.length && why !== 'editing') {
      meantFor = place;
      wasAway = !linkUp;
    } else if (meantFor !== null && place !== null && place !== meantFor) {
      // Typed at another program than what waits already, and all of it goes to one: the user says which.
      question('elsewhere');
    }
    waiting.push(piece);
  }

  /** One input, in two where a key in it acts: what stands behind that is typed at nobody knows what. */
  function piecesOf(data: string, open: boolean, box: boolean, typedAt: number): Piece[] {
    const as = { open, box, secret: shows === 'hidden', asked: false, away: !linkUp, at: typedAt, input: ++inputs };
    const first = open ? throughAct(data, box) : data.length;
    return first === data.length ? [pieceOf(data, as)] : [pieceOf(data.slice(0, first), as), pieceOf(data.slice(first), { ...as, open: false })];
  }

  /** Nothing behind a key that acts is open, wherever text was put in front of it. */
  function closeBehindActs() {
    let behind = false;
    for (const p of pending()) {
      if (behind) p.open = false;
      behind ||= starts(p);
    }
  }

  function setWaiting(pieces: Piece[]) {
    waiting = pieces;
    closeBehindActs();
    if (!pieces.length && why !== 'editing') wasAway = false;
  }

  const stalled = () => {
    const now = deps.now();
    return (sent.length > 0 && now - sent[0].sentAt >= HOLD_MS) || (taken.length > 0 && now - taken[0].pieces[0].at >= HOLD_MS);
  };

  /** Sends what waited, in order, as far as it may go now. */
  function pump() {
    while (linkUp && !why && waiting.length && !stalled() && sent.length < maxSent) {
      if (wasAway && deps.now() - waiting[0].at >= ASK_AFTER_MS) return void (why = 'long');
      // Where the program cannot be named, nobody can promise that the keys go to the one they were meant for.
      if (wasAway && meantFor === null) return void (why = 'away');
      const [chunk, rest] = cut(waiting, maxInput);
      if (!put(chunk, meantFor)) return;
      setWaiting(rest);
    }
  }

  function type(data: string): void {
    if (!data) return;
    const pieces = piecesOf(data, (shows === 'shown' || shows === 'box') && !pending().some(starts), shows === 'box', deps.now());
    // A key that acts may start a program that hides what is typed: letters after it need a new proof.
    if (pieces.some(starts)) shows = 'unknown';
    if (data === CTRL_C) {
      // Never behind a queue. What waited is what Ctrl+C throws away in a terminal, too.
      discard();
      if (linkUp && put(pieces, null)) return;
    } else if (!waiting.length && !why && linkUp && !stalled() && sent.length < maxSent && data.length <= maxInput && put(pieces, null)) return;
    pieces.forEach(keep);
    if (data.length > maxInput) pump();
  }

  /** The session server has the key. `null`: an older one, which knows no numbers and answers in order. */
  function answered(answer: TypedAnswer | null): void {
    if (!answer) {
      numbered = false;
      sent.shift();
      return pump();
    }
    numbered = true;
    if (answer.run !== run) return;
    arrived(answer.through);
    // The word that this key was shown was here first, and is newer: it may have overtaken the answer on the way.
    if (answer.through > shownThrough || answer.shows === 'hidden') stands(answer);
    if (!linkUp || goAgain()) pump();
  }

  /** The next one came too early the first time. */
  const goAgain = () => !sent[0]?.early || putAgain(sent[0], sent[0].guard);

  /** The terminal has every key through `through`. The answer says so, or the word that it was shown, which may overtake the answer. */
  function arrived(through: number) {
    const it = sent.find((s) => s.seq === through);
    if (it && !it.again) {
      took = [...took, deps.now() - it.sentAt].slice(-ANSWERS_KEPT);
      const usual = took.toSorted((a, b) => a - b)[took.length >> 1];
      slow = usual >= (slow ? QUICK_MS : SLOW_MS);
    }
    arrivedThrough = Math.max(arrivedThrough, through);
    if (!deps.untilTaken) taken.push(...sent.filter((s) => s.seq <= through && s.seq > shownThrough));
    sent = sent.filter((s) => s.seq > through);
  }

  function stands(answer: { shows?: Shows; place?: string | null }) {
    const moved = place !== (answer.place ?? null);
    place = answer.place ?? null;
    if (moved) {
      ask(false);
      froms = [];
    }
    if (answer.shows === 'hidden') return hides();
    const proven = answer.shows === 'shown' || answer.shows === 'box';
    // It says what the terminal shows after that key. One that acts and is not answered yet may change it.
    const acting = pending().some(starts);
    const other = answer.shows === 'other';
    if (!proven && (moved || other || !acting)) doubt(moved || other, other);
    shows = proven && !acting ? answer.shows! : 'unknown';
  }

  /** What was typed at the screen the proof was about stays proven: while the link was away it could not change. */
  const typedAway = (p: Piece) => p.open && p.away;

  /** The proof is over, by somebody else's key perhaps, and what is still on its way may have been typed after that. */
  function doubt(differs: boolean, awayToo = false) {
    shows = 'unknown';
    froms = differs ? [] : froms.filter((f) => f.at.box);
    // An agent's box is lost for a moment whenever it is drawn in two parts.
    for (const p of [...pending(), ...asItWas, ...thrown]) if ((awayToo || !typedAway(p)) && (differs || !p.box)) p.open = false;
  }

  /** The page's own screen shows that something else may be reading now. */
  function unproven(): void {
    if (shows === 'shown' || shows === 'box') doubt(true);
  }

  /**
   * The screen is about to be painted anew, after a link was away or another window had the terminal. A word on what typing shows
   * may have been lost meanwhile. What is there was typed at the old screen; what comes next needs a new proof.
   */
  function repainted(): void {
    froms = [];
    if (shows !== 'hidden') shows = 'unknown';
  }

  /** Another window has the terminal: this one hears no more of it, so it shows no letter until it has it back. */
  function unheld(): void {
    elsewhere = true;
    ask(false);
    refill();
    if (shows !== 'hidden') doubt(true, true);
    if (why === 'editing') closeEdit();
  }

  /** The edit ends without the user. What they emptied to type it anew is all there is of it. */
  function refill(): void {
    if (why === 'editing' && !changing) setWaiting([...asItWas, ...waiting]);
  }

  /** This window is told again. */
  function heldAgain(): void {
    elsewhere = false;
  }

  /** The program hides what is typed. What was typed before that was known may be its password. */
  function hides() {
    shows = 'hidden';
    froms = [];
    refill();
    for (const p of [...pending(), ...asItWas]) [p.secret, p.open, p.asked] = [true, false, false];
    thrown = [];
    if (why !== 'editing' || ![...waiting, ...asItWas].some((p) => p.secret)) return;
    closeEdit();
  }

  /** The text goes off the screen as the user left it, and not to the program without them. */
  function closeEdit(): void {
    why = waiting.length ? (whyBefore ?? 'elsewhere') : null;
    asItWas = [];
  }

  /** The program has shown them so far. What stands behind it is late until the next word. */
  function shown(answer: TypedShown): void {
    // Another's key, or an old one of this page, says nothing about these. What typing shows now is so all the same.
    let gone: Piece[] = [];
    if (answer.run === run) {
      numbered = true;
      shownThrough = Math.max(shownThrough, answer.through);
      gone = [...taken, ...sent].filter((s) => s.seq <= shownThrough).flatMap((s) => s.pieces);
      arrived(shownThrough);
      taken = taken.filter((s) => s.seq > shownThrough);
    } else froms = [];
    at = answer.at ?? null;
    stands(answer);
    placed(gone);
    pump();
  }

  /**
   * One input was not taken, or nobody answered it (`code` absent). `through`: the last number of its run that the session
   * server has, where it said so.
   */
  function refusedBy({ run: of, seq }: { run: number; seq: number }, code: string | undefined, through = 0): void {
    const it = sent.find((s) => s.seq === seq);
    // A late word about a run that was given up says nothing about this one.
    if (of !== run || !it) return;
    arrived(Math.min(through, seq - 1));
    switch (code) {
      // It never left, or its answer was lost: sent again under its own number once the link is back.
      case undefined: case 'link-down': case 'not-connected': case 'unknown-session-manager': case 'unreachable': return linkDown();
      // It says that it did nothing with this key, so this one can go again whether or not the numbers are known there.
      case 'upgrading':
        it.undone = true;
        return linkDown();
      // The program asks for a secret, and this was typed at it.
      case 'secret-prompt':
        giveUp('refused', false);
        return hides();
      // The session server keeps what an ended program did not read, and gives it back itself (process:take-unread).
      case 'process-exited': case 'not-found': return programEnded();
      case 'daemon-restarted': return giveUp('ended', true);
      case 'typed-gap':
        // It overtook one that is still on its way, and waits for that one's answer. With none in front, a key was lost on the way.
        if (++it.overtook > MAX_OVERTAKES || (sent[0] === it && arrivedThrough !== seq - 1)) return giveUp('unknown', true);
        it.early = true;
        if (linkUp && goAgain()) pump();
        return;
      case 'typed-unknown':
        // A session server that began again knows nothing of this run. What was sent once and refused was never typed.
        if (sent[0] === it && !sent.some((s) => s.again)) return beginAgain();
        return giveUp('unknown', true);
      case 'delivery-uncertain': case 'typed-closed': return giveUp('unknown', true);
      case 'typed-elsewhere': return giveUp(deps.now() - sent[0].pieces[0].at >= ASK_AFTER_MS ? 'long' : 'elsewhere', false);
      default: return giveUp('refused', false);
    }
  }

  /** What was on its way is kept in front of what waited. A new run closes the old numbers, so none of it is typed late. */
  function giveUp(reason: AskWhy, uncertain: boolean) {
    if (sent.length && uncertain) mayBeTyped = true;
    const back = sent.flatMap((s) => s.pieces);
    newRun();
    refill();
    setWaiting([...back, ...waiting]);
    // The word on what typing shows was about the program these were for.
    shows = shows === 'hidden' ? shows : 'unknown';
    if (waiting.length) why = reason;
  }

  function beginAgain() {
    const first = sent;
    newRun();
    for (const [i, s] of first.entries()) {
      if (put(s.pieces, s.guard)) continue;
      setWaiting([...first.slice(i).flatMap((f) => f.pieces), ...waiting]);
      wasAway = true;
      return;
    }
  }

  function newRun() {
    [sent, taken, froms] = [[], [], []];
    run = ++runs;
    lastSeq = shownThrough = arrivedThrough = 0;
  }

  function linkDown(): void {
    linkUp = false;
    if (waiting.length || why === 'editing') wasAway = true;
  }

  function linkBack(): void {
    linkUp = true;
    if (!numbered && sent.some((s) => !s.undone)) return giveUp('unknown', true);
    for (const s of sent) {
      const old = deps.now() - s.pieces[0].at >= ASK_AFTER_MS;
      // It keeps that name if it overtakes another now and has to go once more.
      s.guard = old ? NOWHERE : (s.guard ?? s.place ?? NOWHERE);
      if (!putAgain(s, s.guard)) return;
    }
    pump();
  }

  function programEnded(): void {
    // What was on its way when the link went may never have arrived; what did, the session server gives back itself.
    const back = linkUp ? [] : sent.flatMap((s) => s.pieces);
    newRun();
    refill();
    if (back.length) {
      mayBeTyped = true;
      setWaiting([...back, ...waiting]);
    }
    at = null;
    if (waiting.length) why = 'ended';
  }

  /** The user's yes: into the program that is in front now. */
  function sendAnyway(): void {
    why = null;
    mayBeTyped = false;
    wasAway = false;
    meantFor = null;
    pump();
  }

  /** Throws away what is still here; what is on its way cannot be called back. A second one with nothing here keeps the first's. */
  function discard(): void {
    refill();
    if (waiting.length) {
      thrown = waiting.filter((p) => !p.secret);
      discards++;
    }
    setWaiting([]);
    why = null;
    mayBeTyped = false;
    // What was thrown away did not arrive, so nothing says "All sent" of it.
    if (!pending().length) [late, lingerUntil] = [false, 0];
  }

  /** The text thrown away last, once, in front of what was typed since. Nothing of it goes out without the user. False: there is none. */
  function bringBack(): boolean {
    if (!thrown.length) return false;
    refill();
    setWaiting([...thrown, ...waiting]);
    thrown = [];
    why = 'broughtBack';
    return true;
  }

  /** What is still here, for the pane to offer once its program is over. It leaves the queue. */
  function leftOver(): LeftOver | null {
    if (!waiting.length) return null;
    const plain = waiting.filter((p) => p.open && !p.secret && !NO_TEXT.test(p.data.replace(PASTE_MARKS, '')));
    const left = { text: fold(textOf(plain), '\n').text, withheld: plain.length < waiting.length };
    discard();
    thrown = [];
    return left;
  }

  /** The user closed the note: the text is gone for good. */
  function forgetThrown(): void {
    thrown = [];
  }

  /** The terminal as it stands now; asked for after a link was away, and while nothing is typed. */
  function standsAt(state: TypingStand): void {
    numbered = true;
    if (!state.shown || state.shown.run !== run) taken = [];
    else if (state.shown.through < shownThrough) return pump(); // A newer word was here first.
    else {
      shownThrough = Math.max(shownThrough, state.shown.through);
      taken = taken.filter((s) => s.seq > shownThrough);
    }
    at = state.at ?? null;
    froms = [];
    stands(state);
    placed([]);
    pump();
  }

  /** What waits, as text to change, and it stays here meanwhile. Null when it holds a secret or keys that are no text, or is too long for that. */
  function edit(): string | null {
    if (why !== 'editing') {
      if (!editable()) return null;
      whyBefore = why;
      why = 'editing';
      asItWas = waiting;
      changing = waiting.length;
    }
    return textOf(waiting.slice(0, changing)).replace(PASTE_MARKS, '').replace(/\r/g, '\n');
  }

  // eslint-disable-next-line no-control-regex
  const editable = () => !elsewhere && waiting.length > 0 && lengthOf(waiting) <= MAX_EDITED && !waiting.some((p) => p.secret || /[\x00-\x08\x0b\x0c\x0e-\x1f\x7f]/.test(p.data.replace(PASTE_MARKS, '')));

  /** The text as the user has it so far; nothing goes out. What was typed meanwhile stays behind it. */
  function drafted(text: string): void {
    if (why !== 'editing') return;
    const data = keysOf(text, textOf(asItWas), asItWas.every((p) => p.box));
    const later = waiting.slice(changing);
    const now = data ? piecesOf(data, (shows === 'shown' || shows === 'box') && asItWas.every((p) => p.open), asItWas.every((p) => p.box), asItWas[0]?.at ?? deps.now()) : [];
    setWaiting([...now, ...later]);
    changing = now.length;
  }

  /** The user is done with it; `null` puts it back as it was. */
  function edited(text: string | null): void {
    if (why !== 'editing') return;
    if (text === null) setWaiting([...asItWas, ...waiting.slice(changing)]);
    else drafted(text);
    asItWas = [];
    why = waiting.length ? whyBefore : null;
    pump();
  }

  const revealable = () => !elsewhere && shows !== 'hidden' && !!pending().length && !pending().some((p) => p.secret);

  /** The user asks to see what is there now, or not any more. What is typed later is counted again: it may be a password. */
  function ask(on: boolean): void {
    const may = on && revealable();
    for (const p of pending()) p.asked = may;
    if (!may) for (const p of asItWas) p.asked = false;
  }

  const pending = () => [...taken, ...sent].flatMap((s) => s.pieces).concat(waiting);

  /** It may be drawn: typed where the session server had said that it shows, and not taken back since. */
  const open = (p: Piece) => p.open && !p.secret && shows !== 'hidden';

  /** The program has shown `gone`, and the next letter goes to `at`, as far as that is known. */
  function placed(gone: Piece[]) {
    if (gone.some((p) => starts(p) || !open(p))) froms = [];
    const now = deps.now();
    for (const f of froms) {
      f.typed += textOf(gone);
      // Its screen may not have come yet, though the word on it has.
      if (at || f.at.box) f.until = Math.min(f.until, now + PASSING_MS);
    }
    if (at) froms.push({ at, typed: '', until: Infinity });
    froms = froms.filter((f) => f.until > now && f.typed.length <= MAX_AHEAD).slice(-FROMS_KEPT);
  }

  /**
   * What to draw before the program shows it, on a slow link ({@link SLOW_MS}): the letters up to the first key that does more than
   * add or take back one. Null: nothing may be drawn, and what is drawn goes.
   */
  function ahead(): TypingAhead | null {
    if (!slow || elsewhere || why || shows === 'hidden') return null;
    const all = pending();
    const closed = all.findIndex((p) => !open(p));
    const typed = textOf(closed < 0 ? all : all.slice(0, closed));
    let every = closed < 0;
    const from: TypingAhead['from'] = [];
    const now = deps.now();
    froms = froms.filter((f) => f.until > now);
    for (const f of froms.toReversed()) {
      const keys = f.typed + typed;
      const end = keys.search(NOT_AHEAD);
      if (end >= 0) every = false;
      const { text, erased } = fold(end < 0 ? keys : keys.slice(0, end), '');
      // A Backspace into what the program shows: only the program can take that away.
      if (!erased && text.length <= MAX_AHEAD) from.push({ at: f.at, text });
    }
    return from.length ? { from, all: every, passing: froms.some((f) => f.until < Infinity) } : null;
  }

  function view(): TypingQueueView {
    const now = deps.now();
    const all = pending();
    const since = all.length ? all[0].at : null;
    if (why || (since !== null && now - since >= lateAfter())) late = true;
    else if (late && since === null) {
      late = false;
      lingerUntil = now + LINGER_MS;
    }
    const mayAsk = revealable();
    const asked = (p: Piece) => p.asked && mayAsk;
    const programLate = linkUp && taken.length > 0 && !(sent.length && now - sent[0].sentAt >= lateAfter());
    return {
      visible: late || now < lingerUntil || thrown.length > 0,
      state: why ? 'asking' : waiting.length ? 'waiting' : taken.length && programLate ? 'taken' : sent.length ? 'sent' : taken.length ? 'taken' : 'idle',
      programLate,
      why,
      taken: taken.reduce((n, s) => n + keysIn(s.pieces), 0),
      sent: sent.reduce((n, s) => n + keysIn(s.pieces), 0),
      waiting: keysIn(waiting),
      since,
      pieces: written(all, open),
      asked: all.some(asked) ? written(all, (p) => open(p) || asked(p)) : null,
      at,
      editable: editable(),
      revealable: mayAsk,
      mayBeTyped,
      thrown: keysIn(thrown),
      discards
    };
  }

  return {
    type, answered, shown, refusedBy, edit, drafted, edited, ask, unproven, unheld, heldAgain, repainted, linkDown, linkBack, programEnded, sendAnyway, discard, bringBack, forgetThrown, leftOver, standsAt, ahead, view,
    /** Call as time passes: what waited behind a silent link goes once it speaks. */
    tick: pump
  };
}

/** Changed text as keys. Lines that sent nothing, in a paste or an agent's box, still send nothing, and an Enter at the end stays one. */
function keysOf(text: string, was: string, box: boolean): string {
  const lines = text.replace(/\r\n?/g, '\n');
  const pasted = was.includes('\x1b[200~');
  if (!pasted && (!box || acts(was.replace(/\r$/, ''), true))) return lines.replace(/\n/g, '\r');
  const enter = was.endsWith('\r') && lines.endsWith('\n') ? '\r' : '';
  const body = enter ? lines.slice(0, -1) : lines;
  return (pasted && body.includes('\n') ? `\x1b[200~${body.replace(/\n/g, '\r')}\x1b[201~` : body) + enter;
}

/** The first letters of those that may show, how many keys the rest of these are, and how many the others. */
function written(all: Piece[], may: (p: Piece) => boolean): TypedPiece[] {
  const pieces: TypedPiece[] = [];
  let room = MAX_SHOWN;
  for (const p of all) {
    const last = pieces.at(-1);
    if (!may(p)) {
      if (last && 'hidden' in last) last.hidden += p.keys;
      else pieces.push({ hidden: p.keys });
      continue;
    }
    // Once some are left out, all that follow are: letters behind a gap would read as one text with those before it.
    const text = p.data.slice(0, endOfPart(p.data, 0, room));
    room = text.length < p.data.length ? 0 : room - text.length;
    if (text) {
      if (last && 'text' in last) last.text += text;
      else pieces.push({ text });
    }
    if (text.length === p.data.length) continue;
    const more = p.keys - count(text);
    // Only the mark that ends a paste is left.
    if (!more) continue;
    const before = pieces.at(-1);
    if (before && 'more' in before) before.more += more;
    else pieces.push({ more });
  }
  return pieces;
}

/** Keys as the text they leave: Backspace applied, an Enter as its sign, another control key as a terminal writes it (^C). `erased`: how many letters before it they take back. */
export const lettersOf = (keys: string) => fold(keys, '\u23ce');

function fold(keys: string, enter: string): { text: string; erased: number } {
  let erased = 0;
  const out: string[] = [];
  // A line end inside a paste is a new line, not an Enter.
  const plain = keys.replace(PASTE_BEGUN, (_, text: string) => text.replace(/\r\n?/g, '\n')).replace(PASTE_MARKS, '').replace(BOX_LINES, '\n').replace(LONG_KEY, '\x1b').replace(/\r/g, enter);
  if (!EDITS.test(plain)) return { text: plain, erased };
  for (const c of plain) {
    if (c === '\x7f' || c === '\b') {
      if (out.length) out.pop();
      else erased++;
    } else out.push(c < ' ' && c !== '\n' ? `^${String.fromCharCode(0x40 + c.charCodeAt(0))}` : c);
  }
  return { text: out.join(''), erased };
}

/**
 * What goes next, of `most` characters at the most, and the rest. The pieces of one input stay together if they fit: what stands
 * behind its first line would otherwise come after the program that line starts.
 */
function cut(pieces: Piece[], most: number): [Piece[], Piece[]] {
  const endOf = (from: number) => {
    let end = from + 1;
    while (end < pieces.length && pieces[end].input === pieces[from].input) end++;
    return end;
  };
  let n = endOf(0);
  let length = lengthOf(pieces.slice(0, n));
  if (length > most) {
    if (pieces[0].data.length > most) pieces = [...partsOf(pieces[0], most), ...pieces.slice(1)];
    [n, length] = [1, pieces[0].data.length];
    while (length + pieces[n].data.length <= most) length += pieces[n++].data.length;
    return [pieces.slice(0, n), pieces.slice(n)];
  }
  while (n < pieces.length) {
    const end = endOf(n);
    length += lengthOf(pieces.slice(n, end));
    if (length > Math.min(CHUNK, most)) break;
    n = end;
  }
  return [pieces.slice(0, n), pieces.slice(n)];
}

/** All parts at once, so that a long text is read once and not again for each part that leaves. */
function partsOf(p: Piece, most: number): Piece[] {
  const parts: Piece[] = [];
  for (let from = 0; from < p.data.length;) {
    const at = endOfPart(p.data, from, most);
    const end = at > from ? at : from + most;
    parts.push(pieceOf(p.data.slice(from, end), p));
    from = end;
  }
  return parts;
}

/** Where a part that begins at `from` ends: never between the halves of one character, nor inside a key or the mark of a paste. `from`: not even one fits. */
function endOfPart(data: string, from: number, most: number): number {
  const end = from + most;
  if (end >= data.length) return data.length;
  const near = Math.max(from, end - LONGEST_KEY);
  const key = data.slice(near, end).lastIndexOf('\x1b');
  if (key >= 0) return near + key;
  return end > from && isPair(data, end) ? end - 1 : end;
}

export type TypingQueue = ReturnType<typeof createTypingQueue>;

/**
 * A terminal's screen as the phone shows it (DESIGN.md "Mobile UI › Terminal view"), as a pure projection of the
 * daemon's `process.watch` stream (docs/features/term-watch.md), relayed by the web host as `screen:event`.
 *
 * The daemon reads its own emulator (`PtyScreen`, redacted) and sends a snapshot, then deltas of the rows that
 * changed with their styled runs. Nothing here emulates a terminal: there is no xterm on the phone, no PTY, and no
 * size of the phone's that ever reaches the daemon — a phone NEVER changes a desktop terminal's cols×rows. The
 * screen is drawn as DOM rows at the desktop's own geometry and scaled to fit (`WatchScreen.svelte`).
 *
 * Also here, because they read the same rows: the quick answers a visible menu offers, and the bytes each key of
 * the key bar sends. What they are allowed to reach is the session server's decision, not this module's.
 */
import type { PreviewRun } from '$lib/utils/preview-style';
import { parseInputModes, type InputModes } from './drag-scroll';

export interface WatchCursor {
  row: number;
  col: number;
  visible: boolean;
}

export interface ScreenState {
  cols: number;
  rows: number;
  /** Exactly `rows` strings, right-trimmed. */
  lines: string[];
  /** Per row, its styled runs; null for a row that came without them. */
  runs: (PreviewRun[] | null)[];
  /**
   * Per row, whether it CONTINUES the row above (the terminal soft-wrapped a long line there). From the daemon's
   * emulator; all false from a daemon too old to say, which only means each row wraps on its own on the phone.
   */
  wrapped: boolean[];
  cursor: WatchCursor;
  alt: boolean;
  /**
   * The program's input modes (mouse reporting, its encoding, DECCKM): what a drag on the screen turns into
   * (`drag-scroll.ts`). Null from a daemon too old to send them — then a drag sends nothing.
   */
  input: InputModes | null;
  /** The daemon's activity state (`needs-input`, `working`, `idle`, `unknown`, `suspended`), once it has said one. */
  state: string | null;
  exited: boolean;
  exitCode: number | null;
  /** The last line's sequence number (per watch). */
  seq: number;
}

/** The largest screen accepted: anything bigger is a malformed frame, not a terminal. */
export const MAX_ROWS = 500;
export const MAX_COLS = 1000;

const isObj = (v: unknown): v is Record<string, unknown> => !!v && typeof v === 'object' && !Array.isArray(v);
const int = (v: unknown, min: number, max: number): number | null =>
  typeof v === 'number' && Number.isInteger(v) && v >= min && v <= max ? v : null;

function cursorOf(v: unknown): WatchCursor | null {
  if (!isObj(v)) return null;
  const row = int(v.row, 0, MAX_ROWS);
  const col = int(v.col, 0, MAX_COLS);
  if (row === null || col === null) return null;
  return { row, col, visible: v.visible !== false };
}

function runsOf(v: unknown): PreviewRun[] | null {
  if (!Array.isArray(v)) return null;
  for (const r of v) if (!isObj(r) || typeof r.t !== 'string') return null;
  return v as PreviewRun[];
}

/**
 * The screen after one `process.watch` line (`screen:event`'s `event`). A snapshot replaces everything; a delta
 * patches rows of a screen it follows (with no screen yet it is ignored — the next snapshot sets one); `state`
 * and `exit` say what the program is doing. A malformed line leaves the screen as it was.
 */
export function applyWatchEvent(screen: ScreenState | null, raw: unknown): ScreenState | null {
  if (!isObj(raw) || typeof raw.type !== 'string') return screen;
  const seq = int(raw.seq, 0, Number.MAX_SAFE_INTEGER) ?? screen?.seq ?? 0;
  switch (raw.type) {
    case 'snapshot': {
      const cols = int(raw.cols, 1, MAX_COLS);
      const rows = int(raw.rows, 1, MAX_ROWS);
      if (cols === null || rows === null || !Array.isArray(raw.lines)) return screen;
      const given = raw.lines as unknown[];
      const lines = Array.from({ length: rows }, (_, i) => (typeof given[i] === 'string' ? (given[i] as string) : ''));
      const runList = Array.isArray(raw.runs) ? raw.runs : [];
      const wrapped = lines.map(() => false);
      if (Array.isArray(raw.wrapped)) {
        for (const r of raw.wrapped) {
          const row = int(r, 1, rows - 1);
          if (row !== null) wrapped[row] = true;
        }
      }
      return {
        cols,
        rows,
        lines,
        runs: lines.map((_, i) => runsOf(runList[i])),
        wrapped,
        cursor: cursorOf(raw.cursor) ?? { row: 0, col: 0, visible: false },
        alt: raw.alt === true,
        input: parseInputModes(raw.input),
        state: typeof raw.state === 'string' ? raw.state : (screen?.state ?? null),
        exited: false,
        exitCode: null,
        seq
      };
    }
    case 'delta': {
      if (!screen) return screen;
      const lines = screen.lines.slice();
      const runs = screen.runs.slice();
      const wrapped = screen.wrapped.slice();
      if (Array.isArray(raw.changes)) {
        for (const c of raw.changes) {
          if (!isObj(c)) continue;
          const row = int(c.row, 0, screen.rows - 1);
          if (row === null || typeof c.text !== 'string') continue;
          lines[row] = c.text;
          runs[row] = runsOf(c.runs);
          wrapped[row] = row > 0 && c.wrapped === true;
        }
      }
      return {
        ...screen,
        lines,
        runs,
        wrapped,
        cursor: cursorOf(raw.cursor) ?? screen.cursor,
        alt: typeof raw.alt === 'boolean' ? raw.alt : screen.alt,
        input: parseInputModes(raw.input) ?? screen.input,
        seq
      };
    }
    case 'state':
      return screen && typeof raw.state === 'string' ? { ...screen, state: raw.state, seq } : screen;
    case 'exit':
      return screen
        ? { ...screen, exited: true, exitCode: int(raw.exitCode, -2147483648, 2147483647), seq }
        : screen;
    default:
      return screen;
  }
}

/** Whether a row's runs can be drawn styled (they spell its text); otherwise the plain text is drawn. */
export function rowRuns(screen: ScreenState, row: number): PreviewRun[] | null {
  const runs = screen.runs[row];
  if (!runs) return null;
  return runs.map((r) => r.t).join('').trimEnd() === screen.lines[row].trimEnd() ? runs : null;
}

// ---- quick answers ---------------------------------------------------------------------------------

export interface QuickAnswer {
  /** What the button says. */
  label: string;
  /** What is typed: a menu's digit, or a word and Enter. */
  keys: string;
}

/** An entry of a numbered menu an agent draws (`❯ 1. Yes`, `│ 2. No, and tell Claude…`). */
const MENU_ROW = /^[\s│|]*(?:[❯>›●▶]\s*)?(\d{1,2})[.)]\s+(\S.*?)[\s│|]*$/;
/** A line-oriented yes/no prompt at the end of a row (`[Y/n]`, `(y/N)`, `yes/no`). */
const YES_NO = /(?:\[(?:y\/n|yes\/no)\]|\((?:y\/n|yes\/no)\))\s*[:?]?\s*$/i;

/**
 * How far up from the bottom of what is DRAWN a visible menu is looked for. The drawn bottom, not the grid's: a
 * program that clears and draws its question at the top (Claude Code after a clear, the E2E mock) leaves the rest
 * of a tall terminal blank, and on a desktop tile 35+ rows high the menu then sat above a reach counted from the
 * grid's last row — the phone offered no answer for a question it was showing (mobile-held-consent hung on it).
 */
const MENU_REACH = 24;

/**
 * The answers a visible question offers, read from the bottom of the screen: a numbered menu's entries (each a
 * digit, which picks it — Claude Code, Codex and their kin choose on the digit), else a yes/no prompt on the
 * cursor's row (`y` / `n` with Enter). Empty when the screen offers no such choice; the key bar and the compose
 * box are always there. A menu must count up from 1 without gaps, so a numbered list in prose above it is not one.
 */
export function quickAnswers(screen: ScreenState | null): QuickAnswer[] {
  if (!screen || screen.exited) return [];
  let bottom = screen.rows;
  while (bottom > 0 && !(screen.lines[bottom - 1] ?? '').trim()) bottom--;
  const from = Math.max(0, bottom - MENU_REACH);
  // The LAST run of consecutive numbered rows from 1 is the live menu.
  let best: QuickAnswer[] = [];
  let current: QuickAnswer[] = [];
  for (let i = from; i < bottom; i++) {
    const m = MENU_ROW.exec(screen.lines[i] ?? '');
    if (m) {
      const n = Number(m[1]);
      if (n === 1) current = [];
      if (n === current.length + 1) {
        current.push({ label: `${n}. ${m[2].trim()}`.slice(0, 60), keys: String(n) });
        if (current.length >= 2) best = current.slice();
        continue;
      }
    }
    // A wrapped entry's next line, or the menu's footer, does not break it; a numbered row out of step does.
    if (m) current = [];
  }
  if (best.length >= 2 && best.length <= 9) return best;

  const cursorLine = screen.lines[screen.cursor.row] ?? '';
  if (YES_NO.test(cursorLine.trimEnd())) {
    return [
      { label: 'Yes', keys: 'y\r' },
      { label: 'No', keys: 'n\r' }
    ];
  }
  return [];
}

/** The row the selection stands on is marked, and the mark moves without the question changing. */
const SELECTION_MARK = /[❯>›●▶]/g;

/**
 * The question {@link quickAnswers} offers answers to, as text to compare with later: what is drawn above and in its
 * choice, without the selection mark. Menus reuse their entries ("1. Yes"), so two questions differ only in what stands
 * above. Null when the screen offers no choice.
 */
export function questionAsked(screen: ScreenState | null): string | null {
  const answers = quickAnswers(screen);
  if (!screen || !answers.length) return null;
  let bottom = screen.rows;
  while (bottom > 0 && !(screen.lines[bottom - 1] ?? '').trim()) bottom--;
  const from = Math.max(0, bottom - MENU_REACH);
  let end = screen.cursor.row;
  if (answers[0].keys === '1') {
    // Below the last entry is the menu's footer, which may tick while the question stands.
    const last = answers[answers.length - 1].keys;
    end = bottom - 1;
    while (end > from && MENU_ROW.exec(screen.lines[end] ?? '')?.[1] !== last) end--;
  }
  return screen.lines.slice(from, end + 1).map((l) => l.replace(SELECTION_MARK, '').trim()).filter(Boolean).join('\n');
}

/**
 * The same answers, read from a terminal's prompt PREVIEW (the redacted bottom lines the inbox shows for a terminal
 * that waits): what lets the inbox card answer in one tap without opening the screen. The cursor is taken to be on
 * the last line, where a yes/no prompt waits.
 */
export function quickAnswersFromLines(lines: readonly string[] | undefined): QuickAnswer[] {
  return quickAnswers(screenOfLines(lines));
}

/** {@link questionAsked}, read from a prompt preview. */
export function questionInLines(lines: readonly string[] | undefined): string | null {
  return questionAsked(screenOfLines(lines));
}

function screenOfLines(lines: readonly string[] | undefined): ScreenState | null {
  if (!lines?.length) return null;
  return {
    cols: Math.max(1, ...lines.map((l) => l.length)),
    rows: lines.length,
    lines: [...lines],
    runs: lines.map(() => null),
    wrapped: lines.map(() => false),
    cursor: { row: lines.length - 1, col: lines[lines.length - 1].length, visible: true },
    alt: false,
    input: null,
    state: 'needs-input',
    exited: false,
    exitCode: null,
    seq: 0
  };
}

// ---- the key bar -----------------------------------------------------------------------------------

/** The key bar (DESIGN.md "Key bar"): what each key sends, as a terminal in normal cursor mode reads it. */
export const KEYS = {
  enter: { label: 'Enter', keys: '\r' },
  esc: { label: 'Esc', keys: '\x1b' },
  tab: { label: 'Tab', keys: '\t' },
  ctrlC: { label: '^C', keys: '\x03' },
  up: { label: '↑', keys: '\x1b[A' },
  down: { label: '↓', keys: '\x1b[B' },
  left: { label: '←', keys: '\x1b[D' },
  right: { label: '→', keys: '\x1b[C' },
  pageUp: { label: 'PgUp', keys: '\x1b[5~' },
  pageDown: { label: 'PgDn', keys: '\x1b[6~' }
} as const;

export type KeyName = keyof typeof KEYS;

/** UTF-8 then base64: what `screen:input`'s `data` carries. */
export function keysToBase64(keys: string): string {
  const bytes = new TextEncoder().encode(keys);
  let bin = '';
  for (const b of bytes) bin += String.fromCharCode(b);
  return btoa(bin);
}

// ---- what a refusal means --------------------------------------------------------------------------

/**
 * A refused input or message, in the phone's words. The codes are the session server's (`InputPolicy`,
 * `msg.send`); anything else is said as the server said it.
 */
export function refusalText(code: string | null | undefined, message?: string): string {
  switch (code) {
    case 'secret-prompt':
      return 'It is asking for a password or secret. Answer that at your computer.';
    case 'draft-present':
      return 'Someone has an unsent line in this terminal at your computer. It was left alone.';
    case 'not-an-agent':
      return 'This is a plain shell. Typing into shells needs “Full terminal” for this phone (Settings › Remote access on your computer).';
    case 'held':
      // Answered by "Type anyway", which this sign-in is asked once per terminal (the web host remembers it).
      return 'Your computer’s window has this terminal open. Type here anyway? You will not be asked again for this terminal.';
    case 'user-held':
      return 'Your computer’s window has this terminal open.';
    case 'read-only':
      return 'This terminal is read-only.';
    case 'process-exited':
    case 'exited':
    case 'not-found':
      return 'This terminal has ended.';
    case 'timed-out':
      return 'It did not come back to its prompt in time. Nothing was typed.';
    case 'question':
    case 'no-input-box':
      return 'It is asking something. Nothing was typed.';
    case 'not-at-prompt':
      return 'It is not at its prompt. Nothing was typed.';
    case 'cannot-check':
      return 'BeagleTerm on that computer is too old to wait for the prompt. Tap Send when you see it.';
    case 'busy':
      return 'It is busy. Nothing was typed.';
    case 'queue-full':
      return 'Too many messages are waiting for it already.';
    case 'forbidden':
      return 'This phone is not allowed to do that.';
    case 'too-old':
      return 'BeagleTerm on that computer is too old to take typing from a phone. Update it to type here.';
    case 'link-down':
    case 'disconnected':
      return 'Not sent: the link to your computer is away. Your text is still here; send it when the link is back.';
    case 'timeout':
      return 'No answer came. It may have arrived: look at the screen before you send it again.';
    case 'limit':
      return 'Too many terminals are open on this phone. Close one and try again.';
    default:
      return message || 'It could not be sent.';
  }
}

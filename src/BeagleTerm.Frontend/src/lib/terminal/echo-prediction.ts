/**
 * Shows a typed letter at the cursor before its program has echoed it, on a connection where the echo takes long, and only
 * while the program is seen to echo.
 *
 * The rule that keeps a password off the screen: what follows an Enter, an arrow or any other key that acts is a new
 * passage, and nothing of a passage is shown until the program itself has shown one letter of it in the place it was expected.
 * A prompt that hides what is typed never does, so nothing typed into it is ever drawn. A letter that does not come, or
 * another in its place, ends the passage: what was drawn goes, and nothing more is drawn until the program echoes again.
 *
 * Behind an Enter a letter counts only with something in front of it that the program wrote since, a prompt. An Enter this
 * was never told of counts too: one is taken for given wherever the cursor stands on no line whose prompt is known.
 *
 * Pure and for any connection. It knows the program's screen only through {@link EchoScreen}, never writes to it, and
 * logs nothing. The same idea as Mosh's, from the paper (Winstein and Balakrishnan, 2012).
 */

/** The program's own screen, without anything drawn over it. */
export interface EchoScreen {
  cols: number;
  rows: number;
  row: number;
  col: number;
  /** The letter in a cell; a blank for an empty one. */
  letterAt(row: number, col: number): string;
  /** The terminal went on in this row at the right edge of the one above. */
  wrapped(row: number): boolean;
  /** Counted up when lines leave the top, so that a row can be followed. */
  scrolled: number;
}

export interface EchoLetters { row: number; col: number; text: string }

interface Guess { ch: string; line: number; col: number; at: number; before: string }

/** An Enter behind which the program has not yet echoed at a prompt of its own. */
interface OpenEnter {
  /** What stood in front of the cursor when it was pressed. */
  oldLine: string;
  /** All that was typed since, as a terminal echoes it. */
  typed: string;
  /** Pressed here. Any other is only inferred from where the cursor stands. */
  seen: boolean;
  /**
   * The old line with the letters that were still on their way, and how many rows showed just that. One more of them above
   * the cursor, and a line like the old one is a new one. Null when what was on its way is not known.
   */
  whole: { text: string; rows: number } | null;
}

/** An echo that comes sooner needs no help. */
export const SLOW_ECHO_MS = 40;
/** A letter not echoed by then is taken for one that will not be. */
export const MIN_PATIENCE_MS = 500;
/** More on its way than this is a paste. */
const MAX_GUESSES = 256;
/** Of what was typed since an Enter, as much as is compared with a line. */
const MAX_TYPED = 4096;
/** One cell wide in every font; anything else is left to the program. */
const LETTER = /^[\x20-\x7e\u00a1-\u02ff\u0370-\u052f]$/;

export class EchoPrediction {
  private guesses: Guess[] = [];
  /** The program has shown a letter of this passage. */
  private proven = false;
  /** Keys that acted and whose effect is still to come: where the cursor will be is not known. */
  private blindUntil: number | null = null;
  private enter: OpenEnter | null = null;
  /** What stood in front of the first letter echoed at the last prompt. */
  private prompt: string | null = null;
  private echo = 0;
  /** Where the cursor stands when the program has only echoed. Anywhere else, it has done something of its own. */
  private rest: { line: number; col: number } | null = null;

  /** The usual time from a key to its echo, in milliseconds; 0 before the first. */
  get echoMs(): number { return Math.round(this.echo); }

  /** Something was typed. Call it before it is sent. */
  typed(data: string, screen: EchoScreen, now: number): void {
    this.noteEnter(data, screen);
    const letters = [...data];
    if (!letters.length || letters.length > MAX_GUESSES || !letters.every((c) => LETTER.test(c))) {
      this.endPassage();
      // The screen the program had when the key was pressed says nothing about where the next letter goes.
      this.blindUntil = now + this.patience();
      return;
    }
    if (this.blindUntil !== null && now < this.blindUntil) return;
    this.blindUntil = null;
    const last = this.guesses[this.guesses.length - 1];
    // It has written since, a prompt perhaps, so what it echoed before says nothing about this letter.
    if (!last && (this.rest?.line !== screen.scrolled + screen.row || this.rest.col !== screen.col)) this.proven = false;
    let line = last?.line ?? screen.scrolled + screen.row;
    let col = last ? last.col + 1 : screen.col;
    for (const ch of letters) {
      // Where a line ends is the program's to say: a shell wraps, an editor scrolls sideways.
      if (col >= screen.cols - 1 || this.guesses.length >= MAX_GUESSES) return;
      this.guesses.push({ ch, line, col, at: now, before: screen.letterAt(line - screen.scrolled, col) });
      col++;
    }
  }

  /** The program has drawn. */
  drawn(screen: EchoScreen, now: number): void {
    // It has answered the key that acted: the cursor is where the next letter goes.
    if (this.blindUntil !== null) this.blindUntil = null;
    while (this.guesses.length) {
      const guess = this.guesses[0];
      const row = guess.line - screen.scrolled;
      const reached = screen.row === row && screen.col > guess.col;
      const shown = row >= 0 ? screen.letterAt(row, guess.col) : '';
      if (reached && shown === guess.ch) {
        const took = now - guess.at;
        this.echo = this.echo === 0 ? took : this.echo * 0.8 + took * 0.2;
        // A blank proves nothing, nor does a star: a prompt that hides what is typed has them too.
        if (guess.ch !== ' ' && guess.ch !== '*' && guess.before !== guess.ch && this.atPrompt(screen, row, guess.col)) {
          this.proven = true;
          if (this.enter) this.prompt = lineBefore(screen, row, guess.col);
          this.enter = null;
        }
        this.rest = { line: guess.line, col: guess.col + 1 };
        this.guesses.shift();
        continue;
      }
      // Something else stands there, or the cursor has left: the guess was wrong.
      if (reached || row < 0 || screen.row !== row || screen.col < guess.col) this.endPassage();
      return;
    }
  }

  /** Lets go of what the program has not shown in time. Returns when to ask again, or null. */
  tick(now: number): number | null {
    const first = this.guesses[0];
    if (!first) return null;
    const due = first.at + this.patience();
    if (now < due) return due;
    this.endPassage();
    return null;
  }

  /** The letters to draw now, or null. */
  letters(screen: EchoScreen): EchoLetters | null {
    if (!this.proven || !this.guesses.length || this.echo < SLOW_ECHO_MS) return null;
    const row = this.guesses[0].line - screen.scrolled;
    return row < 0 ? null : { row, col: this.guesses[0].col, text: this.guesses.map((g) => g.ch).join('') };
  }

  /** The lines have moved or are others: nothing is drawn until the program echoes again. An open Enter stays open. */
  forget(): void {
    this.endPassage();
    if (this.enter) this.enter.whole = null;
  }

  private endPassage(): void {
    this.guesses = [];
    this.proven = false;
    this.rest = null;
  }

  private noteEnter(data: string, screen: EchoScreen): void {
    const end = Math.max(data.lastIndexOf('\r'), data.lastIndexOf('\n'));
    if (end >= 0) {
      this.enter = { oldLine: lineBefore(screen, screen.row, screen.col), typed: '', seen: true, whole: this.wholeLine(data, screen) };
    } else if (!this.guesses.length) this.inferEnter(screen);
    if (this.enter) this.enter.typed = (this.enter.typed + asEchoed(data.slice(end + 1))).slice(-MAX_TYPED);
  }

  /** A passage begins: unless it does so at a prompt that is known, an Enter may have come from elsewhere or before this was made. */
  private inferEnter(screen: EchoScreen): void {
    if (this.enter?.seen) return;
    const front = lineBefore(screen, screen.row, screen.col);
    if (this.prompt !== null && front.startsWith(this.prompt)) {
      this.enter = null;
      return;
    }
    // The cursor can stand in the very cell where the last echo left it.
    this.proven = false;
    this.enter ??= { oldLine: '', typed: '', seen: false, whole: null };
    // A prompt ends in a blank. Anything else can be letters typed before, by whom is not known.
    this.enter.oldLine = front.endsWith(' ') ? '' : front;
  }

  private wholeLine(data: string, screen: EchoScreen): OpenEnter['whole'] {
    if (data.length > 1 || this.blindUntil !== null || !this.guesses.length) return null;
    const first = this.guesses[0];
    const text = textBefore(screen, first.line - screen.scrolled, first.col) + this.guesses.map((g) => g.ch).join('');
    return { text, rows: rowsShowing(text, screen, screen.rows) };
  }

  /** No Enter is open, or the program has written something of its own in front of this cell since. */
  private atPrompt(screen: EchoScreen, row: number, col: number): boolean {
    if (!this.enter) return true;
    const front = lineBefore(screen, row, col);
    const { oldLine, typed, whole } = this.enter;
    // Compared by its text: the new line can come in the same row, and another size moves the old one.
    if (oldLine.trim() && front.startsWith(oldLine) && !(whole && rowsShowing(whole.text, screen, row) > whole.rows)) return false;
    return !isPartOf(front.replace(/\s/g, ''), typed);
  }

  private patience(): number { return Math.max(MIN_PATIENCE_MS, this.echo * 4); }
}

/** The same with the rows above that it was wrapped from. */
function lineBefore(screen: EchoScreen, row: number, col: number): string {
  let text = textBefore(screen, row, col);
  for (let r = row; r > 0 && screen.wrapped(r); r--) text = textBefore(screen, r - 1, screen.cols) + text;
  return text;
}

function textBefore(screen: EchoScreen, row: number, col: number): string {
  let text = '';
  for (let c = 0; c < col; c++) text += screen.letterAt(row, c);
  return text;
}

/** How many of the first `rows` rows show `text` and nothing else. */
function rowsShowing(text: string, screen: EchoScreen, rows: number): number {
  const wanted = text.trimEnd();
  let count = 0;
  for (let r = 0; r < rows; r++) if (textBefore(screen, r, screen.cols).trimEnd() === wanted) count++;
  return count;
}

/** A terminal echoes a key that is no letter as ^ and a letter: ^[[A for an arrow. */
function asEchoed(data: string): string {
  return data.replace(/[\x00-\x1f\x7f]/g, (c) => '^' + String.fromCharCode(c.charCodeAt(0) ^ 0x40));
}

/** Whether `text` is left of `typed` when some of it is taken out, as a Backspace does. */
function isPartOf(text: string, typed: string): boolean {
  let at = 0;
  for (const ch of typed) if (ch === text[at]) at++;
  return at === text.length;
}

/**
 * Shows a typed letter at the cursor before its program has echoed it, on a connection where the echo takes long, and only
 * while the program is seen to echo.
 *
 * The rule that keeps a password off the screen: what follows an Enter, an arrow or any other key that acts is a new
 * passage, and nothing of a passage is shown until the program itself has shown one letter of it in the place it was expected.
 * A prompt that hides what is typed never does, so nothing typed into it is ever drawn. A letter that does not come, or
 * another in its place, ends the passage: what was drawn goes, and nothing more is drawn until the program echoes again.
 *
 * Where the session server says what typing shows ({@link Shows}, typing-queue.ts), its word goes before that: `shown` and `box`
 * open a passage with its first letter, `hidden` and `other` close it. With no word (an older one, Mosh) the rule above holds.
 *
 * Pure and for any connection. It knows the program's screen only through {@link EchoScreen}, never writes to it, and
 * logs nothing. The same idea as Mosh's, from the paper (Winstein and Balakrishnan, 2012).
 */

import type { Shows } from './typing-queue';

/** The program's own screen, without anything drawn over it. */
export interface EchoScreen {
  cols: number;
  row: number;
  col: number;
  /** The letter in a cell; a blank for an empty one. */
  letterAt(row: number, col: number): string;
  /** Counted up when lines leave the top, so that a row can be followed. */
  scrolled: number;
}

export interface EchoLetters { row: number; col: number; text: string }

interface Guess { ch: string; line: number; col: number; at: number; before: string }

/** An echo that comes sooner needs no help. */
export const SLOW_ECHO_MS = 40;
/** A letter not echoed by then is taken for one that will not be. */
export const MIN_PATIENCE_MS = 500;
/** More on its way than this is a paste. */
const MAX_GUESSES = 256;
/** One cell wide in every font; anything else is left to the program. */
const LETTER = /^[\x20-\x7e\u00a1-\u02ff\u0370-\u052f]$/;

export class EchoPrediction {
  private guesses: Guess[] = [];
  /** The program has shown a letter of this passage. */
  private proven = false;
  /** Keys that acted and whose effect is still to come: where the cursor will be is not known. */
  private blindUntil: number | null = null;
  private echo = 0;
  /** Where the cursor stands when the program has only echoed. Anywhere else, it has done something of its own. */
  private rest: { line: number; col: number } | null = null;

  /** The usual time from a key to its echo, in milliseconds; 0 before the first. */
  get echoMs(): number { return Math.round(this.echo); }

  /** Something was typed. Call it before it is sent. */
  typed(data: string, screen: EchoScreen, now: number, shows: Shows = 'unknown'): void {
    if (this.closed(shows)) return;
    const letters = [...data];
    if (!letters.length || letters.length > MAX_GUESSES || !letters.every((c) => LETTER.test(c))) {
      this.forget();
      // The screen the program had when the key was pressed says nothing about where the next letter goes.
      this.blindUntil = now + this.patience();
      return;
    }
    if (this.blindUntil !== null && now < this.blindUntil) return;
    this.blindUntil = null;
    const last = this.guesses[this.guesses.length - 1];
    // It has written since, a prompt perhaps, so what it echoed before says nothing about this letter.
    if (!last && (this.rest?.line !== screen.scrolled + screen.row || this.rest.col !== screen.col)) this.proven = false;
    if (shows === 'shown' || shows === 'box') this.proven = true;
    let line = last?.line ?? screen.scrolled + screen.row;
    let col = last ? last.col + 1 : screen.col;
    for (const ch of letters) {
      // Where a line ends is the program's to say: a shell wraps, an editor scrolls sideways.
      if (col >= screen.cols - 1 || this.guesses.length >= MAX_GUESSES) return;
      this.guesses.push({ ch, line, col, at: now, before: screen.letterAt(line - screen.scrolled, col) });
      col++;
    }
  }

  /** The session server says that typing is not shown, or shown as something else: what is drawn goes. */
  closed(shows: Shows): boolean {
    if (shows !== 'hidden' && shows !== 'other') return false;
    this.forget();
    return true;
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
        // A blank that was blank before proves nothing: a hidden prompt has them too.
        if (guess.ch !== ' ' && guess.before !== guess.ch) this.proven = true;
        this.rest = { line: guess.line, col: guess.col + 1 };
        this.guesses.shift();
        continue;
      }
      // Something else stands there, or the cursor has left: the guess was wrong.
      if (reached || row < 0 || screen.row !== row || screen.col < guess.col) this.forget();
      return;
    }
  }

  /** Lets go of what the program has not shown in time. Returns when to ask again, or null. */
  tick(now: number): number | null {
    const first = this.guesses[0];
    if (!first) return null;
    const due = first.at + this.patience();
    if (now < due) return due;
    this.forget();
    return null;
  }

  /** The letters to draw now, or null. */
  letters(screen: EchoScreen): EchoLetters | null {
    if (!this.proven || !this.guesses.length || this.echo < SLOW_ECHO_MS) return null;
    const row = this.guesses[0].line - screen.scrolled;
    return row < 0 ? null : { row, col: this.guesses[0].col, text: this.guesses.map((g) => g.ch).join('') };
  }

  /** Ends the passage: nothing is drawn until the program echoes again. */
  forget(): void {
    this.guesses = [];
    this.proven = false;
    this.rest = null;
  }

  private patience(): number { return Math.max(MIN_PATIENCE_MS, this.echo * 4); }
}

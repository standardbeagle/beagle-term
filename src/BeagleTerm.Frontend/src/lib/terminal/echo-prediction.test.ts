import { describe, expect, it } from 'vitest';
import { EchoPrediction, MIN_PATIENCE_MS, type EchoScreen } from './echo-prediction';

/** A program's screen that only `echo` and `say` change. */
class Host implements EchoScreen {
  cols = 20;
  row = 0;
  col = 0;
  scrolled = 0;
  private cells = new Map<string, string>();
  letterAt(row: number, col: number) { return this.cells.get(`${row + this.scrolled},${col}`) ?? ' '; }
  say(text: string) {
    for (const ch of text) {
      if (ch === '\n') { this.row++; this.col = 0; continue; }
      this.cells.set(`${this.row + this.scrolled},${this.col}`, ch);
      this.col++;
    }
  }
}

/** A shell whose user has typed `a`, and seen it come back after 100 ms. */
function echoing() {
  const host = new Host();
  host.say('$ ');
  const echo = new EchoPrediction();
  echo.typed('a', host, 0);
  host.say('a');
  echo.drawn(host, 100);
  return { host, echo };
}

describe('EchoPrediction', () => {
  it('draws nothing until the program has echoed a letter', () => {
    const host = new Host();
    const echo = new EchoPrediction();
    echo.typed('ls', host, 0);
    expect(echo.letters(host)).toBeNull();
    host.say('l');
    echo.drawn(host, 100);
    expect(echo.letters(host)).toEqual({ row: 0, col: 1, text: 's' });
  });

  it('draws the next letters at once, where they will stand', () => {
    const { host, echo } = echoing();
    echo.typed('b', host, 200);
    echo.typed('c', host, 210);
    expect(echo.letters(host)).toEqual({ row: 0, col: 3, text: 'bc' });
    host.say('b');
    echo.drawn(host, 300);
    expect(echo.letters(host)).toEqual({ row: 0, col: 4, text: 'c' });
  });

  it('never draws a password', () => {
    const { host, echo } = echoing();
    echo.typed('\r', host, 200);
    expect(echo.letters(host)).toBeNull();
    host.say('\nPassword: ');
    echo.drawn(host, 300);
    let now = 400;
    for (const ch of 'hunter2 and more') {
      echo.typed(ch, host, now);
      expect(echo.letters(host)).toBeNull();
      now += 50;
      echo.drawn(host, now);
      expect(echo.letters(host)).toBeNull();
    }
  });

  it('never draws a password typed before its prompt has come', () => {
    const { host, echo } = echoing();
    echo.typed('\r', host, 200);
    for (const ch of 'hunter2') echo.typed(ch, host, 210);
    host.say('\nPassword: ');
    echo.drawn(host, 300);
    expect(echo.letters(host)).toBeNull();
  });

  it('letters typed ahead of a hidden prompt prove nothing for it', () => {
    const { host, echo } = echoing();
    echo.typed('\r', host, 200);
    host.say('\n');
    echo.drawn(host, 300);
    echo.typed('h', host, 310);
    host.say('h'); // the terminal still echoed
    echo.drawn(host, 400);
    host.say('\nPassword: ');
    echo.drawn(host, 410);
    echo.typed('u', host, 420);
    expect(echo.letters(host)).toBeNull();
  });

  describe('behind an Enter', () => {
    /** Echoes `text` one letter at a time, and sees nothing drawn after any of them. */
    function echoesUnseen(host: Host, echo: EchoPrediction, text: string, from: number) {
      let now = from;
      for (const ch of text) {
        host.say(ch);
        echo.drawn(host, now);
        expect(echo.letters(host)).toBeNull();
        now += 10;
      }
    }

    it('an echoed letter proves nothing for those behind it on an empty line', () => {
      const { host, echo } = echoing();
      echo.typed('\r', host, 200);
      host.say('\n');
      echo.drawn(host, 300);
      for (const ch of 'letters') echo.typed(ch, host, 310);
      echoesUnseen(host, echo, 'letter', 410);
    });

    it('nor do letters typed before the new line came back', () => {
      const { host, echo } = echoing();
      echo.typed('\r', host, 200);
      for (const ch of 'let') echo.typed(ch, host, 210);
      host.say('\nlet');
      echo.drawn(host, 300);
      for (const ch of 'ters') echo.typed(ch, host, 310);
      echoesUnseen(host, echo, 'ter', 410);
    });

    it.each(['ls\r', 'ls\n', '\x1b[200~ls\r\x1b[201~'])('nor after a paste with an Enter in it: %j', (paste) => {
      const { host, echo } = echoing();
      echo.typed(paste, host, 200);
      host.say('ls\n');
      echo.drawn(host, 300);
      for (const ch of 'letters') echo.typed(ch, host, 310);
      echoesUnseen(host, echo, 'letter', 410);
    });

    it('nor on the old line, when other output comes before the new line', () => {
      const { host, echo } = echoing();
      echo.typed('b', host, 200);
      echo.typed('\r', host, 210);
      echo.drawn(host, 220); // drawn elsewhere: the cursor has not moved
      for (const ch of 'bcd') echo.typed(ch, host, 230);
      echoesUnseen(host, echo, 'b', 300); // the b from before the Enter
    });

    it('a blank in front is no prompt', () => {
      const { host, echo } = echoing();
      echo.typed('\r', host, 200);
      host.say('\n    ');
      echo.drawn(host, 300);
      for (const ch of 'letters') echo.typed(ch, host, 310);
      echoesUnseen(host, echo, 'letter', 410);
    });

    it.each([
      ['an arrow the terminal echoes', '\x1b[A', '^[[A'],
      ['a Backspace', '\x7f', '']
    ])('%s does not lift it', (_name, key, shown) => {
      const { host, echo } = echoing();
      echo.typed('\r', host, 200);
      host.say('\n');
      echo.drawn(host, 300);
      echo.typed(key, host, 310);
      host.say(shown);
      echo.drawn(host, 400);
      for (const ch of 'letters') echo.typed(ch, host, 410);
      echoesUnseen(host, echo, 'letter', 510);
    });

    it('nor does another size', () => {
      const { host, echo } = echoing();
      echo.typed('\r', host, 200);
      host.say('\n');
      echo.drawn(host, 300);
      echo.forget();
      for (const ch of 'letters') echo.typed(ch, host, 310);
      echoesUnseen(host, echo, 'letter', 410);
    });

    it('draws again once a prompt stands in front of the cursor', () => {
      const { host, echo } = echoing();
      echo.typed('\r', host, 200);
      host.say('\n$ ');
      echo.drawn(host, 300);
      for (const ch of 'ls') echo.typed(ch, host, 310);
      expect(echo.letters(host)).toBeNull();
      host.say('l');
      echo.drawn(host, 410);
      expect(echo.letters(host)).toEqual({ row: 1, col: 3, text: 's' });
    });

    it('draws again at a prompt that takes the place of the old line', () => {
      const { host, echo } = echoing();
      echo.typed('\r', host, 200);
      host.col = 0; // the bottom line of a screen that keeps no scrollback, as Mosh's
      host.say('$  ');
      host.col = 2;
      echo.drawn(host, 300);
      for (const ch of 'ls') echo.typed(ch, host, 310);
      host.say('l');
      echo.drawn(host, 410);
      expect(echo.letters(host)).toEqual({ row: 0, col: 3, text: 's' });
    });
  });

  it('a blank in a hidden prompt is no echo', () => {
    const host = new Host();
    const echo = new EchoPrediction();
    host.say('PIN: ');
    echo.typed(' ', host, 0);
    host.col++; // the program moves on and shows nothing
    echo.drawn(host, 100);
    echo.typed('1', host, 200);
    expect(echo.letters(host)).toBeNull();
  });

  it('stars instead of letters end it', () => {
    const { host, echo } = echoing();
    echo.typed('b', host, 200);
    host.say('*');
    echo.drawn(host, 300);
    echo.typed('c', host, 310);
    expect(echo.letters(host)).toBeNull();
  });

  it('a letter that never comes goes away', () => {
    const { host, echo } = echoing();
    echo.typed('b', host, 200);
    expect(echo.tick(210)).toBe(200 + MIN_PATIENCE_MS);
    expect(echo.letters(host)).not.toBeNull();
    expect(echo.tick(200 + MIN_PATIENCE_MS)).toBeNull();
    expect(echo.letters(host)).toBeNull();
  });

  it('keys that act draw nothing', () => {
    for (const key of ['\x1b[A', '\x7f', '\t', '\x03', '漢']) {
      const { host, echo } = echoing();
      echo.typed('b', host, 200);
      echo.typed(key, host, 210);
      echo.typed('c', host, 220);
      expect(echo.letters(host)).toBeNull();
    }
  });

  it('stays out of the way where the echo is quick', () => {
    const host = new Host();
    const echo = new EchoPrediction();
    echo.typed('a', host, 0);
    host.say('a');
    echo.drawn(host, 5);
    echo.typed('b', host, 100);
    expect(echo.letters(host)).toBeNull();
  });

  it('follows its line when the screen scrolls', () => {
    const { host, echo } = echoing();
    host.row = 5;
    host.col = 0;
    host.say('$ a');
    echo.forget();
    echo.typed('b', host, 200);
    host.say('b');
    echo.drawn(host, 300);
    echo.typed('c', host, 400);
    host.scrolled = 1;
    host.row = 4;
    expect(echo.letters(host)).toEqual({ row: 4, col: 4, text: 'c' });
  });

  it('stops before the end of the line', () => {
    const { host, echo } = echoing();
    echo.typed('x'.repeat(40), host, 200);
    expect(echo.letters(host)!.text.length).toBe(host.cols - 1 - host.col);
  });
});

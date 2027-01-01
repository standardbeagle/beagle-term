import { describe, expect, it } from 'vitest';
import { writesRepaintsAtTheirSize, type RepaintTerminal } from './repaint-size';

/** Parses a write when told to, as xterm does it in its own time, and notes the size each text is drawn at. */
class Terminal implements RepaintTerminal {
  drawn: string[] = [];
  private queue: Array<[string, (() => void) | undefined]> = [];
  private handler: (data: string) => boolean = () => false;
  constructor(public cols = 80, public rows = 20) {}
  resize(cols: number, rows: number) { [this.cols, this.rows] = [cols, rows]; }
  write(data: Uint8Array | string, callback?: () => void) {
    this.queue.push([typeof data === 'string' ? data : new TextDecoder().decode(data), callback]);
  }
  parser = { registerOscHandler: (_: number, handler: (data: string) => boolean) => { this.handler = handler; return { dispose() {} }; } };
  parse() {
    for (let next = this.queue.shift(); next; next = this.queue.shift()) {
      for (const part of next[0].split(/(\x1b\]7748;[^\x1b]*\x1b\\)/)) {
        const size = /^\x1b\]7748;([^\x1b]*)/.exec(part);
        if (size) this.handler(size[1]);
        else if (part) this.drawn.push(`${part}@${this.cols}x${this.rows}`);
      }
      next[1]?.();
    }
  }
}

const bytes = (text: string) => new TextEncoder().encode(text);
const repaintOf = (size: string) => bytes(`\x1b]7748;${size}\x1b\\screen`);

describe('a repaint', () => {
  it('is drawn at the size it was made for, and the terminal has its own again before the next output', () => {
    const t = new Terminal();
    const write = writesRepaintsAtTheirSize(t);
    const sizes: string[] = [];
    t.write('before');
    write(repaintOf('60;9'), () => sizes.push(`${t.cols}x${t.rows}`));
    t.write('after');
    t.parse();
    expect(t.drawn).toEqual(['before@80x20', 'screen@60x9', 'after@80x20']);
    expect(sizes).toEqual(['80x20']);
  });

  it('leaves the terminal the size its pane got while the repaint waited', () => {
    const t = new Terminal();
    writesRepaintsAtTheirSize(t)(repaintOf('60;9'), () => {});
    t.resize(100, 30);
    t.parse();
    expect(t.drawn).toEqual(['screen@60x9']);
    expect([t.cols, t.rows]).toEqual([100, 30]);
  });

  it('that says no size, or none a terminal can have, is drawn as it is', () => {
    for (const repaint of [bytes('screen'), repaintOf('0;9'), repaintOf('60;9999'), repaintOf('x')]) {
      const t = new Terminal();
      writesRepaintsAtTheirSize(t)(repaint, () => {});
      t.parse();
      expect(t.drawn).toEqual(['screen@80x20']);
    }
  });

  it('is the only thing that changes the size: a program that prints the sequence does not', () => {
    const t = new Terminal();
    const write = writesRepaintsAtTheirSize(t);
    t.write(repaintOf('60;9'));
    write(repaintOf('80;20'), () => {});
    t.write(repaintOf('60;9'));
    t.parse();
    expect(t.drawn).toEqual(['screen@80x20', 'screen@80x20', 'screen@80x20']);
    expect([t.cols, t.rows]).toEqual([80, 20]);
  });
});

import { describe, it, expect } from 'vitest';
import { previewColor, runStyle, usableRuns } from './preview-style';

const defaults = { fg: 'currentColor', bg: 'var(--bg-terminal, #000)' };

describe('previewColor', () => {
  it('maps the first sixteen indices to the active theme', () => {
    expect(previewColor(1)).toBe('var(--ansi-red)');
    expect(previewColor(15)).toBe('var(--ansi-bright-white)');
  });

  it('maps the xterm cube and greyscale', () => {
    expect(previewColor(16)).toBe('rgb(0, 0, 0)');
    expect(previewColor(196)).toBe('rgb(255, 0, 0)');
    expect(previewColor(231)).toBe('rgb(255, 255, 255)');
    expect(previewColor(232)).toBe('rgb(8, 8, 8)');
    expect(previewColor(255)).toBe('rgb(238, 238, 238)');
  });

  it('passes a true colour through', () => {
    expect(previewColor('#1a2b3c')).toBe('#1a2b3c');
  });

  it('drops anything malformed rather than interpolating it into a style', () => {
    for (const bad of ['red', '#12345', '#gggggg', 'red;background:url(x)', -1, 256, 1.5, NaN, null, undefined]) {
      expect(previewColor(bad as never)).toBeUndefined();
    }
  });
});

describe('runStyle', () => {
  it('is empty for a plain run', () => {
    expect(runStyle({ t: 'x' }, defaults)).toBe('');
  });

  it('applies colour and attributes', () => {
    expect(runStyle({ t: 'x', fg: 2, bg: '#000011', a: 1 | 8 }, defaults)).toBe(
      'color:var(--ansi-green);background-color:#000011;font-weight:700;text-decoration:underline'
    );
  });

  it('swaps the sides for inverse, using the panel defaults where a side is unset', () => {
    expect(runStyle({ t: 'x', a: 16 }, defaults)).toBe(
      'color:var(--bg-terminal, #000);background-color:currentColor'
    );
    expect(runStyle({ t: 'x', fg: 1, a: 16 }, defaults)).toBe(
      'color:var(--bg-terminal, #000);background-color:var(--ansi-red)'
    );
  });

  it('hides invisible text', () => {
    expect(runStyle({ t: 'x', a: 64 }, defaults)).toContain('color:transparent');
  });

  it('ignores a non-integer attribute field', () => {
    expect(runStyle({ t: 'x', a: 'bold' as never }, defaults)).toBe('');
  });
});

describe('usableRuns', () => {
  it('accepts runs that describe every row', () => {
    const runs = [[{ t: 'a' }], []];
    expect(usableRuns(runs, 2)).toBe(runs);
  });

  it('rejects a mismatched row count or a malformed run', () => {
    expect(usableRuns([[{ t: 'a' }]], 2)).toBeNull();
    expect(usableRuns([[{ t: 1 }]], 1)).toBeNull();
    expect(usableRuns([null], 1)).toBeNull();
    expect(usableRuns(undefined, 1)).toBeNull();
  });
});

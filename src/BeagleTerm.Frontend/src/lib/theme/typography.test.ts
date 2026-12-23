import { describe, it, expect } from 'vitest';
import {
  clampFontSize, clampLineHeight, parseStoredNumber, typographyTokens, isFontAvailable,
  DEFAULT_TYPOGRAPHY, MONO_FONTS, UI_FONTS,
  FONT_SIZE_MIN, FONT_SIZE_MAX, LINE_HEIGHT_MIN, LINE_HEIGHT_MAX
} from './typography';

describe('font size clamping', () => {
  it('holds the bounds', () => {
    expect(clampFontSize(FONT_SIZE_MIN - 5)).toBe(FONT_SIZE_MIN);
    expect(clampFontSize(FONT_SIZE_MAX + 50)).toBe(FONT_SIZE_MAX);
    expect(clampFontSize(16)).toBe(16);
  });

  it('rounds to whole pixels', () => {
    expect(clampFontSize(14.4)).toBe(14);
    expect(clampFontSize(14.6)).toBe(15);
  });

  it('falls back rather than letting NaN reach the DOM', () => {
    // A stored preference is a string from SQLite; Number('') is 0 and Number('abc') is NaN.
    // Either one reaching a CSS token gives an unreadable UI and no way to reach the control
    // that fixes it, which is the whole reason this clamps instead of validating.
    expect(clampFontSize(Number.NaN)).toBe(DEFAULT_TYPOGRAPHY.uiSize);
    // Infinity IS a magnitude, so it clamps rather than falling back.
    expect(clampFontSize(Number.POSITIVE_INFINITY)).toBe(FONT_SIZE_MAX);
    expect(clampFontSize(Number.NEGATIVE_INFINITY)).toBe(FONT_SIZE_MIN);
  });
});

describe('line height clamping', () => {
  it('holds the bounds and keeps two decimals', () => {
    expect(clampLineHeight(LINE_HEIGHT_MIN - 1)).toBe(LINE_HEIGHT_MIN);
    expect(clampLineHeight(LINE_HEIGHT_MAX + 1)).toBe(LINE_HEIGHT_MAX);
    expect(clampLineHeight(1.234)).toBe(1.23);
  });

  it('falls back on NaN', () => {
    expect(clampLineHeight(Number.NaN)).toBe(DEFAULT_TYPOGRAPHY.terminalLineHeight);
  });
});

describe('tokens', () => {
  it('maps typography onto the CSS custom properties the app reads', () => {
    const tokens = typographyTokens({
      uiFamily: 'A', monoFamily: 'B', uiSize: 15, terminalSize: 20, terminalLineHeight: 1.2
    });
    expect(tokens['--font-ui']).toBe('A');
    expect(tokens['--font-mono']).toBe('B');
    // Terminal size and line height are NOT tokens: they go to xterm options, not to CSS.
    expect(tokens['--font-size']).toBe('15px');
    expect(Object.keys(tokens)).toHaveLength(4);
  });

  it('gives a word gap the width of the interface font\'s space', () => {
    const gap = (uiFamily: string) => typographyTokens({ ...DEFAULT_TYPOGRAPHY, uiFamily })['--word-gap'];
    for (const font of UI_FONTS) expect(gap(font.stack), font.id).toBe(font.mono ? '0.6em' : '0.3em');
    for (const font of MONO_FONTS) expect(gap(font.stack), font.id).toBe('0.6em');
  });
});

describe('defaults', () => {
  it('ships a sans interface beside a monospace terminal, and keeps all-monospace as a choice', () => {
    expect(DEFAULT_TYPOGRAPHY.uiFamily).toBe(UI_FONTS.find((f) => f.id === 'system')?.stack);
    expect(MONO_FONTS.find((f) => f.stack === DEFAULT_TYPOGRAPHY.monoFamily)?.mono).toBe(true);
    expect(UI_FONTS.find((f) => f.id === 'match-mono')?.stack).toBe(DEFAULT_TYPOGRAPHY.monoFamily);
  });

  it('offers the default stacks as selectable choices', () => {
    // Otherwise the settings screen opens showing "Custom" for a user who has changed nothing.
    expect(MONO_FONTS.some((f) => f.stack === DEFAULT_TYPOGRAPHY.monoFamily)).toBe(true);
    expect(UI_FONTS.some((f) => f.stack === DEFAULT_TYPOGRAPHY.uiFamily)).toBe(true);
  });

  it('gives every stack a generic fallback', () => {
    // A missing family must degrade to something readable, never to the browser default.
    for (const font of MONO_FONTS) expect(font.stack).toMatch(/monospace$/);
    for (const font of UI_FONTS) expect(font.stack).toMatch(/(sans-serif|monospace)$/);
  });

  it('has unique ids', () => {
    const ids = [...MONO_FONTS, ...UI_FONTS].map((f) => f.id);
    expect(new Set(ids).size).toBe(ids.length);
  });
});

describe('font availability', () => {
  it('assumes available when the API is absent, rather than marking everything missing', () => {
    // vitest runs with environment: 'node', so there is no document here — the same path a
    // browser without document.fonts takes.
    expect(isFontAvailable('Definitely Not Installed 12345')).toBe(true);
  });
});

describe('parseStoredNumber', () => {
  it('treats absent, blank and non-numeric as the fallback, not zero', () => {
    expect(parseStoredNumber(null, 14)).toBe(14);
    expect(parseStoredNumber(undefined, 14)).toBe(14);
    expect(parseStoredNumber('', 14)).toBe(14);
    expect(parseStoredNumber('   ', 14)).toBe(14);
    expect(parseStoredNumber('abc', 14)).toBe(14);
    expect(clampFontSize(parseStoredNumber(null, 14))).toBe(14);
  });

  it('parses real values, including an explicit zero', () => {
    expect(parseStoredNumber('18', 14)).toBe(18);
    expect(parseStoredNumber('1.25', 1)).toBe(1.25);
    expect(parseStoredNumber('0', 14)).toBe(0);
  });
});
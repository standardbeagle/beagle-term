/**
 * The left rail's contrast pairs (spec v11 §7.2), measured against the CSS the app ships.
 *
 * The rail's colours are not literals: they are `global.css` declarations derived from the theme
 * slots (`--tx-needs: color-mix(in srgb, var(--state-needs) 80%, var(--text-primary))`). So the
 * test resolves each one the way the browser does — `var()` against the theme's slots, then the
 * legacy aliases in the same `:root`, srgb `color-mix`, and an rgba scrim composited over the
 * surface beneath it — and checks the WCAG ratio for every built-in theme. A slot change that
 * pushes a pair under its target fails here instead of in someone's eyes.
 */
import { describe, expect, it } from 'vitest';
import { darkTheme } from './themes/dark';
import { lightTheme } from './themes/light';
import { classicDarkTheme } from './themes/classic-dark';
import { classicLightTheme } from './themes/classic-light';
import { editorSelection } from './codemirror-theme';
import { css, over, ratio, resolver, type RGBA } from '../../test-setup/theme-colors';

/** The names the rail block declares — the test fails if one of them stops resolving to a colour. */
const RAIL_BLOCK = (() => {
  const from = css.indexOf('/* === Left rail');
  const to = css.indexOf('/* === end left rail === */');
  if (from < 0 || to < 0) throw new Error('global.css lost its left-rail markers');
  return [...css.slice(from, to).replace(/\/\*[\s\S]*?\*\//g, '').matchAll(/(--[\w-]+)\s*:/g)].map((m) => m[1]);
})();

interface Pair {
  what: string;
  fg: string;
  bg: 'rail' | 'hover' | 'active' | 'front' | 'attn' | 'err' | 'accent';
  min: 3 | 4.5;
  /** A different foreground in dark themes (the mockup's link pair uses accent-hover there). */
  darkFg?: string;
}

const PAIRS: Pair[] = [
  { what: 'title', fg: '--text-primary', bg: 'rail', min: 4.5 },
  { what: 'title on hover', fg: '--text-primary', bg: 'hover', min: 4.5 },
  { what: 'title on the open desktop', fg: '--text-primary', bg: 'active', min: 4.5 },
  { what: 'meta line', fg: '--text-subtle', bg: 'rail', min: 4.5 },
  { what: 'meta line on hover', fg: '--text-muted', bg: 'hover', min: 4.5 },
  { what: 'meta line on the open desktop', fg: '--text-subtle', bg: 'active', min: 4.5 },
  { what: 'context line on the Inbox card under the pointer', fg: '--rail-meta-front', bg: 'hover', min: 4.5 },
  { what: 'meta line on the row in front', fg: '--rail-meta-front', bg: 'front', min: 4.5 },
  { what: 'host tag label', fg: '--text-muted', bg: 'rail', min: 4.5 },
  { what: 'host tag label on hover', fg: '--text-muted', bg: 'hover', min: 4.5 },
  { what: 'needs word', fg: '--tx-needs', bg: 'rail', min: 4.5 },
  { what: 'needs word on the Inbox card under the pointer', fg: '--tx-needs', bg: 'hover', min: 4.5 },
  { what: 'error word', fg: '--tx-error', bg: 'rail', min: 4.5 },
  { what: 'warning word', fg: '--tx-warn', bg: 'rail', min: 4.5 },
  { what: 'done word', fg: '--tx-done', bg: 'rail', min: 4.5 },
  { what: 'count badge', fg: '--on-attention', bg: 'attn', min: 4.5 },
  { what: 'open desktop tile', fg: '--on-accent', bg: 'accent', min: 4.5 },
  { what: 'needs orb', fg: '--st-needs', bg: 'rail', min: 3 },
  { what: 'working orb', fg: '--st-working', bg: 'rail', min: 3 },
  { what: 'stalled orb', fg: '--st-stalled', bg: 'rail', min: 3 },
  { what: 'off orb', fg: '--st-off', bg: 'rail', min: 3 },
  { what: 'failed orb', fg: '--st-error', bg: 'rail', min: 3 },
  { what: 'done mark', fg: '--st-done', bg: 'rail', min: 3 },
  { what: 'the "!" on the needs orb', fg: '--on-attention', bg: 'attn', min: 3 },
  { what: 'the "×" on the failed orb', fg: '--on-attention', bg: 'err', min: 3 },
  { what: 'pip', fg: '--text-subtle', bg: 'rail', min: 3 },
  { what: 'focus ring', fg: '--focus-ring', bg: 'rail', min: 3 },
  { what: 'link', fg: '--accent', darkFg: '--accent-hover', bg: 'rail', min: 4.5 },
  // The planning screens (components/plan): their marks and words, on the page and on a row under the pointer.
  ...(['active', 'front'] as const).flatMap((bg): Pair[] => [
    { what: `plan: work on ${bg}`, fg: '--plan-work', bg, min: 3 },
    { what: `plan: waits for you on ${bg}`, fg: '--plan-need', bg, min: 3 },
    { what: `plan: finding on ${bg}`, fg: '--plan-trouble', bg, min: 3 },
    { what: `plan: reserved on ${bg}`, fg: '--plan-reserved', bg, min: 3 },
    { what: `plan: finding word on ${bg}`, fg: '--tx-trouble', bg, min: 4.5 },
    { what: `plan: reserved word on ${bg}`, fg: '--tx-reserved', bg, min: 4.5 }
  ])
];

describe.each([darkTheme, lightTheme])('rail contrast in the $label theme', (theme) => {
  const v = resolver(theme);
  const rail = over(v('--rail-bg'), [255, 255, 255, 1]);
  const backgrounds: Record<Pair['bg'], RGBA> = {
    rail,
    hover: over(v('--rail-hover'), rail),
    active: v('--surface-base'),
    front: v('--surface-hover'),
    attn: v('--st-needs'),
    err: v('--st-error'),
    accent: v('--accent')
  };

  it('every rail token resolves to a colour', () => {
    expect(RAIL_BLOCK.length).toBeGreaterThan(10);
    for (const name of RAIL_BLOCK) expect(() => v(name), name).not.toThrow();
  });

  it.each(PAIRS)('$what clears $min:1', (pair) => {
    const fg = v(theme.appearance === 'dark' && pair.darkFg ? pair.darkFg : pair.fg);
    const r = ratio(fg, backgrounds[pair.bg]);
    expect(r, `${pair.what}: ${pair.fg} on ${pair.bg} = ${r.toFixed(2)}:1`).toBeGreaterThanOrEqual(pair.min);
  });
});

// --intent-error is a mark colour: as text it is 4.06:1 (dark) and 4.44:1 (light) on a card. Words of an error wear --tx-error.
// Not held here: --surface-hover, where the words are only while the pointer is on them (4.03:1 dark; the mark colour had 2.83:1).
describe.each([darkTheme, lightTheme, classicDarkTheme, classicLightTheme])('the words of an error in the $label theme', (theme) => {
  const v = resolver(theme);
  const tinted = (share: number, surface: string): RGBA => over([...v('--intent-error').slice(0, 3), share] as unknown as RGBA, v(surface));

  it.each(['--surface-base', '--surface-raised', '--surface-overlay', '--intent-error-bg'])('are readable on %s', (surface) => {
    expect(ratio(v('--tx-error'), v(surface))).toBeGreaterThanOrEqual(4.5);
  });
  it.each([[0.2, '--surface-base'], [0.12, '--surface-overlay']])('are readable on a tint of %s over %s', (share, surface) => {
    expect(ratio(v('--tx-error'), tinted(share, surface))).toBeGreaterThanOrEqual(4.5);
  });
});

describe.each([darkTheme, lightTheme, classicDarkTheme, classicLightTheme])('selected text in the $label theme', (theme) => {
  const rule = css.match(/^::selection\s*\{([^}]*)\}/m)![1].replace(/\/\*[\s\S]*?\*\//g, '');
  const slot = (property: string) => rule.match(new RegExp(`(?:^|[\\s;])${property}:\\s*var\\((--[\\w-]+)\\)`))![1];
  const v = resolver(theme);
  const hex = (h: string): RGBA => [1, 3, 5].map((i) => parseInt(h.slice(i, i + 2), 16)).concat(1) as RGBA;

  it('is readable in the app', () => {
    expect(ratio(v(slot('color')), v(slot('background-color')))).toBeGreaterThanOrEqual(4.5);
  });
  it('is readable in a terminal', () => {
    expect(ratio(v('--term-selection-fg'), v('--term-selection-bg'))).toBeGreaterThanOrEqual(4.5);
  });
  it('is readable in the editor', () => {
    const { background, ink } = editorSelection(theme);
    expect(ratio(hex(ink), hex(background))).toBeGreaterThanOrEqual(4.5);
  });
});

describe('the resolver itself', () => {
  const v = resolver(darkTheme);

  it('reads a slot through a legacy alias', () => {
    // --accent-orange → --obj-process
    expect(v('--accent-orange')).toEqual([0xce, 0x91, 0x78, 1]);
  });

  it('mixes in srgb by the stated percentage', () => {
    const mixed = v('--tx-error');
    const err = v('--intent-error');
    const text = v('--text-primary');
    for (let i = 0; i < 3; i++) expect(mixed[i]).toBeCloseTo(err[i] * 0.55 + text[i] * 0.45, 6);
  });

  it('measures black on white as 21:1', () => {
    expect(ratio([0, 0, 0, 1], [255, 255, 255, 1])).toBeCloseTo(21, 6);
  });
});

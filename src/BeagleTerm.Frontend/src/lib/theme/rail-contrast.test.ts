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
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { darkTheme } from './themes/dark';
import { lightTheme } from './themes/light';
import { classicDarkTheme } from './themes/classic-dark';
import { classicLightTheme } from './themes/classic-light';
import { editorSelection } from './codemirror-theme';
import type { Theme } from './registry';

type RGBA = [r: number, g: number, b: number, a: number];

// Read from disk: vitest does not process CSS, so a `?raw` import of a .css file comes back empty.
const css = readFileSync(fileURLToPath(new URL('../../styles/global.css', import.meta.url)), 'utf8').replace(/\r\n/g, '\n');

/** Every `--name: value;` in the first top-level `:root { … }` block, in order. */
function rootDeclarations(source: string): Map<string, string> {
  const start = source.search(/^:root\s*\{/m);
  if (start < 0) throw new Error('global.css has no :root block');
  const body = source.slice(source.indexOf('{', start) + 1, source.indexOf('\n}', start));
  const out = new Map<string, string>();
  const stripped = body.replace(/\/\*[\s\S]*?\*\//g, '');
  for (const m of stripped.matchAll(/(--[\w-]+)\s*:\s*([^;]+);/g)) out.set(m[1], m[2].trim());
  return out;
}

const ROOT = rootDeclarations(css);

/** The names the rail block declares — the test fails if one of them stops resolving to a colour. */
const RAIL_BLOCK = (() => {
  const from = css.indexOf('/* === Left rail');
  const to = css.indexOf('/* === end left rail === */');
  if (from < 0 || to < 0) throw new Error('global.css lost its left-rail markers');
  return [...css.slice(from, to).replace(/\/\*[\s\S]*?\*\//g, '').matchAll(/(--[\w-]+)\s*:/g)].map((m) => m[1]);
})();

function splitArgs(s: string): string[] {
  const out: string[] = [];
  let depth = 0;
  let cur = '';
  for (const ch of s) {
    if (ch === '(') depth++;
    if (ch === ')') depth--;
    if (ch === ',' && depth === 0) {
      out.push(cur.trim());
      cur = '';
    } else cur += ch;
  }
  if (cur.trim()) out.push(cur.trim());
  return out;
}

function inner(s: string, fn: string): string | null {
  const t = s.trim();
  if (!t.startsWith(`${fn}(`) || !t.endsWith(')')) return null;
  return t.slice(fn.length + 1, -1);
}

function resolver(theme: Theme) {
  const vars = new Map(ROOT);
  for (const [k, v] of Object.entries(theme.tokens)) vars.set(`--${k}`, v);

  function color(expr: string, depth = 0): RGBA {
    if (depth > 20) throw new Error(`var() cycle at ${expr}`);
    const e = expr.trim();
    const v = inner(e, 'var');
    if (v !== null) {
      const [name, fallback] = splitArgs(v);
      const value = vars.get(name) ?? fallback;
      if (value === undefined) throw new Error(`${name} is not defined for ${theme.id}`);
      return color(value, depth + 1);
    }
    const mix = inner(e, 'color-mix');
    if (mix !== null) {
      const [space, a, b] = splitArgs(mix);
      if (space !== 'in srgb') throw new Error(`unsupported color-mix space: ${space}`);
      const part = (p: string) => {
        const m = p.match(/^(.*?)(?:\s+([\d.]+)%)?$/)!;
        return { c: color(m[1], depth + 1), p: m[2] === undefined ? undefined : Number(m[2]) / 100 };
      };
      const pa = part(a);
      const pb = part(b);
      const wa = pa.p ?? (pb.p === undefined ? 0.5 : 1 - pb.p);
      const wb = pb.p ?? 1 - wa;
      // srgb color-mix premultiplies by alpha.
      const alpha = pa.c[3] * wa + pb.c[3] * wb;
      const ch = (i: number) => (alpha === 0 ? 0 : (pa.c[i] * pa.c[3] * wa + pb.c[i] * pb.c[3] * wb) / alpha);
      return [ch(0), ch(1), ch(2), alpha];
    }
    const rgba = inner(e, 'rgba') ?? inner(e, 'rgb');
    if (rgba !== null) {
      const [r, g, b, a = '1'] = splitArgs(rgba).map((x) => x.trim());
      return [Number(r), Number(g), Number(b), Number(a)];
    }
    if (e === 'transparent') return [0, 0, 0, 0];
    const hex = e.match(/^#([0-9a-f]{3}|[0-9a-f]{6})$/i);
    if (hex) {
      const h = hex[1].length === 3 ? [...hex[1]].map((c) => c + c).join('') : hex[1];
      return [parseInt(h.slice(0, 2), 16), parseInt(h.slice(2, 4), 16), parseInt(h.slice(4, 6), 16), 1];
    }
    throw new Error(`cannot resolve colour "${e}" for ${theme.id}`);
  }

  return (name: string) => color(`var(${name})`);
}

/** `fg` composited over an opaque `bg`. */
function over(fg: RGBA, bg: RGBA): RGBA {
  const a = fg[3];
  return [fg[0] * a + bg[0] * (1 - a), fg[1] * a + bg[1] * (1 - a), fg[2] * a + bg[2] * (1 - a), 1];
}

function luminance([r, g, b]: RGBA): number {
  const lin = (c: number) => {
    const s = c / 255;
    return s <= 0.04045 ? s / 12.92 : ((s + 0.055) / 1.055) ** 2.4;
  };
  return 0.2126 * lin(r) + 0.7152 * lin(g) + 0.0722 * lin(b);
}

function ratio(fg: RGBA, bg: RGBA): number {
  const solidBg = over(bg, [255, 255, 255, 1]);
  const solidFg = over(fg, solidBg);
  const [hi, lo] = [luminance(solidFg), luminance(solidBg)].sort((x, y) => y - x);
  return (hi + 0.05) / (lo + 0.05);
}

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

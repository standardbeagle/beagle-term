/**
 * The colours the app ships, resolved the way the browser does, for the contrast tests: `var()` against the theme's slots, then the
 * aliases in global.css's `:root`, srgb `color-mix`, and a see-through colour composited over the surface beneath it.
 */
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import type { Theme } from '$lib/theme/registry';

export type RGBA = [r: number, g: number, b: number, a: number];

// Read from disk: vitest does not process CSS, so a `?raw` import of a .css file comes back empty.
export const css = readFileSync(fileURLToPath(new URL('../styles/global.css', import.meta.url)), 'utf8').replace(/\r\n/g, '\n');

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

export function resolver(theme: Theme) {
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
    if (e === 'white') return [255, 255, 255, 1];
    if (e === 'black') return [0, 0, 0, 1];
    const hex = e.match(/^#([0-9a-f]{3}|[0-9a-f]{6})$/i);
    if (hex) {
      const h = hex[1].length === 3 ? [...hex[1]].map((c) => c + c).join('') : hex[1];
      return [parseInt(h.slice(0, 2), 16), parseInt(h.slice(2, 4), 16), parseInt(h.slice(4, 6), 16), 1];
    }
    throw new Error(`cannot resolve colour "${e}" for ${theme.id}`);
  }

  return (value: string) => color(value.startsWith('--') ? `var(${value})` : value);
}

/** `fg` composited over an opaque `bg`. */
export function over(fg: RGBA, bg: RGBA): RGBA {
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

export function ratio(fg: RGBA, bg: RGBA): number {
  const solidBg = over(bg, [255, 255, 255, 1]);
  const solidFg = over(fg, solidBg);
  const [hi, lo] = [luminance(solidFg), luminance(solidBg)].sort((x, y) => y - x);
  return (hi + 0.05) / (lo + 0.05);
}

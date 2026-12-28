/**
 * The colours a chat draws itself in, from its agent's one colour (`agentFace`). A vendor's hue is not chosen to be
 * read as text on our surfaces, so text and lines get an ink: the hue moved toward white or black only as far as WCAG
 * AA needs on the theme's own surfaces. Filled parts keep the hue and pick black or white text, one of which always
 * clears AA. Pure.
 */
import type { TokenMap } from '$lib/theme/slots';

type Rgb = [number, number, number];

export interface AgentAccent {
  /** Text, borders, focus: at least 4.5:1 on every surface a chat draws on. */
  ink: string;
  /** Filled parts: the agent's own colour. */
  fill: string;
  fillHover: string;
  /** Text on `fill` and `fillHover`. */
  onFill: string;
}

/** The header's tint of the accent over its background (AiChat's `.chat-header`). */
export const HEADER_TINT = 0.15;

const AA = 4.5;
const WHITE: Rgb = [255, 255, 255];
const BLACK: Rgb = [0, 0, 0];

/** `#rrggbb`, or the `hsl(h s% l%)` a made-up face has. */
export function parseColor(color: string): Rgb {
  const hex = /^#([0-9a-f]{6})$/i.exec(color.trim());
  if (hex) return [0, 2, 4].map((i) => parseInt(hex[1].slice(i, i + 2), 16)) as Rgb;
  const hsl = /^hsl\((\d+) (\d+)% (\d+)%\)$/.exec(color.trim());
  if (!hsl) throw new Error(`agent colour is neither #rrggbb nor hsl(h s% l%): ${color}`);
  const [h, s, l] = [Number(hsl[1]), Number(hsl[2]) / 100, Number(hsl[3]) / 100];
  const channel = (n: number) => {
    const k = (n + h / 30) % 12;
    return Math.round(255 * (l - s * Math.min(l, 1 - l) * Math.max(-1, Math.min(k - 3, 9 - k, 1))));
  };
  return [channel(0), channel(8), channel(4)];
}

const toHex = (c: Rgb) => '#' + c.map((v) => Math.round(v).toString(16).padStart(2, '0')).join('');

/** `amount` of `top` over `base`, as `color-mix(in srgb)` does it. */
export const mix = (top: Rgb, base: Rgb, amount: number) =>
  top.map((v, i) => Math.round(v * amount + base[i] * (1 - amount))) as Rgb;

function luminance(c: Rgb): number {
  const [r, g, b] = c.map((v) => {
    const s = v / 255;
    return s <= 0.04045 ? s / 12.92 : ((s + 0.055) / 1.055) ** 2.4;
  });
  return 0.2126 * r + 0.7152 * g + 0.0722 * b;
}

export function contrast(a: Rgb, b: Rgb): number {
  const [hi, lo] = [luminance(a), luminance(b)].sort((x, y) => y - x);
  return (hi + 0.05) / (lo + 0.05);
}

export function agentAccent(color: string, tokens: TokenMap): AgentAccent {
  const hue = parseColor(color);
  const surfaces = (['surface-base', 'surface-raised', 'surface-overlay', 'surface-hover'] as const).map((s) => parseColor(tokens[s]));
  const header = parseColor(tokens['surface-overlay']);
  const pole = contrast(WHITE, surfaces[0]) > contrast(BLACK, surfaces[0]) ? WHITE : BLACK;

  let ink = hue;
  for (let step = 0; step <= 20; step++) {
    ink = mix(pole, hue, step / 20);
    if ([...surfaces, mix(ink, header, HEADER_TINT)].every((s) => contrast(ink, s) >= AA)) break;
  }

  const onFill = contrast(WHITE, hue) >= AA ? WHITE : BLACK;
  // Hover moves away from the text on it, so it only gets easier to read.
  return { ink: toHex(ink), fill: toHex(hue), fillHover: toHex(mix(onFill === WHITE ? BLACK : WHITE, hue, 0.15)), onFill: toHex(onFill) };
}

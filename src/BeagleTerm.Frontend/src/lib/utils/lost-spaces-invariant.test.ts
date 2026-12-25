// A space at the very start or end of a Svelte block or an element is not drawn: `{#if x} · {x}{/if}` right after a word shows
// "word· x", and so does `<span> · {x}</span>`. Write such a space as `{' '}`. A space or line break outside is kept.
import { describe, expect, it } from 'vitest';
import { readFileSync, readdirSync } from 'node:fs';
import { join, relative, resolve } from 'node:path';

const root = resolve(__dirname, '../..');
const blank = (m: string) => m.replace(/[^\n]/g, ' ');
const START = /(^|[^])\{(#(?:if|each|key|await)|:(?:else|then|catch))(?:[^{}]|\{[^{}]*\})*\} +(?=[^\s<{]|\{(?![#/:@]))/g;
const END = /[^\s>] +\{(?:\/(?:if|each|key|await)\}(?=\S)|:else)/g;
// Elements that stand in a line of text.
const INLINE = '(?:span|b|em|strong|a|code|small|i|kbd|When)';
const ATTRS = '(?:[^<>{}"]|"[^"]*"|\\{(?:[^{}]|\\{[^{}]*\\})*\\})*';
const IN_START = new RegExp(`\\S<${INLINE}\\b${ATTRS}> +(?=[^\\s<])`, 'g');
const IN_END = new RegExp(`[^\\s>] +</${INLINE}>(?=\\S)`, 'g');

/** The lines of a component on which a space is lost. */
function lostSpaces(source: string): number[] {
  const markup = source.replace(/<(script|style)\b[^]*?<\/\1>/g, blank).replace(/<!--[^]*?-->/g, blank);
  const at = (i: number) => markup.slice(0, i).split('\n').length;
  const starts = [...markup.matchAll(START)].filter((m) => m[2].startsWith(':') || !/\s/.test(m[1] || ' '));
  return [...starts, ...[END, IN_START, IN_END].flatMap((r) => [...markup.matchAll(r)])].map((m) => at(m.index + m[0].length)).sort((a, b) => a - b);
}

function* components(dir: string): Generator<string> {
  for (const e of readdirSync(dir, { withFileTypes: true })) {
    const path = join(dir, e.name);
    if (e.isDirectory()) yield* components(path);
    else if (e.name.endsWith('.svelte')) yield path;
  }
}

describe('spaces at the edge of a block or an element', () => {
  it('are told from those that are drawn', () => {
    expect(lostSpaces('{a}{#if b} · {b}{/if}')).toEqual([1]);
    expect(lostSpaces('{#if a}{a} · {/if}{b}')).toEqual([1]);
    expect(lostSpaces('x{#if a}y{:else} z{/if}')).toEqual([1]);
    expect(lostSpaces('{a}<span class="x"> ({b})</span>')).toEqual([1]);
    expect(lostSpaces('<span title={`${a}`}>{a} — </span><b>{b}</b>')).toEqual([1]);
    expect(lostSpaces("{a}{#if b}{' '}· {b}{/if}")).toEqual([]);
    expect(lostSpaces('{a} <span>{b}</span>')).toEqual([]);
    expect(lostSpaces('{a}\n{#if b} · {b}{/if}')).toEqual([]);
    expect(lostSpaces('{#if a}{a} · {/if}\n{b}')).toEqual([]);
    expect(lostSpaces('<!-- {a}{#if b} · {/if} -->')).toEqual([]);
  });

  it('are written out in every component', () => {
    const lost = [...components(root)].flatMap((f) => lostSpaces(readFileSync(f, 'utf8')).map((n) => `${relative(root, f)}:${n}`));
    expect(lost, "write the space as {' '}").toEqual([]);
  });
});

/**
 * Web addresses in plain text: the links a terminal screen shows, for the keyboard's way to them
 * (a terminal's links are drawn on a canvas, so nothing on screen can take focus). Pure, so it is
 * tested without the emulator (see the `@xterm/xterm` note in AGENTS.md).
 */

const URL_IN_TEXT = /\bhttps?:\/\/[^\s"'<>`\u0000-\u001f]+/gi;
/** Punctuation that ends a sentence around an address rather than belonging to it. */
const TRAILING = /[.,;:!?'")\]}>]+$/;

/** Each address in `text`, trailing sentence punctuation dropped; a `)` that closes a `(` inside it is kept. */
export function urlsIn(text: string): string[] {
  const out: string[] = [];
  for (const match of text.matchAll(URL_IN_TEXT)) {
    let url = match[0];
    for (;;) {
      const trimmed = url.replace(TRAILING, '');
      if (trimmed === url) break;
      // `https://en.wikipedia.org/wiki/Foo_(bar)` keeps its own closing parenthesis.
      const cut = url.slice(trimmed.length);
      if (cut.startsWith(')') && count(trimmed, '(') > count(trimmed, ')')) {
        url = trimmed + ')';
        break;
      }
      url = trimmed;
    }
    if (url.length > 'https://'.length) out.push(url);
  }
  return out;
}

function count(s: string, ch: string): number {
  let n = 0;
  for (const c of s) if (c === ch) n++;
  return n;
}

/**
 * The distinct addresses on a screen, the one nearest the bottom first — the newest output is what
 * someone reaching for a link has just read. `rows` are the screen's lines, wrapped rows already joined.
 */
export function linksOnScreen(rows: readonly string[], max = 12): string[] {
  const seen = new Set<string>();
  const out: string[] = [];
  for (let i = rows.length - 1; i >= 0 && out.length < max; i--) {
    const found = urlsIn(rows[i]);
    for (let j = found.length - 1; j >= 0 && out.length < max; j--) {
      if (seen.has(found[j])) continue;
      seen.add(found[j]);
      out.push(found[j]);
    }
  }
  return out;
}

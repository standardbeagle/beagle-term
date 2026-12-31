/**
 * Text an agent wants approved, with nothing in it hidden: a control character can move the cursor, turn the reading
 * direction round or take no room at all, and what the user reads is then not what they approve.
 */

/**
 * C0 but tab and newline, DEL, C1, those that take no room or draw nothing (fillers, joiners, tags, variation selectors), and
 * those that change the reading direction. The selector that only picks how an emoji is drawn stays with its emoji.
 */
const HIDDEN = new RegExp([
  '[\\u0000-\\u0008\\u000b-\\u001f\\u007f-\\u009f\\u00ad\\u034f\\u061c\\u115f\\u1160\\u17b4\\u17b5\\u180b-\\u180f]',
  '[\\u200b-\\u200f\\u2028-\\u202e\\u2060-\\u206f\\u2800\\u3164\\ufe00-\\ufe0d\\ufeff\\uffa0\\ufff9-\\ufffb]',
  '[\\u{e0000}-\\u{e0fff}]',
  '(?<![\\p{Extended_Pictographic}0-9#*])[\\ufe0e\\ufe0f]'
].join('|'), 'gu');

/** `text` with a visible mark in place of each hidden character: `␛` for escape, `⟨U+202E⟩` for one that has no picture. */
export function showControls(text: string): string {
  return text.replace(HIDDEN, (c) => {
    const code = c.codePointAt(0)!;
    if (code < 0x20) return String.fromCharCode(0x2400 + code);
    if (code === 0x7f) return '\u2421';
    return `⟨U+${code.toString(16).toUpperCase().padStart(4, '0')}⟩`;
  });
}

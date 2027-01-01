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
  '[\\u{13430}-\\u{1343f}\\u{1bca0}-\\u{1bca3}\\u{1d173}-\\u{1d17a}\\u{e0000}-\\u{e0fff}]',
  '(?<![\\p{Extended_Pictographic}0-9#*])[\\ufe0e\\ufe0f]'
].join('|'), 'gu');

/** `text` with a visible mark in place of each hidden character: `␛` for escape, `⟨U+202E⟩` for one that has no picture. */
export function showControls(text: string): string {
  return text.replace(HIDDEN, (c) => {
    const code = c.codePointAt(0)!;
    if (code < 0x20) return String.fromCharCode(0x2400 + code);
    if (code === 0x7f) return '\u2421';
    return mark(c);
  });
}

function mark(c: string): string {
  return `⟨U+${c.codePointAt(0)!.toString(16).toUpperCase().padStart(4, '0')}⟩`;
}

/**
 * A folder's path as one line of names: `showControls`, and a mark for every blank that is not one plain space inside a name,
 * so that nothing in it reads as another path or as its end. Names in a right-to-left script keep their order.
 */
export function showPath(path: string): string {
  const shown = showControls(path)
    .replace(/[\t\n]|(?! )\p{Zs}/gu, mark)
    .replace(/ {2,}|^ | $|(?<=[/\\]) | (?=[/\\])/g, (run) => `⟨${run.length} ${run.length === 1 ? 'space' : 'spaces'}⟩`);
  return /[^\0-\x7f]/.test(path) ? shown.replace(/[/\\]/g, '$&\u200e') : shown;
}

/**
 * Text an agent wants approved, with nothing in it hidden: a control character can move the cursor, turn the reading
 * direction round or take no room at all, and what the user reads is then not what they approve.
 */

/** C0 but tab and newline, DEL, C1, zero-width characters, and those that change the reading direction. */
// eslint-disable-next-line no-control-regex
const HIDDEN = /[\u0000-\u0008\u000b-\u001f\u007f-\u009f\u00ad\u061c\u180e\u200b-\u200f\u2028-\u202e\u2060-\u2069\ufeff]/g;

/** `text` with a visible mark in place of each hidden character: `␛` for escape, `⟨U+202E⟩` for one that has no picture. */
export function showControls(text: string): string {
  return text.replace(HIDDEN, (c) => {
    const code = c.charCodeAt(0);
    if (code < 0x20) return String.fromCharCode(0x2400 + code);
    if (code === 0x7f) return '\u2421';
    return `⟨U+${code.toString(16).toUpperCase().padStart(4, '0')}⟩`;
  });
}

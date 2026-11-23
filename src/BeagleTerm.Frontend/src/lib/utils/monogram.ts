/**
 * A desktop's two-letter monogram: the first letters of its first two words, else its first two
 * characters, upper-cased. Words are split on spaces and on the separators people put in names
 * instead of spaces ("data-migration-q4" → "DM"), so a hyphenated name does not read as its first
 * two letters. Counted by code point, so a name that starts with an emoji is not cut in half.
 */
export function monogram(name: string): string {
  const words = name.trim().split(/[\s\-_./]+/u).filter(Boolean);
  if (words.length === 0) return '?';
  const first = (w: string) => Array.from(w)[0] ?? '';
  const text = words.length >= 2 ? first(words[0]) + first(words[1]) : Array.from(words[0]).slice(0, 2).join('');
  return text.toLocaleUpperCase();
}

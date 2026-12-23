/**
 * A desktop's two-letter monogram: the first letters of its first two words, else its first two
 * characters, upper-cased. Words are split on spaces and on the separators people put in names
 * instead of spaces ("data-migration-q4" → "DM"), so a hyphenated name does not read as its first
 * two letters. Counted by code point, so a name that starts with an emoji is not cut in half, and two at most: `ß`
 * upper-cased is two letters ("SS"), of which one is kept.
 */
export function monogram(name: string): string {
  const words = name.trim().split(/[\s\-_./]+/u).filter(Boolean);
  if (words.length === 0) return '?';
  const letters = words.length >= 2 ? words.slice(0, 2).map((w) => Array.from(w)[0]) : Array.from(words[0]).slice(0, 2);
  return letters.map((l) => Array.from(l.toLocaleUpperCase())[0]).join('');
}

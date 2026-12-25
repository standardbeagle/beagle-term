/** Small helpers for a sentence with counts and names in it. */
import { count, upTo } from './formats.svelte';

/** A count that may be only the least there is: "at least 12", and never a bare 12. */
export const least = (n: number, isLeast: boolean): string => (!isLeast ? count(n) : n > 0 ? `at least ${count(n)}` : '0 known');

/** Said under a list that was sent in part. */
export const notListed = (n: number, isLeast = false): string => `${capitalized(plural(n, 'more is', 'more are', isLeast))} not listed here.`;

/** "1 thing", "3 things", "at least 3 things". */
export const plural = (n: number, one: string, many: string, isLeast = false): string => `${least(n, isLeast)} ${n === 1 ? one : many}`;

/** "1 core", "3.8 cores". */
export const coresText = (n: number): string => `${upTo(n, 1)} ${upTo(n, 1) === upTo(1, 1) ? 'core' : 'cores'}`;

/** "a", "a and b", "a, b and c". */
export function joined(names: string[]): string {
  return names.length < 2 ? (names[0] ?? '') : `${names.slice(0, -1).join(', ')} and ${names[names.length - 1]}`;
}

export const capitalized = (s: string): string => s.charAt(0).toUpperCase() + s.slice(1);
/** To go on after a comma. */
export const uncapitalized = (s: string): string => s.charAt(0).toLowerCase() + s.slice(1);

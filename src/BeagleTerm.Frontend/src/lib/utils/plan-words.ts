/** Small helpers for a sentence with counts and names in it. */
import { count } from './formats.svelte';

/** "1 thing", "3 things". */
export const plural = (n: number, one: string, many: string): string => `${count(n)} ${n === 1 ? one : many}`;

/** "a", "a and b", "a, b and c". */
export function joined(names: string[]): string {
  return names.length < 2 ? (names[0] ?? '') : `${names.slice(0, -1).join(', ')} and ${names[names.length - 1]}`;
}

export const capitalized = (s: string): string => s.charAt(0).toUpperCase() + s.slice(1);

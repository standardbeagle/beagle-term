/**
 * `[19:55 UTC](time:2026-12-23T19:55:00Z)`: an instant in a notice's or surface's markdown. What counts as one is held
 * to the `links` of tests/fixtures/formats-vectors.json, which `bctl` (tools/bctl/formats.go) reads too.
 */
import { moment } from './formats.svelte';

/** Only an instant that names its zone: a local time without one is what the link replaces. */
const INSTANT = /^time:((\d{4}-\d{2}-\d{2}T\d{2}:\d{2})(?::\d{2}(?:\.\d{1,9})?)?(?:Z|[+-]\d{2}:\d{2}))$/;
const LINK = /\[([^\]\n]*)\]\((time:[^)\s]*)\)/g;

/** The instant a `time:` link names; null for any other link, and for a date or hour no calendar has. */
export function linkedInstant(href: string): number | null {
  const m = INSTANT.exec(href);
  if (!m) return null;
  // Date.parse makes 30 February the 2nd of March, and a wrong time looks as sure as a right one.
  const wall = Date.parse(`${m[2]}Z`);
  if (!Number.isFinite(wall) || new Date(wall).toISOString().slice(0, 16) !== m[2]) return null;
  const at = Date.parse(m[1]);
  return Number.isFinite(at) ? at : null;
}

/** Markdown shown as one line of plain text (a headline): each `time:` link as the reader's time, else as its own words. */
export function withLocalTimes(text: string): string {
  return text.replace(LINK, (_, words: string, href: string) => {
    const at = linkedInstant(href);
    return at === null ? words : moment(at, Date.now());
  });
}

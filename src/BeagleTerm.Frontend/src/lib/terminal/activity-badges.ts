/**
 * A terminal's status badges — short `key=value` text its program put in BeagleTerm's chrome
 * (`beaglectl activity report --badge proxy=:3000`, or `process.reportActivity {badges}`), shown on its
 * dock card and its own rail row (its desktop's, when it is the only terminal there and has no row). DISPLAY ONLY, except that a badge carrying an `action` can be
 * pressed: the press goes to the daemon (`process:press-badge`, badge-press.ts), which tells the program
 * (`process.badgeClicked`). Nothing here runs, opens or links anything.
 *
 * The daemon owns the badges (ProcessBadges.cs: 4 per process, identifier keys of 24 chars, 48-char
 * values without control, bidi or markup characters) and sends them with the process's activity
 * (`process:activity` → `badges`). This re-checks them: a page must not trust that a payload came from a
 * current daemon.
 *
 * A badge is never an attention state. Nothing here rings a tab or raises a toast; a program that needs
 * the user reports `needs-input`.
 */
import { sanitizeTerminalText } from './user-vars';

export const MAX_BADGES = 4;
export const MAX_BADGE_KEY = 24;
export const MAX_BADGE_VALUE = 48;
export const MAX_BADGE_ACTION = 32;

export interface ActivityBadge {
  key: string;
  value: string;
  /** The program's own id for what a click means; absent when the badge is not pressable. */
  action?: string;
}

const NAME = /^[A-Za-z][A-Za-z0-9_.-]*$/;
const MARKUP = /[<>`]/g;

function isName(s: unknown, max: number): s is string {
  return typeof s === 'string' && s.length > 0 && s.length <= max && NAME.test(s);
}

/** The badges a wire payload carries, checked and bounded, or undefined when there are none. */
export function readBadges(raw: unknown): ActivityBadge[] | undefined {
  if (!Array.isArray(raw)) return undefined;
  const out: ActivityBadge[] = [];
  for (const b of raw) {
    if (out.length >= MAX_BADGES) break;
    if (!b || typeof b !== 'object') continue;
    const { key, value, action } = b as Record<string, unknown>;
    if (!isName(key, MAX_BADGE_KEY) || typeof value !== 'string') continue;
    if (out.some((x) => x.key === key)) continue;
    const clean = sanitizeTerminalText(value.replace(MARKUP, ''), MAX_BADGE_VALUE);
    if (!clean) continue;
    out.push({ key, value: clean, ...(isName(action, MAX_BADGE_ACTION) ? { action } : {}) });
  }
  return out.length > 0 ? out : undefined;
}

/** Two badge lists say the same thing, in the same order. */
export function sameBadges(a?: ActivityBadge[], b?: ActivityBadge[]): boolean {
  if (a === b) return true;
  if (!a || !b || a.length !== b.length) return false;
  return a.every((x, i) => x.key === b[i].key && x.value === b[i].value && x.action === b[i].action);
}

/** What a badge shows: `key=value`. */
export function badgeText(b: ActivityBadge): string {
  return `${b.key}=${b.value}`;
}

/** Its hover text: the full badge, and what a click does when it does anything. */
export function badgeTitle(b: ActivityBadge): string {
  return b.action ? `${badgeText(b)} — click: ${b.action}` : badgeText(b);
}

/** A badge, with the terminal it belongs to and the session manager whose daemon holds it. */
export interface OwnedBadge extends ActivityBadge {
  processId: string;
  sessionManagerId?: string;
}

/** The part of a desktop process the badges of a row are gathered from. */
export interface BadgeSource {
  id: string;
  daemonProcessId?: string;
  sessionManagerId?: string;
  state?: string;
}

/**
 * The badges a desktop's row shows: each live process's own, in the desktop's order, owned by the
 * daemon process that set them — at most `max`, so a busy desktop cannot crowd its own name out.
 */
export function desktopBadges(
  processes: readonly BadgeSource[],
  badgesOf: (daemonProcessId: string) => ActivityBadge[] | undefined,
  max = MAX_BADGES
): OwnedBadge[] {
  const out: OwnedBadge[] = [];
  for (const p of processes) {
    if (p.state === 'exited') continue;
    const processId = p.daemonProcessId ?? p.id;
    for (const b of badgesOf(processId) ?? []) {
      if (out.length >= max) return out;
      out.push({ ...b, processId, ...(p.sessionManagerId ? { sessionManagerId: p.sessionManagerId } : {}) });
    }
  }
  return out;
}

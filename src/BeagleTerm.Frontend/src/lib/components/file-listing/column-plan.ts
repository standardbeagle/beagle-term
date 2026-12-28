/**
 * Which columns a long listing shows at the width its OWN container has — a tile, a dock card and
 * the file viewer each size a listing independently of the window, so this is decided from the
 * listing's measured width, never from the viewport.
 *
 * The name is what a reader came for, so it is protected: it keeps at least `NAME_MIN_CH` (or its
 * whole length, if shorter) and everything else gives way first, one step at a time, in a fixed
 * order — owner, then the inline action buttons (they collapse to the ⋯ menu, which holds every
 * action), then mode, then the date compacts (`Nov 25 10:52` → `5d` / `Oct 14`), then size, then
 * the date. Whatever is hidden is still on the row's details card (hover, or keyboard rest) and in
 * the ⋯ menu's header; sorting by a hidden column moves to the toolbar's sort menu.
 *
 * Pure and in `ch`, so it is tested without layout.
 */

import { dateText, yearText } from '$lib/utils/formats.svelte';

/** The name never gets less than this, unless every name is shorter. */
export const NAME_MIN_CH = 20;
/** The ⋯ button alone, when the inline actions have collapsed into it. */
export const MORE_ONLY_CH = 4;
/**
 * What a row spends that is not a column: the 2.6em gutter (≈4.4ch), the row's 8px of padding and
 * the name's 1ch right padding, rounded up.
 */
export const ROW_FIXED_CH = 7;
/** The gutter's own part of `ROW_FIXED_CH`. */
const GUTTER_CH = 4;
/** The gutter while the window is used by touch: two 24 px buttons and the space between (`--fl-gutter`). */
const TOUCH_GUTTER_PX = 50;

/** What the wider touch gutter takes from the columns, at `chPx` per character. */
export function touchGutterExtraCh(chPx: number): number {
  return Math.max(0, Math.ceil(TOUCH_GUTTER_PX / chPx) - GUTTER_CH);
}

export type DateForm = 'full' | 'short' | 'none';

export interface ColumnPlan {
  size: boolean;
  date: DateForm;
  perms: boolean;
  owner: boolean;
  /** False: only the ⋯ button shows; the actions are in its menu. */
  inlineActions: boolean;
  /** The name column's floor, in ch. */
  nameMin: number;
}

/** Every track's full width in ch, padding included; 0 for a column the listing has no data for. */
export interface ColumnNeeds {
  name: number;
  act: number;
  size: number;
  date: number;
  dateShort: number;
  perms: number;
  owner: number;
}

export function fullPlan(needs: ColumnNeeds): ColumnPlan {
  return {
    size: needs.size > 0,
    date: needs.date > 0 ? 'full' : 'none',
    perms: needs.perms > 0,
    owner: needs.owner > 0,
    inlineActions: true,
    nameMin: Math.min(needs.name, NAME_MIN_CH)
  };
}

export function planWidth(plan: ColumnPlan, needs: ColumnNeeds): number {
  return ROW_FIXED_CH + plan.nameMin
    + (plan.inlineActions ? needs.act : Math.min(needs.act, MORE_ONLY_CH))
    + (plan.size ? needs.size : 0)
    + (plan.date === 'full' ? needs.date : plan.date === 'short' ? needs.dateShort : 0)
    + (plan.perms ? needs.perms : 0)
    + (plan.owner ? needs.owner : 0);
}

/** Each step gives up one more thing, in the order a reader misses them least. */
const STEPS: ((p: ColumnPlan) => ColumnPlan)[] = [
  (p) => ({ ...p, owner: false }),
  (p) => ({ ...p, inlineActions: false }),
  (p) => ({ ...p, perms: false }),
  (p) => ({ ...p, date: p.date === 'full' ? 'short' : p.date }),
  (p) => ({ ...p, size: false }),
  (p) => ({ ...p, date: 'none' })
];

/**
 * The plan for `availableCh` of row width. Null (not measured yet, or no layout) is today's full
 * layout, so a listing never flashes a compact form before its first measurement.
 */
export function planColumns(availableCh: number | null, needs: ColumnNeeds): ColumnPlan {
  let plan = fullPlan(needs);
  if (availableCh === null || !Number.isFinite(availableCh)) return plan;
  for (const step of STEPS) {
    if (planWidth(plan, needs) <= availableCh) break;
    plan = step(plan);
  }
  // Nothing left to give up: the name shrinks rather than push the row past its container.
  const excess = planWidth(plan, needs) - availableCh;
  if (excess > 0) plan = { ...plan, nameMin: Math.max(6, plan.nameMin - excess) };
  return plan;
}

/** The shown columns as a token list, for the listing's `data-columns` (tests read it). */
export function planTokens(plan: ColumnPlan): string {
  const t = ['name'];
  t.push(plan.inlineActions ? 'actions' : 'menu');
  if (plan.size) t.push('size');
  if (plan.date === 'full') t.push('date');
  else if (plan.date === 'short') t.push('date-short');
  if (plan.perms) t.push('mode');
  if (plan.owner) t.push('owner');
  return t.join(' ');
}

/**
 * The compact date: relative while recent (`now`, `12m`, `5h`, `3d`), the day within the last six
 * months (`Oct 14`), the year before that (`2024`). At most six characters in English.
 */
export function shortDate(ms: number | null, now: number): string {
  if (ms === null) return '';
  const s = Math.round((now - ms) / 1000);
  if (s >= 0) {
    if (s < 60) return 'now';
    if (s < 3600) return `${Math.floor(s / 60)}m`;
    if (s < 86400) return `${Math.floor(s / 3600)}h`;
    if (s < 14 * 86400) return `${Math.floor(s / 86400)}d`;
  }
  return Math.abs(now - ms) < 182 * 86400_000 ? dateText(ms, false) : yearText(ms);
}

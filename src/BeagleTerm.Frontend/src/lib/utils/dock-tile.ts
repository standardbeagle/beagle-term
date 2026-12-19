/**
 * What a compact dock icon says about its terminal beyond the ring: one status mark; on its corner, what waits — on
 * the user (questions) or on its agent (unread messages); and under it, set apart, its resource figures. Pure — the icon gathers the facts from the stores
 * (DockIcon.svelte) and this decides what to draw, so the rules are tested here.
 *
 * The status mark is the ONE most urgent thing, in the activity vocabulary's priority
 * (activity-state.ts): something gone outranks something waiting on the user, which outranks a
 * failure, which outranks silence. Ready and working have no mark — the ring already says them,
 * and a mark on the resting state is decoration a user learns to ignore.
 */
import type { ActivityState } from './activity-state';
import type { HoverRow } from './dock-hover';
import { unreadWords } from './unread-messages';
import { paneTileState, tileState } from './tile-header';
import type { OrbState } from '$lib/components/rail/StateOrb.svelte';

export type DockStatusTone = 'attention' | 'error' | 'warning' | 'muted';

export interface DockStatusMark {
  /** A short glyph drawn on the icon's corner. */
  icon: string;
  /** The words for it: the tooltip, the screen reader, and the icon's caption line. */
  label: string;
  tone: DockStatusTone;
  key: 'exited' | 'interrupted' | 'needs-input' | 'error' | 'suspended' | 'stalled' | 'disconnected';
}

export interface DockStatusFacts {
  state: ActivityState;
  exited: boolean;
  exitCode?: number;
  /** An interruption's words (INTERRUPTION_LABEL), when one is on it. */
  interrupted?: string;
  suspended: boolean;
  /** Its last command failed to run: the daemon said the machinery failed (`outcome.alerts`). Failing tests do not set it. */
  hasError: boolean;
}

export function dockStatusMark(f: DockStatusFacts): DockStatusMark | null {
  if (f.exited) {
    // One vocabulary (Decision 4): done, failed · exit N, or ended when the status is not known.
    const label = f.exitCode === undefined || f.exitCode === null ? 'ended' : f.exitCode === 0 ? 'done' : `failed · exit ${f.exitCode}`;
    return { key: 'exited', icon: '■', tone: 'muted', label };
  }
  if (f.interrupted) return { key: 'interrupted', icon: '⚠', tone: 'warning', label: f.interrupted };
  if (f.state === 'needs-input') return { key: 'needs-input', icon: '!', tone: 'attention', label: 'needs you' };
  if (f.state === 'disconnected') return { key: 'disconnected', icon: '⌁', tone: 'muted', label: 'disconnected' };
  if (f.hasError) return { key: 'error', icon: '✗', tone: 'error', label: 'last command failed to run' };
  if (f.suspended) return { key: 'suspended', icon: 'z', tone: 'muted', label: 'suspended' };
  if (f.state === 'stalled') return { key: 'stalled', icon: '⏸', tone: 'warning', label: 'quiet' };
  return null;
}

/**
 * Whether the icon throbs, beyond a needs-input ring, which always does. An open question holds the
 * alarm until it is answered; a failure or a lost terminal says so and then rests, its mark staying.
 * Nothing else throbs: working, quiet and finished are business as usual.
 */
export function dockRingAlert(f: { asks: number; status?: DockStatusMark['key'] }): 'hold' | 'brief' | undefined {
  if (f.asks > 0 && f.status !== 'exited') return 'hold';
  return f.status === 'error' || f.status === 'interrupted' ? 'brief' : undefined;
}

export interface DockBadgeFacts {
  /** CPU of its process tree, percent of one core, when the daemon measured it. */
  cpuPercent?: number | null;
  /** Resident memory of its process tree, bytes, when measured. */
  rssBytes?: number | null;
  /** The program's own status badges (`key=value`, OSC 7501 / activity_report). */
  status?: ReadonlyArray<{ key: string; value: string }>;
}

export interface DockBadge {
  kind: 'cpu' | 'memory' | 'status';
  text: string;
  title: string;
}

/** "2 questions for you": the question mark's words everywhere. */
export function asksWords(n: number): string {
  return `${n} question${n === 1 ? '' : 's'} for you`;
}

/** Compact the way an app icon's badge is: "99+", never a wide number. */
export function badgeCount(n: number): string {
  return n > 99 ? '99+' : String(n);
}

export function formatMem(bytes: number): string {
  const mb = bytes / (1024 * 1024);
  if (mb >= 1024) return `${(mb / 1024).toFixed(mb >= 10 * 1024 ? 0 : 1)}G`;
  return `${Math.max(1, Math.round(mb))}M`;
}

/** At most this many program badges float on an icon; the rest are in its tooltip. */
export const MAX_STATUS_BADGES = 2;

/** The program's own words (status badges): they say what they are themselves. */
export function dockStatusBadges(f: Pick<DockBadgeFacts, 'status'>): DockBadge[] {
  return (f.status ?? []).slice(0, MAX_STATUS_BADGES)
    .map((b) => ({ kind: 'status', text: b.value ? `${b.key} ${b.value}` : b.key, title: b.value ? `${b.key}=${b.value}` : b.key }));
}

/** Its resource figures, each drawn beside its icon. One that was not measured is absent, never 0. */
export function dockFigures(f: Pick<DockBadgeFacts, 'cpuPercent' | 'rssBytes'>): DockBadge[] {
  const out: DockBadge[] = [];
  if (typeof f.cpuPercent === 'number' && Number.isFinite(f.cpuPercent)) {
    out.push({ kind: 'cpu', text: `${Math.round(f.cpuPercent)}%`, title: `CPU ${f.cpuPercent.toFixed(1)}% of a core` });
  }
  if (typeof f.rssBytes === 'number' && Number.isFinite(f.rssBytes) && f.rssBytes > 0) {
    out.push({ kind: 'memory', text: formatMem(f.rssBytes), title: `Memory ${formatMem(f.rssBytes)}` });
  }
  return out;
}

/** The marks in words, for the details card beside them. */
export function markHoverRows(f: { asks?: number; unread?: number; figures?: readonly DockBadge[] }): HoverRow[] {
  const rows: HoverRow[] = [];
  if (f.asks) rows.push({ key: 'asks', label: 'Questions', value: asksWords(f.asks), attention: true });
  if (f.unread) rows.push({ key: 'messages', label: 'Messages', value: `${unreadWords(f.unread)} — its agent has not read ${f.unread === 1 ? 'it' : 'them'}` });
  for (const b of f.figures ?? []) if (b.kind !== 'status') rows.push({ key: b.kind, label: b.kind === 'cpu' ? 'CPU' : 'Memory', value: b.title.replace(/^(CPU|Memory) /, '') });
  return rows;
}

/**
 * The scale that fits a terminal screen `contentWidth` px wide into `available` px: never larger
 * than 1 (a narrow terminal is not blown up past its real size), never so small it is a smear.
 */
export const MIN_PREVIEW_SCALE = 0.25;

export function previewScale(available: number, contentWidth: number): number {
  if (!(available > 0) || !(contentWidth > 0)) return 1;
  return Math.max(MIN_PREVIEW_SCALE, Math.min(1, available / contentWidth));
}

/**
 * The dock icon's state badge (Decision 8): the same shapes as the tile header and the rail — `!` for needs you, the
 * arc for working, the closed ring for an idle agent, `›_` for a shell at its prompt, check / × / hollow square once
 * it has ended. One map, `tileState` / `paneTileState`, so the dock can never draw a state the header does not.
 */
export function dockOrb(f: {
  state: ActivityState | undefined;
  exited: boolean;
  exitCode?: number | null;
  agent: boolean;
  /** The daemon's `phase: 'background'`: working only for work a finished turn left running. */
  background?: boolean;
}): OrbState {
  if (f.exited) return tileState({ ended: true, exitCode: f.exitCode, now: 0 }).orb;
  return paneTileState(f.state, f.agent ? 'agent' : 'shell', f.background).orb;
}

/** The status keys the orb badge already draws: the corner glyph is kept for the others (interrupted, failed to run, suspended). */
export function orbSaysStatus(key: DockStatusMark['key'] | undefined): boolean {
  return key === 'needs-input' || key === 'disconnected' || key === 'stalled' || key === 'exited';
}

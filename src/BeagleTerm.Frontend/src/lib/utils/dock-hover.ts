/**
 * What a dock card's hover card says, as rows: who runs, on what, where, in what state and for how
 * long, what it said last or is waiting on, which desktop it is on, and what it has asked you to
 * review. Pure — the card gathers facts from the stores and renders these rows; a row with nothing
 * to say is left out rather than shown empty.
 */
import type { SourceKind } from '$lib/types/desktop';
import type { RepoIdentity } from '$lib/types/terminal';
import { ACTIVITY_STATE_LABEL, type ActivityState } from './activity-state';
import type { DockIdentity } from './dock-identity';

export interface DockHoverInput {
  identity: DockIdentity;
  /** The model the agent reported, when it did. */
  model?: string;
  /** The command line, for a program (shown when it says more than the name). */
  commandLine?: string;
  /** What it is about, whole: a list may have had to cut it. */
  title?: string;
  repo?: RepoIdentity;
  cwd?: string;
  host: { kind: SourceKind; label: string };
  state: ActivityState;
  /** Epoch ms the state began, when this page saw it begin. */
  stateSince?: number;
  now: number;
  /** The question or prompt it is blocked on (needs-input evidence, a chat's question). */
  waitingOn?: string;
  /** The program's own status line. */
  status?: string;
  /** Its last line of output (screen tail, or a chat's latest words). */
  lastLine?: string;
  /** What took or holds it, already in words ("session lost"). */
  interruption?: string;
  suspended?: boolean;
  exitCode?: number | null;
  exited?: boolean;
  desktopName?: string;
  /** Review panels from this terminal still waiting on the user. */
  reviews?: ReadonlyArray<{ title: string; since: string }>;
  /** Why its ring is still or slow, in words (ring-motion.ts), when there is something to explain. */
  motion?: string;
}

export type HoverRowKey =
  | 'title' | 'agent' | 'program' | 'project' | 'cwd' | 'host' | 'state' | 'waiting' | 'status' | 'last'
  | 'desktop' | 'reviews' | 'vars' | 'asks' | 'messages' | 'cpu' | 'memory' | 'motion';

export interface HoverRow {
  key: HoverRowKey;
  label: string;
  value: string;
  /** Rendered as a warning: it is waiting on the user, or something took it. */
  attention?: boolean;
  /** Extra lines under the value (the pending reviews' titles). */
  items?: string[];
}

/** "45s", "14m", "2h 5m", "3d": how long, compactly. */
export function formatSpan(ms: number): string {
  const s = Math.max(0, Math.floor(ms / 1000));
  if (s < 60) return `${s}s`;
  const m = Math.floor(s / 60);
  if (m < 60) return `${m}m`;
  const h = Math.floor(m / 60);
  if (h < 24) return m % 60 ? `${h}h ${m % 60}m` : `${h}h`;
  return `${Math.floor(h / 24)}d`;
}

/** "Waiting for you since 2m", "Working 14m", "Ready" — the state and how long it has held. */
export function stateLine(state: ActivityState, since: number | undefined, now: number): string {
  const label = ACTIVITY_STATE_LABEL[state];
  if (since === undefined || !(now >= since)) return label;
  const span = formatSpan(now - since);
  return state === 'needs-input' || state === 'disconnected' ? `${label} since ${span}` : `${label} ${span}`;
}

const HOST_KIND: Partial<Record<SourceKind, string>> = { wsl: 'WSL', ssh: 'SSH', workspace: 'SSH', docker: 'Docker' };

/** "This PC", "WSL · Ubuntu-24.04", "SSH · buildhost3"; a name that says its kind is kept as it is ("basebox (WSL Ubuntu)"). */
export function hostLine(kind: SourceKind, label: string): string {
  const k = HOST_KIND[kind];
  if (!k) return label;
  if (label.includes(`(${k} `) || label.endsWith(`(${k})`)) return label;
  return label && label !== k ? `${k} · ${label}` : k;
}

/** The last line of text that is not blank, trimmed of trailing space. */
export function lastNonBlank(lines: readonly string[] | undefined): string | undefined {
  if (!lines) return undefined;
  for (let i = lines.length - 1; i >= 0; i--) {
    const l = lines[i].trimEnd();
    if (l.trim() !== '') return l.trim();
  }
  return undefined;
}

export function dockHoverRows(input: DockHoverInput): HoverRow[] {
  const rows: HoverRow[] = [];
  const id = input.identity;
  if (input.title) rows.push({ key: 'title', label: 'Title', value: input.title });

  if (id.agent) {
    rows.push({ key: 'agent', label: 'Agent', value: input.model ? `${id.who} · ${input.model}` : id.who });
  } else {
    const cmd = input.commandLine?.trim();
    rows.push({ key: 'program', label: 'Program', value: cmd && cmd.toLowerCase() !== id.who.toLowerCase() ? cmd : id.who });
  }

  const repo = input.repo?.state === 'repo' ? input.repo : undefined;
  if (id.leadKind === 'project') {
    const branch = id.branch ? ` · ${id.branch}` : '';
    const wt = repo?.isLinkedWorktree ? ' (worktree)' : '';
    rows.push({ key: 'project', label: 'Project', value: `${id.lead}${branch}${wt}` });
  }
  if (input.cwd) rows.push({ key: 'cwd', label: 'Folder', value: input.cwd });
  rows.push({ key: 'host', label: 'Host', value: hostLine(input.host.kind, input.host.label) });

  let state = stateLine(input.state, input.stateSince, input.now);
  if (input.exited) state = `Exited${input.exitCode !== undefined && input.exitCode !== null ? ` (${input.exitCode})` : ''}`;
  else if (input.suspended) state = 'Suspended (Ctrl+Z) — restore to resume';
  else if (input.interruption) state = `${state} — ${input.interruption}`;
  rows.push({
    key: 'state', label: 'State', value: state,
    attention: !input.exited && (input.state === 'needs-input' || !!input.interruption)
  });
  if (input.motion && !input.exited) rows.push({ key: 'motion', label: 'Motion', value: input.motion });

  if (input.waitingOn && input.state === 'needs-input') {
    rows.push({ key: 'waiting', label: 'Asking', value: input.waitingOn, attention: true });
  } else if (input.status) {
    rows.push({ key: 'status', label: 'Status', value: input.status });
  }
  if (input.lastLine && input.lastLine !== input.waitingOn && input.lastLine !== input.status) {
    rows.push({ key: 'last', label: 'Last line', value: input.lastLine });
  }
  if (input.desktopName) rows.push({ key: 'desktop', label: 'Desktop', value: input.desktopName });

  const reviews = input.reviews ?? [];
  if (reviews.length > 0) {
    const oldest = reviews.reduce((a, r) => (r.since < a ? r.since : a), reviews[0].since);
    const t = Date.parse(oldest);
    const age = Number.isNaN(t) ? '' : ` · oldest ${formatSpan(input.now - t)}`;
    rows.push({
      key: 'reviews',
      label: 'Reviews',
      value: `${reviews.length} waiting${age}`,
      attention: true,
      items: reviews.slice(0, 3).map((r) => r.title || 'Untitled').concat(reviews.length > 3 ? [`+${reviews.length - 3} more`] : [])
    });
  }
  return rows;
}

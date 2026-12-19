/**
 * What a tile header says (core-state UI, Decision 2): the state orb and the state word on the left, the place on the
 * right — `project ⎇ branch`, the directory, the machine. Pure; components feed it the stores' facts.
 */
import { baseName, middleElide } from './path-display';
import type { OrbState } from '$lib/components/rail/StateOrb.svelte';

/** The facts a tile's state is read from. */
export interface TileStateFacts {
  /** The daemon's word for the terminal (`process.activity {state}`), when it has one. */
  daemon?: 'working' | 'needs-input' | 'idle' | 'unknown' | string;
  /** Gone quiet while working (the daemon's `quiet`), with when it began. */
  quietSince?: number | null;
  /** The terminal has ended. */
  ended: boolean;
  exitCode?: number | null;
  /** False for an ended terminal whose exit status is not known (an adopted terminal). */
  exitKnown?: boolean;
  /** Its host is down, or it is held elsewhere. */
  disconnected?: boolean;
  /** A detected agent runs in it (an idle agent is a ring; an idle shell is `›_`). */
  agent?: boolean;
  now: number;
}

/** A header's state: its orb, and the word for the states that ask for a look (null: the orb says it). */
export interface TileState {
  orb: OrbState;
  word: string | null;
  /** The word for screen readers and the orb's tooltip when `word` is null. */
  label: string;
  tone: 'needs' | 'fail' | 'off' | 'muted' | 'done' | null;
}

/** Minutes, at the precision a header shows (`quiet 4m`). */
function minutes(since: number, now: number): string {
  const m = Math.max(1, Math.floor((now - since) / 60_000));
  return m < 60 ? `${m}m` : `${Math.floor(m / 60)}h`;
}

/**
 * The one vocabulary (Decision 4): `needs you` (amber, the only amber), `quiet 4m`, `failed · exit 1`, `disconnected`;
 * `working` and `idle` are said by the orb alone on a tile; `done` is green, the only green.
 */
export function tileState(f: TileStateFacts): TileState {
  if (f.ended) {
    if (f.exitKnown === false || f.exitCode === undefined || f.exitCode === null) {
      return { orb: 'exit', word: 'ended', label: 'ended', tone: 'muted' };
    }
    if (f.exitCode === 0) return { orb: 'done', word: null, label: 'done', tone: 'done' };
    const word = `failed · exit ${f.exitCode}`;
    return { orb: 'fail', word, label: word, tone: 'fail' };
  }
  if (f.disconnected) return { orb: 'off', word: 'disconnected', label: 'disconnected', tone: 'off' };
  if (f.daemon === 'needs-input') return { orb: 'needs', word: 'needs you', label: 'needs you', tone: 'needs' };
  if (f.daemon === 'working') {
    if (f.quietSince) {
      const word = `quiet ${minutes(f.quietSince, f.now)}`;
      return { orb: 'stalled', word, label: word, tone: 'muted' };
    }
    return { orb: 'working', word: null, label: 'working', tone: null };
  }
  if (f.daemon === 'idle') return f.agent
    ? { orb: 'idle', word: null, label: 'idle', tone: null }
    : { orb: 'shell', word: null, label: 'at its prompt', tone: null };
  return { orb: 'pending', word: null, label: 'not reported yet', tone: null };
}

/**
 * The right group's `project ⎇ branch` (slot 5): the project label is left out when the name already ends with it
 * (`Claude Code · agnt`) or when the directory's last folder is the project's (the path says it); a long branch is
 * middle-elided, keeping its distinguishing end, with the whole branch in `branchTitle`.
 */
export function headerProject(
  f: { name: string | null | undefined; project: string | null | undefined; branch: string | null | undefined; cwd: string | null | undefined },
  maxBranch = 24
): { project: string | null; branch: string | null; branchTitle: string | null } {
  const name = (f.name ?? '').trim().toLowerCase();
  const project = f.project?.trim() || null;
  const lower = project?.toLowerCase();
  const nameSays = !!lower && (name === lower || name.endsWith(` ${lower}`) || name.endsWith(`·${lower}`) || name.endsWith(`/${lower}`));
  const cwdSays = !!lower && !!f.cwd && baseName(f.cwd).toLowerCase() === lower;
  const branch = f.branch?.trim() || null;
  return {
    project: nameSays || cwdSays ? null : project,
    branch: branch ? middleElide(branch, maxBranch) : null,
    branchTitle: branch && branch.length > maxBranch ? branch : null
  };
}

/** The machine slot (slot 7): plain muted text on the desktop's home machine, a bordered chip elsewhere. */
export interface MachineLabel {
  text: string;
  chip: boolean;
  title: string;
}

/**
 * The place's machine: `host` is where the terminal runs (its label), `home` the desktop's home machine label (null:
 * none, so every tile shows a chip), `remote` the far host a transparent program reached (`devbox › stage3`).
 */
export function machineLabel(f: { host: string; hostTitle?: string | null; home: string | null; remote?: string | null }): MachineLabel {
  if (f.remote && f.remote !== f.host) {
    return { text: `${f.host} › ${f.remote}`, chip: true, title: `${f.remote}, reached via ssh from ${f.host}` };
  }
  const chip = !f.home || f.home !== f.host;
  return { text: f.host, chip, title: f.hostTitle || f.host };
}

/**
 * The header's accessible name (Accessibility, Decision 2): `{name}, {state}, in {project} {branch}, {cwd}, on {host}`.
 */
export function headerAriaLabel(f: {
  name: string; state: string; project?: string | null; branch?: string | null; cwd?: string | null; host?: string | null;
}): string {
  const where = [f.project, f.branch].filter(Boolean).join(' ');
  return [f.name, f.state, where ? `in ${where}` : null, f.cwd || null, f.host ? `on ${f.host}` : null]
    .filter(Boolean).join(', ');
}

/** A pane's state (the dock card's rule, `ActivityState`) as a header says it: shells at their prompt draw `›_`. */
export function paneTileState(
  state: 'disconnected' | 'needs-input' | 'stalled' | 'working' | 'ready' | undefined,
  kind: 'shell' | 'agent'
): TileState {
  switch (state) {
    case 'needs-input': return { orb: 'needs', word: 'needs you', label: 'needs you', tone: 'needs' };
    case 'disconnected': return { orb: 'off', word: 'disconnected', label: 'disconnected', tone: 'off' };
    case 'stalled': return { orb: 'stalled', word: 'quiet', label: 'quiet', tone: 'muted' };
    case 'working': return { orb: 'working', word: null, label: 'working', tone: null };
    case 'ready': return kind === 'agent'
      ? { orb: 'idle', word: null, label: 'idle', tone: null }
      : { orb: 'shell', word: null, label: 'at its prompt', tone: null };
    default: return { orb: kind === 'shell' ? 'shell' : 'pending', word: null, label: 'not reported yet', tone: null };
  }
}

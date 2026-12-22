/**
 * A tile header's title, from a user template (Settings → Appearance → Tile titles). Pure: the header, the Settings
 * preview and the tests all call `formatTileTitle`.
 *
 * Template rules:
 * - Placeholders: `{project}`, `{branch}`, `{host}`, `{cwd}`, `{dir}`, `{name}`, `{title}`, `{agent}`, `{process}`,
 *   `{state}`. Anything else is literal text, an unknown placeholder included (`{foo}` is shown as typed, so a typo is
 *   visible in the preview rather than silently gone).
 * - The primary element (strongest text, kept longest when the row truncates) is the placeholder marked with `*`
 *   (`{*branch}`), else the first placeholder that renders.
 * - A placeholder with nothing to say renders nothing, and so does the separator it would have needed: literal text
 *   between two placeholders is a separator, shown only between two pieces that render; when pieces in between are
 *   empty, the separator written just before the next piece that renders is the one kept. Text before the first
 *   placeholder or after the last is a prefix or suffix, shown when anything renders.
 * - `{project}` falls back to the directory's last folder (`{dir}`) when the place is in no repository; a piece whose
 *   text repeats an earlier name-like piece (project, dir, name, title, agent, process) is dropped, and so is the
 *   agent after the program that runs it (`claude`, then "Claude Code").
 * - A title with nothing to show is the terminal's name alone.
 */
import { agentFace } from './dock-identity';
import { baseName, middleElide } from './path-display';
import { cwdSlot } from './place-display';
import type { PlaceView } from '$lib/stores/process-identity';
import type { MachineLabel, TileState } from './tile-header';

export const TILE_TITLE_KEYS = ['project', 'branch', 'host', 'cwd', 'dir', 'name', 'title', 'agent', 'process', 'state'] as const;
export type TileTitleKey = (typeof TILE_TITLE_KEYS)[number];

/**
 * A terminal's own header (an xterm block, a terminal tile): its project first, then what it is on and which agent it
 * is, then its branch and its machine. Two agents in one project differ only in the second and third, so those come
 * before the branch they share; the title is ahead of the agent because the end gives way first on a narrow tile.
 */
export const DEFAULT_TERMINAL_TITLE = '{project} {title} {agent} {branch} {host}';
/**
 * A console pane's header (the CLI wrapper): its shell and its machine. No place — the prompt line at the pane's foot
 * already says the shell's directory and branch.
 */
export const DEFAULT_SHELL_TITLE = '{name} {host}';

/**
 * The template for a command shown beside its panels (its pane's CLI tab, its pane while a panel of it is peeled
 * out): the program first — as the sidebar, the dock and "from …" call it — then the template's own pieces, so the
 * command is called one thing in every place it shows. A template that already names it is left as it is.
 */
export function programFirst(template: string): string {
  return /\{\*?(name|process)\}/.test(template) ? template : `{*process} · ${template}`;
}

/** Longest title template kept (a header row holds far less; this only bounds what is stored). */
export const MAX_TILE_TITLE_CHARS = 200;

/** Longest `{title}` shown; the whole one is its tooltip. */
const MAX_TITLE_PIECE = 40;

/** What each placeholder means, for Settings. */
export const TILE_TITLE_HELP: Record<TileTitleKey, string> = {
  project: 'the project (repository); its folder when not in one',
  branch: 'the git branch',
  host: 'the machine',
  cwd: 'the directory, shortened',
  dir: "the directory's last folder",
  name: "the terminal's name",
  title: "what it is on: the agent's own title, or the name you gave it",
  agent: 'the agent it runs',
  process: 'the program it runs',
  state: 'the state word, when it asks for a look'
};

export interface TileTitleFacts {
  name: string;
  /** What it is on (`agentTitleFacts`): the agent's own title or a name someone gave; null when it has neither. */
  title?: string | null;
  /** The agent it runs, as a person calls it (`Claude Code`); null for any other program. */
  agent?: string | null;
  /** The project's name; null when the place is in none. */
  project?: string | null;
  branch?: string | null;
  host?: MachineLabel | null;
  /** The place (`terminalPlace`): `{cwd}` and `{dir}` read it. */
  place?: PlaceView | null;
  /** The foreground program (`claude`, `pwsh`). */
  process?: string | null;
  state?: TileState | null;
}

export interface TileTitlePiece {
  key: TileTitleKey | 'literal';
  text: string;
  /** Tooltip (the whole branch when elided, the machine's full name, why `{project}` shows a folder). */
  title?: string;
  primary?: boolean;
  /** `{host}`: a bordered chip (not the desktop's own machine). */
  chip?: boolean;
  /** `{project}` showing the folder because the place is in no repository. */
  fallback?: boolean;
  /** Faint: `location unknown`. */
  faint?: boolean;
  /** `{state}`: the state word's tone. */
  tone?: TileState['tone'];
}

export interface TileTitle {
  pieces: TileTitlePiece[];
  /** The title as one line of text (screen readers, previews). */
  text: string;
  /** Which placeholders rendered. */
  shows: ReadonlySet<TileTitleKey>;
  /** The piece that carries the place card (the directory, else the project or folder), when a place is known. */
  placeKey: 'cwd' | 'project' | 'dir' | null;
}

type Token = { kind: 'literal'; text: string } | { kind: 'key'; key: TileTitleKey; star: boolean };

const TOKEN = /\{(\*?)([a-zA-Z]+)\}/g;

function parse(template: string): Token[] {
  const out: Token[] = [];
  const lit = (text: string) => {
    if (!text) return;
    const last = out.at(-1);
    if (last?.kind === 'literal') last.text += text;
    else out.push({ kind: 'literal', text });
  };
  let at = 0;
  for (const m of template.matchAll(TOKEN)) {
    lit(template.slice(at, m.index));
    const key = m[2].toLowerCase();
    if ((TILE_TITLE_KEYS as readonly string[]).includes(key)) out.push({ kind: 'key', key: key as TileTitleKey, star: m[1] === '*' });
    else lit(m[0]);
    at = m.index! + m[0].length;
  }
  lit(template.slice(at));
  return out;
}

/** A stored template, cleaned: trimmed to the bound; empty means the default. */
export function normalizeTileTitleTemplate(value: string | null | undefined, fallback: string): string {
  const v = (value ?? '').slice(0, MAX_TILE_TITLE_CHARS);
  return v.trim() ? v : fallback;
}

const NAME_LIKE: ReadonlySet<string> = new Set(['project', 'dir', 'name', 'title', 'agent', 'process']);

function pieceFor(key: TileTitleKey, f: TileTitleFacts): TileTitlePiece | null {
  const cwd = f.place?.cwd ?? null;
  const dir = cwd ? baseName(cwd) : '';
  switch (key) {
    case 'project': {
      const project = f.project?.trim();
      if (project) return { key, text: project };
      return dir ? { key, text: dir, fallback: true, title: 'Not in a repository: the folder' } : null;
    }
    case 'branch': {
      const branch = f.branch?.trim();
      if (!branch) return null;
      const text = middleElide(branch, 24);
      return { key, text, ...(text !== branch ? { title: branch } : {}) };
    }
    case 'host':
      return f.host?.text ? { key, text: f.host.text, chip: f.host.chip, title: f.host.title } : null;
    case 'cwd': {
      if (!f.place) return null;
      const slot = cwdSlot(f.place);
      if (slot.hasPath) return { key, text: slot.text };
      return f.place.source === 'unknown' ? { key, text: slot.text, faint: true, title: slot.title } : null;
    }
    case 'dir':
      return dir ? { key, text: dir } : null;
    case 'name':
      return f.name?.trim() ? { key, text: f.name.trim() } : null;
    case 'title': {
      const title = f.title?.trim();
      if (!title) return null;
      return title.length > MAX_TITLE_PIECE
        ? { key, text: `${title.slice(0, MAX_TITLE_PIECE - 1).trimEnd()}…`, title }
        : { key, text: title };
    }
    case 'agent':
      return f.agent?.trim() ? { key, text: f.agent.trim() } : null;
    case 'process':
      return f.process?.trim() ? { key, text: f.process.trim() } : null;
    case 'state':
      return f.state?.word ? { key, text: f.state.word, tone: f.state.tone } : null;
  }
}

/** The title for `template` (see the module comment for the rules). */
export function formatTileTitle(template: string, f: TileTitleFacts): TileTitle {
  const tokens = parse(template);
  const firstKey = tokens.findIndex((t) => t.kind === 'key');
  let lastKey = -1;
  tokens.forEach((t, i) => { if (t.kind === 'key') lastKey = i; });

  const pieces: TileTitlePiece[] = [];
  const seen = new Set<string>();
  let starred: TileTitlePiece | null = null;
  let prefix = '';
  let suffix = '';
  let sep: string | null = null;
  tokens.forEach((t, i) => {
    if (t.kind === 'literal') {
      if (firstKey === -1 || i < firstKey) prefix += t.text;
      else if (i > lastKey) suffix += t.text;
      else sep = t.text;
      return;
    }
    const piece = pieceFor(t.key, f);
    if (!piece) return;
    if (t.key === 'agent' && pieces.some((p) => p.key === 'process')) return;
    const said = (t.key === 'title' ? piece.title ?? piece.text : piece.text).toLowerCase();
    if (NAME_LIKE.has(t.key)) {
      if (seen.has(said)) return;
      seen.add(said);
    }
    if (pieces.length > 0 && sep !== null) pieces.push({ key: 'literal', text: sep });
    sep = null;
    pieces.push(piece);
    if (t.star && !starred) starred = piece;
  });

  if (!pieces.some((p) => p.key !== 'literal')) {
    const name = f.name?.trim();
    const only: TileTitlePiece[] = name ? [{ key: 'name', text: name, primary: true }] : [];
    return finish(only, '', '', f);
  }
  (starred ?? pieces.find((p) => p.key !== 'literal')!).primary = true;
  return finish(pieces, prefix, suffix, f);
}

function finish(pieces: TileTitlePiece[], prefix: string, suffix: string, f: TileTitleFacts): TileTitle {
  const all: TileTitlePiece[] = [
    ...(prefix && pieces.length ? [{ key: 'literal' as const, text: prefix }] : []),
    ...pieces,
    ...(suffix && pieces.length ? [{ key: 'literal' as const, text: suffix }] : [])
  ];
  const shows = new Set(all.filter((p) => p.key !== 'literal').map((p) => p.key as TileTitleKey));
  const placeKey = !f.place ? null
    : shows.has('cwd') ? 'cwd'
    : shows.has('project') ? 'project'
    : shows.has('dir') ? 'dir'
    : null;
  return { pieces: all, text: all.map((p) => p.text).join('').replace(/\s+/g, ' ').trim(), shows, placeKey };
}

/** One piece of a title with the separator written before it (and, for the last, the suffix after it). */
export interface TileTitleSegment {
  /** Index of the piece in `TileTitle.pieces`: what the header keys its place card and test ids by. */
  at: number;
  piece: TileTitlePiece;
  /** The literal before it (a separator, or the prefix before the first piece). */
  before?: string;
  /** The literal after it (the suffix, on the last piece). */
  after?: string;
}

/**
 * The title split for the header's layout: the `lead`, every piece up to and including the primary one, and the
 * `rest` after it. The lead holds its room: the primary piece is the last thing a narrow tile truncates, and it is
 * never truncated while anything else still shows. The rest give way first, whole and from the end — each with the
 * separator before it, so no separator is left dangling — the machine, the branch, the agent and the title of the
 * default terminal title (`{project} {title} {agent} {branch} {host}`) drop before a letter of the project goes.
 */
export function tileTitleSegments(title: TileTitle): { lead: TileTitleSegment[]; rest: TileTitleSegment[] } {
  const segments: TileTitleSegment[] = [];
  let pending: string | undefined;
  title.pieces.forEach((piece, at) => {
    if (piece.key === 'literal') {
      if (segments.length && at === title.pieces.length - 1) segments[segments.length - 1].after = piece.text;
      else pending = (pending ?? '') + piece.text;
      return;
    }
    segments.push({ at, piece, ...(pending !== undefined ? { before: pending } : {}) });
    pending = undefined;
  });
  const primary = segments.findIndex((s) => s.piece.primary);
  const split = primary < 0 ? segments.length : primary + 1;
  return { lead: segments.slice(0, split), rest: segments.slice(split) };
}

/**
 * The header's accessible name: the whole title, the state, and what the title leaves out that a listener needs —
 * the terminal's name and its directory.
 */
export function tileTitleLabel(title: TileTitle, f: { name: string; state: string; cwd?: string | null }): string {
  const name = f.name?.trim();
  const nameSaid = !!name && title.text.toLowerCase().includes(name.toLowerCase());
  return [
    title.text || null,
    title.shows.has('state') ? null : f.state,
    name && !nameSaid ? name : null,
    f.cwd && !title.shows.has('cwd') ? f.cwd : null
  ].filter(Boolean).join(', ');
}

/** `{title}` and `{agent}` for a terminal, from what the daemon says runs in it and what it calls it. */
export function agentTitleFacts(
  agent: string | null | undefined, named: { name: string; nameSource: string } | null | undefined
): Pick<TileTitleFacts, 'title' | 'agent'> {
  return {
    title: named && (named.nameSource === 'title' || named.nameSource === 'user') ? named.name : null,
    agent: agent ? agentFace(agent).label : null
  };
}

/**
 * One terminal named on its own, away from its header: what it is on and which agent ("Fix the login flow · Claude
 * Code"), else the daemon's name for it, which already says the agent or the program.
 */
export function namedWithAgent(agent: string | null | undefined, named: { name: string; nameSource: string }): string {
  const { title, agent: label } = agentTitleFacts(agent, named);
  return title && label && title.toLowerCase() !== label.toLowerCase() ? `${title} · ${label}` : named.name;
}

/** `claude` for `/usr/local/bin/claude --resume`, `pwsh` for `C:\…\pwsh.exe`. */
export function programOf(command: string | null | undefined): string | null {
  const line = (command ?? '').trim().replace(/^\/x\s+/, '');
  const quoted = /^(["'])(.*?)\1/.exec(line);
  const first = quoted ? quoted[2] : line.split(/\s+/)[0];
  if (!first) return null;
  return baseName(first).replace(/\.exe$/i, '') || null;
}

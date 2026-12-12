/**
 * Who a terminal card is, at a glance: WHERE it works (the project, and its branch) and WHAT runs in it (which agent,
 * or a shell), then where it lives (host, desktop, the name the user gave it). Pure — a card passes the daemon's facts
 * and draws the answer.
 *
 * The facts are the daemon's decisions, never re-made here: the project and branch a terminal was started in (its
 * project registry, `process.listActivity {project {key, name, branch}}`), the folder label of a terminal in no project
 * (`folder`, the last two segments of its folder, or relative to home), and the agent CLI it runs (`agent`, from
 * AgentProcessDetector). This module only orders them and gives an agent its face — the same faces the window's dock
 * cards draw (`dock-identity.ts`), so a terminal reads the same on the desktop and on the phone.
 *
 * Two cards with the same project, branch, agent and the same host/desktop/name line still need telling apart: they get
 * ONE disambiguator, the first fact that actually differs between them (their tmux pane, else when they started, else
 * their order) — never every field (`disambiguators`).
 */
import { agentFace, chosenName as dockChosenName, programOf } from './dock-identity';
import { monogram } from './monogram';

/** What the daemon (and the window's desktop listing) says about one terminal. */
export interface CardFacts {
  /** The project's display name (`project.name`), or null when it is in none. */
  project: string | null;
  /** The branch its checkout is on (`project.branch`; `detached` for a detached HEAD). */
  branch: string | null;
  /** The folder label of a terminal in no project (`folder`). */
  folder: string | null;
  /** The agent CLI the daemon found running in it (`claude`, `agy`, `copilot`, …), null for a plain shell. */
  agent: string | null;
  /** The program it was started with (`bash`, `node idle.js`), when said: names a terminal that runs no agent. */
  program?: string | null;
  /** The host, already named by the host-name rule (`hostLabelOf`). */
  host: string;
  /** The desktop that shows it, when one does. */
  desktop: string | null;
  /** A name the user gave it (Rename), when they did — never the program it runs (see `givenName`). */
  given: string | null;
  /** Its tmux pane (`%3`), when it is one. */
  pane: string | null;
  /** Epoch ms it started, when known. */
  startedAt: number | null;
}

/** How a card names what runs in it. */
export interface CardAgent {
  /** The agent's key, or null for a plain shell. */
  key: string | null;
  /** The name a person calls it: `Claude Code`, `Antigravity`, `Copilot`, `ACP agent`, … or `Shell`. */
  label: string;
  /** A short mark for its tile. */
  mark: string;
  /** Its colour, or null for a shell (drawn neutral). */
  color: string | null;
}

export interface CardIdentity {
  /** The first thing to read: the project, else the folder, else that there is none. */
  lead: string;
  leadKind: 'project' | 'folder' | 'none';
  branch: string | null;
  agent: CardAgent;
  /** The second line, in order: host, desktop, the user's name for it (those that are known). */
  secondary: string[];
}

export const SHELL: CardAgent = { key: null, label: 'Shell', mark: '>_', color: null };

/** Programs that ARE a shell: a terminal running one is "Shell", whatever it is called. */
const SHELLS = new Set(['bash', 'sh', 'zsh', 'fish', 'dash', 'ksh', 'tcsh', 'csh', 'nu', 'elvish', 'xonsh', 'pwsh', 'powershell', 'cmd', 'login']);

/**
 * What a card says runs in a terminal: the agent the daemon found, given the window's face for it; else the program it
 * was started with when that is not a shell (`node`, `htop` — the dock's `who` says the same); else "Shell".
 */
export function cardAgent(agent: string | null | undefined, program?: string | null): CardAgent {
  const key = agent?.trim().toLowerCase();
  if (key) {
    const face = agentFace(key);
    return { key, label: face.label, mark: face.mark, color: face.color };
  }
  const name = programOf(program ?? undefined);
  if (!name || SHELLS.has(name)) return SHELL;
  const m = monogram(name);
  return { key: null, label: name, mark: m.length > 1 ? m[0] + m.slice(1).toLowerCase() : m, color: null };
}

export function cardIdentity(f: CardFacts): CardIdentity {
  const lead = f.project ?? f.folder;
  const secondary = [f.host, f.desktop, f.given].filter((s): s is string => !!s && !!s.trim());
  return {
    lead: lead ?? 'No folder',
    leadKind: f.project ? 'project' : f.folder ? 'folder' : 'none',
    branch: f.project ? f.branch : null,
    agent: cardAgent(f.agent, f.program),
    secondary
  };
}

/**
 * The user's name for a terminal, from what the desktop listing says it is called, where that name came from and the
 * command it runs: the name when someone chose it (Rename), else null — a name that is only the program (`claude`,
 * `node idle.js`) or a launch line is a default. The dock's rule (`dock-identity.ts`), so both surfaces agree.
 */
export function chosenName(
  name: string | null | undefined,
  command: string | null | undefined,
  nameSource?: string | null
): string | null {
  const source = nameSource === 'user' || nameSource === 'auto' ? nameSource : undefined;
  return dockChosenName({ name: name ?? undefined, command: command ?? undefined, nameSource: source });
}

/** What makes two cards look the same: everything their two lines show. */
function lookKey(id: CardIdentity): string {
  return JSON.stringify([id.lead, id.branch, id.agent.key, id.agent.label, id.secondary]);
}

const pad = (n: number) => String(n).padStart(2, '0');

/** `started 14:02`, or with seconds when minutes do not tell them apart. */
function startLabel(at: number, seconds: boolean): string {
  const d = new Date(at);
  return `started ${pad(d.getHours())}:${pad(d.getMinutes())}${seconds ? ':' + pad(d.getSeconds()) : ''}`;
}

function allDistinct(values: Array<string | null>): values is string[] {
  return values.every((v) => v !== null) && new Set(values).size === values.length;
}

/**
 * For each card that would read the same as another, the one fact that tells it apart: its pane, else its start time
 * (to the minute, or the second), else its place in start order (`#1`, `#2`). Cards that already differ get none.
 */
export function disambiguators(cards: ReadonlyArray<{ id: string; facts: CardFacts; identity?: CardIdentity }>): Map<string, string> {
  const groups = new Map<string, Array<{ id: string; facts: CardFacts }>>();
  for (const c of cards) {
    const key = lookKey(c.identity ?? cardIdentity(c.facts));
    groups.set(key, [...(groups.get(key) ?? []), c]);
  }
  const out = new Map<string, string>();
  for (const group of groups.values()) {
    if (group.length < 2) continue;
    const panes = group.map((c) => (c.facts.pane ? `pane ${c.facts.pane}` : null));
    if (allDistinct(panes)) {
      group.forEach((c, i) => out.set(c.id, panes[i]!));
      continue;
    }
    const starts = group.map((c) => c.facts.startedAt);
    if (starts.every((s) => s !== null)) {
      const minutes = starts.map((s) => startLabel(s!, false));
      if (allDistinct(minutes)) {
        group.forEach((c, i) => out.set(c.id, minutes[i]));
        continue;
      }
      const seconds = starts.map((s) => startLabel(s!, true));
      if (allDistinct(seconds)) {
        group.forEach((c, i) => out.set(c.id, seconds[i]));
        continue;
      }
    }
    const ordered = [...group].sort(
      (x, y) => (x.facts.startedAt ?? Infinity) - (y.facts.startedAt ?? Infinity) || (x.id < y.id ? -1 : x.id > y.id ? 1 : 0)
    );
    ordered.forEach((c, i) => out.set(c.id, `#${i + 1}`));
  }
  return out;
}

/**
 * A long name shortened in the MIDDLE, so the tail that tells it apart (`…-frontend`, `…/notes`) stays: at most `max`
 * characters including the ellipsis, the tail given the larger half.
 */
export function middleTruncate(text: string, max: number): string {
  const chars = [...text];
  if (chars.length <= max || max < 3) return text;
  const keep = max - 1;
  const head = Math.floor(keep * 0.4);
  const tail = keep - head;
  return chars.slice(0, head).join('') + '…' + chars.slice(chars.length - tail).join('');
}

/** A card's accessible name: "project, agent, state", then what tells it apart from a card that reads the same. */
export function cardAccessibleName(identity: CardIdentity, state: string, disambiguator?: string | null): string {
  const lead = identity.branch ? `${identity.lead} on ${identity.branch}` : identity.lead;
  return [lead, identity.agent.label, state, disambiguator].filter(Boolean).join(', ');
}

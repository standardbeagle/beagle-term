/**
 * "Run a command": a line, run in a new terminal in a project's folder. It is kept here and not in the box that shows it,
 * because a box closes while the terminal starts: opened again it shows the same run, and a second one waits for it.
 *
 * The line is not part of the request for the terminal. It stays in the box until that terminal is there, and is typed
 * only by its view (`takeLine`), at the shell's prompt. So while the box has it, it has not run, whatever became of the
 * request (`tests/Statewalk/models/checked/phone-run-command.kdl`).
 */
import { flushSync } from 'svelte';
import type { HostProject } from './terminals-model';
import { recentCommands } from './recent-commands.svelte';
import { holdUpdates } from './update-holds';

export type RunProject = Pick<HostProject, 'key' | 'name' | 'hostKey' | 'via'>;
export interface RunPlace extends RunProject {
  id: string;
  label: string;
}

export interface RunHost {
  /** Starts a terminal without opening it; null when the page is going away. */
  start: (project: RunProject) => Promise<{ processId: string } | { refused: string } | null>;
  /** What is on the screen now: a slow start opens only where it was asked for. */
  where: () => string;
  /** False when that terminal is not listed any more. */
  open: (processId: string) => boolean;
}

const LAST_PLACE_KEY = 'beagle.mobile.runPlace';

/** The words as a sentence: what the computer says may lack its full stop. */
const sentence = (text: string): string => (/[.!?…]$/.test(text.trim()) ? text.trim() : `${text.trim()}.`);

export function createRunCommand(host: RunHost) {
  let line = $state('');
  /** Where it runs, chosen once: a list that changes under the user never moves it to another project. */
  let place = $state<RunPlace | null>(null);
  let starting = $state(false);
  let problem = $state<{ text: string; place: RunPlace | null } | null>(null);
  /** Started while the user went elsewhere: that stays in front, and this one waits with its line. */
  let ready = $state<{ processId: string; place: RunPlace } | null>(null);
  /** How often a command came back from a terminal it was not typed into: the box shows itself for it. */
  let returned = $state(0);
  const lines = new Map<string, string>();

  // No field on screen may show the line, and an automatic update reloads the page (`app-update.ts`).
  let releaseHold: (() => void) | null = null;
  function hold(): void {
    if (starting || ready || line || lines.size) releaseHold ??= holdUpdates();
    else {
      releaseHold?.();
      releaseHold = null;
    }
  }
  function changed(): void {
    hold();
    flushSync();
  }

  /** Out of its terminal and back in the box, with why. */
  function backInTheBox(processId: string, text: string, from: RunPlace): void {
    line = lines.get(processId) ?? line;
    lines.delete(processId);
    ready = null;
    place = from;
    problem = { text, place: from };
    changed();
  }

  function open(processId: string, from: RunPlace): boolean {
    if (host.open(processId)) return true;
    backInTheBox(processId, 'That terminal is not there any more. The command has not run.', from);
    return false;
  }

  return {
    get line(): string {
      return line;
    },
    set line(next: string) {
      line = next;
      hold();
    },
    get place(): RunPlace | null {
      return place;
    },
    set place(next: RunPlace | null) {
      place = next;
    },
    get starting(): boolean {
      return starting;
    },
    get problem(): { text: string; place: RunPlace | null } | null {
      return problem;
    },
    get ready(): { processId: string; place: RunPlace } | null {
      return ready;
    },
    get returned(): number {
      return returned;
    },
    /** Something of a run to show: its start, what became of it, or its line. */
    get busy(): boolean {
      return starting || !!problem || !!ready || !!line;
    },

    /** The project to offer first: the last one a command ran in, else the first. Never one in place of another. */
    choose(places: readonly RunPlace[]): void {
      if (starting || ready || (place && (line || places.some((p) => p.id === place!.id)))) return;
      let last: string | null = null;
      try {
        last = localStorage.getItem(LAST_PLACE_KEY);
      } catch {
        // Not remembered: the first project.
      }
      place = places.find((p) => p.id === last) ?? places[0] ?? null;
    },

    /** Runs the line in `at`, unless one is on its way or waits for {@link openReady}. Resolves to whether its terminal opened. */
    async go(at: RunPlace): Promise<boolean> {
      if (starting || ready || !line.trim()) return false;
      const typed = line.trimEnd();
      const before = host.where();
      place = at;
      starting = true;
      problem = null;
      changed();
      recentCommands.add(typed);
      try {
        localStorage.setItem(LAST_PLACE_KEY, at.id);
      } catch {
        // Not remembered: the next one starts at the first project.
      }
      const { key, name, hostKey, via } = at;
      const started = await host.start({ key, name, hostKey, via }).catch(() => ({ refused: 'Your computer did not answer' }));
      starting = false;
      changed();
      if (!started) return false;
      if ('refused' in started) {
        problem = { text: `${sentence(started.refused)} The command has not run.`, place: at };
        flushSync();
        return false;
      }
      lines.set(started.processId, typed);
      line = '';
      if (host.where() !== before) {
        ready = { processId: started.processId, place: at };
        changed();
        return false;
      }
      return open(started.processId, at);
    },

    /** Whether it opened. */
    openReady(): boolean {
      return !!ready && open(ready.processId, ready.place);
    },
    /** Not after all: the command is in the box again. Its terminal stays. */
    dropReady(): void {
      if (ready) backInTheBox(ready.processId, 'The command has not run.', ready.place);
    },

    /** The command `processId` was started for, once: a view opened on it again has nothing to type. */
    takeLine(processId: string): string | null {
      const taken = lines.get(processId) ?? null;
      lines.delete(processId);
      if (ready?.processId === processId) ready = null;
      hold(); // no flush: a view being made calls this
      return taken;
    },

    /** Its terminal was closed before it was typed: back in the box, or only named when something else is there by now. */
    giveBack(typed: string): void {
      const free = !line && !starting && !ready;
      if (free) line = typed;
      problem = { text: free ? 'This command has not run.' : `“${typed}” has not run.`, place: null };
      returned++;
      hold(); // no flush: a view going away calls this
    }
  };
}

export type RunCommandStore = ReturnType<typeof createRunCommand>;

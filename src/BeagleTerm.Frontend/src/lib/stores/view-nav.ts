/**
 * Driving a view from the keyboard, from anywhere in the window (docs/features/leader-key.md, "Inbox, backlog and
 * projects").
 *
 * The Inbox, the Backlog, the Projects list and the project panel each keep their own selection and do their own
 * acts. A mounted one registers what it can do here by name; a leader command opens the view and asks it by that
 * name. So no command holds a second selection, and none repeats a view's rule (what can move, what asks first).
 */

export type NavView = 'inbox' | 'backlog' | 'projects' | 'project';

export interface NavContext {
  /** Asked from Go to, whose field has taken the focus the list had. */
  fromSearch: boolean;
}

/** What a command says when there was nothing to do; nothing when the view shows what it did. */
export type NavAnswer = string | null | undefined | void;
export type NavCommands = Readonly<Record<string, (ctx: NavContext) => NavAnswer | Promise<NavAnswer>>>;

/** A view that is still being loaded (the project panel is) is waited for this long. */
const MOUNT_WAIT_MS = 5_000;

const views = new Map<NavView, NavCommands>();
const waiting = new Set<() => void>();

/** What a mounted view can do. Returns its removal, which never removes a later mount's. */
export function registerNavView(view: NavView, commands: NavCommands): () => void {
  views.set(view, commands);
  for (const wake of [...waiting]) wake();
  return () => {
    if (views.get(view) === commands) views.delete(view);
  };
}

function mounted(view: NavView): Promise<NavCommands | null> {
  const have = views.get(view);
  if (have) return Promise.resolve(have);
  return new Promise((resolve) => {
    const finish = (commands: NavCommands | null) => {
      clearTimeout(timer);
      waiting.delete(check);
      resolve(commands);
    };
    const check = () => {
      const now = views.get(view);
      if (now) finish(now);
    };
    const timer = setTimeout(() => finish(null), MOUNT_WAIT_MS);
    waiting.add(check);
  });
}

/** Ask a view, once it is on screen, for one of its commands. Its answer is for the user to read. */
export async function askNavView(view: NavView, command: string, ctx: NavContext = { fromSearch: false }): Promise<NavAnswer> {
  const commands = await mounted(view);
  return commands?.[command]?.(ctx);
}

/** The index a step from `at` lands on in a list of `count`: the first or last row when nothing is selected yet. */
export function stepIndex(at: number, step: 1 | -1, count: number): number | null {
  if (count === 0) return null;
  if (at < 0) return step === 1 ? 0 : count - 1;
  const next = at + step;
  return next < 0 || next >= count ? null : next;
}

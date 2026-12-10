/**
 * What an ended terminal said about resuming itself, keyed by its block's execution id.
 *
 * Claude Code prints its own resume line as it quits — `Resume this session with: claude
 * --dangerously-skip-permissions --resume 19498993-…` — and that line is the one exact record of
 * which conversation the tile held: the tile's own argv (`claude --dangerously-skip-permissions`)
 * names none, and "the newest conversation of the directory" (`--continue`) can be another tile's.
 * The block reads its final screen once output has drained (InlinePtyTerminal) and leaves the line
 * here; an exited tile's Resume (ended-process-actions.ts) runs exactly what it said.
 *
 * In memory only, bounded: the screen is gone after a reload too, and what a reload restores is
 * the tile's argv, which still resumes when it names its conversation itself.
 */
import { SvelteMap } from 'svelte/reactivity';
import { claudeSessionIdIn, splitCommandLine } from '$lib/utils/process-resume';

/** Kept per block; the oldest go first past this many. */
export const MAX_EXIT_RESUME_HINTS = 64;

const hints = new SvelteMap<string, string[]>();

/**
 * The last `claude … --resume <id>` (or `--session-id`) command line on a screen, as argv — only
 * when it names exactly one conversation. Null for a screen that offers none.
 */
export function resumeArgvOnScreen(screen: string): string[] | null {
  const lines = screen.split('\n');
  for (let i = lines.length - 1; i >= 0; i--) {
    const at = lines[i].search(/\bclaude\b/);
    if (at < 0 || !/--(?:resume|session-id)\b|\s-r\s/.test(lines[i])) continue;
    // From the program on: the line's lead ("Resume this session with:") is prose, not argv.
    const argv = splitCommandLine(lines[i].slice(at).trim());
    if (argv.length > 0 && claudeSessionIdIn(argv)) return argv;
  }
  return null;
}

/** The block's program ended with this screen: keep its resume line, if it printed one. */
export function noteExitScreen(executionId: string, screen: string): void {
  const argv = resumeArgvOnScreen(screen);
  if (!argv) return;
  hints.delete(executionId);
  hints.set(executionId, argv);
  while (hints.size > MAX_EXIT_RESUME_HINTS) {
    const oldest = hints.keys().next().value;
    if (oldest === undefined) break;
    hints.delete(oldest);
  }
}

/** What the block said to resume it with, if anything. */
export function exitResumeHint(executionId: string): string[] | undefined {
  return hints.get(executionId);
}

export function forgetExitResumeHint(executionId: string): void {
  hints.delete(executionId);
}

/** Test seam. */
export function resetExitResumeHints(): void {
  hints.clear();
}

/**
 * What kind of work a docked terminal runs, for the drawing on its card and icon: the same word, from the same session
 * server rule, as an item in the background gets (work-kinds.svelte.ts). An agent and a view of something else (a chat,
 * a page, a panel) wear their own mark and are not asked about.
 */
import type { DesktopProcess } from '$lib/types/desktop';
import type { WorkKind } from '$lib/utils/work-items';
import { processActivity } from './process-activity.svelte';
import { processIdentity } from './process-identity';
import { workKinds, type WorkAsk } from './work-kinds.svelte';

/** What to ask the terminal's host; null for what wears its own mark. */
function askOf(process: DesktopProcess): WorkAsk | null {
  if (process.type !== 'pty' || processIdentity(process).agent) return null;
  const named = process.daemonProcessId ? processActivity.nameOf(process.daemonProcessId) : undefined;
  return {
    sessionManagerId: process.sessionManagerId ?? null,
    command: named?.commandLine ?? [process.command, ...(process.args ?? [])].join(' '),
    cwd: process.startCwd ?? process.source?.cwd ?? null,
    job: false
  };
}

export const dockedAsks = (processes: readonly DesktopProcess[]): WorkAsk[] =>
  processes.map(askOf).filter((a): a is WorkAsk => a !== null);

/** The kind to draw; null when the process has a mark of its own. A PowerShell tab is a terminal without asking. */
export function dockedKind(process: DesktopProcess): WorkKind | null {
  if (process.type === 'powershell') return 'terminal';
  const ask = askOf(process);
  return ask && workKinds.of(ask).kind;
}

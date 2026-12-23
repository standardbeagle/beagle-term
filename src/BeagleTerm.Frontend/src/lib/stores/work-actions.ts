/** What the user can do to background work from the dock: show a terminal on a desktop, stop work, take a finished one off its list. */
import type { WorkEntry } from './work-items.svelte';
import { backgroundCommands } from './background-commands.svelte';
import { backgroundJobs } from './background-jobs.svelte';
import { neverSent } from './late-delivery';
import { send } from './messages';
import { notificationStore } from './notifications.svelte';
import { placeAndGo, routeToTerminal } from './show-terminal';
import { unplacedLabel, unplacedStore } from './unplaced.svelte';

type TerminalEntry = Extract<WorkEntry, { source: 'terminal' }>;
export type OutputEntry = Exclude<WorkEntry, TerminalEntry>;

/** The id to ask a terminal's daemon through; undefined while its host is not connected (show-terminal.ts has the rule). */
export const routeTo = ({ process, host }: TerminalEntry): string | undefined => routeToTerminal(process, host);

/** A terminal with a screen. One that runs over plain pipes has nothing to show. */
export const canShow = (e: TerminalEntry): boolean => e.process.usePty;

/** Puts a terminal no desktop shows on this one, with the keyboard in it, or says that it could not. */
export function showTerminal(desktopId: string, entry: TerminalEntry): void {
  if (!canShow(entry) || placeAndGo(desktopId, entry.process, entry.host)) return;
  notificationStore.showToast(`Could not show “${unplacedLabel(entry.process)}”`, 'This desktop is no longer open in this window.', 'warning');
}

/** Ends work that runs. A terminal asks first: it may hold a shell with more in it than its name says. */
export function stopWork(entry: WorkEntry): void {
  if (entry.source === 'command') return backgroundCommands.stop(entry.command.id);
  if (entry.source === 'job') return backgroundJobs.stop(entry.job.instanceId);
  if (!routeTo(entry)) return;
  const { process: p, host } = entry;
  const where = host.label ?? (host.uri ? host.key : 'this computer');
  if (!confirm(`End "${unplacedLabel(p)}" on ${where}? This stops what it is running.`)) return;
  // Asked again after the question: its host may have dropped while it was up.
  const sessionManagerId = routeTo(entry);
  if (!sessionManagerId) return;
  // Not sent (the page's link is down): it still runs, so it stays listed.
  if (neverSent(send('process:kill', { processId: p.processId, sessionManagerId }))) return;
  unplacedStore.forget(p.processId);
}

/** Takes finished work, and its output, off its host's list. */
export function removeWork(entry: WorkEntry): void {
  if (entry.source === 'command') backgroundCommands.remove(entry.command.id);
  else if (entry.source === 'job') backgroundJobs.remove(entry.job.instanceId);
}

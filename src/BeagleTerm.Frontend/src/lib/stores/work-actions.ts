/** What the user can do to background work from the dock: show a terminal on a desktop, stop work, take a finished one off its list. */
import type { DesktopProcess } from '$lib/types/desktop';
import type { WorkEntry } from './work-items.svelte';
import { FEED_ENDED_EVIDENCE } from '$lib/utils/readonly-terminal';
import { backgroundCommands } from './background-commands.svelte';
import { backgroundJobs } from './background-jobs.svelte';
import { desktopStore } from './desktop.svelte';
import { neverSent } from './late-delivery';
import { send } from './messages';
import { readonlyTerminals } from './readonly-terminals.svelte';
import { sessionManagerStore } from './session-manager.svelte';
import { unplacedLabel, unplacedStore } from './unplaced.svelte';

type TerminalEntry = Extract<WorkEntry, { source: 'terminal' }>;
export type OutputEntry = Exclude<WorkEntry, TerminalEntry>;

/**
 * Whether the window can reach a terminal to show or end it. A request names its session manager, and one the window does
 * not know is routed to this computer's daemon: right for a terminal here (a `bctl op start` one, in the CLI's own
 * session), never for another host's.
 */
export function canReach({ process, host }: TerminalEntry): boolean {
  return host.uri === null || !!sessionManagerStore.getSessionManager(process.sessionManagerId);
}

/** A terminal with a screen, on a host the window can reach. One that runs over plain pipes has nothing to show. */
export const canShow = (e: TerminalEntry): boolean => e.process.usePty && canReach(e);

/** Puts a terminal no desktop shows on this one. */
export function showTerminal(desktopId: string, entry: TerminalEntry): void {
  if (!canShow(entry)) return;
  const p = entry.process;
  const sm = sessionManagerStore.getSessionManager(p.sessionManagerId);
  // On its own host, the way a session's own terminals are (process-state.svelte.ts).
  const source: DesktopProcess['source'] = sm?.connectionKind && sm.connectionKind !== 'local' && sm.connectionUri
    ? { kind: sm.connectionKind, uri: sm.connectionUri } : undefined;
  // Into this desktop's main panel when a shell there runs in its session; a tile otherwise.
  if (!p.readonly && desktopStore.showTerminalInline(desktopId, {
    processId: p.processId, sessionManagerId: p.sessionManagerId, command: p.command, args: p.args ?? []
  })) {
    unplacedStore.forget(p.processId);
    return;
  }
  const shown = desktopStore.adoptTerminal(desktopId, {
    processId: p.processId, sessionManagerId: p.sessionManagerId, command: p.command,
    args: p.args ?? [], title: p.title ?? null, ...(p.readonly ? { readonly: true } : {})
  }, source);
  if (shown && p.readonly) readonlyTerminals.note(p.processId, p.evidence === FEED_ENDED_EVIDENCE);
  if (shown) unplacedStore.forget(p.processId);
}

/** Ends work that runs. A terminal asks first: it may hold a shell with more in it than its name says. */
export function stopWork(entry: WorkEntry): void {
  if (entry.source === 'command') return backgroundCommands.stop(entry.command.id);
  if (entry.source === 'job') return backgroundJobs.stop(entry.job.instanceId);
  if (!canReach(entry)) return;
  const { process: p, host } = entry;
  const where = host.label ?? (host.uri ? host.key : 'this computer');
  if (!confirm(`End "${unplacedLabel(p)}" on ${where}? This stops what it is running.`)) return;
  // Not sent (the page's link is down): it still runs, so it stays listed.
  if (neverSent(send('process:kill', { processId: p.processId, sessionManagerId: p.sessionManagerId }))) return;
  unplacedStore.forget(p.processId);
}

/** Takes finished work, and its output, off its host's list. */
export function removeWork(entry: WorkEntry): void {
  if (entry.source === 'command') backgroundCommands.remove(entry.command.id);
  else if (entry.source === 'job') backgroundJobs.remove(entry.job.instanceId);
}

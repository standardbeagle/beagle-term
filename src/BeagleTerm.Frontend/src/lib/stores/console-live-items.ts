/**
 * What a console started that is still running, as the header's needs-you buttons (ConsoleHeader) and the live list
 * (PaneCorner) both show it: its name, project, machine, state and where it is now.
 */
import type { LiveListItem } from '$lib/components/LiveList.svelte';
import { processActivity } from '$lib/stores/process-activity.svelte';
import type { MoveStub } from '$lib/stores/console-moves.svelte';
import type { WaitingRow } from '$lib/stores/console-ui.svelte';
import type { Execution } from '$lib/types/terminal';
import type { ConsoleMachine } from '$lib/utils/console-target';
import { executionShelfState, cleanLine } from '$lib/utils/live-shelf';
import { terminalLabel } from '$lib/utils/terminal-label';

/** An item that left the console and still runs: where it is now, and whether it is on this desktop (it can come back). */
export interface MovedItem {
  stub: MoveStub;
  place: MoveStub['place'];
  here: boolean;
}

/** Where an item is, for bringing it into view. */
export interface LiveTarget { executionId?: string; daemonProcessId?: string }

/**
 * The way to an item that moved out: `pane` when an open desktop shows it, `reopen` when its desktop was closed in this
 * window, `elsewhere` when this window has neither (another window's desktop).
 */
export type WayTo =
  | { to: 'pane'; desktopId: string; processId: string }
  | { to: 'reopen'; desktopId: string }
  | { to: 'elsewhere'; name: string };

export function wayTo(
  pane: { desktopId: string; processId: string } | undefined,
  place: MoveStub['place'] | undefined,
  closed: readonly { id: string }[]
): WayTo {
  if (pane) return { to: 'pane', desktopId: pane.desktopId, processId: pane.processId };
  const desktop = closed.find((d) => d.id === place?.desktopId);
  return desktop ? { to: 'reopen', desktopId: desktop.id } : { to: 'elsewhere', name: place?.desktopName ?? 'another desktop' };
}

/** The console's part: only while the CLI is in front (its live items, moves and live list). */
export interface ConsoleLive {
  live: Execution[];
  /** Its items that moved out and still run, with where each is now. */
  moved: MovedItem[];
  /** Commands accepted for a machine that is not up yet: nothing runs, so they are no live item. */
  waiting?: WaitingRow[];
  machines: ConsoleMachine[];
  liveSessionOf: (executionId: string) => string | undefined;
  /** Activating an item brings it into view wherever it lives. */
  onGoTo: (target: LiveTarget) => void;
  /** Stop a running row (the live list's Stop; guarded for an interactive terminal). */
  onStop?: (executionId: string) => void;
  onBringBack?: (stub: MoveStub) => void;
}

/** What the daemon says of a terminal, as a list names it. */
export function liveLabelOf(id: string | undefined, fallback: string) {
  const named = processActivity.nameOf(id);
  return terminalLabel({
    name: named?.name, nameSource: named?.nameSource, commandLine: named?.commandLine,
    agent: processActivity.get(id)?.agent, project: processActivity.placeOf(id)?.project?.name, fallback
  });
}

export function consoleLiveItems(cli: ConsoleLive | null, now: number): { items: LiveListItem[]; targets: Map<string, LiveTarget> } {
  const targets = new Map<string, LiveTarget>();
  const items: LiveListItem[] = [];
  if (!cli) return { items, targets };
  const { onStop, onBringBack } = cli;
  const home = cli.machines.find((m) => m.home);
  const machineOf = (hostKey: string | undefined) => cli.machines.find((m) => m.hostKey === (hostKey ?? home?.hostKey)) ?? home;
  for (const e of cli.live) {
    const id = cli.liveSessionOf(e.id);
    const m = machineOf(e.hostKey);
    // A terminal has a name of its own; a command is what was typed.
    const label = id ? liveLabelOf(id, e.command) : { title: cleanLine(e.command.replace(/^\/x\s+/, ''), 40) || 'command', project: null, detail: e.command };
    items.push({
      key: `x:${e.id}`, group: 'here', name: label.title, project: label.project, detail: label.detail, activityId: id,
      state: executionShelfState(e, processActivity.get(id), undefined, now),
      machineNumber: m?.number ?? 1, machineLabel: m?.label ?? '', startedAt: e.startTime.getTime(),
      ...(onStop ? { stop: { run: () => onStop(e.id), interactive: e.outputs.some((o) => o.type === 'pty') } } : {})
    });
    targets.set(`x:${e.id}`, { executionId: e.id });
  }
  for (const { stub: s, place, here } of cli.moved) {
    const daemon = processActivity.get(s.daemonProcessId);
    const m = machineOf(s.hostKey);
    const label = liveLabelOf(s.daemonProcessId, s.name);
    items.push({
      key: `m:${s.daemonProcessId}`, group: place.kind === 'dock' ? 'docked' : 'moved',
      name: label.title, project: label.project, detail: label.detail, activityId: s.daemonProcessId,
      state: daemon?.state === 'needs-input' ? 'needs-input' : daemon?.state === 'working' ? 'working' : 'ready',
      machineNumber: m?.number ?? 1, machineLabel: m?.label ?? '',
      place: place.kind === 'desktop' ? place.desktopName ?? 'another desktop' : place.kind === 'dock' ? 'dock' : 'pane',
      startedAt: 0,
      ...(onBringBack ? { bringBack: { run: () => onBringBack(s), ...(here ? {} : { blocked: 'It is on another desktop: go to it and move it here first' }) } } : {})
    });
    targets.set(`m:${s.daemonProcessId}`, { daemonProcessId: s.daemonProcessId });
  }
  return { items, targets };
}

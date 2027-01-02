import type { Execution } from '$lib/types';
import { activityClock } from '$lib/stores/activity-clock.svelte';
import { processActivity } from '$lib/stores/process-activity.svelte';
import { terminalPlaceOf } from '$lib/stores/process-identity';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import { settingsStore } from '$lib/stores/settings.svelte';
import { hostWorthShowing } from '$lib/utils/card-identity';
import { managerConnectionKey } from '$lib/utils/connection';
import { hostLabelOf, hostTitleOf } from '$lib/utils/host-name';
import { collapseHome, isCaseInsensitivePlatform } from '$lib/utils/path-display';
import { remoteTargetOf } from '$lib/utils/remote-terminal-command';
import { titleWorthShowing } from '$lib/utils/terminal-context';
import { machineLabel, tileState } from '$lib/utils/tile-header';
import { agentTitleFacts, formatTileTitle, programFirst, programOf, tileTitleLabel } from '$lib/utils/tile-title';

/** What a block tells its header facts; read live, so each is a getter on the component's side. */
interface HeaderFactsBlock {
  readonly execution: Execution;
  readonly liveSessionId: string | undefined;
  readonly hasPty: boolean;
  readonly tileMode: boolean;
  readonly headerSlot: HTMLElement | null;
  readonly besidePanels: boolean;
  readonly homeHost: string | null;
}

/** What the header of a block's terminal says: its name, where it runs, its state and its title. */
export function createHeaderFacts(block: HeaderFactsBlock) {
  /** The hosts the window's sessions are on: what a header's host chip is weighed against. */
  function otherHostKeys(): string[] {
    const keys: string[] = [];
    for (const m of sessionManagerStore.sessionManagers?.values?.() ?? []) {
      const k = managerConnectionKey(m);
      if (k) keys.push(k);
    }
    return keys;
  }

  /**
   * Where a terminal block runs and what it is doing, for its header: the host (every kind alike —
   * "local" included, so the header reads the same on every transport), the directory (the one the
   * program last reported over OSC 7 / 9;9, else the one it was started in, home collapsed by the
   * session's own platform rules) and the program's title when it says more than the command does.
   * All read off the execution, so a dock, a remount or a desktop switch shows the same thing.
   */
  const ptyContext = $derived.by(() => {
    const found = block.execution.outputs.find(o => o.type === 'pty');
    const pty = found?.type === 'pty' ? found : undefined;
    // A tombstone (a terminal lost with its daemon) has no terminal left, but its record says where
    // it ran (createLostSessionExecution): the header shows that as the live block's did.
    if (!pty && !block.execution.lostSessionId) return null;
    const smId = pty?.sessionManagerId ?? block.execution.sessionManagerId ?? '';
    const sm = sessionManagerStore.getSessionManager(smId);
    // The terminal's place by the one accessor (terminalPlaceOf: the daemon's order — the running program's own
    // directory first, unknown behind ssh), with what the page recorded as where it started for an older daemon.
    const place = terminalPlaceOf(ptyProcessId, {
      startCwd: block.execution.renderState?.cwd ?? pty?.cwd ?? null,
      ended: !!block.execution.endTime,
      sessionManagerId: smId
    });
    const rawCwd = place.cwd ?? undefined;
    const cwd = rawCwd
      ? collapseHome(rawCwd, sm?.env?.home, isCaseInsensitivePlatform(sm?.env?.platform)) || rawCwd
      : undefined;
    // The host by THE host-name rule: its alias (`buildhost2`), else the computer's name, never the address the
    // connection was made with; the address and the system's name are in the tooltip.
    const key = sm ? managerConnectionKey(sm) : undefined;
    // Named only when it tells the user something (docs/design/terminal-names.md, Decision 3): not on this computer,
    // and not when every session the window holds is on this one host — then the alias, never the system's name.
    const runsOn = key && hostWorthShowing([key, ...otherHostKeys()], 'local')(key) ? hostLabelOf(key, sm?.hostLabel) : undefined;
    // An ssh or docker terminal is on its target, always named: the host its client runs on is only where it left from.
    const target = remoteTargetOf(pty?.command, pty?.args);
    const where = target?.name ?? runsOn;
    const whereTitle = target
      ? `${target.full}, from ${key ? hostLabelOf(key, sm?.hostLabel) : 'this computer'}`
      : key ? hostTitleOf(key, sm?.hostLabel) : undefined;
    const title = titleWorthShowing(block.execution.renderState?.title, block.execution.command);
    const known = place.source !== null;
    if (!where && !cwd && !title && !known) return null;
    // An ssh or docker terminal's directory is on its target: where its local client started is never offered in its
    // stead, so until the daemon has a report from the far side the place is not known.
    const shown = target && !['remote', 'unknown', 'pending'].includes(place.source ?? '')
      ? { ...place, cwd: null, project: null, branch: null, source: 'pending' as const }
      : place;
    return { where, whereTitle, cwd, rawCwd, title, place: shown };
  });

  /** The daemon's id of the terminal: the live one, else the one the block attached to. */
  const ptyProcessId = $derived.by(() => {
    const pty = block.execution.outputs.find(o => o.type === 'pty');
    return block.liveSessionId ?? (pty && pty.type === 'pty' ? pty.attachSessionId : undefined);
  });
  /**
   * What the daemon calls this terminal (docs/design/terminal-names.md): the header leads with it, as every other
   * surface does, and the command line it runs is the tooltip. A name that is only the command leaves the command.
   */
  const daemonName = $derived.by(() => {
    if (!block.hasPty) return undefined;
    const named = processActivity.nameOf(ptyProcessId);
    return named && named.nameSource !== 'command' && named.name !== block.execution.command ? named : undefined;
  });
  // The daemon's name when it says more than the command line (the rule the history header has always used), else the
  // command as typed: a block is found by what was run.
  const tileName = $derived(daemonName?.name ?? block.execution.command);
  /** Whether a working orb turns: for as long as its daemon says the terminal is working (processRingFlow's rule). */
  const tileFlow = $derived(
    block.tileMode && processActivity.get(ptyProcessId)?.state === 'working' ? true : undefined
  );

  const tileFacts = $derived.by(() => {
    if (!block.tileMode) return null;
    const activity = processActivity.get(ptyProcessId);
    const found = block.execution.outputs.find(o => o.type === 'pty');
    const pty = found?.type === 'pty' ? found : undefined;
    const sm = sessionManagerStore.getSessionManager(pty?.sessionManagerId ?? block.execution.sessionManagerId ?? '');
    const state = tileState({
      daemon: activity?.state,
      background: activity?.phase === 'background',
      quietSince: activity?.quiet?.since ?? null,
      ended: !!block.execution.endTime,
      exitCode: block.execution.exitCode ?? null,
      exitKnown: block.execution.exitCode !== undefined,
      outcome: block.execution.outcome,
      // A retired session is no lost connection: a terminal that outlived it is held by the new one, and one that did
      // not is ended by its own report.
      disconnected: !block.execution.endTime && !!sm && sm.state !== 'connected' && sm.state !== 'retired',
      agent: !!activity?.agent,
      now: activityClock.now
    });
    const place = ptyContext?.place ?? null;
    const key = sm ? managerConnectionKey(sm) : undefined;
    const target = remoteTargetOf(pty?.command, pty?.args);
    const host = hostLabelOf(key, sm?.hostLabel);
    const machine = machineLabel({
      host, hostTitle: key ? hostTitleOf(key, sm?.hostLabel) : null, home: block.homeHost,
      remote: place?.remoteHost ?? target?.name ?? null
    });
    // The tooltip: the command as run, the program's own title when it says more, and the terminal's name (the
    // default title leads with the project, so the name lives here and in the accessible name).
    const nameTitle = [...new Set([
      block.execution.command,
      ptyContext?.title && daemonName?.nameSource !== 'title' ? ptyContext.title : null,
      tileName
    ].filter((x): x is string => !!x))].join('\n');
    // The terminal's own identity, from the terminal header's template (Settings → Tile titles).
    // As its pane's CLI tab, or beside a panel peeled out of it, the header names the command first, as the sidebar and the dock do, so the command is
    // called one thing beside its panels (pane-tabs); the template's own pieces follow.
    const template = block.headerSlot || block.besidePanels
      ? programFirst(settingsStore.tileTitleTerminal) : settingsStore.tileTitleTerminal;
    const title = formatTileTitle(template, {
      name: tileName, ...agentTitleFacts(activity?.agent, processActivity.nameOf(ptyProcessId)),
      project: place?.project, branch: place?.branch, host: machine, place,
      process: programOf(pty?.command ?? block.execution.command), state
    });
    const label = tileTitleLabel(title, { name: tileName, state: state.label, cwd: place?.cwd });
    return { state, place, machine, nameTitle, title, label };
  });

  return {
    get ptyProcessId() { return ptyProcessId; },
    get ptyContext() { return ptyContext; },
    get daemonName() { return daemonName; },
    get tileName() { return tileName; },
    get tileFlow() { return tileFlow; },
    get tileFacts() { return tileFacts; }
  };
}

export type HeaderFacts = ReturnType<typeof createHeaderFacts>;

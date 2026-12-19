/**
 * What a pane's own header says when it is not a terminal tile (a console pane, an agent chat, a page or a file view):
 * the same row as a tile's (TileHeader), from the same accessors. A console pane names its shell and shows the shell's
 * place — unless a live terminal started at its prompt is in front (`claude` typed at it): then the header shows THAT
 * program's place, and that terminal's own block header leaves its place out (`placeShownByPane`), so the running
 * program's place is said once (the header) and the shell's once (the prompt line, labelled `shell`) — never a third.
 */
import type { DesktopProcess } from '$lib/types/desktop';
import { isViewProcess } from '$lib/types/desktop';
import type { AgentChatSlot } from './desktop-overlay.svelte';
import { terminalPlace, terminalPlaceOf, type PlaceView } from './process-identity';
import { processConnectionKey } from './connection.svelte';
import { sessionManagerStore } from './session-manager.svelte';
import { hostLabelOf, hostTitleOf } from '$lib/utils/host-name';
import {
  headerAriaLabel, headerProject, machineLabel, paneTileState, type MachineLabel, type TileState
} from '$lib/utils/tile-header';
import type { ActivityState } from '$lib/utils/activity-state';

export interface PaneHeaderFacts {
  name: string;
  state: TileState;
  glyph?: string;
  place: PlaceView | null;
  project: ReturnType<typeof headerProject> | null;
  machine: MachineLabel | null;
  label: string;
}

export function paneHeaderFacts(f: {
  process: DesktopProcess;
  chat?: AgentChatSlot;
  /** The daemon id of the newest live terminal started at this pane's prompt, when there is one. */
  liveTerminalId?: string | null;
  state?: ActivityState;
  homeHost: string | null;
}): PaneHeaderFacts {
  const p = f.process;
  const name = p.name ?? '';
  if (isViewProcess(p)) {
    const state: TileState = { orb: 'pending', word: null, label: p.type, tone: null };
    return { name, state, glyph: p.type === 'browser' ? '◫' : '▤', place: null, project: null, machine: null, label: name };
  }
  const hostKey = processConnectionKey(p);
  const sm = p.sessionManagerId ? sessionManagerStore.getSessionManager(p.sessionManagerId) : undefined;
  const place = f.liveTerminalId
    ? terminalPlaceOf(f.liveTerminalId, { sessionManagerId: p.sessionManagerId, hostKey })
    : terminalPlace(p, f.chat);
  const state = paneTileState(f.state, p.type === 'agent' || !!f.liveTerminalId ? 'agent' : 'shell');
  const project = headerProject({ name, project: place.project, branch: place.branch, cwd: place.cwd });
  const host = hostLabelOf(hostKey, sm?.hostLabel ?? p.source?.hostname ?? null);
  const machine = machineLabel({ host, hostTitle: hostTitleOf(hostKey, sm?.hostLabel), home: f.homeHost, remote: place.remoteHost });
  const label = headerAriaLabel({ name, state: state.label, project: project.project, branch: project.branch, cwd: place.cwd, host: machine.text });
  return { name, state, place: place.source ? place : null, project, machine, label };
}

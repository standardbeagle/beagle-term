/**
 * What a pane's own header says when it is not a terminal tile (a console pane, an agent chat, a page or a file view):
 * the same row as a tile's (TileHeader), from the same accessors.
 *
 * A console pane (the CLI wrapper) and a live terminal started at its prompt (`claude` typed at it, an xterm block)
 * are two identities, never merged. The console pane's header names the SHELL and its machine and says no place: the
 * prompt line at the pane's foot already shows the shell's directory and branch, so a place here would only repeat it
 * — and it must never borrow the terminal's place. The terminal's own block header says ITS project, branch,
 * directory and machine. (The pane header used to show the running program's place while the block left its own out,
 * which put the program's identity on the shell's row.)
 */
import type { DesktopProcess } from '$lib/types/desktop';
import { isViewProcess } from '$lib/types/desktop';
import type { AgentChatSlot } from './desktop-overlay.svelte';
import { terminalPlace, type PlaceView } from './process-identity';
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
  /**
   * A live terminal started at this pane's prompt is in front: only the orb's resting kind follows it (an idle agent
   * is a ring, not `›_`). Its place is never borrowed — the pane says the shell's own.
   */
  fronted?: boolean;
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
  const place = terminalPlace(p, f.chat);
  // The console wrapper says no place of its own (its prompt line does); an agent chat or a tile's pane says its own.
  const placeless = p.type === 'powershell';
  const state = paneTileState(f.state, p.type === 'agent' || !!f.fronted ? 'agent' : 'shell');
  const project = placeless ? null : headerProject({ name, project: place.project, branch: place.branch, cwd: place.cwd });
  const host = hostLabelOf(hostKey, sm?.hostLabel ?? p.source?.hostname ?? null);
  const machine = machineLabel({ host, hostTitle: hostTitleOf(hostKey, sm?.hostLabel), home: f.homeHost, remote: place.remoteHost });
  const label = headerAriaLabel({
    name, state: state.label, project: project?.project, branch: project?.branch, cwd: placeless ? null : place.cwd, host: machine.text
  });
  return { name, state, place: placeless || !place.source ? null : place, project, machine, label };
}

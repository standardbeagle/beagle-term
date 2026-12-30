/**
 * `container:list` — the containers each connected host's session server stops when nobody uses them, as that server
 * judges them (docs/features/container-idle-stop.md). The daemon decides; the window shows it.
 */

export type ContainerStopMode = 'off' | 'report' | 'auto';

/** Containers judged together: those of a compose project, or one alone. */
export interface ContainerGroupRow {
  /** `project:<name>` or `container:<name>`. */
  group: string;
  containers: string[];
  /** `due`: a pass stops it. `unproven`: whether it is used can't be told, so it stays. */
  state: 'used' | 'idle' | 'due' | 'stays' | 'unproven';
  why: string;
  idleMinutes: number;
}

export interface ContainerStopRow {
  id: string;
  group: string;
  state: 'reported' | 'planned' | 'stopped' | 'started' | 'takenBack' | 'gone';
  at: number;
  containers: string[];
  idleMinutes: number;
  why: string;
  problem?: string | null;
}

export interface HostContainerStops {
  /** False where a container's use can't be seen (a Windows or macOS host). */
  supported: boolean;
  installed: boolean;
  problem?: string | null;
  mode: ContainerStopMode;
  /** The server's environment sets the mode, so it can't be changed here. */
  pinned: boolean;
  limit: number;
  idleMinutes: number;
  groups: ContainerGroupRow[];
  stops: ContainerStopRow[];
}

/** One connected host's answer, or why there is none. */
export interface ContainerStopsHost {
  hostKey: string;
  label: string;
  result?: HostContainerStops | null;
  error?: string | null;
  /** Its session server is too old to be asked. */
  unsupported?: boolean;
}

// Connection profile types and workspace (remote session) types

// Connection profile types (session store)
export type TransportKind = 'ssh' | 'wsl' | 'docker' | 'local' | 'psremote' | 'mosh';
export type AuthMethod = 'agent' | 'keyfile' | 'password';

export interface ConnectionProfile {
  id: string;
  name: string;
  transportKind: TransportKind;
  hostname?: string;
  port?: number;
  username?: string;
  distro?: string;
  container?: string;
  authMethod?: AuthMethod;
  identityFiles?: string;
  sshConfigHost?: string;
  color?: string;
  icon?: string;
  sortOrder: number;
  /**
   * The key this profile's connection is reported under, from the backend (`ProfileWire`). Absent
   * for a profile with no session server (local, docker). Never derive it here.
   */
  connectionKey?: string;
  /** The URI its connection is made by, from the backend; absent with `connectionKey`. */
  uri?: string;
  /** Its host is always listed in the rail, connected or not (`profile:pin`). */
  alwaysShow?: boolean;
}

export interface ConnectionHistoryEntry {
  id: number;
  connectionProfileId?: string;
  sourceKind: string;
  sourceUri?: string;
  /** What the row names the host by, from the backend: an ssh config alias, user@host or host. Never the URI. */
  label?: string | null;
  cwd?: string;
  command?: string;
  usedAt: string;
}

// Connection profile message payloads (backend -> frontend)
export interface ProfileListResultPayload {
  profiles: ConnectionProfile[];
  grouped: Record<string, ConnectionProfile[]>;
}

export interface ProfileCreatedPayload {
  profile: ConnectionProfile;
}

export interface ProfileUpdatedPayload {
  profile: ConnectionProfile;
}

export interface ProfileDeletedPayload {
  id: string;
}

export interface ProfileErrorPayload {
  error: string;
}

export interface ProfileConnectingPayload {
  profileId: string;
  name: string;
  transportKind: TransportKind;
  host: string;
  desktopId?: string;
  /** `console`: the connect joins the current desktop's console; no tab is opened for it. */
  into?: 'console';
}

export interface ProfileWslResultPayload {
  distros: string[];
  /** WslHealth's state on the wire: `available`, `not-responding`, `not-installed`, `service-error`, … */
  wslState?: string;
  /** Why WSL cannot be used, and what to do; absent when it can. */
  wslMessage?: string | null;
}

export interface ProfileDockerResultPayload {
  containers: string[];
}

export interface HistoryRecentResultPayload {
  entries: ConnectionHistoryEntry[];
}

// Workspace types (remote session management)
export type WorkspaceConnectionStatus = 'connecting' | 'connected' | 'error' | 'disconnected';

export interface WorkspaceRemoteSession {
  sessionId: string;
  name: string;
  command: string;
  cwd: string;
  pid: number;
  running: boolean;
  attached: boolean;
}

export interface WorkspaceSessionsPayload {
  host: string;
  sessions: WorkspaceRemoteSession[];
}

export interface WorkspaceErrorPayload {
  host: string;
  error: string;
}

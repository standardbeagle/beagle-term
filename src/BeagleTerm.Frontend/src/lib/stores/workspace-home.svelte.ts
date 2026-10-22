/**
 * Workspace home — publish this computer's remote desktops to a host the user chose, and open a
 * workspace published there on another computer.
 *
 * The backend owns the record (what is portable, the version check, the import); this store is the
 * thin request layer. Opening imports DETACHED desktops and runs nothing: the caller reattaches the
 * ones the user picks through `desktop:reattach`, whose restore verifies each session against the
 * daemon that owns it.
 */
import { tryRequest, type RpcOutcome } from './rpc';

export interface HomeWorkspace {
  workspaceId: string;
  name?: string;
  version: number;
  updatedAt?: string;
}

export interface PublishResult {
  workspaceId: string;
  version: number | null;
  desktops: number;
  skipped: { localProcesses: number; localAttachments: number };
}

export interface OpenResult {
  workspaceId: string;
  imported: string[];
  alreadyPresent: string[];
  /** The imported desktops, shaped for the Detached list. */
  desktops?: { id: string; name: string; detachedAt: string; processCount: number }[];
}

/** `host` is a session-manager id: the connection whose daemon holds the home rows. */
export const workspaceHome = {
  async list(host: string): Promise<RpcOutcome<HomeWorkspace[]>> {
    const r = await tryRequest<{ workspaces: HomeWorkspace[] }>('slice:workspaces', { sessionManagerId: host });
    return r.ok ? { ok: true, value: r.value.workspaces ?? [] } : r;
  },

  publish(host: string, workspaceId: string, name: string): Promise<RpcOutcome<PublishResult>> {
    return tryRequest<PublishResult>('home:publish', { sessionManagerId: host, workspaceId, name });
  },

  open(host: string, workspaceId: string): Promise<RpcOutcome<OpenResult>> {
    return tryRequest<OpenResult>('home:open', { sessionManagerId: host, workspaceId });
  }
};

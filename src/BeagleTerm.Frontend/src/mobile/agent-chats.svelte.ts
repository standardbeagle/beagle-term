/**
 * "Agent chats" on the phone: every running `/acp` chat on every host the phone can reach, with its permission level —
 * how much the agent may do without asking — and the one act that changes it.
 *
 * The phone reads `acp:permissions` from each host (this computer with no route id, each online remote host by its
 * route id as `sessionManagerId`) and sends `acp:setPermission {sessionId, level}` to the chat's host. Nothing is
 * decided here: the host's session server decides who may set what (`AcpPermissionAuthority` — a paired phone counts
 * as the user, a remote window), and the web host's device gate lets a phone choose Allow all only with Full terminal
 * (`terminal`). The phone shows the level the host answered with, never the one it asked for.
 *
 * The vocabulary is `$lib/stores/acp-permission.svelte` — a leaf with no imports, which the phone may load.
 */
import { flushSync } from 'svelte';
import { ACP_PERMISSION_LEVELS, confirmsLevel, parseAcpPermission, type AcpPermissionLevel } from '$lib/stores/acp-permission.svelte';
import type { RpcError } from '$lib/stores/rpc';
import type { MobileTransport } from './transport';

/** The device scope Allow all needs (the web host's `DeviceGate` refuses it without Full terminal). */
export const ALLOW_ALL_SCOPE = 'terminal';

/** What the phone says about Allow all when the device does not have the scope, or the host refused it for that. */
export const ALLOW_ALL_NEEDS_TERMINAL =
  'Allow all and BeagleTerm reviews need Full terminal on this phone. Turn it on in Settings › Remote access on your computer.';

/** Whether a device with these scopes may choose Allow all (the host's device gate decides; this only says so first). */
export function canAllowAll(scopes: readonly string[]): boolean {
  return scopes.includes(ALLOW_ALL_SCOPE);
}

/** One choice of the level control: whether this device may make it, and why not when it may not. */
export interface LevelChoice {
  level: AcpPermissionLevel;
  allowed: boolean;
  reason: string | null;
}

/** The choices, in order, for a device that does or does not have Full terminal. */
export function levelChoices(allowAll: boolean): LevelChoice[] {
  return ACP_PERMISSION_LEVELS.map((level) =>
    confirmsLevel(level) && !allowAll
      ? { level, allowed: false, reason: ALLOW_ALL_NEEDS_TERMINAL }
      : { level, allowed: true, reason: null });
}

/** One chat, as a request names it: its session id, and its host's route id (null or absent: this computer). */
export interface ChatTarget {
  sessionId: string;
  sessionManagerId?: string | null;
}

/**
 * Asks the chat's host to change one chat's level: `{ ok: true, level }` with the level the host answered with, or
 * `{ ok: false, text }` with the refusal in words. For a chat view that holds one chat; the list uses it too.
 */
export async function setChatLevel(
  transport: Pick<MobileTransport, 'request'>,
  target: ChatTarget,
  level: AcpPermissionLevel
): Promise<{ ok: true; level: AcpPermissionLevel } | { ok: false; text: string }> {
  const outcome = await transport.request<{ level?: unknown }>('acp:setPermission', {
    sessionId: target.sessionId,
    level,
    ...(target.sessionManagerId ? { sessionManagerId: target.sessionManagerId } : {})
  });
  if (!outcome.ok) return { ok: false, text: setRefusalText(outcome.error, level) };
  return { ok: true, level: parseAcpPermission(outcome.value?.level) ?? level };
}

/** Bounds what one host's list may put on the screen. */
export const MAX_CHATS_PER_HOST = 100;

export interface AcpChatRow {
  sessionId: string;
  /** The agent's id (`agy`, `codex`, …) as the host names it. */
  agent: string;
  project: string | null;
  folder: string | null;
  level: AcpPermissionLevel;
  /** A window shows it right now. */
  attached: boolean;
  /** Permission requests waiting on the user. */
  waiting: number;
  /** The host's route id, or null for this computer. */
  via: string | null;
  /** The host's connection key (`local` for this computer), for naming it. */
  hostKey: string;
  /** The host's own label, when it gave one. */
  hostLabel: string | null;
}

/** A host the list reads: this computer (`via` null) or a remote host by its route id. */
export interface ChatHost {
  via: string | null;
  hostKey: string;
  hostLabel: string | null;
}

export const THIS_COMPUTER: ChatHost = { via: null, hostKey: 'local', hostLabel: null };

/** The rows of one `acp:permissions` reply; anything that is not a chat with a known level is left out. */
export function parseAcpChats(raw: unknown, host: ChatHost): AcpChatRow[] {
  const list = raw && typeof raw === 'object' ? (raw as { chats?: unknown }).chats : undefined;
  if (!Array.isArray(list)) return [];
  const str = (v: unknown) => (typeof v === 'string' && v ? v : null);
  const out: AcpChatRow[] = [];
  for (const c of list) {
    if (out.length >= MAX_CHATS_PER_HOST) break;
    if (!c || typeof c !== 'object') continue;
    const r = c as Record<string, unknown>;
    const sessionId = str(r.sessionId);
    const level = parseAcpPermission(r.level);
    if (!sessionId || !level) continue;
    const waiting = typeof r.waiting === 'number' && Number.isFinite(r.waiting) && r.waiting > 0 ? Math.floor(r.waiting) : 0;
    out.push({
      sessionId,
      agent: str(r.agent) ?? 'agent',
      project: str(r.project),
      folder: str(r.folder),
      level,
      attached: r.attached === true,
      waiting,
      via: host.via,
      hostKey: host.hostKey,
      hostLabel: host.hostLabel
    });
  }
  return out;
}

/** The order the list shows: chats waiting on the user first, then Allow all (the riskiest), then by agent. */
export function chatOrder(rows: readonly AcpChatRow[]): AcpChatRow[] {
  const rank = (r: AcpChatRow) => (r.waiting ? 0 : r.level === 'allow-all' ? 1 : 2);
  return [...rows].sort((a, b) => rank(a) - rank(b) || a.agent.localeCompare(b.agent) || a.sessionId.localeCompare(b.sessionId));
}

/** Where a chat is, in words: its project, else its folder's last part. */
export function chatPlace(row: Pick<AcpChatRow, 'project' | 'folder'>): string | null {
  if (row.project) return row.project;
  if (!row.folder) return null;
  const parts = row.folder.split(/[\\/]+/).filter(Boolean);
  return parts[parts.length - 1] ?? row.folder;
}

/** A refusal of `acp:setPermission` in the words the phone shows. */
export function setRefusalText(error: Pick<RpcError, 'message'> & { payload?: unknown }, level: AcpPermissionLevel): string {
  const p = error.payload && typeof error.payload === 'object' ? (error.payload as Record<string, unknown>) : null;
  const code = typeof p?.code === 'string' ? p.code : null;
  switch (code) {
    case 'forbidden':
    case 'scope':
      return confirmsLevel(level) ? ALLOW_ALL_NEEDS_TERMINAL : 'This phone may not change that. Turn it on in Settings › Remote access on your computer.';
    case 'unsupported':
      return 'BeagleTerm on that host is older than permission levels. Update it to change them from here.';
    case 'not-found':
      return 'That chat has ended.';
    default:
      return error.message || 'The level was not changed.';
  }
}

const keyOf = (via: string | null) => via ?? '';
const busyKey = (row: Pick<AcpChatRow, 'via' | 'sessionId'>) => `${row.via ?? ''}|${row.sessionId}`;

export function createAgentChats(
  transport: Pick<MobileTransport, 'request' | 'onLink'>,
  /** The remote hosts to read besides this computer; offline ones are skipped. */
  remoteHosts: () => readonly { sessionManagerId: string; connectionKey: string; hostLabel: string | null; state: string }[] = () => []
) {
  let byHost = $state<Record<string, AcpChatRow[]>>({});
  let loaded = $state(false);
  let busy = $state<Record<string, boolean>>({});
  let unsubs: Array<() => void> = [];
  let stopped = false;
  let generation = 0;

  function hosts(): ChatHost[] {
    const out = [THIS_COMPUTER];
    for (const h of remoteHosts()) {
      if (h.state !== 'online') continue;
      out.push({ via: h.sessionManagerId, hostKey: h.connectionKey, hostLabel: h.hostLabel });
    }
    return out;
  }

  /** Reads one host. A host that cannot answer (offline, too old) simply lists nothing. */
  async function listHost(host: ChatHost, gen = generation): Promise<void> {
    const outcome = await transport.request<{ chats?: unknown[] }>('acp:permissions', host.via ? { sessionManagerId: host.via } : {});
    if (stopped || gen !== generation) return;
    const rows = outcome.ok ? parseAcpChats(outcome.value, host) : [];
    byHost = { ...byHost, [keyOf(host.via)]: rows };
    flushSync();
  }

  async function refresh(): Promise<void> {
    const gen = ++generation;
    const all = hosts();
    await Promise.all(all.map((h) => listHost(h, gen)));
    if (stopped || gen !== generation) return;
    // A host that went away takes its chats with it.
    const live = new Set(all.map((h) => keyOf(h.via)));
    byHost = Object.fromEntries(Object.entries(byHost).filter(([k]) => live.has(k)));
    loaded = true;
    flushSync();
  }

  return {
    get chats(): AcpChatRow[] {
      return chatOrder(Object.values(byHost).flat());
    },
    get loaded(): boolean {
      return loaded;
    },
    /** Whether a change for this chat is in flight. */
    busy(row: Pick<AcpChatRow, 'via' | 'sessionId'>): boolean {
      return !!busy[busyKey(row)];
    },
    refresh,
    start(): void {
      if (unsubs.length) return;
      stopped = false;
      unsubs = [
        transport.onLink((status, reconnected) => {
          if (status === 'connected' && reconnected) void refresh();
        })
      ];
      void refresh();
    },
    stop(): void {
      stopped = true;
      for (const u of unsubs) u();
      unsubs = [];
    },
    /**
     * Asks the chat's host to change its level. Resolves to null when the host changed it (the row then shows the
     * level the host answered with), or the refusal in words.
     */
    async setLevel(row: AcpChatRow, level: AcpPermissionLevel): Promise<string | null> {
      const b = busyKey(row);
      if (busy[b]) return null;
      busy = { ...busy, [b]: true };
      flushSync();
      const outcome = await setChatLevel(transport, { sessionId: row.sessionId, sessionManagerId: row.via }, level);
      const { [b]: _done, ...rest } = busy;
      busy = rest;
      if (stopped) return null;
      if (!outcome.ok) {
        flushSync();
        return outcome.text;
      }
      const answered = outcome.level;
      const key = keyOf(row.via);
      byHost = { ...byHost, [key]: (byHost[key] ?? []).map((r) => (r.sessionId === row.sessionId ? { ...r, level: answered } : r)) };
      flushSync();
      // The host's own list is the truth (a request it answered meanwhile, a chat that ended).
      void listHost({ via: row.via, hostKey: row.hostKey, hostLabel: row.hostLabel });
      return null;
    }
  };
}

export type AgentChats = ReturnType<typeof createAgentChats>;

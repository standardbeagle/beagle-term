/**
 * The secrets vault, as the frontend sees it (docs/design/secrets/SPEC.md §8): names, scopes and
 * when each was last lent — never a value. A value crosses this layer exactly once, outbound, in
 * `secret:put`, and nothing here keeps it.
 *
 * The vault is the LOCAL session server's; the GUI backend relays `secret:*` to it and re-lends to
 * every connected host after a change. What a host may have is decided there (`SecretPolicy`), not
 * here: this store only says what the user chose.
 */
import { tryRequest } from './rpc';

export type SecretDelivery = 'auto' | 'on-request';

export interface SecretInfo {
  name: string;
  envName: string;
  description?: string | null;
  delivery: SecretDelivery;
  /** `local`, `hosts:*`, or `host:<connection key>`. */
  scopes: string[];
  createdAt: string;
  updatedAt: string;
  rotatedAt?: string | null;
  /** Connection key → when a host was last lent it. */
  lastUsed: Record<string, string>;
  /** Whether terminal output is redacted for it (a value under 8 characters is not). */
  redacted: boolean;
}

export interface SecretInput {
  name: string;
  /** Required to create; to rotate, send a new one. Omitted on a metadata-only update. */
  value?: string;
  envName?: string;
  description?: string;
  delivery?: SecretDelivery;
  scopes?: string[];
}

export const SCOPE_LOCAL = 'local';
export const SCOPE_ALL_HOSTS = 'hosts:*';
export const hostScope = (connectionKey: string) => `host:${connectionKey}`;

/** Same rule the daemon applies (`SecretRules.IsValidName`): a portable environment variable name. */
export function isValidSecretName(name: string): boolean {
  return /^[A-Za-z_][A-Za-z0-9_]{0,127}$/.test(name);
}

/**
 * A host as the user typed it → the connection key a `host:` scope must name, which is how the
 * backend keys a connection (`connectionKeyFromProfile`): `user@host:port` for SSH (port 22 when
 * left out), the bare distro name for WSL. A key that matches no connection lends to nothing and
 * says nothing, so the forms people naturally type — a URI, `wsl:Ubuntu`, `user@host` — are
 * translated here rather than stored as written.
 */
export function normalizeHostKey(input: string): { key: string; note?: string } | { error: string } {
  let text = input.trim();
  if (!text) return { error: 'Enter a host.' };
  text = text.replace(/^ssh:\/\//i, '').replace(/^workspace:\/\//i, '');
  const wsl = text.match(/^wsl:(?:\/\/)?(.*)$/i);
  if (wsl) {
    const distro = wsl[1] || 'default';
    return /^[\w.-]+$/.test(distro) ? { key: distro } : { error: 'A WSL distro name has no spaces or slashes.' };
  }
  if (text.includes('@')) {
    const m = text.match(/^([^@\s/]+)@([^@\s:/]+)(?::(\d{1,5}))?$/);
    if (!m) return { error: 'Write an SSH host as user@host or user@host:port.' };
    const port = m[3] ? Number(m[3]) : 22;
    if (port < 1 || port > 65535) return { error: 'The port must be from 1 to 65535.' };
    return { key: `${m[1]}@${m[2]}:${port}` };
  }
  if (/^[\w.-]+$/.test(text)) {
    return { key: text, note: `Read as the WSL distro “${text}”. For an SSH host, write user@${text}.` };
  }
  return { error: 'Write user@host[:port] for SSH, or a WSL distro name.' };
}

/** A scope as a short label for a chip. */
export function describeScope(scope: string): string {
  if (scope === SCOPE_LOCAL) return 'This computer';
  if (scope === SCOPE_ALL_HOSTS) return 'Every remote host';
  if (scope.startsWith('host:')) return scope.slice('host:'.length);
  return scope;
}

/** One process, on one host, that was started with a secret in its environment (SPEC §5.5). */
export interface SecretUseProcess {
  connectionKey: string;
  processId: string;
  startedAt: string;
}

interface UsageReply {
  usage?: { connectionKey?: string; name?: string; processes?: { processId?: string; startedAt?: string }[] }[];
}

/** `secret:usage` as name → the processes still running with it, on every host. */
export function groupUsage(reply: UsageReply | null | undefined): Record<string, SecretUseProcess[]> {
  const out: Record<string, SecretUseProcess[]> = {};
  for (const u of reply?.usage ?? []) {
    if (!u.name) continue;
    for (const p of u.processes ?? []) {
      if (!p.processId || !p.startedAt) continue;
      (out[u.name] ??= []).push({ connectionKey: u.connectionKey ?? 'local', processId: p.processId, startedAt: p.startedAt });
    }
  }
  return out;
}

/**
 * Processes that still hold a secret's PREVIOUS value: started before it was rotated. A process
 * keeps the environment it started with, so a rotation does not reach it (SPEC §5.5).
 */
export function staleProcesses(secret: SecretInfo, usage: Record<string, SecretUseProcess[]>): SecretUseProcess[] {
  const rotated = secret.rotatedAt ? Date.parse(secret.rotatedAt) : NaN;
  if (Number.isNaN(rotated)) return [];
  return (usage[secret.name] ?? []).filter((p) => Date.parse(p.startedAt) < rotated);
}

/** Secrets that were deleted (or revoked from this vault) but that running processes still hold. */
export function orphanedUsage(secrets: readonly SecretInfo[], usage: Record<string, SecretUseProcess[]>): { name: string; processes: SecretUseProcess[] }[] {
  const known = new Set(secrets.map((s) => s.name));
  return Object.entries(usage)
    .filter(([name, procs]) => !known.has(name) && procs.length > 0)
    .map(([name, processes]) => ({ name, processes }))
    .sort((a, b) => a.name.localeCompare(b.name));
}

/** "3 processes still run with the previous value" — the count, phrased. */
export function processCount(n: number): string {
  return n === 1 ? '1 process' : `${n} processes`;
}

interface ListReply {
  protection?: string;
  osProtected?: boolean;
  secrets?: SecretInfo[];
}

class SecretsStore {
  secrets = $state<SecretInfo[]>([]);
  /** `dpapi` / `keychain` / `libsecret` / `file`, so Settings can say how the vault is protected at rest. */
  protection = $state<string | null>(null);
  osProtected = $state(false);
  loading = $state(false);
  /** Why the last operation failed (a message written for the user), or null. */
  error = $state<string | null>(null);
  /** The vault cannot be used on this computer at all (`no-vault`). */
  unavailable = $state(false);
  /** Secret name → running processes started with it, on every connected host (names only). */
  usage = $state<Record<string, SecretUseProcess[]>>({});

  /** Re-reads which processes still run with which secrets. A failure leaves the last answer. */
  async refreshUsage(): Promise<void> {
    const outcome = await tryRequest<UsageReply>('secret:usage');
    if (outcome?.ok) this.usage = groupUsage(outcome.value);
  }

  async refresh(): Promise<void> {
    this.loading = true;
    const outcome = await tryRequest<ListReply>('secret:list');
    this.loading = false;
    if (!outcome.ok) {
      this.error = outcome.error.message;
      this.unavailable = true;
      return;
    }
    this.unavailable = false;
    this.error = null;
    this.secrets = outcome.value.secrets ?? [];
    this.protection = outcome.value.protection ?? null;
    this.osProtected = outcome.value.osProtected ?? false;
    await this.refreshUsage();
  }

  /** Creates, or rotates when `value` is given for an existing name. Returns whether it worked. */
  async save(input: SecretInput, existing: boolean): Promise<boolean> {
    const method = existing && !input.value ? 'secret:update' : 'secret:put';
    const payload: Record<string, unknown> = { name: input.name };
    if (input.value) payload.value = input.value;
    if (input.envName) payload.envName = input.envName;
    if (input.description !== undefined) payload.description = input.description;
    if (input.delivery) payload.delivery = input.delivery;
    if (input.scopes) payload.scopes = input.scopes;
    const outcome = await tryRequest(method, payload);
    if (!outcome.ok) {
      this.error = outcome.error.message;
      return false;
    }
    this.error = null;
    await this.refresh();
    return true;
  }

  async remove(name: string): Promise<boolean> {
    const outcome = await tryRequest('secret:delete', { name });
    if (!outcome.ok) {
      this.error = outcome.error.message;
      return false;
    }
    this.error = null;
    await this.refresh();
    return true;
  }
}

export const secretsStore = new SecretsStore();

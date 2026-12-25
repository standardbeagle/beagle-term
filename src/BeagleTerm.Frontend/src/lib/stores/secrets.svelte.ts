/**
 * The secrets vault, as the frontend sees it (docs/design/secrets/SPEC.md §8): names, scopes and
 * when each was last lent — never a value. A value crosses this layer exactly once, outbound, in
 * `secret:put`, and nothing here keeps it.
 *
 * The vault is the LOCAL session server's; the GUI backend relays `secret:*` to it and re-lends to
 * every connected host after a change. What a host may have is decided there (`SecretPolicy`), not
 * here: this store only says what the user chose.
 */
import { relativeWords } from '$lib/utils/formats.svelte';
import { tryRequest } from './rpc';

export type SecretDelivery = 'auto' | 'auto-agents' | 'on-request';

export interface SecretInfo {
  name: string;
  /** The other variables it is set as; it is always set as its name too. */
  aliases: string[];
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
  /** Replaces the aliases; omitted leaves them as they are. */
  aliases?: string[];
  description?: string;
  delivery?: SecretDelivery;
  scopes?: string[];
}

export const SCOPE_LOCAL = 'local';
export const SCOPE_ALL_HOSTS = 'hosts:*';
export const hostScope = (connectionKey: string) => `host:${connectionKey}`;

/** Two stored secrets that would set one variable on a host both are allowed on (the vault decides). */
export interface SecretConflict {
  variable: string;
  secrets: string[];
}

/** The daemon's cap (`SecretVariables.MaxAliases`); it refuses more, this only says so sooner. */
export const MAX_ALIASES = 8;

/**
 * The aliases a draft means: the chips plus anything still typed in the box, trimmed, in order, each
 * once and never the secret's own name. Validity is checked separately (and again by the daemon).
 */
export function commitAliases(name: string, aliases: string[], typed = ''): string[] {
  const out: string[] = [];
  for (const raw of [...aliases, ...typed.split(/[\s,]+/)]) {
    const a = raw.trim();
    if (a && a !== name && !out.includes(a)) out.push(a);
  }
  return out;
}

function legacyAliases(s: SecretInfo & { envName?: string }): string[] {
  return s.envName && s.envName !== s.name ? [s.envName] : [];
}

/** Same rule the daemon applies (`SecretRules.IsValidName`): a portable environment variable name. */
export function isValidSecretName(name: string): boolean {
  return /^[A-Za-z_][A-Za-z0-9_]{0,127}$/.test(name);
}

/**
 * A host as the user typed it → the connection key a `host:` scope must name. A key that matches no
 * connection lends to nothing and says nothing, so the backend answers it (`SecretHostKey`): it
 * parses the input the way the connect does, SSH config alias, port and user included, which a
 * derivation here could not see.
 */
export async function resolveHostKey(input: string): Promise<{ key: string; note?: string } | { error: string }> {
  if (!input.trim()) return { error: 'Enter a host.' };
  const outcome = await tryRequest<{ connectionKey?: string; note?: string | null }>('secret:resolveHost', { host: input });
  if (!outcome.ok) return { error: outcome.error.message };
  const key = outcome.value.connectionKey;
  if (!key) return { error: 'Could not read that host.' };
  return outcome.value.note ? { key, note: outcome.value.note } : { key };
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

/**
 * What saving a secret says. An edit that kept the stored value says so in as many words: the panel keeps
 * the value unless Replace value is pressed, and "Saved" alone read as if a pasted value had been stored.
 */
export function savedSecretText(name: string, mode: 'create' | 'edit', valueReplaced: boolean): string {
  if (mode === 'create') return `Added ${name}`;
  return valueReplaced ? `${name}: Saved — value replaced` : `${name}: Saved — value unchanged`;
}

/**
 * A paste meant for the hidden value field, as the field itself would take it: a single-line input drops
 * line breaks, so a token copied with its trailing newline is stored without it.
 */
export function pastedSecretValue(text: string): string {
  return text.replace(/[\r\n]+/g, '');
}

/**
 * "set 3 days ago": when the stored value was last set (replaced, else first entered), for the
 * edit panel's hidden-value row. Empty when the vault did not say.
 */
export function valueSetText(secret: Pick<SecretInfo, 'createdAt' | 'rotatedAt'>, now = Date.now()): string {
  const at = Date.parse(secret.rotatedAt || secret.createdAt || '');
  if (Number.isNaN(at)) return '';
  const s = Math.max(0, Math.round((now - at) / 1000));
  if (s < 60) return 'set just now';
  const [n, unit]: [number, Intl.RelativeTimeFormatUnit] =
    s < 3600 ? [Math.floor(s / 60), 'minute']
    : s < 86400 ? [Math.floor(s / 3600), 'hour']
    : s < 86400 * 30 ? [Math.floor(s / 86400), 'day']
    : s < 86400 * 365 ? [Math.floor(s / (86400 * 30)), 'month']
    : [Math.floor(s / (86400 * 365)), 'year'];
  return `set ${relativeWords(-n, unit)}`;
}

interface ListReply {
  protection?: string;
  osProtected?: boolean;
  secrets?: SecretInfo[];
  conflicts?: SecretConflict[];
}

class SecretsStore {
  secrets = $state<SecretInfo[]>([]);
  /** Variables two stored secrets would both set; such a variable is set as neither until fixed. */
  conflicts = $state<SecretConflict[]>([]);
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
    // A daemon from before aliases sends none; its secret is set as its old envName, an alias now.
    this.secrets = (outcome.value.secrets ?? []).map((s) => ({ ...s, aliases: s.aliases ?? legacyAliases(s) }));
    this.conflicts = outcome.value.conflicts ?? [];
    this.protection = outcome.value.protection ?? null;
    this.osProtected = outcome.value.osProtected ?? false;
    await this.refreshUsage();
  }

  /** Creates, or rotates when `value` is given for an existing name. Returns whether it worked. */
  async save(input: SecretInput, existing: boolean): Promise<boolean> {
    const method = existing && !input.value ? 'secret:update' : 'secret:put';
    const payload: Record<string, unknown> = { name: input.name };
    if (input.value) payload.value = input.value;
    if (input.aliases) payload.aliases = input.aliases;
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

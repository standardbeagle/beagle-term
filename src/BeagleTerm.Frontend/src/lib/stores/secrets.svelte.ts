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

/** A scope as a short label for a chip. */
export function describeScope(scope: string): string {
  if (scope === SCOPE_LOCAL) return 'This computer';
  if (scope === SCOPE_ALL_HOSTS) return 'Every remote host';
  if (scope.startsWith('host:')) return scope.slice('host:'.length);
  return scope;
}

interface ListReply {
  protection?: string;
  osProtected?: boolean;
  secrets?: SecretInfo[];
}

class SecretsStore {
  secrets = $state<SecretInfo[]>([]);
  /** `dpapi` / `file`, so Settings can say how the vault is protected at rest. */
  protection = $state<string | null>(null);
  osProtected = $state(false);
  loading = $state(false);
  /** Why the last operation failed (a message written for the user), or null. */
  error = $state<string | null>(null);
  /** The vault cannot be used on this computer at all (`no-vault`). */
  unavailable = $state(false);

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

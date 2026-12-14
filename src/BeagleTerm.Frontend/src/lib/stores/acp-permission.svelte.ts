/**
 * An `/acp` chat's permission level — how much the agent may do without asking — as every client spells and shows it.
 * The session server decides the level and who may change it (`AcpPermissionAuthority`, AGENTS.md "Core owns
 * decisions"); this is the vocabulary, the words, and the user's default from Settings > Shell > Agent chats.
 *
 *  - `ask`: every permission request is shown (the agent's own default mode);
 *  - `accept-edits`: file edits go ahead (the agent's accept-edits mode where it has one); commands still ask;
 *  - `allow-all`: BeagleTerm approves every request with the agent's allow option and records each in the chat.
 *
 * Held here, in a leaf with no imports, like `auto-continue.svelte.ts`: the chat and the phone read it without the
 * settings store's own dependencies. `settingsStore` owns the stored default (`settings.agents.acpPermission`).
 */

export type AcpPermissionLevel = 'ask' | 'accept-edits' | 'allow-all';

export const ACP_PERMISSION_LEVELS: readonly AcpPermissionLevel[] = ['ask', 'accept-edits', 'allow-all'];

/** The control's words: a short label, and a sentence for a title or a hint. */
export const ACP_PERMISSION_WORDS: Record<AcpPermissionLevel, { label: string; hint: string }> = {
  ask: { label: 'Ask', hint: 'Ask before edits and commands' },
  'accept-edits': { label: 'Accept edits', hint: 'File edits go ahead; commands still ask' },
  'allow-all': { label: 'Allow all', hint: 'Approve every request without asking (each is recorded in the chat)' }
};

/** A level from the wire, or null for anything else — never a guess. */
export function parseAcpPermission(value: unknown): AcpPermissionLevel | null {
  return typeof value === 'string' && (ACP_PERMISSION_LEVELS as readonly string[]).includes(value)
    ? (value as AcpPermissionLevel)
    : null;
}

let defaultLevel = $state<AcpPermissionLevel>('ask');

export const acpPermissionDefault = {
  get level(): AcpPermissionLevel { return defaultLevel; },
  /** For `settingsStore` only: it owns the stored value. */
  apply(value: AcpPermissionLevel) { defaultLevel = value; }
};

/**
 * The permission fields an `acp:create` carries: the user's default always (the host prefers the level remembered for
 * the agent in the project, then this), and a requested level when the opener named one (`chat open --permission`),
 * with the host's consent stamp when it gave one. A typed allow-all flag needs nothing here: the host reads it.
 */
export function acpPermissionFields(requested?: unknown, consent?: unknown): {
  defaultPermission: AcpPermissionLevel; permission?: AcpPermissionLevel;
} {
  const level = parseAcpPermission(requested);
  // Allow all asked for by anything but the user arrives with the host's stamp (`permissionConsent`), set only after
  // the user said Allow; without it the request is not the user's, and the chat starts at the default instead.
  const allowed = level && (level !== 'allow-all' || consent === 'user') ? level : null;
  return { defaultPermission: defaultLevel, ...(allowed ? { permission: allowed } : {}) };
}

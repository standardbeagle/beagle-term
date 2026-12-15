/**
 * An `/acp` chat's permission level — how much the agent may do without asking — as every client spells and shows it.
 * The session server decides the level and who may change it (`AcpPermissionAuthority`, AGENTS.md "Core owns
 * decisions"); this is the vocabulary, the words, and the user's default from Settings > Shell > Agent chats.
 *
 *  - `ask`: every permission request is shown (the agent's own default mode);
 *  - `accept-edits`: edits to the project's files go ahead (in the agent's accept-edits mode where it has one); the rest
 *    still asks. What the agent does without asking is its own: agy 1.5.30 writes anywhere in /tmp;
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
  'accept-edits': { label: 'Accept edits', hint: 'BeagleTerm accepts edits to this project’s files and asks about the rest. The agent may make some changes without asking: agy also writes in the temp folder' },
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
 * The permission facts an `acp:create` carries; the host decides from them (`AcpPermissionAuthority`). The user's
 * default always; a requested level when the opener named one (`chat open --permission`); and `openedByCaller` for a
 * chat that `chat open` opened with no Allow from the user, which the host never starts at Allow all. A typed
 * allow-all flag needs nothing here: the host reads it from the command.
 */
export function acpPermissionFields(requested?: unknown, openedByCaller = false): {
  defaultPermission: AcpPermissionLevel; permission?: AcpPermissionLevel; openedByCaller?: true;
} {
  const level = parseAcpPermission(requested);
  return {
    defaultPermission: defaultLevel,
    ...(level ? { permission: level } : {}),
    ...(openedByCaller ? { openedByCaller: true as const } : {})
  };
}

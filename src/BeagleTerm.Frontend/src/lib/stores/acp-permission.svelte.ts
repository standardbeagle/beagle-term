/**
 * An `/acp` chat's permission level — how much the agent may do without asking — as every client spells and shows it.
 * The session server decides the level and who may change it (`AcpPermissionAuthority`, AGENTS.md "Core owns
 * decisions"); this is the vocabulary, the words, and the user's default from Settings > Shell > Agent chats.
 *
 *  - `ask`: every permission request is shown (the agent's own default mode);
 *  - `accept-edits`: edits to the project's files go ahead (in the agent's accept-edits mode where that can be
 *    relied on; agy is kept in its Default mode and BeagleTerm answers its ordinary edits); the rest still asks. What the agent does without asking is its own: agy 1.5.30 writes anywhere in /tmp;
 *  - `review`: BeagleTerm allows what is clearly safe and asks about the rest, giving its reason either way;
 *  - `allow-all`: BeagleTerm approves every request with the agent's allow option and records each in the chat.
 *
 * Held here, in a leaf with no imports, like `auto-continue.svelte.ts`: the chat and the phone read it without the
 * settings store's own dependencies. `settingsStore` owns the stored default (`settings.agents.acpPermission`).
 */

export type AcpPermissionLevel = 'ask' | 'accept-edits' | 'review' | 'allow-all';

export const ACP_PERMISSION_LEVELS: readonly AcpPermissionLevel[] = ['ask', 'accept-edits', 'review', 'allow-all'];

/** The control's words: a short label, and a sentence for a title or a hint. */
export const ACP_PERMISSION_WORDS: Record<AcpPermissionLevel, { label: string; hint: string }> = {
  ask: { label: 'Ask', hint: 'Ask before edits and commands' },
  'accept-edits': { label: 'Accept edits', hint: 'BeagleTerm accepts edits to this project’s files and asks about the rest. The agent may make some changes without asking: agy also writes in the temp folder' },
  review: { label: 'BeagleTerm reviews', hint: 'BeagleTerm allows what is clearly safe and asks you about the rest' },
  'allow-all': { label: 'Allow all', hint: 'Approve every request without asking (each is recorded in the chat)' }
};

/** Levels at which commands run with nobody looking: confirmed once, and on a phone only with Full terminal. */
export function confirmsLevel(level: AcpPermissionLevel): level is 'review' | 'allow-all' {
  return level === 'review' || level === 'allow-all';
}

/**
 * What the user is told before either is turned on. For reviews that includes what they cannot do: an agent asks only
 * about some of what it does, and what it does without asking never reaches BeagleTerm.
 */
export function confirmText(level: 'review' | 'allow-all', agent = 'the agent'): string {
  if (level === 'allow-all') return 'Approve every request without asking?';
  return `BeagleTerm will allow ${agent}’s clearly safe requests, like reading project files and running the project’s `
    + 'tests, and ask you about the rest. It only sees what the agent asks for. Agents do some things without '
    + 'asking, like reading project files, and agy also writes in the temp folder. Tests also run code the agent just wrote. This cuts down on questions; it does not '
    + 'fence the agent in.';
}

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

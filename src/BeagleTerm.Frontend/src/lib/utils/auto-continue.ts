/**
 * Auto-continue: when a daemon restart (or a server replace) cuts an agent's turn, the resume the
 * window starts asks the daemon to send one short prompt ("continue") so the agent picks up where it
 * was cut, instead of sitting at an empty prompt until someone notices.
 *
 * The window only ASKS. Whether to send is the daemon's decision (`AutoContinue` in the session
 * server): it reads the conversation's own record of whether the turn was open, sends at most once
 * per cut, never into a pending draft or a question, and stands down the moment anyone types. So
 * every resume after a restart carries the ask, and this module decides only whether the user
 * wants it at all: the global switch, the switch for that kind of agent, and the switch for that
 * pane — what the note's [Turn off for this agent] records.
 *
 * Pure: the settings store holds the value and persists it; this reads and changes it.
 */

/** The agent surfaces a resume can come from. `terminal` is an agent in an inline terminal (`claude` typed at a prompt). */
export type AutoContinueKind = 'terminal' | 'claude' | 'acp' | 'copilot';

export const AUTO_CONTINUE_KINDS: readonly { kind: AutoContinueKind; label: string }[] = [
  { kind: 'terminal', label: 'Agents in terminals' },
  { kind: 'claude', label: '/claude chats' },
  { kind: 'acp', label: '/acp chats' },
  { kind: 'copilot', label: 'Copilot chats' },
];

export interface AutoContinueSettings {
  enabled: boolean;
  /** What is sent. One line, trimmed, at most {@link MAX_TEXT_CHARS} (the daemon's own cap). */
  text: string;
  /** Per kind; a kind not listed follows {@link enabled}. */
  kinds: Partial<Record<AutoContinueKind, boolean>>;
  /** Panes (desktop process ids) the user turned it off for, oldest first, at most {@link MAX_OFF_PANES}. */
  offPanes: string[];
}

/** What a resume sends: `autoContinue: {text, cut}` on `process:spawn` / `acp:create` / `copilot:create`. */
export interface AutoContinueAsk {
  text: string;
  /**
   * Which cut this continues across: the daemon instance the lost session was recorded under. The
   * daemon sends once per (conversation, cut). Unknown → {@link RESTART_CUT}: the new daemon is new
   * for every cut, so "once per conversation in this daemon" is once per cut as well.
   */
  cut: string;
}

export const DEFAULT_TEXT = 'continue';
export const MAX_TEXT_CHARS = 200;
export const MAX_CUT_CHARS = 128;
export const MAX_OFF_PANES = 256;
export const RESTART_CUT = 'daemon-restart';

export const DEFAULT_AUTO_CONTINUE: AutoContinueSettings = Object.freeze({
  enabled: true, text: DEFAULT_TEXT, kinds: {}, offPanes: []
}) as AutoContinueSettings;

/** One line, no control characters, within the cap. Empty → the default. */
export function cleanText(text: string): string {
  // eslint-disable-next-line no-control-regex
  const line = text.replace(/[\u0000-\u001f\u007f]+/g, ' ').trim().slice(0, MAX_TEXT_CHARS).trim();
  return line.length > 0 ? line : DEFAULT_TEXT;
}

/** A stored value; anything unreadable falls back field by field to the defaults (on, "continue"). */
export function parseAutoContinue(value: string | null): AutoContinueSettings {
  if (!value) return { ...DEFAULT_AUTO_CONTINUE, kinds: {}, offPanes: [] };
  let raw: unknown;
  try { raw = JSON.parse(value); } catch { return { ...DEFAULT_AUTO_CONTINUE, kinds: {}, offPanes: [] }; }
  const o = (raw && typeof raw === 'object' ? raw : {}) as Record<string, unknown>;
  const kinds: Partial<Record<AutoContinueKind, boolean>> = {};
  const k = (o.kinds && typeof o.kinds === 'object' ? o.kinds : {}) as Record<string, unknown>;
  for (const { kind } of AUTO_CONTINUE_KINDS) if (typeof k[kind] === 'boolean') kinds[kind] = k[kind] as boolean;
  const offPanes = Array.isArray(o.offPanes)
    ? o.offPanes.filter((p): p is string => typeof p === 'string' && p.length > 0).slice(-MAX_OFF_PANES)
    : [];
  return {
    enabled: typeof o.enabled === 'boolean' ? o.enabled : true,
    text: typeof o.text === 'string' ? cleanText(o.text) : DEFAULT_TEXT,
    kinds,
    offPanes
  };
}

export function kindEnabled(s: AutoContinueSettings, kind: AutoContinueKind): boolean {
  return s.enabled && (s.kinds[kind] ?? true);
}

export function paneEnabled(s: AutoContinueSettings, paneId: string | undefined | null): boolean {
  return !paneId || !s.offPanes.includes(paneId);
}

/** The pane's switch set; the off list stays bounded (oldest dropped). */
export function withPane(s: AutoContinueSettings, paneId: string, on: boolean): AutoContinueSettings {
  const rest = s.offPanes.filter((p) => p !== paneId);
  return { ...s, offPanes: on ? rest : [...rest, paneId].slice(-MAX_OFF_PANES) };
}

/**
 * The ask a resume carries, or undefined when the user turned it off — globally, for this kind, or
 * for this pane. `cut` is the daemon instance the lost session was recorded under, when known.
 */
export function autoContinueAsk(
  s: AutoContinueSettings, kind: AutoContinueKind, paneId?: string | null, cut?: string | null
): AutoContinueAsk | undefined {
  if (!kindEnabled(s, kind) || !paneEnabled(s, paneId)) return undefined;
  const c = cut && cut.length <= MAX_CUT_CHARS && !/[\u0000-\u001f]/.test(cut) ? cut : RESTART_CUT;
  return { text: cleanText(s.text), cut: c };
}

/** Appended to a recovered chat's notice when its turn was cut and a Resume will continue it. */
export const autoContinueNote = ' Its turn was cut off, so Resume also tells it to continue.';

/** The transcript line a chat shows when the daemon continued it (`acp:system` / `copilot:system`, reason `auto-continued`). */
export function autoContinuedMessage(text: string | undefined): string {
  const shown = text && text.length > 0 ? text : DEFAULT_TEXT;
  return `BeagleTerm sent “${shown}” because a restart cut this agent off mid-turn. `
    + 'Turn this off for this agent from its menu, or for every agent in Settings.';
}

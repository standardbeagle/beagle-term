/**
 * The commands run from this phone's "Run a command", newest first, to run again without typing them. Kept on the phone
 * only. Only what that box ran is kept, never what was typed into an open terminal: that can be an answer or a password.
 * A command typed with a space before it is not kept, as in a shell.
 */
export const RECENT_COMMANDS_KEY = 'beagle.mobile.recentCommands';
export const MAX_RECENT_COMMANDS = 12;

type KV = Pick<Storage, 'getItem' | 'setItem' | 'removeItem'>;

function defaultStorage(): KV | null {
  try {
    return typeof localStorage === 'undefined' ? null : localStorage;
  } catch {
    return null;
  }
}

export function createRecentCommands(storage: KV | null = defaultStorage()) {
  function load(): string[] {
    try {
      const raw: unknown = JSON.parse(storage?.getItem(RECENT_COMMANDS_KEY) ?? '[]');
      return Array.isArray(raw) ? raw.filter((v): v is string => typeof v === 'string' && v !== '').slice(0, MAX_RECENT_COMMANDS) : [];
    } catch {
      return [];
    }
  }
  let list = $state<string[]>(load());

  function keep(next: string[]): void {
    list = next;
    try {
      if (next.length) storage?.setItem(RECENT_COMMANDS_KEY, JSON.stringify(next));
      else storage?.removeItem(RECENT_COMMANDS_KEY);
    } catch {
      // Not kept (private mode, full storage): this page still has it.
    }
  }

  return {
    get list(): readonly string[] {
      return list;
    },
    /** `typed` is the line as it stood in the box, its leading space included. */
    add(typed: string): void {
      const line = typed.trim();
      if (!line || /^\s/.test(typed)) return;
      keep([line, ...list.filter((c) => c !== line)].slice(0, MAX_RECENT_COMMANDS));
    },
    clear(): void {
      keep([]);
    }
  };
}

export const recentCommands = createRecentCommands();

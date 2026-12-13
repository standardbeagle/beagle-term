/**
 * The user's auto-continue setting (Settings > Shell > Agent chats): whether a chat or terminal a session server
 * upgrade or restart cut off mid-turn is told to continue once it is back. The daemon decides what was cut off and
 * whether it resumed; this is the one fact the window adds — `autoContinue: false` on the restart's request — and it
 * only ever turns the continuation off: the resume itself, and an idle chat coming back, are unaffected.
 *
 * Stored and persisted by `settingsStore` (`settings.agents.autoContinue`); held here, in a leaf with no imports, so
 * the process store and the chats can read it without importing the settings store's own dependencies.
 */
let enabled = $state(true);

export const autoContinueSetting = {
  get enabled(): boolean { return enabled; },
  /** For `settingsStore` only: it owns the stored value. */
  apply(value: boolean) { enabled = value; },
};

/** The fields a restart's request carries for the setting: nothing when on (the daemon's default), `autoContinue: false` when off. */
export function autoContinueFields(): { autoContinue?: false } {
  return enabled ? {} : { autoContinue: false };
}

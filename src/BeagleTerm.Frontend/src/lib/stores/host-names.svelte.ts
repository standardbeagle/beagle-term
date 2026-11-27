/**
 * What the user calls each host. The one store behind every host name the page prints.
 *
 * A host was named by about ten different rules, one per surface: "This PC" in one place,
 * "this PC" or "local" in another; `buildhost2`, `user@buildhost2` or `user@buildhost2:22` for the same SSH
 * host; and for an SSH-config alias that resolves to a Tailscale address, the address
 * (`100.64.0.10`) instead of the alias the user typed — the backend's label is the resolved
 * HostName. Every rule now ends in {@link hostLabelOf} (`connection-summary.ts`), which asks
 * this store first.
 *
 * A rename is keyed by the backend's connection key (`user@buildhost2:22`, a WSL distro, `local`),
 * persisted as the `hosts.names` UI preference, and applies everywhere at once: rail, Inbox,
 * connection strip, toasts, and the tiles whose name was only ever the host's.
 *
 * This module imports nothing that reaches `rpc.ts`: the pure naming helpers and their tests read
 * it. Loading and saving are handed in by {@link hostNames.init}.
 */

export const PREF_KEY_HOST_NAMES = 'hosts.names';

/** Longest name kept. A host name is a label, not a note. */
export const MAX_HOST_NAME = 40;

let names = $state<Record<string, string>>({});
let save: ((value: string) => void) | null = null;
let loaded = false;

/** The user's name for the host, if they gave it one. Reactive. */
export function hostRename(connectionKey: string | null | undefined): string | undefined {
  if (!connectionKey) return undefined;
  return names[connectionKey];
}

function persist() {
  // Never before the stored names have arrived: an early save would overwrite them with {}.
  if (loaded && save) save(JSON.stringify(names));
}

export const hostNames = {
  /** Every rename, by connection key. */
  get all(): Readonly<Record<string, string>> {
    return names;
  },

  /**
   * Names a host. A blank name removes the rename, so the host goes back to its own name.
   * Returns the name kept (trimmed and capped), or undefined when the rename was removed.
   */
  rename(connectionKey: string, name: string | null | undefined): string | undefined {
    if (!connectionKey) return undefined;
    const clean = (name ?? '').replace(/\s+/g, ' ').trim().slice(0, MAX_HOST_NAME);
    const next = { ...names };
    if (clean) next[connectionKey] = clean;
    else delete next[connectionKey];
    names = next;
    persist();
    return clean || undefined;
  },

  /** Takes the stored names (the preference's JSON). Anything malformed is ignored, not thrown. */
  load(value: string | null) {
    const next: Record<string, string> = {};
    try {
      const parsed = value ? JSON.parse(value) : {};
      if (parsed && typeof parsed === 'object' && !Array.isArray(parsed)) {
        for (const [k, v] of Object.entries(parsed)) {
          if (typeof v === 'string' && v.trim()) next[k] = v.trim().slice(0, MAX_HOST_NAME);
        }
      }
    } catch {
      // A corrupt preference names nothing; the hosts keep their own names.
    }
    // A rename made before the load landed wins over the stored one for that key.
    names = { ...next, ...names };
    loaded = true;
    // Save only when that early rename changed what was stored.
    const changed = Object.keys(names).length !== Object.keys(next).length
      || Object.entries(names).some(([k, v]) => next[k] !== v);
    if (changed) persist();
  },

  /**
   * Wires persistence. `load` reads the preference and hands it to {@link hostNames.load};
   * `save` writes it. Returns the teardown.
   */
  init(deps: { load: (apply: (value: string | null) => void) => void; save: (value: string) => void }): () => void {
    save = deps.save;
    deps.load((value) => hostNames.load(value));
    return () => { save = null; };
  },

  /** Test seam. */
  reset() {
    names = {};
    save = null;
    loaded = false;
  }
};

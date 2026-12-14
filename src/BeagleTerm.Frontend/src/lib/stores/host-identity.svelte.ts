/**
 * Which computer each connection key reaches, as the BACKEND named it.
 *
 * The GUI backend decides a host's name (`TransportConfig.ComputerNameFor`: what the host's daemon
 * says it is called, else the SSH alias, else the address) and sends it as `computerName` on
 * `sm:connected` and `sm:active-list`. This store remembers that answer per connection key, so a
 * host the page is not connected to right now — a pinned project, a notice, a recent folder — is
 * still printed by its name (where a name, not an address, reached it — see {@link hostLabelOf}). It reads this.
 *
 * It also remembers the backend's LABEL for each key (`hostLabel`, `TransportConfig.HostLabel`: an
 * SSH-config alias for an address typed by hand, a distro), learned from `sm:connected`,
 * `sm:active-list`, `sm:connecting` and `sm:error`. A host that is down sends none of those, and
 * without the remembered label it read as its address or its system name — never as the alias the
 * user knows it by — for exactly as long as it could not be reached.
 *
 * It is a cache of backend facts, never a decision: the page does not guess a name from a URI.
 * Persisted as the `hosts.computers` UI preference and bounded ({@link MAX_KNOWN_COMPUTERS},
 * least recently seen dropped first). Imports nothing that reaches `rpc.ts`.
 */

export const PREF_KEY_HOST_COMPUTERS = 'hosts.computers';

/** Most connection keys remembered. */
export const MAX_KNOWN_COMPUTERS = 64;

/** Longest name kept: a host name is a label (63 per DNS label, plus a WSL distro suffix). */
const MAX_NAME = 120;

/** A seen-time older than this is refreshed on the next connect, which is what saves it. */
const RESEEN_MS = 24 * 60 * 60 * 1000;

interface Known {
  /** The computer's name, once a connect has reported one. */
  name?: string;
  /** The backend's label for the key, once anything has reported one. */
  label?: string;
  /** When a connect last named it (ms). Orders eviction. */
  at: number;
}

let known = $state<Record<string, Known>>({});
let save: ((value: string) => void) | null = null;
let loaded = false;

function clean(name: unknown): string | undefined {
  if (typeof name !== 'string') return undefined;
  const s = name.replace(/\s+/g, ' ').trim().slice(0, MAX_NAME);
  return s || undefined;
}

function bounded(next: Record<string, Known>): Record<string, Known> {
  const keys = Object.keys(next);
  if (keys.length <= MAX_KNOWN_COMPUTERS) return next;
  const keep = keys.sort((a, b) => next[b].at - next[a].at).slice(0, MAX_KNOWN_COMPUTERS);
  return Object.fromEntries(keep.map((k) => [k, next[k]]));
}

function persist() {
  // Never before the stored names have arrived: an early save would overwrite them.
  if (loaded && save) save(JSON.stringify(known));
}

/** The computer the backend said `connectionKey` reaches, if it ever said. Reactive. */
export function computerNameOf(connectionKey: string | null | undefined): string | undefined {
  if (!connectionKey) return undefined;
  return known[connectionKey]?.name;
}

/** The label the backend last gave `connectionKey` (`hostLabel`), if it ever gave one. Reactive. */
export function rememberedLabelOf(connectionKey: string | null | undefined): string | undefined {
  if (!connectionKey) return undefined;
  return known[connectionKey]?.label;
}

/** Every remembered key with its computer name. Reactive. */
export function knownComputers(): ReadonlyArray<readonly [key: string, name: string]> {
  return Object.entries(known).flatMap(([k, v]) => (v.name ? [[k, v.name] as const] : []));
}

export const hostIdentity = {
  /**
   * Records the backend's name for the computer behind `connectionKey`. Nothing changes (and
   * nothing is saved) when it is the name already known and was seen within the last day.
   */
  learn(connectionKey: unknown, computerName: unknown, now: number = Date.now()) {
    if (typeof connectionKey !== 'string' || !connectionKey) return;
    const name = clean(computerName);
    if (!name) return;
    const prev = known[connectionKey];
    if (prev && prev.name === name && now - prev.at < RESEEN_MS) return;
    known = bounded({ ...known, [connectionKey]: { ...prev, name, at: now } });
    persist();
  },

  /**
   * Records the backend's label for `connectionKey` (`hostLabel`). The local daemon's label is
   * `local`, which names nothing, and is not kept.
   */
  learnLabel(connectionKey: unknown, hostLabel: unknown, now: number = Date.now()) {
    if (typeof connectionKey !== 'string' || !connectionKey || connectionKey === 'local') return;
    const label = clean(hostLabel);
    if (!label || label === 'local') return;
    const prev = known[connectionKey];
    if (prev && prev.label === label && now - prev.at < RESEEN_MS) return;
    known = bounded({ ...known, [connectionKey]: { ...prev, label, at: now } });
    persist();
  },

  /** Takes the stored preference's JSON. Anything malformed is ignored, not thrown. */
  load(value: string | null) {
    const next: Record<string, Known> = {};
    try {
      const parsed = value ? JSON.parse(value) : {};
      if (parsed && typeof parsed === 'object' && !Array.isArray(parsed)) {
        for (const [k, v] of Object.entries(parsed as Record<string, unknown>)) {
          const entry = v as Partial<Known> | null;
          const name = clean(entry?.name);
          const label = clean(entry?.label);
          if (k && (name || label))
            next[k] = { ...(name ? { name } : {}), ...(label ? { label } : {}), at: typeof entry?.at === 'number' ? entry.at : 0 };
        }
      }
    } catch {
      // A corrupt preference names nothing; the backend names each host again on its next connect.
    }
    // A name learned before the load landed is newer than the stored one.
    // Field by field: a label learned early must not drop the stored name, nor a name the label.
    const merged: Record<string, Known> = { ...next };
    for (const [k, v] of Object.entries(known)) merged[k] = { ...next[k], ...v };
    const learnedEarly = Object.keys(known).some((k) => next[k]?.name !== merged[k].name || next[k]?.label !== merged[k].label);
    known = bounded(merged);
    loaded = true;
    if (learnedEarly) persist();
  },

  /** Wires persistence, as `hostNames.init` does. Returns the teardown. */
  init(deps: { load: (apply: (value: string | null) => void) => void; save: (value: string) => void }): () => void {
    save = deps.save;
    deps.load((value) => hostIdentity.load(value));
    return () => { save = null; };
  },

  /** Test seam. */
  reset() {
    known = {};
    save = null;
    loaded = false;
  }
};

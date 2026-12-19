/**
 * The name the user gave a host in a connection profile, per connection key: what {@link hostLabelOf} prints ahead
 * of the computer's own name when the connection itself was made at an address (`andy@100.64.0.12:22`) and so
 * carries no SSH-config alias. The profile store registers its list here; this module reads it and decides nothing
 * else. Imports nothing that reaches `rpc.ts`, as `host-identity` does not, so the phone can load the host-name rule.
 */

interface ProfileFacts {
  name?: string;
  sshConfigHost?: string;
  connectionKey?: string;
}

let source = $state<(() => readonly ProfileFacts[]) | null>(null);

/** A bare name — not an address, not dotted, no spaces: a word the user types for a machine. */
function bareName(s: string | undefined): string | null {
  const t = s?.trim();
  if (!t || !/^[A-Za-z0-9][\w-]{0,62}$/.test(t) || /^\d+$/.test(t)) return null;
  return t;
}

export const hostAliases = {
  /** Wires the profile list (a reactive getter). Returns the teardown. */
  source(get: () => readonly ProfileFacts[]): () => void {
    source = get;
    return () => { if (source === get) source = null; };
  },

  /**
   * The alias a profile gives `connectionKey`: its SSH-config host when that is a bare name, else its own name when
   * that is one. Null when no profile reaches the key, or none names it so. Reactive.
   */
  of(connectionKey: string): string | null {
    const list = source?.() ?? [];
    for (const p of list) {
      if (p.connectionKey !== connectionKey) continue;
      const alias = bareName(p.sshConfigHost) ?? bareName(p.name);
      if (alias) return alias;
    }
    return null;
  },

  /** Test seam. */
  reset() {
    source = null;
  }
};

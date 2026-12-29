/**
 * The host-name rule, on its own so that stores which must not reach `rpc.ts` (interruptions,
 * host recovery) can name a host the same way the rail does. `connection-summary.ts` re-exports it.
 *
 * Every surface that prints a host prints {@link hostLabelOf} (and puts {@link hostTitleOf} in its
 * tooltip). Components never print a host field, a connection key or a URI themselves —
 * `HostDisplayInvariant.test.ts` fails on one.
 */
import { hostRename, hostNames } from '$lib/stores/host-names.svelte';
import { computerNameOf, knownComputers, rememberedLabelOf } from '$lib/stores/host-identity.svelte';
import { hostAliases } from '$lib/stores/host-aliases.svelte';

/** The local daemon's connection key (mirrors `LOCAL_CONNECTION_KEY`, which lives behind rpc). */
const LOCAL_CONNECTION_KEY = 'local';

/**
 * The host as a person names it — THE host-name rule; every surface ends here.
 *
 * 1. The user's own name for it (`hostNames.rename`, persisted).
 * 1a. The ALIAS the user reaches the computer by (docs/design/terminal-names.md, Decision 3): this SSH key's
 *    host when it is an SSH-config alias (a bare name like `buildhost2`, never an address or a dotted name), else the
 *    alias of ANY other key the same computer is known under — so this computer's own daemon, reached locally, reads
 *    as the alias the user knows it by elsewhere, and one machine is never `buildhost2` on one card and its
 *    `uname -n` on the next. A connection made at an address takes the name its connection profile gives it
 *    (`hostAliases`: the profile's SSH-config host, else its name, when a bare name), and then a backend label that
 *    is a bare name. The computer's own name moves to the tooltip ({@link hostTitleOf}).
 *    The backend's label is the one it gave on this connect, else the one it last gave for the key
 *    (`rememberedLabelOf`): a host that is down still reads as the alias it was reached by.
 * 1b. A connection typed by hand at an ADDRESS that no alias, profile or rename names is shown as
 *    that address. The computer's own name (`uname -n`, often a vendor default like `owner-Laptop-1234`)
 *    is not a name the user gave it, and on another host's chip it reads as a stranger; it goes
 *    to the tooltip ({@link hostTitleOf}). The backend gives such a connection the SSH-config alias
 *    whose `HostName` is the address as its label, so an address the user has a name for reads as it.
 * 2. The COMPUTER's name, as the backend decided it (`computerName`, remembered per key by
 *    `hostIdentity`): what the host's own daemon says it is called — `basehub` for a key that
 *    reached it by a DNS name (never for one at a bare address, 1b) — this computer's name for `local`,
 *    and `basebox (WSL Ubuntu)` for a distro, so a Windows machine and its distros read as one
 *    computer. When the same computer is known under more than one key (a tailnet name and a LAN
 *    name, two users), each says what tells it apart: `basehub (hub.lan)`, `root@buildhost3`.
 * 3. "This PC" for the local daemon until its name is known.
 * 4. For an SSH key (`user@box:22`), the host part: the SSH-config alias when the user connected
 *    by one. (An address in the key gives way to a label that is a name.)
 * 5. The backend's label (a WSL distro, a container).
 * 6. "WSL" for the default distro, else the key.
 *
 * No key is this computer: a record that names no host (a pin, a post) was made here.
 */
export function hostLabelOf(hostKey: string | null | undefined, label?: string | null): string {
  const key = hostKey || LOCAL_CONNECTION_KEY;
  const renamed = hostRename(key);
  if (renamed) return renamed;
  label = label || rememberedLabelOf(key) || null;
  const computer = computerNameOf(key);
  const alias = aliasOf(key, computer) ?? labelAlias(key, label);
  if (alias) return computer ? disambiguated(key, computer, alias) : alias;
  const ssh = parseSshKey(key);
  if (computer && !(ssh && isAddress(ssh.host))) return disambiguated(key, computer);
  if (key === LOCAL_CONNECTION_KEY) return 'This PC';
  // Of the key's host and the label, the one that is a NAME: an address is the last resort.
  if (ssh) return isAddress(ssh.host) && label && !isAddress(label) ? label : ssh.host;
  if (label) return label;
  if (key === 'default') return 'WSL';
  return key;
}

/** A label of {@link hostLabelOf} inside a sentence: "on this PC", "on buildhost2". */
export const hostInText = (label: string): string => (label === 'This PC' ? 'this PC' : label);

/**
 * The computer alone, without what tells one of its connections from another — for a list that
 * names each COMPUTER once (a recent project's hosts): `basehub` for both its tailnet and
 * its LAN address. A rename or the backend's name, else the label {@link hostLabelOf} gives.
 */
export function hostComputerOf(hostKey: string | null | undefined, label?: string | null): string {
  const key = hostKey || LOCAL_CONNECTION_KEY;
  const computer = computerNameOf(key);
  return hostRename(key) ?? aliasOf(key, computer) ?? computer ?? hostLabelOf(key, label);
}

/** A host part the user typed as an SSH-config alias: a bare name — not an address, not a dotted DNS name. */
function aliasHost(key: string): string | null {
  const ssh = parseSshKey(key);
  if (!ssh || isAddress(ssh.host) || ssh.host.includes('.') || !/^[A-Za-z0-9][\w-]*$/.test(ssh.host)) return null;
  return ssh.host;
}

/**
 * The backend's label for an SSH key reached at an address or a DNS name, when the label is a NAME (an SSH-config
 * alias, a profile's name): the user's word for the computer, which outranks the computer's `uname -n` as an alias
 * does. Never for a WSL distro or a container, whose label is not a name for the computer.
 */
function labelAlias(key: string, label: string | null | undefined): string | null {
  const ssh = parseSshKey(key);
  if (!ssh || aliasHost(key) || !label) return null;
  const l = label.trim();
  return l && !isAddress(l) && !l.includes('.') && /^[A-Za-z0-9][\w-]*$/.test(l) && l.toLowerCase() !== ssh.host.toLowerCase() ? l : null;
}

/**
 * Whether two host keys reach the same computer: the same key, or keys the backend named the same computer
 * (a tailnet address and an alias, this computer's own daemon and an SSH login to it). What decides whether a
 * host chip tells the user anything: a row on its group's computer, or on the one the user is at, says nothing.
 */
export function sameComputer(a: string | null | undefined, b: string | null | undefined): boolean {
  const x = a || LOCAL_CONNECTION_KEY;
  const y = b || LOCAL_CONNECTION_KEY;
  if (x === y) return true;
  const cx = computerNameOf(x);
  const cy = computerNameOf(y);
  return !!cx && !!cy && cx.toLowerCase() === cy.toLowerCase();
}

/** Whether a host key is the computer this window runs on (its own daemon, or a login back to it). */
export function isThisComputer(hostKey: string | null | undefined): boolean {
  return sameComputer(hostKey, LOCAL_CONNECTION_KEY);
}

/** The computer's own name, when the label shown for it is something else (an alias): what a tooltip adds. */
export function systemNameBehind(hostKey: string | null | undefined, label?: string | null): string | null {
  const key = hostKey || LOCAL_CONNECTION_KEY;
  const computer = computerNameOf(key);
  return computer && computer !== hostLabelOf(key, label) ? computer : null;
}

/** Whether the label {@link hostLabelOf} gives is only the computer's own name (no alias or rename is known). */
export function labelIsSystemName(hostKey: string | null | undefined, label?: string | null): boolean {
  const key = hostKey || LOCAL_CONNECTION_KEY;
  const computer = computerNameOf(key);
  return !!computer && hostLabelOf(key, label).toLowerCase().startsWith(computer.toLowerCase());
}

/**
 * The alias the user knows this computer by: this key's own, else that of another key the same computer
 * (`computerName`) is known under (the first in order, so every key of it agrees). Null when it is reached by none.
 */
function aliasOf(key: string, computer: string | undefined): string | null {
  const own = aliasHost(key) ?? hostAliases.of(key);
  if (own) return own;
  if (!computer) return null;
  const folded = computer.toLowerCase();
  const twins = knownComputers()
    .filter(([k, n]) => k !== key && n.toLowerCase() === folded)
    .map(([k]) => aliasHost(k) ?? hostAliases.of(k))
    .filter((a): a is string => !!a)
    .sort();
  return twins[0] ?? null;
}

/**
 * The tooltip for a host: its name and, when the name is not the whole story, how it is reached —
 * `basehub · beagle@100.64.0.12:22`. The address belongs here, not in the label, unless
 * it is what tells two of the same computer apart.
 */
export function hostTitleOf(hostKey: string | null | undefined, label?: string | null): string {
  const key = hostKey || LOCAL_CONNECTION_KEY;
  const shown = hostLabelOf(key, label);
  // The computer's own name when the label is an alias for it: the other name belongs here, never on the card.
  const computer = computerNameOf(key);
  const also = computer && computer !== shown && !shown.startsWith(computer + ' ') ? ` (${computer})` : '';
  if (key === LOCAL_CONNECTION_KEY || key === 'default' || shown === key) return shown + also;
  // A WSL distro's key is its distro, which its name already says.
  if (!parseSshKey(key) && shown.includes(`(WSL ${key})`)) return shown;
  return `${shown}${also} · ${key}`;
}

/** `user@host:port` → its parts; null for any other key (local, a WSL distro, psremote:…, mosh:…). */
export function parseSshKey(key: string): { user: string; host: string; port: string } | null {
  if (key.includes('://') || /^(psremote|mosh):/i.test(key)) return null;
  const m = key.match(/^([^@]*)@(.+?)(?::(\d+))?$/);
  if (!m) return null;
  return { user: m[1], host: m[2], port: m[3] ?? '' };
}

/**
 * `name`, or — when another key the user has NOT renamed reaches a computer of the same name —
 * `name` plus what tells this key apart: its address (`basehub (100.64.0.12)`), its user
 * (`root@buildhost3`), its port (`buildhost3 (:2222)`). One key for a computer gives the bare name.
 */
function disambiguated(key: string, name: string, shownAs: string = name): string {
  const fromAlias = shownAs !== name;
  name = shownAs;
  const folded = (computerNameOf(key) ?? name).toLowerCase();
  const renamed = hostNames.all;
  const twins = knownComputers()
    .filter(([k, n]) => k !== key && !renamed[k] && n.toLowerCase() === folded)
    .map(([k]) => k);
  if (twins.length === 0) return name;

  const me = parseSshKey(key);
  const others = twins.map(parseSshKey);
  if (fromAlias) {
    // Shown by its alias, the computer is one machine however it is reached — locally, at an address, by the alias:
    // one label (Decision 3). Only what tells two SSH logins to it apart is printed: the user, the port.
    if (!me) return name;
    const logins = others.filter((o): o is NonNullable<typeof o> => o !== null);
    const user = logins.some((o) => o.port === me.port && o.user !== me.user);
    const port = logins.some((o) => o.port !== me.port);
    const base = user && me.user ? `${me.user}@${name}` : name;
    return port && me.port ? `${base} (:${me.port})` : base;
  }
  if (!me || others.some((o) => o === null)) return `${name} (${key === LOCAL_CONNECTION_KEY ? 'this PC' : key})`;
  const peers = others as NonNullable<ReturnType<typeof parseSshKey>>[];

  const needHost = peers.some((o) => o.host.toLowerCase() !== me.host.toLowerCase());
  const sameHost = (o: (typeof peers)[number]) => o.host.toLowerCase() === me.host.toLowerCase();
  const needUser = peers.some((o) => sameHost(o) && o.port === me.port && o.user !== me.user);
  const needPort = peers.some((o) => sameHost(o) && o.port !== me.port);

  const base = needUser && me.user ? `${me.user}@${name}` : name;
  const where = needHost ? (needPort && me.port ? `${me.host}:${me.port}` : me.host) : needPort && me.port ? `:${me.port}` : '';
  if (where) return `${base} (${where})`;
  return base === name ? `${name} (${key})` : base;
}

/** An IPv4 or bracketed/bare IPv6 literal, which names a host only when nothing else does. */
export function isAddress(host: string): boolean {
  return /^\d{1,3}(\.\d{1,3}){3}$/.test(host) || /^\[?[0-9a-f:]+\]?$/i.test(host) && host.includes(':');
}

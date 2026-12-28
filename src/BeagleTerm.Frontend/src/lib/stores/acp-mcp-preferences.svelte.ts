/**
 * The MCP servers `/acp` agents are given (docs/features/acp-mcp-servers.md), as the user set them in
 * Settings → Add-ons. The window holds the user's choices and sends them as FACTS with each
 * `acp:create`; the daemon on the agent's host decides what is offered (AcpMcpOffer): it adds BeagleTerm's
 * own server as the chat, resolves each secret by NAME from what that host holds, and withholds an http
 * server from an agent that cannot reach one. No secret value is ever stored here.
 */
import { contributePreference, preferences } from '$lib/stores/preferences.svelte';
import { LIST_NOT_LOADED } from '$lib/stores/ui-prefs';

const section = 'Agent tools';

export const acpBeagletermTools = contributePreference({
  id: 'acp.beagletermTools', section, order: 0, shownOn: 'addons', title: "BeagleTerm's tools for agent chats",
  description: 'Give every /acp agent the beagleterm MCP server (notices, questions, terminals, messages), acting as the chat.',
  type: 'boolean', default: true,
});

/** The user's servers, as JSON (a list of {@link AcpMcpServerSetting}). */
export const acpMcpServersJson = contributePreference({
  id: 'acp.mcpServers', section, order: 1, shownOn: 'addons', title: 'MCP servers for agent chats',
  description: 'Servers given to every /acp agent, besides BeagleTerm\'s own.',
  type: 'string', default: '[]', maxLength: 32 * 1024,
});

export type AcpMcpTransport = 'stdio' | 'http' | 'sse';

/** A header whose value is a secret: `prefix` + the secret's value (`Bearer ` + token). */
export interface AcpMcpHeaderSetting {
  name: string;
  secret: string;
  prefix?: string;
}

export interface AcpMcpServerSetting {
  name: string;
  type: AcpMcpTransport;
  /** stdio: the program, and its arguments. */
  command?: string;
  args?: string[];
  /** stdio: secrets set as environment variables (their names and aliases). */
  secrets?: string[];
  /** http / sse */
  url?: string;
  headers?: AcpMcpHeaderSetting[];
  /** Switched off: kept in the list, given to no chat. */
  off?: boolean;
}

const NAME = /^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}$/;
const SECRET = /^[A-Za-z_][A-Za-z0-9_]{0,127}$/;
const HEADER = /^[A-Za-z0-9!#$%&'*+.^_`|~-]{1,128}$/;

/** Why a server cannot be saved, or null. The daemon checks again: this is for the form. */
export function validateServer(s: AcpMcpServerSetting, others: AcpMcpServerSetting[]): string | null {
  if (!NAME.test(s.name)) return 'Name: letters, digits, ".", "_" or "-", up to 64.';
  if (s.name.toLowerCase() === 'beagleterm') return '"beagleterm" is BeagleTerm\'s own server.';
  if (others.some((o) => o.name.toLowerCase() === s.name.toLowerCase())) return `A server named "${s.name}" is already listed.`;
  for (const name of s.secrets ?? []) if (!SECRET.test(name)) return `"${name}" is not a secret name.`;
  if (s.type === 'stdio') {
    if (!s.command?.trim()) return 'A stdio server needs a command.';
  } else {
    let url: URL;
    try { url = new URL(s.url ?? ''); } catch { return 'URL: an http:// or https:// address.'; }
    if (url.protocol !== 'http:' && url.protocol !== 'https:') return 'URL: an http:// or https:// address.';
    for (const h of s.headers ?? []) {
      if (!HEADER.test(h.name)) return `"${h.name}" is not a header name.`;
      if (!SECRET.test(h.secret)) return `"${h.secret}" is not a secret name.`;
    }
  }
  return null;
}

/** Reads the stored list, dropping anything that is not a server. Never throws. */
export function parseServers(json: string): AcpMcpServerSetting[] {
  let raw: unknown;
  try { raw = JSON.parse(json); } catch { return []; }
  if (!Array.isArray(raw)) return [];
  const strs = (v: unknown) => (Array.isArray(v) ? v.filter((x): x is string => typeof x === 'string') : undefined);
  const out: AcpMcpServerSetting[] = [];
  for (const r of raw) {
    if (!r || typeof r !== 'object') continue;
    const o = r as Record<string, unknown>;
    if (typeof o.name !== 'string') continue;
    const type: AcpMcpTransport = o.type === 'http' || o.type === 'sse' ? o.type : 'stdio';
    const off = o.off === true ? { off: true } : {};
    out.push(type === 'stdio'
      ? { ...off, name: o.name, type, command: typeof o.command === 'string' ? o.command : '', args: strs(o.args) ?? [], secrets: strs(o.secrets) ?? [] }
      : {
          ...off, name: o.name, type, url: typeof o.url === 'string' ? o.url : '',
          headers: Array.isArray(o.headers)
            ? o.headers.filter((h): h is AcpMcpHeaderSetting => !!h && typeof h.name === 'string' && typeof h.secret === 'string')
              .map((h) => ({ name: h.name, secret: h.secret, ...(typeof h.prefix === 'string' && h.prefix ? { prefix: h.prefix } : {}) }))
            : [],
        });
  }
  return out;
}

export const acpMcpServers = {
  get list(): AcpMcpServerSetting[] { return parseServers(acpMcpServersJson.value); },
  /** Saves the whole list; why it was not, or null. */
  save(list: AcpMcpServerSetting[]): string | null {
    if (!preferences.mayReplace(acpMcpServersJson.id)) return LIST_NOT_LOADED;
    return acpMcpServersJson.set(JSON.stringify(list)) ? null : 'The list is too long to save.';
  },
};

/** What `acp:create` carries as `mcp`: the user's switch and servers, secret names only. */
export function acpMcpFacts(): { beagleterm: boolean; servers: AcpMcpServerSetting[] } {
  return { beagleterm: acpBeagletermTools.value, servers: acpMcpServers.list.flatMap(({ off, ...server }) => (off ? [] : [server])) };
}

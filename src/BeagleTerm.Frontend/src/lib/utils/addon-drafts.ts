/**
 * What the Add form of Settings → Add-ons holds while it is filled in, and how each kind turns into what its owner keeps:
 * a program into the host daemon's `addon:add`, a status-bar command into the window's list, an MCP server into the
 * agent chats' list. Free of the DOM and of every store, so each rule is tested on its own.
 */
import type { AcpMcpServerSetting, AcpMcpTransport } from '$lib/stores/acp-mcp-preferences.svelte';
import type { StatusCommandSetting } from './status-items';
import { lineOf, wordsOf, type AddonOffer, type HookedCommand } from './hooked-items';

export type AddKind = 'program' | 'status' | 'mcp';

export interface StatusDraft {
  mode: 'interval' | 'click';
  intervalText: string;
  timeoutText: string;
}

export interface McpDraft {
  type: AcpMcpTransport;
  command: string;
  argsText: string;
  secretsText: string;
  url: string;
  headerName: string;
  headerSecret: string;
  headerPrefix: string;
}

export interface AddDraft {
  kind: AddKind;
  name: string;
  /** The host it runs on, by connection key (`local`: this computer). */
  host: string;
  /** Program and status-bar command: one line, read by {@link wordsOf} for a program. */
  command: string;
  about: string;
  secretsText: string;
  status: StatusDraft;
  mcp: McpDraft;
  /** The terminal this program runs in now, started by hand: it ends once the add-on runs. */
  takeOver?: string;
  /** What an edited program keeps that the form does not show (its booking, another machine's name). */
  kept?: HookedCommand;
}

export const mcpTransports: { value: AcpMcpTransport; label: string; description: string }[] = [
  { value: 'stdio', label: 'Command', description: 'The agent starts it (every agent can)' },
  { value: 'http', label: 'HTTP', description: 'Given only to agents that support HTTP servers' },
  { value: 'sse', label: 'SSE', description: 'Deprecated by MCP; only agents that support it' },
];

const names = (text: string) => [...new Set(text.split(/[\s,]+/).filter(Boolean))];
const lines = (text: string) => text.split('\n').map((l) => l.trim()).filter(Boolean);
const ADDON_NAME = /^[A-Za-z0-9][A-Za-z0-9._-]{0,47}$/;
const SECRET = /^[A-Za-z_][A-Za-z0-9_]{0,127}$/;

export function newDraft(over: Partial<AddDraft> = {}): AddDraft {
  return {
    kind: 'program', name: '', host: 'local', command: '', about: '', secretsText: '',
    status: { mode: 'interval', intervalText: '30', timeoutText: '' },
    mcp: { type: 'stdio', command: '', argsText: '', secretsText: '', url: '', headerName: 'Authorization', headerSecret: '', headerPrefix: 'Bearer ' },
    ...over,
  };
}

/** A name an add-on may have, from a program's or a status item's own. */
export function nameFrom(text: string): string {
  const base = text.split(/[\\/]/).pop()!.replace(/\.(exe|cmd|bat|com)$/i, '');
  return base.replace(/[^A-Za-z0-9._-]+/g, '-').replace(/^[^A-Za-z0-9]+/, '').slice(0, 48);
}

export const draftOfOffer = (offer: AddonOffer, host: string): AddDraft => newDraft({
  host, name: offer.name, command: lineOf([offer.command, ...offer.args]), about: offer.about ?? '',
});

export const draftOfProgram = (name: string, host: string, c: HookedCommand, about?: string | null): AddDraft => newDraft({
  host, name, command: lineOf([c.command, ...c.args]), about: about ?? '', secretsText: (c.secrets ?? []).join(' '), kept: c,
});

export function draftOfStatus(c: StatusCommandSetting): AddDraft {
  return newDraft({
    kind: 'status', name: c.label, host: c.host, command: c.command,
    status: {
      mode: c.intervalSeconds === null ? 'click' : 'interval',
      intervalText: String(c.intervalSeconds ?? 30), timeoutText: c.timeoutSeconds === undefined ? '' : String(c.timeoutSeconds),
    },
  });
}

export function draftOfServer(s: AcpMcpServerSetting): AddDraft {
  const h = s.headers?.[0];
  return newDraft({
    kind: 'mcp', name: s.name,
    mcp: {
      type: s.type, command: s.command ?? '', argsText: (s.args ?? []).join('\n'), secretsText: (s.secrets ?? []).join(' '), url: s.url ?? '',
      headerName: h?.name ?? 'Authorization', headerSecret: h?.secret ?? '', headerPrefix: h?.prefix ?? (h ? '' : 'Bearer '),
    },
  });
}

export function statusSettingOf(d: AddDraft, id: string): StatusCommandSetting {
  const timeout = d.status.timeoutText.trim() === '' ? undefined : Number(d.status.timeoutText);
  return {
    id, label: d.name.trim(), command: d.command.trim(), host: d.host,
    intervalSeconds: d.status.mode === 'click' ? null : Number(d.status.intervalText),
    ...(timeout !== undefined ? { timeoutSeconds: timeout } : {}),
  };
}

export function serverOf(d: AddDraft): AcpMcpServerSetting {
  const m = d.mcp;
  return m.type === 'stdio'
    ? { name: d.name.trim(), type: 'stdio', command: m.command.trim(), args: lines(m.argsText), secrets: names(m.secretsText) }
    : {
        name: d.name.trim(), type: m.type, url: m.url.trim(),
        headers: m.headerSecret.trim()
          ? [{ name: m.headerName.trim(), secret: m.headerSecret.trim(), ...(m.headerPrefix ? { prefix: m.headerPrefix } : {}) }]
          : [],
      };
}

/** `addon:add`'s fields. The daemon checks every one again. */
export function programRequest(d: AddDraft, replace: boolean): Record<string, unknown> {
  const [command, ...args] = wordsOf(d.command) ?? [];
  const k = d.kept;
  return {
    name: d.name.trim(), command, args, about: d.about.trim(), secrets: names(d.secretsText), replace,
    ...(k?.host ? { host: k.host } : {}),
    ...(k?.service === false ? { service: false } : {}),
    ...(typeof k?.cores === 'number' ? { cores: k.cores } : {}),
    ...(typeof k?.mem === 'number' ? { mem: k.mem } : {}),
    ...(d.takeOver ? { takeOver: d.takeOver } : {}),
  };
}

/** What is wrong with a program's fields, by field; empty when nothing is. */
export function programErrors(d: AddDraft, taken: readonly string[]): Record<string, string> {
  const out: Record<string, string> = {};
  const name = d.name.trim();
  if (!ADDON_NAME.test(name)) out.name = name ? 'Letters, digits, ".", "_" or "-", up to 48, starting with a letter or digit.' : 'Give it a name.';
  else if (taken.some((t) => t.toLowerCase() === name.toLowerCase())) out.name = `${name} is already on this host.`;
  const words = wordsOf(d.command);
  if (words === null) out.command = 'A quote is not closed.';
  else if (!words.length || !words[0]) out.command = 'Enter the program to run.';
  const bad = names(d.secretsText).find((s) => !SECRET.test(s));
  if (bad) out.secrets = `"${bad}" is not a secret's name.`;
  return out;
}

const NAMES_A_SECRET = /^(--?|\/)?[A-Za-z0-9_-]*(password|passwd|pwd|secret|token|api[_-]?key|access[_-]?key|private[_-]?key|credential)[A-Za-z0-9_-]*(=.+)?$/i;

/** Whether a command line seems to carry a credential's value, which belongs in Settings → Secrets, named here. */
export function seemsToHoldSecret(line: string): boolean {
  const words = wordsOf(line) ?? [];
  return words.some((w, i) => i > 0 && NAMES_A_SECRET.test(w) && (w.includes('=') || (w.startsWith('-') && !!words[i + 1] && !words[i + 1].startsWith('-'))));
}

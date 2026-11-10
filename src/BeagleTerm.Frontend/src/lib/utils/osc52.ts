/**
 * OSC 52 (clipboard) payloads: `<selection>;<base64 | ?>`. A SET names text for the clipboard; a
 * QUERY (`?`) asks for what the clipboard holds, which would hand it to whatever program is
 * printing to the terminal — so what happens to each is a policy (`ClipboardPolicy`), as in
 * Ghostty: write defaults to allow, read defaults to ask. Pure, so it is testable without xterm.
 */

/** Largest decoded text accepted, in bytes: enough for a screenful of code, not a paste-bomb. */
export const OSC52_MAX_BYTES = 256 * 1024;

export type ClipboardPolicy = 'allow' | 'ask' | 'deny';

export type Osc52Request =
  | { kind: 'write'; selection: string; text: string }
  | { kind: 'read'; selection: string };

export function parseOsc52Request(data: string): Osc52Request | undefined {
  const sep = data.indexOf(';');
  if (sep < 0) return undefined;
  const selection = data.slice(0, sep) || 'c';
  const payload = data.slice(sep + 1);
  if (payload === '?') return { kind: 'read', selection };
  if (payload === '') return undefined;
  if (payload.length > Math.ceil((OSC52_MAX_BYTES * 4) / 3) + 4) return undefined;
  try {
    const bin = atob(payload);
    const bytes = Uint8Array.from(bin, (c) => c.charCodeAt(0));
    if (bytes.length > OSC52_MAX_BYTES) return undefined;
    return { kind: 'write', selection, text: new TextDecoder('utf-8', { fatal: true }).decode(bytes) };
  } catch {
    return undefined;
  }
}

/** The reply to a query: the clipboard (or nothing, when refused) for the selection that was asked. */
export function encodeOsc52Reply(selection: string, text: string): string {
  const bytes = new TextEncoder().encode(text.length > OSC52_MAX_BYTES ? text.slice(0, OSC52_MAX_BYTES) : text);
  let bin = '';
  for (const b of bytes) bin += String.fromCharCode(b);
  return `\x1b]52;${selection};${btoa(bin)}\x1b\\`;
}

export function isClipboardPolicy(v: unknown): v is ClipboardPolicy {
  return v === 'allow' || v === 'ask' || v === 'deny';
}

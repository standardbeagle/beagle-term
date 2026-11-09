/**
 * OSC 52 (clipboard) payloads: `<selection>;<base64>`. Only SET is honoured. A query (`?`) would
 * hand the user's clipboard to whatever program is printing to the terminal, so it is refused, as
 * the server-side emulator also refuses it. Pure, so it is testable without xterm.
 */

/** Largest decoded text accepted, in bytes: enough for a screenful of code, not a paste-bomb. */
export const OSC52_MAX_BYTES = 256 * 1024;

export function parseOsc52(data: string): string | undefined {
  const sep = data.indexOf(';');
  if (sep < 0) return undefined;
  const payload = data.slice(sep + 1);
  if (payload === '' || payload === '?') return undefined;
  if (payload.length > Math.ceil((OSC52_MAX_BYTES * 4) / 3) + 4) return undefined;
  try {
    const bin = atob(payload);
    const bytes = Uint8Array.from(bin, (c) => c.charCodeAt(0));
    if (bytes.length > OSC52_MAX_BYTES) return undefined;
    return new TextDecoder('utf-8', { fatal: true }).decode(bytes);
  } catch {
    return undefined;
  }
}

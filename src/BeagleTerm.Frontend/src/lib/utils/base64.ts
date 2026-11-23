/**
 * Base64 → bytes, for the PTY output path, which decodes every chunk the daemon sends.
 *
 * It used to be `Uint8Array.from(atob(s), (c) => c.charCodeAt(0))`: a string iterator plus a
 * callback per byte. Profiled under a 16 MB WSL flood that one line was 37% of the page's CPU —
 * seven times what xterm spent parsing the same bytes (tests/playwright/tests/perf-pty-throughput).
 *
 * `Uint8Array.fromBase64` decodes natively in one pass. Where the engine lacks it (an older
 * WebView2), `atob` plus a plain indexed loop is the fallback: no iterator, no callback.
 */

type NativeFromBase64 = (base64: string) => Uint8Array;

const nativeFromBase64: NativeFromBase64 | undefined = (
  Uint8Array as unknown as { fromBase64?: NativeFromBase64 }
).fromBase64;

export function base64ToBytesFallback(base64: string): Uint8Array {
  const binary = atob(base64);
  const length = binary.length;
  const bytes = new Uint8Array(length);
  for (let i = 0; i < length; i++) bytes[i] = binary.charCodeAt(i);
  return bytes;
}

export const base64ToBytes: (base64: string) => Uint8Array = nativeFromBase64
  ? (base64) => nativeFromBase64.call(Uint8Array, base64)
  : base64ToBytesFallback;

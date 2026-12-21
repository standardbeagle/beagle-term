// Stub: the dev token is not used yet.
export const DEV_TOKEN_HEADER = 'x-beagle-dev-token';
export const MAX_DEV_TOKEN_BYTES = 256;
export function devTokenFile(_port: string, _env: Record<string, string | undefined>, _repoRoot: string): string {
  return '';
}
export interface DevTokenFs {
  statSync(path: string): { size: number; mtimeMs: number };
  readFileSync(path: string, encoding: 'utf8'): string;
}
export function createDevTokenReader(_file: string, _fs?: DevTokenFs): () => string | null {
  return () => null;
}
export function withDevToken(_read: () => string | null) {
  return (_proxyReq: { setHeader(name: string, value: string): void }) => {};
}

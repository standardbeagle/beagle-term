// The dev backend's per-launch token (src/BeagleTerm/App/DevServerToken.cs) for the suite's DIRECT clients: the
// ones that open a WebSocket to the backend's own port instead of going through the page (whose requests Vite's
// proxy signs). Read from the file the backend writes, named the same way scripts/start-backend.* name it.
import { readFileSync, statSync } from 'node:fs';
import { resolve } from 'node:path';

const HEADER = 'x-beagle-dev-token';
const MAX_BYTES = 256;

function tokenFile(port: string): string {
  const configured = process.env.BEAGLE_DEV_TOKEN_FILE;
  return configured ? resolve(configured) : resolve(__dirname, '..', '..', '..', '.beagle-dev', `devserver-${port}.token`);
}

/**
 * Options for `new WebSocket(url, options)` (the `ws` package) that carry the token for the backend on `port`
 * (BACKEND_PORT, else 5280). Read on every call: the runner restarts the backend between batches, and each start
 * writes a new token. No file means no header, and the backend's 401 says why (see `unauthorized`).
 */
export function backendWsOptions(port: string = process.env.BACKEND_PORT || '5280'): { headers: Record<string, string> } {
  const file = tokenFile(port);
  let token = '';
  try {
    const stat = statSync(file);
    if (stat.isFile() && stat.size <= MAX_BYTES) token = readFileSync(file, 'utf8').trim();
    else console.warn(`[dev-token] ${file} is not a token file (a file of at most ${MAX_BYTES} bytes); not used`);
  } catch {
    // not there
  }
  return { headers: token ? { [HEADER]: token } : {} };
}

/**
 * The error to fail with when a direct connection was refused for its token, else null. A refusal is not "no backend":
 * read as one, a spec skipped itself and a reset between tests did nothing, both without a word.
 */
export function unauthorized(err: Error, port: string = process.env.BACKEND_PORT || '5280'): Error | null {
  return /\b401\b/.test(err.message)
    ? new Error(`the backend on ${port} refused the dev token in ${tokenFile(port)} (BEAGLE_DEV_TOKEN_FILE names another?): ${err.message}`)
    : null;
}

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
 * writes a new token. No file means no header, and the backend's 401 says why.
 */
export function backendWsOptions(port: string = process.env.BACKEND_PORT || '5280'): { headers: Record<string, string> } {
  const file = tokenFile(port);
  try {
    if (statSync(file).size > MAX_BYTES) return { headers: {} };
    const token = readFileSync(file, 'utf8').trim();
    return { headers: token ? { [HEADER]: token } : {} };
  } catch {
    return { headers: {} };
  }
}

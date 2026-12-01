/**
 * Lanes: one isolated app stack per Playwright worker, so the suite can run with more than one
 * worker on one machine.
 *
 * Every spec drives a backend, a frontend and the backend's local session daemon, and resets them
 * (`closeAllSessions`, `resetAppState`) as it likes. Two workers sharing that stack reset each
 * other's sessions, which is why the suite ran with `workers: 1`. A lane is a whole stack of its
 * own: lane N's backend listens on 5280+N, its Vite dev server on 5273+N proxies to that backend,
 * and the backend runs as instance `e2e-wN` — its own sessions.db, socket namespace and local
 * daemon, and on every WSL/SSH host its own `~/.beagle-term-e2e-wN`, socket directory, deploy lock
 * and daemon (AGENTS.md § Instance isolation; RemoteHostLayout). Lane 0 is exactly the stack a
 * single-worker run has always used: 5280, 5273, instance `e2e`.
 *
 * `BEAGLE_E2E_WORKERS` (default 1) is the lane count. scripts/run-e2e.ps1 starts the stacks (it
 * mirrors `laneOf` in Get-E2eLane — keep the two in step) and sets the variable for the
 * playwright process; playwright.config.ts maps each worker to its lane through
 * `TEST_PARALLEL_INDEX`, which Playwright sets in the worker before it loads the config and keeps
 * stable across the worker restarts that follow a failed test, so a restarted worker comes back to
 * the same stack.
 *
 * Nothing here starts a server. A lane whose stack is not up fails its first `waitForSession`
 * exactly as a dead single stack always has.
 */

/** Ports and instance names are derived, so the lane count is bounded by the port gap: 5273+N must stay below 5280. */
export const MAX_LANES = 4;
export const BASE_BACKEND_PORT = 5280;
export const BASE_FRONTEND_PORT = 5273;
export const BASE_INSTANCE = 'e2e';

export interface Lane {
  index: number;
  backendPort: number;
  frontendPort: number;
  /** BEAGLETERM_INSTANCE of the lane's backend: `e2e` for lane 0, `e2e-wN` otherwise. */
  instance: string;
  /** IPv4 on purpose: the frontend binds 127.0.0.1 (AGENTS.md § The frontend must bind IPv4). */
  baseUrl: string;
}

/** How many lanes the run uses. Unset, empty or 1 is the single-stack run; anything else invalid throws. */
export function laneCount(env: NodeJS.ProcessEnv = process.env): number {
  const raw = env.BEAGLE_E2E_WORKERS?.trim();
  if (!raw) return 1;
  const n = Number(raw);
  if (!Number.isInteger(n) || n < 1 || n > MAX_LANES) {
    throw new Error(`BEAGLE_E2E_WORKERS must be a whole number from 1 to ${MAX_LANES}, got '${raw}'`);
  }
  return n;
}

export function laneOf(index: number): Lane {
  if (!Number.isInteger(index) || index < 0 || index >= MAX_LANES) {
    throw new Error(`lane index ${index} is outside 0..${MAX_LANES - 1}`);
  }
  const frontendPort = BASE_FRONTEND_PORT + index;
  return {
    index,
    backendPort: BASE_BACKEND_PORT + index,
    frontendPort,
    instance: index === 0 ? BASE_INSTANCE : `${BASE_INSTANCE}-w${index}`,
    baseUrl: `http://127.0.0.1:${frontendPort}`,
  };
}

/**
 * The lane of THIS process: the worker's `TEST_PARALLEL_INDEX` when the run has more than one lane,
 * otherwise lane 0. The runner process (no parallel index) is lane 0 too; it drives no app.
 */
export function currentLane(env: NodeJS.ProcessEnv = process.env): Lane | null {
  const count = laneCount(env);
  if (count === 1) return null;
  const index = Number(env.TEST_PARALLEL_INDEX ?? '0');
  if (!Number.isInteger(index) || index < 0 || index >= count) {
    throw new Error(`TEST_PARALLEL_INDEX '${env.TEST_PARALLEL_INDEX}' has no lane in a ${count}-lane run`);
  }
  return laneOf(index);
}

/**
 * Points this process at its lane: BACKEND_PORT (closeAllSessions, backendHealthy, perf), BASE_URL
 * (the config's baseURL) and BEAGLE_E2E_INSTANCE (remote-layout.ts, the local daemon lookup, the
 * beaglectl specs). A single-stack run keeps whatever BACKEND_PORT / BASE_URL the caller exported,
 * as before, and its instance is `e2e`.
 */
export function applyLane(env: NodeJS.ProcessEnv = process.env): Lane | null {
  const lane = currentLane(env);
  if (lane) {
    env.BACKEND_PORT = String(lane.backendPort);
    env.BASE_URL = lane.baseUrl;
    env.BEAGLE_E2E_INSTANCE = lane.instance;
  } else if (!env.BEAGLE_E2E_INSTANCE) {
    env.BEAGLE_E2E_INSTANCE = BASE_INSTANCE;
  }
  return lane;
}

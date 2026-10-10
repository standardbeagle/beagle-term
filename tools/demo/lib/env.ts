import { spawnSync } from 'node:child_process';
import * as http from 'node:http';
import * as path from 'node:path';
import * as fx from './fixtures';
import { seedPlaywrightBuildRoot } from '../../../tests/playwright/fixtures/build-layout';
import type { Capability, DemoEnvironment, Requirement, RunInfo } from './types';

export const repoRoot = process.env.BEAGLE_DEMO_REPO_ROOT ?? path.resolve(__dirname, '..', '..', '..');

export function backendPort(): number {
  return Number(process.env.BACKEND_PORT || '5280');
}

export function backendUrl(): string {
  return `http://127.0.0.1:${backendPort()}`;
}

interface HttpReply {
  status: number;
  body: string;
}

/** node:http, like the fixtures' `backendHealthy` — and 127.0.0.1, never `localhost` (::1). */
export function httpGet(url: string, timeoutMs = 4_000): Promise<HttpReply | null> {
  return new Promise((resolve) => {
    const req = http.get(url, { timeout: timeoutMs }, (res) => {
      const chunks: Buffer[] = [];
      res.on('data', (c: Buffer) => chunks.push(c));
      res.on('end', () => resolve({ status: res.statusCode ?? 0, body: Buffer.concat(chunks).toString('utf8') }));
      res.on('error', () => resolve(null));
    });
    req.on('timeout', () => {
      req.destroy();
      resolve(null);
    });
    req.on('error', () => resolve(null));
  });
}

function parseJson(text: string | undefined): unknown {
  if (!text) return null;
  try {
    return JSON.parse(text);
  } catch {
    return text.length > 300 ? `${text.slice(0, 300)}…` : text;
  }
}

/** First string value under a key matching `key`, anywhere in a small JSON document. */
function findString(value: unknown, key: RegExp, depth = 0): string | null {
  if (!value || typeof value !== 'object' || depth > 4) return null;
  for (const [k, v] of Object.entries(value as Record<string, unknown>)) {
    if (key.test(k) && (typeof v === 'string' || typeof v === 'number')) return String(v);
  }
  for (const v of Object.values(value as Record<string, unknown>)) {
    const nested = findString(v, key, depth + 1);
    if (nested) return nested;
  }
  return null;
}

export interface Preflight {
  ok: boolean;
  problems: string[];
}

/**
 * Both servers must already be up — this tool never starts one (the build and the servers
 * belong to whoever is running it; see AGENTS.md § Commands). Each failure names its fix.
 */
export async function preflight(baseUrl: string): Promise<Preflight> {
  const problems: string[] = [];

  if (!(await fx.backendHealthy(4_000))) {
    problems.push(
      `Backend is not answering ${backendUrl()}/health.\n` +
        '  Start it (E2E flavour: isolated instance, SSH fixture aliases, agent mocks):\n' +
        "    Start-Process tman -ArgumentList 'run','--name','backend','--replace','--alias','backend-e2e' -WindowStyle Hidden\n" +
        '  (foreground equivalent: tman run --name backend --replace --alias backend-e2e)'
    );
  }

  const front = await httpGet(baseUrl);
  if (!front || front.status >= 500) {
    problems.push(
      `Frontend is not answering ${baseUrl}${front ? ` (HTTP ${front.status})` : ''}.\n` +
        '  Start it (binds IPv4 on purpose — bare `pnpm dev` binds ::1 and is unreachable here):\n' +
        "    Start-Process tman -ArgumentList 'run','--name','frontend','--replace','--alias','frontend' -WindowStyle Hidden\n" +
        '  (foreground equivalent: tman run --name frontend --replace --alias frontend)'
    );
  }
  return { ok: problems.length === 0, problems };
}

export async function readHealth(): Promise<RunInfo['health']> {
  const health = await httpGet(`${backendUrl()}/health`);
  const capacity = await httpGet(`${backendUrl()}/health/session-capacity`);
  const body = parseJson(health?.body);
  const capacityBody = parseJson(capacity?.body);
  return {
    status: health?.status ?? null,
    body,
    capacity: capacityBody,
    daemonInstanceId:
      findString(body, /^(daemon)?instanceid$/i) ?? findString(capacityBody, /^(daemon)?instanceid$/i),
    version: findString(body, /version|versionhash/i) ?? findString(capacityBody, /version|versionhash/i),
  };
}

function git(args: string[]): string | null {
  // Bounded: with other tools working in the tree `git status` has been seen to take minutes.
  const r = spawnSync('git', args, { cwd: repoRoot, encoding: 'utf8', timeout: 20_000 });
  return r.status === 0 ? r.stdout.trim() : null;
}

export function readGit(): RunInfo['git'] {
  const commit = git(['rev-parse', '--short=12', 'HEAD']) ?? 'unknown';
  const branch = git(['rev-parse', '--abbrev-ref', 'HEAD']) ?? 'unknown';
  // Tracked files only (-uno): the question is "does this run match the commit", and scanning
  // untracked files is the slow part.
  const status = git(['status', '--porcelain', '-uno']);
  if (status === null) {
    return { commit, branch, dirty: null, note: 'git status did not answer within 20s — dirty state unknown' };
  }
  const changed = status.split('\n').filter(Boolean).length;
  return { commit, branch, dirty: changed > 0, note: changed > 0 ? `${changed} tracked file(s) modified` : undefined };
}

async function probe(what: Requirement): Promise<Capability & { distro?: string; uri?: string }> {
  try {
    switch (what) {
      case 'local':
        return { available: true };
      case 'git': {
        const r = spawnSync('git', ['--version'], { encoding: 'utf8', timeout: 10_000 });
        return r.status === 0 ? { available: true } : { available: false, reason: '`git` is not on PATH' };
      }
      case 'wsl': {
        if (!fx.isWindows) return { available: false, reason: 'WSL needs a Windows host' };
        // What playwright.config.ts does at load: `checkWslSessionServer` reads the isolated
        // build root (and throws without it) before falling back to the repo's own output.
        seedPlaywrightBuildRoot(process.pid);
        if (!(await fx.checkWslFixture())) {
          return { available: false, reason: 'no WSL distro with `pwsh` installed (wsl -l -q / wsl which pwsh)' };
        }
        const distro = (await fx.getDefaultWslDistro())?.trim();
        if (!distro) return { available: false, reason: 'no default WSL distro' };
        if (!(await fx.checkWslSessionServer())) {
          return { available: false, reason: 'the linux-x64 session-server payload is not built (tman build)' };
        }
        return { available: true, distro };
      }
      case 'ssh': {
        if (!(await fx.checkSshFixture())) {
          return { available: false, reason: 'SSH fixture is down on :2232 — start it with `tman fixtures`' };
        }
        if (!(await fx.checkWorkspaceServer())) {
          return { available: false, reason: 'workspace server is not deployed in the SSH fixture — run `tman fixtures`' };
        }
        return { available: true, uri: 'workspace://testuser@beagle-test-ssh' };
      }
    }
  } catch (err) {
    return { available: false, reason: `probe failed: ${err instanceof Error ? err.message : String(err)}` };
  }
}

/** Probes only what the selected scenarios mention; the rest is reported as "not probed". */
export async function probeEnvironment(needed: Set<Requirement>): Promise<DemoEnvironment> {
  const notProbed: Capability = { available: false, reason: 'not probed (no selected scenario uses it)' };
  const get = async (what: Requirement) => (needed.has(what) ? probe(what) : notProbed);
  return {
    local: { available: true },
    git: await get('git'),
    wsl: await get('wsl'),
    ssh: await get('ssh'),
  };
}

/** The first unmet requirement, as a skip reason — or null when the scenario can run. */
export function unmet(requires: Requirement[], env: DemoEnvironment): string | null {
  for (const r of requires) {
    const cap = env[r];
    if (!cap.available) return `requires ${r}: ${cap.reason ?? 'unavailable'}`;
  }
  return null;
}

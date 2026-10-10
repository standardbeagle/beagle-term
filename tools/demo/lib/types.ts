import type { BrowserContext, Page, expect as playwrightExpect } from '@playwright/test';
import type * as fixtures from './fixtures';

/**
 * What a scenario needs from the environment.
 *   local — a healthy backend + frontend (always true once preflight passed)
 *   wsl   — Windows, a WSL distro with pwsh, and the session-server payload built
 *   ssh   — the Docker SSH fixture (`tman fixtures`) with the workspace server deployed
 *   git   — a `git` executable on the host the local session runs on
 */
export type Requirement = 'local' | 'wsl' | 'ssh' | 'git';

export interface Scenario {
  /** Stable id: the `--scenario` argument and the output file stem. */
  id: string;
  title: string;
  /** What the scenario does, in a sentence or two. */
  summary: string;
  /** What a green run proves — one sentence. */
  claim: string;
  /** All must be met or the scenario is reported SKIPPED (never passed). */
  requires: Requirement[];
  /** Probed and exposed on `demo.env`, but not required: the scenario adapts and skips steps. */
  optional?: Requirement[];
  /** Whole-scenario budget. Default 5 minutes. */
  timeoutMs?: number;
  run(demo: Demo): Promise<void>;
}

export interface Capability {
  available: boolean;
  /** Why not, when unavailable. */
  reason?: string;
}

export interface DemoEnvironment {
  local: Capability;
  wsl: Capability & { distro?: string };
  ssh: Capability & { uri?: string };
  git: Capability;
}

/** One message on the page's backend WebSocket (`/ws`), as the page sent or received it. */
export interface WsMessage {
  dir: 'sent' | 'received';
  type: string;
  payload: Record<string, unknown>;
  /** ms since video start */
  at: number;
}

export interface WsTap {
  /** A cursor: pass it as `since` to only match messages after this point. */
  mark(): number;
  /** Resolves with the first matching message at or after `since`; rejects on timeout. */
  waitFor(
    match: string | ((m: WsMessage) => boolean),
    opts?: { dir?: 'sent' | 'received'; since?: number; timeoutMs?: number }
  ): Promise<WsMessage>;
  /** Everything seen so far (bounded). */
  all(): readonly WsMessage[];
}

export interface StepOptions {
  /** Shown under the step title in the report: what to look at, or what is NOT shown. */
  note?: string;
}

export interface Demo {
  page: Page;
  context: BrowserContext;
  /** Playwright's `expect`. A failed expectation inside a step fails that step and the scenario. */
  expect: typeof playwrightExpect;
  /** The E2E fixture helpers (`tests/playwright/fixtures`), plus `ACTIVE` and `switchTo`. */
  fx: typeof fixtures;
  env: DemoEnvironment;
  baseUrl: string;
  /** Messages on the app's backend socket — the synchronisation point when the DOM has none. */
  ws: WsTap;

  /**
   * Runs `body`, then screenshots the page, timestamps the step against the video and records
   * pass/fail with the error text. A failure aborts the rest of the scenario.
   */
  step(title: string, body: () => Promise<void>, opts?: StepOptions): Promise<void>;
  /** Records a step that could not be performed here, with the reason. Never counted as passed. */
  skipStep(title: string, reason: string, opts?: StepOptions): void;
  /** Sets the banner text shown over the page (and so in the video). Empty string clears it. */
  caption(text: string): Promise<void>;
  /** A fixed wait, for the viewer's benefit ONLY. Never use it to synchronise. */
  pause(ms: number): Promise<void>;
  /** A scenario-level remark for the report: a limit, an injected fault, a thing not covered. */
  note(text: string): void;
  /** Runs after the scenario, pass or fail, before the context closes. Last registered first. */
  onCleanup(fn: () => Promise<void> | void): void;

  /** Fresh local session: closes backend sessions, loads `/?auto-session`, resets app state. */
  openLocal(): Promise<void>;
  /** Fresh remote session on `uri`, waited until the tab is bound to the remote host. */
  openRemote(uri: string): Promise<void>;
  /** Reloads to `/` so the restore path runs (the persistence-spec convention). */
  reloadForRestore(): Promise<void>;
}

export type StepStatus = 'passed' | 'failed' | 'skipped';

export interface StepResult {
  index: number;
  title: string;
  note?: string;
  status: StepStatus;
  /** ms since video start, at step start / end */
  startedAt: number;
  endedAt: number;
  error?: string;
  /** Skip reason for a skipped step. */
  reason?: string;
  /** Relative to the output directory. */
  screenshot?: string;
}

export type ScenarioStatus = 'passed' | 'failed' | 'skipped';

export interface ScenarioResult {
  id: string;
  title: string;
  summary: string;
  claim: string;
  requires: Requirement[];
  status: ScenarioStatus;
  /** Skip reason (scenario skipped), or the error raised outside any step. */
  reason?: string;
  error?: string;
  durationMs: number;
  steps: StepResult[];
  notes: string[];
  video?: { webm?: string; mp4?: string; mp4Note?: string };
  trace?: string;
  /** Browser console errors seen during the scenario (informational). */
  consoleErrors: string[];
}

export interface RunInfo {
  startedAt: string;
  finishedAt: string;
  baseUrl: string;
  backendUrl: string;
  git: { commit: string; branch: string; dirty: boolean | null; note?: string };
  health: {
    status: number | null;
    body: unknown;
    capacity: unknown;
    daemonInstanceId: string | null;
    version: string | null;
  };
  environment: DemoEnvironment;
  ffmpeg: { available: boolean; note: string };
  options: { headed: boolean; slowMo: number };
  host: { platform: string; node: string; playwright: string };
}

export interface RunResults {
  run: RunInfo;
  totals: { passed: number; failed: number; skipped: number };
  scenarios: ScenarioResult[];
}

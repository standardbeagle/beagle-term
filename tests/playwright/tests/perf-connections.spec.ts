// e2e: windows: drives WSL
import { test, expect } from "@playwright/test";
import { writeFileSync, mkdirSync } from "node:fs";
import { resolve, dirname } from "node:path";
import {
  gotoApp,
  gotoAppWithConnection,
  runCommand,
  textarea,
  xtermContainer,
  checkWslFixture,
  checkSshFixture,
  checkDockerFixture,
  getDefaultWslDistro,
} from "../fixtures";
import {
  armPerf,
  collectPerf,
  resetPerf,
  measureEcho,
  readCommandLatencies,
  formatReport,
  type JourneyResult,
} from "../fixtures/perf";

/**
 * Connection performance harness — profiles the three journeys a user actually feels
 * (connection startup, typing echo, immediate command response) across every transport,
 * and prints one comparative report.
 *
 * This is a MEASUREMENT run, not a pass/fail gate: it asserts only that each transport
 * reached an interactive state, so a slow result is reported rather than hidden behind a
 * red test. Thresholds belong in a separate regression test once baselines are agreed.
 *
 * Requires the backend to be started with BEAGLE_TRACE=perf; the report says so loudly if
 * it wasn't, because an unarmed run looks identical to a fast one.
 *
 *   BEAGLE_TRACE=perf dotnet run --project src/BeagleTerm/BeagleTerm.csproj \
 *     -p:SkipFrontend=true -- --dev-server --port 5280
 *   cd tests/playwright && npx playwright test tests/perf-connections.spec.ts --headed
 *
 * --headed matters: in a backgrounded/hidden page requestAnimationFrame never fires, so
 * the rAF output batcher in PtyTerminal would never flush and echo numbers would be junk.
 */

/** Keystrokes per transport. Enough for a stable p95 without making the run long. */
const KEYSTROKES = 20;
/** Immediate commands per transport, timed submit→first output. */
const COMMAND_REPS = 10;
/**
 * Per-transport connect budget. Above the worst legitimate cold bootstrap observed
 * (WSL cold probe + deploy ≈ 27s, SSH with a full server deploy is slower), but far below
 * the test timeout so a broken transport is reported rather than killing the run.
 */
const CONNECT_BUDGET_MS = 180_000;

const results: JourneyResult[] = [];

// NOT serial: under serial mode a failing transport SKIPS the remaining ones, so one
// broken connection (SSH) silently costs the Docker row too. The suite already runs
// sequentially via workers:1, which is all the ordering this needs — each transport is
// independent, and every one should be measured even if a sibling fails.

test.describe("connection performance", () => {
  // Generous: a cold WSL probe alone measured ~11s and an SSH bootstrap that has to
  // deploy the session server is far slower. A timeout here destroys the browser context
  // and loses the whole row, so the budget is set well above the worst observed connect.
  test.setTimeout(900_000);

  /**
   * Drives one transport through all three journeys.
   *
   * `open` performs navigation + connection; its wall-clock is the connect figure. It is
   * measured around the helper rather than read from the backend's connect.total so that
   * frontend session setup — which the user also waits through — is included.
   */
  async function profile(
    page: import("@playwright/test").Page,
    transport: string,
    open: () => Promise<void>,
    ptyMode: boolean,
    /**
     * Command that starts an interactive, echoing shell on THIS transport. There is no
     * portable answer: a Windows-local session has no `bash`, so using one command
     * everywhere silently yields zero echo samples on local.
     */
    shellCommand = "bash"
  ): Promise<void> {
    // Arm the BACKEND before connecting — connect.stage spans are recorded during
    // open(), so arming afterwards would leave the connection breakdown empty.
    // (perf:enable also resets the backend ring, giving a clean window.)
    const backendArmed = await armPerf(page);
    if (!backendArmed) {
      // eslint-disable-next-line no-console
      console.warn(
        `[perf] backend did not arm for "${transport}" — backend columns will be empty. ` +
          `Is the dev server running the current build?`
      );
    }

    // Bound the connect attempt well below the test timeout. A transport that fails fast
    // (e.g. SSH rejecting an untrusted host key) leaves the session helper retrying
    // page.goto until the test itself dies — which destroys the browser context and loses
    // every remaining transport's row. Capping it turns that into one reported failure.
    const t0 = Date.now();
    let connectError: string | undefined;
    try {
      await Promise.race([
        open(),
        new Promise((_, reject) =>
          setTimeout(
            () => reject(new Error(`connect exceeded ${CONNECT_BUDGET_MS}ms`)),
            CONNECT_BUDGET_MS
          )
        ),
      ]);
    } catch (err) {
      connectError = (err as Error).message.split("\n")[0];
    }
    const connectMs = Date.now() - t0;

    if (connectError) {
      results.push({
        ...emptyResult(transport, `connect failed: ${connectError}`),
        connectMs,
      });
      throw new Error(`[perf] ${transport} connect failed after ${connectMs}ms: ${connectError}`);
    }

    // Capture the bootstrap window before it is reset, then re-arm the fresh page: open()
    // navigated, so the previous page's window.__beaglePerf is gone.
    const connectSnapshot = await collectPerf(page);
    await armPerf(page);
    await resetPerf(page);

    let echoMs: number[] = [];
    let commandMs: number[] = [];
    let echoNote: string | undefined;

    if (ptyMode) {
      await expect(xtermContainer(page).first()).toBeVisible({ timeout: 30_000 });
      echoMs = await measureEcho(page, KEYSTROKES);
      if (echoMs.length === 0) echoNote = "PTY visible but produced no echo samples";
    } else {
      // Rich (non-PTY) sessions: time the command journey, then open a PTY for echo so
      // every transport reports both numbers on the same basis.
      for (let i = 0; i < COMMAND_REPS; i++) {
        await runCommand(page, `Write-Output "perf-${i}"`);
      }
      commandMs = await readCommandLatencies(page);

      // Open an interactive shell so echo is measured the same way as on PTY transports.
      // A failure here must be REPORTED, not swallowed: an empty echo column is otherwise
      // indistinguishable from "this transport has no typing latency".
      try {
        await textarea(page).fill(shellCommand);
        await textarea(page).press("Enter");
        await expect(xtermContainer(page).first()).toBeVisible({ timeout: 30_000 });
        echoMs = await measureEcho(page, KEYSTROKES);
        if (echoMs.length === 0) {
          echoNote = `'${shellCommand}' started but produced no echo samples`;
        }
      } catch (err) {
        echoNote = `could not start '${shellCommand}': ${(err as Error).message.split("\n")[0]}`;
      }
    }

    const snapshot = await collectPerf(page);
    if (commandMs.length === 0 && !ptyMode) {
      echoNote = [echoNote, "no command samples recorded"].filter(Boolean).join("; ");
    }
    results.push({
      transport,
      connectMs,
      echoMs,
      commandMs,
      connectSnapshot,
      snapshot,
      note: echoNote,
    });
    // Recorded first, so the report keeps the row; then failed. As a note alone this hid a real
    // bug on every run: a bare `bash` on WSL and SSH ran in the session (ps-bash's shadowing
    // `bash`) and failed with "ps-bash executable not found" instead of opening a terminal.
    if (echoNote?.startsWith("could not start")) {
      throw new Error(`[perf] ${transport}: ${echoNote}`);
    }
  }

  test("local", async ({ page }) => {
    // Local sessions run Windows PowerShell here — `bash` does not exist, and asking for
    // it yields zero echo samples that look like "instant".
    const shell = process.platform === "win32" ? "pwsh" : "bash";
    await profile(page, "local", () => gotoApp(page), false, shell);
  });

  test("wsl", async ({ page }) => {
    const distro = (await checkWslFixture()) ? await getDefaultWslDistro() : null;
    if (!distro) {
      results.push(emptyResult("wsl", "WSL fixture unavailable"));
      test.skip(true, "WSL fixture unavailable");
      return;
    }
    await profile(page, "wsl", () => gotoAppWithConnection(page, `wsl://${distro}`), false);
  });

  test("ssh", async ({ page }) => {
    if (!(await checkSshFixture())) {
      results.push(emptyResult("ssh", "SSH docker fixture unavailable"));
      test.skip(true, "SSH docker fixture unavailable");
      return;
    }
    await profile(
      page,
      "ssh",
      () => gotoAppWithConnection(page, "workspace://testuser@beagle-test-ssh"),
      false
    );
  });

  /**
   * `docker://` is a RAW PTY transport — it has no session-server bridge, so it can never
   * produce the session this profile measures. SmHandler says so outright: "Use workspace://
   * (SSH + session server) or wsl:// — ssh:// and docker:// are raw PTY only", and sm:connect
   * rejects it in 9ms with "No bridge manager available for docker connections".
   *
   * This profiled it anyway and waited for a session that cannot arrive, so it consumed its
   * full 180s timeout on every run — one test accounting for 11% of a 26.8-minute suite, and
   * failing while doing it. Skipped explicitly rather than deleted: if docker ever gains a
   * bridge manager, this is where its number belongs.
   */
  test("docker", async ({ page }) => {
    if (!(await checkDockerFixture())) {
      results.push(emptyResult("docker", "Docker PTY fixture unavailable"));
      test.skip(true, "Docker PTY fixture unavailable");
      return;
    }
    results.push(emptyResult("docker", "raw PTY transport — no session-server bridge to profile"));
    test.skip(true, "docker:// is raw PTY only; it has no session bridge to connect through");
  });

  test.afterAll(() => {
    const report = formatReport(results);
    // eslint-disable-next-line no-console
    console.log(report);

    const outPath = resolve(__dirname, "../perf-report.txt");
    mkdirSync(dirname(outPath), { recursive: true });
    writeFileSync(outPath, report, "utf8");

    // The raw JSON is what makes before/after comparisons possible — the text table is
    // for reading, this is for diffing across runs.
    writeFileSync(
      resolve(__dirname, "../perf-report.json"),
      JSON.stringify(results, null, 2),
      "utf8"
    );
  });
});

function emptyResult(transport: string, reason: string): JourneyResult {
  return {
    transport,
    connectMs: NaN,
    echoMs: [],
    commandMs: [],
    skipped: reason,
    connectSnapshot: emptySnapshot(),
    snapshot: emptySnapshot(),
  };
}

function emptySnapshot() {
  return { frontend: [], backend: [], frontendEnabled: false, backendEnabled: false };
}

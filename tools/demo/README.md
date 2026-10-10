# Demo runner

Drives the **real app** in a browser through scripted scenarios and leaves evidence a person can
open: a video and a Playwright trace per scenario, a screenshot per step, a PDF report, and the
same data as JSON. Each scenario demonstrates one behaviour and states, in one sentence, what a
green run proves.

It is not a second test suite. The Playwright specs under `tests/playwright` are the regression
gate; this produces something to *look at* when the question is "show me that it works".

## Run

The servers must already be up — the runner never starts one, and stops with the command to
use if either is down.

```powershell
# once per session (detached, per AGENTS.md § Commands)
Start-Process tman -ArgumentList 'run','--name','backend','--replace','--alias','backend-e2e' -WindowStyle Hidden
Start-Process tman -ArgumentList 'run','--name','frontend','--replace','--alias','frontend'  -WindowStyle Hidden

tman demo --list                                   # ids, requirements, claims (needs no servers)
tman demo --all
tman demo --scenario wrong-tab-command --scenario escape-scoped-viewer
tman demo --all --headed --slowmo 150              # watch it
tman demo --all --out demo-results/review
```

Use the `backend-e2e` flavour: it runs as instance `e2e`, with its own daemon and its own
`sessions.db`, so the demo neither drives nor disturbs an installed app. Restart the frontend
after store edits and run `tman stop-daemon` after daemon changes — a demo against a stale
server proves nothing about the working tree.

| Option | |
|---|---|
| `--scenario <id>` | repeatable, or comma-separated |
| `--all` | every scenario, in `scenarios/index.ts` order |
| `--list` | list and exit |
| `--base-url <url>` | default `http://127.0.0.1:5273` (IPv4 — `localhost` resolves to `::1`) |
| `--out <dir>` | default `demo-results/<timestamp>/` (gitignored) |
| `--headed`, `--slowmo <ms>` | |

Exit code: `0` no scenario failed · `1` at least one failed · `2` usage or preflight error.
`BACKEND_PORT` is honoured (default 5280), as in the E2E fixtures.

## Output

```
demo-results/<timestamp>/
  report.pdf            the thing to hand to someone
  report.html           same content, self-contained (inline CSS, screenshots as data URIs)
  results.json          same data, machine-readable
  <id>.webm             video, 1280x720, captioned
  <id>.mp4              H.264 + faststart — only when `ffmpeg` is on PATH (the report says which)
  <id>.trace.zip        npx playwright show-trace <file>
  steps/<id>-NN.jpg     one per step, taken after the step ran
```

The report's title page carries the date, commit and dirty flag, base URL, the backend's
`/health` and `/health/session-capacity` answers, the daemon instance id (read from `/health`
if it reports one, otherwise from the first backend message that names it), and the
pass/fail/skip counts. Each scenario then has its claim, result, duration, files and a step
table: number, title, note, video timestamp, result, error text, screenshot.

## Writing a scenario

A scenario is a module in `scenarios/` exporting a `Scenario`, registered in
`scenarios/index.ts`:

```ts
import type { Scenario } from '../lib/types';
import { echoMarker, stamp } from './_shared';

export const myScenario: Scenario = {
  id: 'my-scenario',
  title: 'Short human title',
  summary: 'What it does, in a sentence or two.',
  claim: 'What a green run proves — one sentence.',
  requires: ['local'],            // 'local' | 'wsl' | 'ssh' | 'git'
  optional: ['wsl'],              // probed, exposed on demo.env, not required

  async run(demo) {
    const { page, fx, expect } = demo;
    const { command, marker } = echoMarker('hello', stamp());

    await demo.step('Run a command', async () => {
      await demo.openLocal();
      await demo.caption('Running a command.');
      await fx.runCommand(page, command);
      await expect(fx.executionOutput(page).filter({ hasText: marker })).not.toHaveCount(0);
      await demo.pause(1500);
    }, { note: 'Shown under the step in the report.' });
  },
};
```

`demo` gives you:

| | |
|---|---|
| `page`, `context` | the scenario's own page, in its own recorded context |
| `fx` | the E2E fixtures, **imported, not copied** (`waitForSession`, `runCommand`, `addDesktop`, `resetAppState`, `textarea`, `tabs`, …) plus `ACTIVE` and `switchTo` |
| `expect` | Playwright's `expect` |
| `step(title, body, { note? })` | runs the body, screenshots, timestamps against the video, records pass/fail and the error text. A failed step ends the scenario; the runner goes on to the next one |
| `skipStep(title, reason)` | records a step that could not be done here. Never counted as passed |
| `caption(text)` | banner over the page (an injected element outside the app root, `pointer-events: none`, re-applied after reloads, removed at the end) — makes the video self-explanatory |
| `pause(ms)` | a fixed wait **for the viewer**. The only place a fixed wait is allowed |
| `note(text)` | a scenario-level remark in the report: a limit, an injected fault |
| `ws` | messages on the app's backend socket: `mark()`, `waitFor(type \| predicate, { dir, since, timeoutMs })` |
| `env` | what was probed: `env.wsl.available`, `env.wsl.distro`, `env.ssh.uri`, … |
| `onCleanup(fn)` | runs pass or fail, before the context closes |
| `openLocal()`, `openRemote(uri)`, `reloadForRestore()` | fresh session / reload to `/` so restore runs |

Rules the existing scenarios follow:

- **No fixed sleeps to synchronise.** Use the fixtures' waits, `expect(...)` with a timeout,
  `expect.poll`, or — when the DOM has nothing to wait on — `demo.ws.waitFor` (e.g. the reply to
  `sm:clear-history` before reloading). `demo.pause` is for watchability only; deleting every
  `pause` must not change a result.
- **Selectors come from the fixtures and specs.** When none uses the element, read it from the
  Svelte source and cite the file in a comment next to the locator.
- **Markers must mean output.** An execution block's header shows the command as typed, so use
  `echoMarker` (the marker text is assembled by the command and never appears in it) and a
  `stamp()` so a previous run's leftovers cannot match.
- **Assert the absence after the presence.** "It did not appear" only counts once something
  proves the thing that would have made it appear has finished.
- **A remote session is ready when the tab's connection badge renders**, not when the textarea
  says "Enter command" (AGENTS.md). `openRemote` / `fx.addDesktop` wait for it.
- **Say what is faked.** If a failure is injected or a row is seeded, `demo.note` it.

`node tests/playwright/node_modules/typescript/bin/tsc -p tools/demo` type-checks the tool
(the runner itself transpiles without checking).

## How it runs

`scripts/demo.ps1` → `node tools/demo/launch.cjs` → `run.ts`. There is no second install:
`launch.cjs` resolves `@playwright/test`, `typescript` and `ws` from
`tests/playwright/node_modules` and registers a `.ts` loader built on that `typescript`
(`transpileModule`), which is what lets the runner import the CommonJS-style fixtures as they
are. One browser, one fresh context per scenario (`recordVideo` + tracing), scenarios run
serially. Each scenario has a budget (5 min unless it sets `timeoutMs`); a scenario that hangs
is recorded as failed at the step it was in.

Requirements are probed with the fixtures' own checks. A scenario whose `requires` is not met is
reported **SKIPPED with the reason** and never run.

## Honest limits

- **A video shows what happened once.** One run, one machine, one commit and working tree
  (named on the title page). It is evidence that the behaviour *can* be observed, not a
  statistical claim about a timing-dependent bug.
- **Skipped is not passed.** A skipped scenario or step verified nothing; the report says so
  in as many words, and a scenario that records no passed step is failed, not green.
- **A pass is only as strong as the assertions.** Read the step notes: they say what was
  asserted, and the scenario notes say what was injected or not covered. In particular
  `failed-connect-keeps-tab` injects its connect failure at the page's WebSocket — it shows how
  the app treats a failed connect, not a backend failing by itself.
- **It runs whatever is being served.** The commit and dirty flag describe the checkout, not
  the processes: a backend, daemon or Vite graph started before an edit serves the old code.
- **Step timestamps** are measured from page creation, which is when recording starts; they
  are accurate to well under a second, not to the frame.
- **mp4 needs a system `ffmpeg`.** Playwright's bundled ffmpeg only encodes VP8/webm.
- **Scenarios share one backend** (and its E2E-instance database). Each starts by closing
  backend sessions and resetting app state, but a scenario that leaves the backend unhealthy
  fails the ones after it — reported as "backend stopped answering", not as their own failure.

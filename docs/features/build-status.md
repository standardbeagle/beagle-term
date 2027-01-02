# Build status: what is running and what is coming

The status bar carries a **build chip**: the short commit of the build the window runs. It stays plain
unless something is coming, then it takes the accent colour and says what:

- `217f0a2 · update available`, `· updating 40%`, `· restart to update` — the app's own updates;
- `217f0a2 · 3 waiting` — changes a deploy pipeline has merged but not deployed to this machine yet.

Clicking it (or **≡ › Build and updates…**) opens a panel with:

- **Running** — version, commit and commit date; the session server's build too when it differs.
- **Updates** — up to date / downloading / ready on restart, with the act of the moment (Download,
  Restart to update, Check now, or copy the upgrade command on Linux and macOS).
- **Changes waiting** — when a pipeline is set up: each change's title, linked, and why it waits
  ("Waiting for Windows CI (24 queued)", "CI failed — will not deploy until fixed", "Ready — waiting
  for the next deploy").
- **New in this build** — what the running build added over the one before it. For an install that
  updates from releases, a link to the release notes instead.

A **development build** says so, there and in the ≡ menu: "Development build, today 11:20 AM", the date and time of its
commit. It follows `main` by itself, so the app's own updates are off: a public release is never offered to it, whatever its
number. `scripts/push-windows.sh` makes such builds (`BEAGLE_BUILD_CHANNEL=development`, stamped into the window's assembly
only, so the session server's hash stays the same); a public release carries no channel.

It is silent by rule: nothing else is ever raised — no toast, no notice. The one exception is a push that is about to close
the window: the Action bar warns and lets the user delay it ([auto-update](../auto-update.md#a-development-deploy-push)).

## What's new

**≡ › What's new…** opens a dialog with the recent changes of the running build, newest first: **New**, **Fixes**, and
everything else folded under **Other**, each with its pull request number and date. It opens only when asked: no popup
after an update, and no dot. When the build carries no list, or it cannot be loaded, the dialog says so.

The list is `changelog.json`, which the Vite build writes from the git history (at most 200 entries,
`src/changelog-build/changelog-gen.ts`); the phone's "What's new" reads the same file. `lib/utils/changelog.ts` reads and groups
it for both. Nobody writes it by hand: a pull request's title is its entry, so write the title for the people who read it.

## Who decides: the daemon

The local session daemon answers `build.status` (`SessionServer/BuildStatus/`): its own build, and the
deploy status file read and bounded, with its verdicts — `stale` (not rewritten for 6 hours) and
`describesRunning` (whether the file's deployed commit is the running build's; when it is not, the
panel does not show another build's changes as this one's). The GUI backend adds its own build
(`build:status`) and passes the rest through; the page renders. An error is one of a fixed set of
codes (`unreadable`, `too-large`, `invalid`, `unsupported-version`, `daemon-unavailable`); detail goes
to the daemon's log.

The build's commit is the SDK's (`InformationalVersion` = `<version>+<sha>`); the date is the commit's,
stamped by the package scripts (`BEAGLE_COMMIT_DATE`, `Directory.Build.props`). The commit's date and
not the clock's, so a rebuild of one commit stays byte-identical and redeploys no remote host.

## The deploy status file (opt-in)

A typical install has none, and its chip shows only the build and the update state. A pipeline that
deploys to a machine writes `~/.config/beagleterm/deploy-status.json` there (on Windows
`%USERPROFILE%\.config\beagleterm\deploy-status.json`). A named instance's own file in its data
directory wins over it; `BEAGLE_DEPLOY_STATUS_FILE` overrides both.

```json
{
  "version": 1,
  "source": "github:standardbeagle/beagle-term",
  "updatedAt": "2026-12-13T15:00:00Z",
  "summary": "3 change(s) merged since the deployed build; 2 waiting for Windows CI (24 queued)",
  "deployed": {
    "commit": "217f0a234d0605d085356f5441935bf10192a721",
    "changes": [ { "number": 290, "title": "…", "url": "https://github.com/…/pull/290" } ]
  },
  "pending": [
    { "number": 305, "title": "…", "url": "https://github.com/…/pull/305", "commit": "ea1e9f3…",
      "mergedAt": "2026-12-13T15:55:38Z", "state": "waiting-ci", "reason": "Waiting for Windows CI (24 queued)" }
  ]
}
```

`state` is one of `waiting-ci`, `ci-running`, `ci-failed`, `ready`, `deploying`, `waiting` (anything
else reads as `waiting`). The daemon reads at most 256 KB and 100 entries per list, caps every string,
removes control characters, and keeps a link only when it is http(s).

### Writing it

`scripts/deploy-status.sh` builds the file from GitHub with `gh` and `jq`: the pull requests merged
between the deployed commit and `main` (merge and squash commits), each one's CI run (`--ci-workflow`,
default `.NET Tests`) and the number queued, and the pull requests the deployed build added over the
previous one.

```bash
scripts/deploy-status.sh --deployed <sha>             # print it
scripts/deploy-status.sh --deployed <sha> --out FILE  # write it
scripts/deploy-status.sh --push-win <wsl-alias>       # a Windows machine reached as push-windows.sh does:
                                                      # reads the installed build, writes the file there
```

Run it on a schedule as well as after each deploy: a deploy stuck behind CI runs no deploy step, and
saying so is the point.

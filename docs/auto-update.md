# Auto-update

The Windows app updates itself from signed releases. Nothing is applied without the user's say-so.

## How it works

- **Engine:** [Velopack](https://velopack.io) (per-user install in `%LOCALAPPDATA%\BeagleTerm`, no admin).
  `VelopackApp.Build().Run()` is the first line of `Main`; dev builds report *Disabled* and never check.
  A Velopack portable zip carries `Update.exe` and its version, so it counts as installed and updates in place.
- **Source:** the public repo `standardbeagle/beagle-term-releases` (`UpdateTrust.ReleasesRepoUrl`), read with
  Velopack's `GithubSource` (`VelopackUpdateEngine.CreateSource`): it lists the 10 newest releases, prereleases
  included, and merges `releases.<channel>.json` from each one that has it. Each channel reads only its own feed
  file, so including prereleases does not offer a beta to a stable install. The assets come by their browser URLs
  (no token), so `SignedFeedDownloader` still checks each feed's `.sig`. This replaced a fixed base of
  `releases/latest/download/`, which could never serve a beta: GitHub's "latest" is the newest release that is not
  a prerelease. Limit: an install sees only the 10 newest releases, so ten betas in a row hide the stable feed
  until the next stable release. `BEAGLE_UPDATE_URL` still selects a fixed directory (`SimpleWebSource`).
- **Trust:** the feed (`releases.<channel>.json`) is signed with an ECDSA P-256 key
  (`releases.<channel>.json.sig`). `SignedFeedDownloader` refuses an unsigned or mis-signed feed and any
  non-https URL. The feed lists each package's SHA-256, which Velopack checks, so one signature covers the packages.
  The public key is `UpdateTrust.PublicKeySpkiBase64`; the private key is the `BEAGLE_UPDATE_SIGNING_KEY` secret.
  **Losing the private key strands every install** (they can never accept another update): keep an offline backup.
- **Schedule:** one check 45 s after launch, then every 6 h (`UpdateService`). A failed check is quiet and retried.
- **UI:** a status-bar button: *Update to X* (downloads), then *Restart to update*. Programs in local terminals keep running:
  the local session server runs from its own copy of the build (`ServerImage`), so the install directory can be replaced under
  it, and the new app upgrades it live. A server that does run from the install directory (the copy could not be made,
  `BEAGLE_SERVER_IMAGE=off`, or a build from before the copies started it) holds it open and is stopped first, which ends the
  local sessions. The button then says so and asks a second time (`InstallHolders`, `UpdateState.EndsSessions`).
  `installer-smoke.yml` replaces the directory with a run's own package while a program runs.
  The updater does end every program that was started from the install directory. That includes BeagleTerm's own tools in a
  terminal, such as an agent's `bctl mcp` or a waiting `bctl events watch`, and a command wrapped in `bctl` may end with it.
- **When it does not go in:** Windows refuses to replace the directory while a program has a file in it open or a terminal's
  current folder is in it. The updater then starts the old version again, and that one says so (`UpdateAttempt`).

## A development deploy push

`scripts/push-windows.sh` installs a development build and closes the running window for it. Release updates wait for a
click; a push does not, so it warns first. The Action bar shows a countdown and three choices:

- **Update now.**
- **Delay 15 minutes.** It can be pressed again.
- **Wait until I'm done.** Then press Update now.

Without an answer the update goes ahead after 60 seconds. It can be held for 1 hour in all, *Wait until I'm done* included,
because the push has the machine's push lock meanwhile: another push gives up after `BEAGLE_PUSH_LOCK_WAIT` (20 minutes).
A window that does not say within 10 seconds that it shows the warning (an older build) is closed as before, and so is the
install's own second close. Paired devices show nothing.

The push and the window exchange two files in the instance's config folder (`~/.config/beagleterm`, or `instances/<name>`
under it), because the push runs in another Windows session: `update-notice.json`, rewritten every 5 seconds, and
`update-answer.json`. A notice older than 20 seconds has no push behind it, and its warning goes away. A choice names its
notice, and is refused, not kept, while the page has no link to the backend. States: [deploy-update-notice](states/deploy-update-notice.md).

## Remote hosts (WSL / SSH)

Nothing extra. The updated GUI carries the new session-server payloads; the next connect to a host sees a different
payload hash and upgrades the session server live without prompting when nothing on the host would be cut off. By
default, a prompt (`IServerReplacementConfirmer`) appears when work would be cut off or a live upgrade is refused.
Set `BEAGLE_UPGRADE_ASK=always` to require confirmation for every upgrade of a running session server.

## Shipping a release

1. One-time: `pwsh scripts/new-update-key.ps1 -PrivateKeyPath ~/.beagle-release/update-signing.key`; add its contents as the
   `BEAGLE_UPDATE_SIGNING_KEY` secret; create the public repo `standardbeagle/beagle-term-releases`; add a fine-grained
   token (contents: write on that repo) as `RELEASES_REPO_TOKEN`.
2. Tag a commit on `main` whose .NET Tests and Fast Checks are green: `git tag v1.2.0 && git push origin v1.2.0`.
   `vX.Y.Z-beta.N` publishes to the `beta-win` channel (GitHub *prerelease*; point a build at it with `BEAGLE_UPDATE_CHANNEL=beta-win`).
3. `.github/workflows/release.yml` builds, packs (`scripts/release-windows.ps1`), signs and uploads. The same release
   carries the Linux and macOS archives (`scripts/release-unix.sh`: `BeagleTerm-linux-x64.tar.gz`,
   `BeagleTerm-osx-arm64.tar.gz`, `BeagleTerm-osx-x64.tar.gz`; macOS is an unsigned preview), the standalone bctl binaries and
   `install-bctl.sh` (`scripts/release-bctl.sh`), and `SHA256SUMS` over every asset. The builds hold no secrets.
   `installer-smoke.yml` installs the run's own packages on clean hosted Linux, macOS and Windows machines
   (on Windows over the newest published release, a real upgrade); a red smoke test ends the run with nothing
   published. Then the run waits once for the `release` environment's reviewer: the `publish` job signs the update
   feed (`scripts/sign-release-set.ps1`), checks the signature against the key in the app, and uploads the tested
   files. With code signing on (`docs/release/signing.md`) the macOS and Windows builds wait for the reviewer too. After publishing it runs again on the published release. The release
   notes come from `.github/release-notes.md`, which labels macOS a preview; keep it in step with the install guide.

Dry run (no secrets, nothing published): `gh workflow run release.yml --ref <branch> -f version=0.0.0-dryrun`. It builds
and verifies every asset, the Windows installer included, then runs `installer-smoke.yml` against that run's artifacts and rehearses the feed signing with a throwaway key. To
smoke-test a published release again: `gh workflow run installer-smoke.yml -f tag=v1.2.0`.

**macOS** builds and its smoke test need GitHub's hosted runners, which are refused while the repository is private.
A tag pushed while it is private skips the macOS job (and the hosted installer smoke tests) and publishes a prerelease
without macOS archives, saying so at the top of its notes; while it is public, a skipped macOS job fails the release.
The other Linux jobs run on hosted runners too while the repository is public, so a busy build machine does not hold
up a release.

### winget

For a stable tag, the Windows job writes the three winget manifests for `StandardBeagle.BeagleTerm`
(`scripts/winget-manifest.ps1`: installer type `exe`, per-user scope, `--silent`, the Setup.exe URL on the releases
repository and its SHA-256) and uploads them as the run's `winget-manifests-<version>` artifact, laid out as
`manifests/s/StandardBeagle/BeagleTerm/<version>/` exactly as in microsoft/winget-pkgs. When `WINGET_TOKEN` is
set, the `winget` job submits the PR itself. Without `WINGET_TOKEN`, nothing is submitted; to submit by hand:

1. Download the artifact: `gh run download <run-id> -n winget-manifests-<version> -D winget`.
2. Test it on Windows: `winget validate winget/manifests/s/StandardBeagle/BeagleTerm/<version>`, then
   `winget settings --enable LocalManifestFiles` (admin) and
   `winget install --manifest winget/manifests/s/StandardBeagle/BeagleTerm/<version>`.
3. Submit, either with [wingetcreate](https://github.com/microsoft/winget-create):
   `wingetcreate submit --token <PAT with public_repo> winget/manifests/s/StandardBeagle/BeagleTerm/<version>`,
   or by hand: copy the directory into a fork of microsoft/winget-pkgs at the same path and open a pull request titled
   `New package: StandardBeagle.BeagleTerm version <version>` (later releases: `New version: …`).
4. The winget-pkgs validation pipeline installs the package in a sandbox. Its first review can take days.

The release workflow does step 3 itself once the `WINGET_TOKEN` secret is set (its **Submit to winget** step, after
the release is published); without it the step leaves a notice and the manifests stay an artifact. Scoop and Homebrew
are generated and pushed the same way. The one-time setup for all three is in
[release/package-managers.md](release/package-managers.md).

Local dry run: `pwsh scripts/release-windows.ps1 -Version 0.0.1-test -PrivateKeyPath ~/.beagle-release/update-signing.key`
(outputs to `releases/`, gitignored).

## Environment

`BEAGLE_UPDATE=off` disables · `BEAGLE_UPDATE_CHANNEL` selects a channel · `BEAGLE_UPDATE_URL` replaces the releases repository with a fixed feed directory (https, still signed).

## Not done yet

Delta packages (full ~190 MB each time), Authenticode signing and Apple Developer ID signing with notarization (both wired
into the release workflow and waiting only for their secrets: [release/signing.md](release/signing.md)), macOS/Linux
self-update (they ship as archives; re-running `install.sh` upgrades), a macOS `.app` bundle,
and a persistent in-app channel/auto-download preference.

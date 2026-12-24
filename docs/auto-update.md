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
- **UI:** a status-bar button — *Update to X* (downloads) → *Restart to update* (asks twice). The restart ends the
  local session daemon, because it holds the install directory open; that is why it is an explicit act.

## Remote hosts (WSL / SSH)

Nothing extra. The updated GUI carries the new session-server payloads; the next connect to a host sees a different
payload hash and redeploys through the existing replace-the-server flow (`IServerReplacementConfirmer`).

## Shipping a release

1. One-time: `pwsh scripts/new-update-key.ps1 -PrivateKeyPath ~/.beagle-release/update-signing.key`; add its contents as the
   `BEAGLE_UPDATE_SIGNING_KEY` secret; create the public repo `standardbeagle/beagle-term-releases`; add a fine-grained
   token (contents: write on that repo) as `RELEASES_REPO_TOKEN`.
2. Tag a commit on `main` whose .NET Tests and Fast Checks are green: `git tag v1.2.0 && git push origin v1.2.0`.
   `vX.Y.Z-beta.N` publishes to the `beta-win` channel (GitHub *prerelease*; point a build at it with `BEAGLE_UPDATE_CHANNEL=beta-win`).
3. `.github/workflows/release.yml` builds, packs (`scripts/release-windows.ps1`), signs and uploads. The same release
   carries the Linux and macOS archives (`scripts/release-unix.sh`: `BeagleTerm-linux-x64.tar.gz`,
   `BeagleTerm-osx-arm64.tar.gz`, `BeagleTerm-osx-x64.tar.gz`; macOS is an unsigned preview), the standalone bctl binaries and
   `install-bctl.sh` (`scripts/release-bctl.sh`), and `SHA256SUMS` over every asset. The run waits for the
   `release` environment's reviewer three times: the macOS builds, the Windows build, and the `publish` job. Before the
   last one, `installer-smoke.yml` installs the run's own packages on clean hosted Linux, macOS and Windows machines
   (on Windows over the newest published release, a real upgrade); a red smoke test ends the run with nothing
   published. After publishing it runs again on the published release. The release
   notes come from `.github/release-notes.md`, which labels macOS a preview; keep it in step with the install guide.

Dry run (no secrets, nothing published): `gh workflow run release.yml --ref <branch> -f version=0.0.0-dryrun`. It builds
and verifies every asset, the Windows installer included, then runs `installer-smoke.yml` against that run's artifacts. To
smoke-test a published release again: `gh workflow run installer-smoke.yml -f tag=v1.2.0`.

**macOS has not been run yet.** Hosted runners are refused while the repository is private, so neither the macOS
build nor its installer smoke test has ever run. Right after the repository goes public, before the first release tag,
run the dry run above and confirm its `macos` and `smoke` jobs are green. Until then the macOS archives are untested.
A tag pushed while the repository is still private skips the macOS job (and the hosted installer smoke tests) and
publishes a prerelease without macOS archives, saying so at the top of its notes; once public, a skipped macOS job fails
the release again.

### winget

For a stable tag, the Windows job writes the three winget manifests for `StandardBeagle.BeagleTerm`
(`scripts/winget-manifest.ps1`: installer type `exe`, per-user scope, `--silent`, the Setup.exe URL on the releases
repository and its SHA-256) and uploads them as the run's `winget-manifests-<version>` artifact, laid out as
`manifests/s/StandardBeagle/BeagleTerm/<version>/` exactly as in microsoft/winget-pkgs. Nothing is submitted
automatically. To submit:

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

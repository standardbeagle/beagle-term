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
3. `.github/workflows/release.yml` builds, packs (`scripts/release-windows.ps1`), signs and uploads.

Local dry run: `pwsh scripts/release-windows.ps1 -Version 0.0.1-test -PrivateKeyPath ~/.beagle-release/update-signing.key`
(outputs to `releases/`, gitignored).

## Environment

`BEAGLE_UPDATE=off` disables · `BEAGLE_UPDATE_CHANNEL` selects a channel · `BEAGLE_UPDATE_URL` replaces the releases repository with a fixed feed directory (https, still signed).

## Not done yet

Delta packages (full ~190 MB each time), Authenticode signing (SmartScreen warns on first install), macOS/Linux self-update,
and a persistent in-app channel/auto-download preference.

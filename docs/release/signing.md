# Code signing: Windows (Azure Trusted Signing) and macOS (Developer ID + notarization)

The release workflow signs when the repository variable `RELEASE_SIGNING` is `on` and the secrets below are present.
Without the variable the build jobs never enter the `release` environment, so they cannot read a signing secret,
and a release asks for one approval, at the end. With it a tag also asks before the macOS builds and before the
Windows build. An unsigned release still ships, and every job that skipped signing
says so in a `::warning` on the run's summary page.

| | Windows | macOS |
| --- | --- | --- |
| Service | Azure Trusted Signing (the Azure portal may list it under its newer name, Artifact Signing) | Apple Developer Program |
| Cost (check the current price pages) | Basic plan about USD 10 a month, 5,000 signatures | USD 99 a year |
| What gets signed | every `.exe`/`.dll` Velopack packs, the package's PowerShell scripts, `Setup.exe`, `Update.exe`, and `bctl-windows-amd64.exe` | every Mach-O file in `BeagleTerm-osx-*.tar.gz`, hardened runtime + timestamp, then notarized |
| Done by | `scripts/azure-signing.ps1` (signtool + the Trusted Signing dlib), through `vpk pack --signTemplate` in `scripts/release-windows.ps1` | `scripts/sign-macos.sh`, from `scripts/release-unix.sh` |
| Checked by | `release-windows.ps1` (`Setup.exe`, and through `scripts/check-signatures.ps1` every Windows program and script in the package, must be `Valid`); the installer smoke, which also keeps the list as `signatures.tsv` | `sign-macos.sh` (`codesign --verify --strict`, `spctl --assess`); the installer smoke (`codesign --verify --deep --strict`, `spctl` must say *Notarized Developer ID*) |
| Effect | SmartScreen shows the publisher instead of "Unknown publisher"; reputation builds per certificate identity | Gatekeeper opens a browser-downloaded copy without the quarantine workaround |

All secrets go in **standardbeagle/beagle-term > Settings > Environments > `release` > Environment secrets**,
never in repository secrets: the `release` environment waits for a reviewer before any job that reads them
starts, and a dry run never enters it. When the secrets of a platform are in place, switch signing on under
**Settings > Secrets and variables > Actions > Variables**: `RELEASE_SIGNING` = `on`. Any other value, or no such
variable, means off. The update feed's own signature is separate: the `publish` job always makes it.

## Windows: Azure Trusted Signing

You need an Azure subscription you can bill and an organization (or, in the US and Canada, an individual) that
Microsoft can verify.

1. **Register the resource provider.** Azure portal > Subscriptions > your subscription > Resource providers >
   `Microsoft.CodeSigning` > Register.
2. **Create the account.** Portal > Create a resource > search "Trusted Signing Account" (or "Artifact Signing
   Account") > Create. Pick a resource group, a name (this is `AZURE_SIGNING_ACCOUNT`), a region, and the Basic
   SKU. Note the region's endpoint from the account's Overview page, for example
   `https://eus.codesigning.azure.net` for East US (this is `AZURE_SIGNING_ENDPOINT`).
3. **Give yourself the identity verifier role.** On the account: Access control (IAM) > Add role assignment >
   **Trusted Signing Identity Verifier** > your own user.
4. **Validate the identity.** Account > Identity validation > New > **Public** > Organization (or Individual).
   Enter the legal name exactly as registered, the address, a primary and a secondary email on the
   organization's domain, and the business identifier (EIN in the US, or the local equivalent). Microsoft may
   ask for documents. This takes from hours to several business days; the status must read **Completed**
   before the next step. The name validated here is the publisher Windows shows.
5. **Create the certificate profile.** Account > Certificate profiles > Create > **Public Trust** > a name (this is
   `AZURE_SIGNING_PROFILE`) > pick the completed identity validation.
6. **Create the identity CI signs as.** Microsoft Entra ID > App registrations > New registration, name it
   `beagle-term-release-signing`, single tenant. From its Overview note the **Directory (tenant) ID**
   (`AZURE_TENANT_ID`) and **Application (client) ID** (`AZURE_CLIENT_ID`). Certificates & secrets > New client
   secret, 12 or 24 months; copy the **Value** now (`AZURE_CLIENT_SECRET`) and put its expiry in a calendar.
7. **Let it sign with that profile only.** Trusted Signing account > Certificate profiles > your profile > Access
   control (IAM) > Add role assignment > **Trusted Signing Certificate Profile Signer** > the app registration.
8. **Add the six secrets** to the `release` environment:

   | Secret | Value |
   | --- | --- |
   | `AZURE_TENANT_ID` | step 6 |
   | `AZURE_CLIENT_ID` | step 6 |
   | `AZURE_CLIENT_SECRET` | step 6 |
   | `AZURE_SIGNING_ENDPOINT` | step 2, e.g. `https://eus.codesigning.azure.net` |
   | `AZURE_SIGNING_ACCOUNT` | step 2 |
   | `AZURE_SIGNING_PROFILE` | step 5 |

   Setting only some of them fails the release on purpose ("half configured"), rather than shipping unsigned
   by accident.

Trusted Signing certificates live for days and renew themselves; each signature carries a timestamp from
`http://timestamp.acs.microsoft.com`, so it stays valid after its certificate expires. SmartScreen reputation is
earned over downloads; signing removes "Unknown publisher" at once, and the warning itself fades as reputation
accrues.

## macOS: Developer ID and notarization

1. **Enrol** in the Apple Developer Program at <https://developer.apple.com/programs/enroll/> as an organization
   (needs a D-U-N-S number for the company; Apple's lookup is free and can take a few days) or as an individual.
   USD 99 a year. Note the **Team ID** from Membership details (`APPLE_TEAM_ID`, ten characters).
2. **Create the certificate.** On a Mac: Keychain Access > Certificate Assistant > Request a Certificate From a
   Certificate Authority, saved to disk. Then <https://developer.apple.com/account/resources/certificates> > + >
   **Developer ID Application** (G2 Sub-CA) > upload the request > download the certificate and double-click it,
   so it lands in your login keychain with its private key. Only the Account Holder can create this type.
3. **Export it as .p12.** Keychain Access > My Certificates > "Developer ID Application: <name> (<team id>)" >
   right-click > Export > .p12, with a strong password (`APPLE_CERT_PASSWORD`). Then
   `base64 -i DeveloperID.p12 | pbcopy` gives `APPLE_CERT_P12`. Delete the .p12 file afterwards.
4. **Create an app-specific password** for notarization: <https://account.apple.com> > Sign-In and Security >
   App-Specific Passwords > + > name it `beagle-term-notarize` (`APPLE_APP_PASSWORD`). The Apple Account's email
   is `APPLE_ID`. Use an account in the team with at least the Developer role.
5. **Add the five secrets** to the `release` environment: `APPLE_CERT_P12`, `APPLE_CERT_PASSWORD`, `APPLE_ID`,
   `APPLE_TEAM_ID`, `APPLE_APP_PASSWORD`.

The hardened-runtime entitlements are in `packaging/macos/entitlements.plist`: `allow-jit` and
`allow-unsigned-executable-memory` (the .NET JIT), `disable-library-validation` (the runtime loads native
libraries signed by their vendors), and `allow-dyld-environment-variables`.

**What notarization does not cover yet.** The archive is a directory of binaries, not an `.app` bundle or a
disk image, so the notarization ticket cannot be stapled to it: Gatekeeper checks it online the first time a
quarantined copy runs (an offline Mac with a browser-downloaded copy still needs the quarantine cleared). A
signed `.app` in a `.dmg`, stapled, is the follow-up that closes that, and it is also what a Homebrew cask
needs (`docs/release/package-managers.md`).

## Trying it before a tag

A dry run (`gh workflow run release.yml -f version=1.2.0-dryrun.N`) never enters the `release` environment, so
it never signs. To prove the secrets before tagging, run the signing scripts by hand with the same variables
exported: `pwsh scripts/release-windows.ps1 -Version 0.0.1-test -PrivateKeyPath <key>` on Windows, and
`scripts/sign-macos.sh publish/osx-arm64` after `scripts/release-unix.sh 0.0.1-test osx-arm64` on a Mac.

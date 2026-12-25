# Code signing: Windows (Microsoft Artifact Signing) and macOS (Developer ID + notarization)

The release workflow signs when the repository variable `RELEASE_SIGNING` is `on` and the settings below are present.
Without the variable the build jobs never enter the `release` environment, so they cannot read a signing secret,
and a release asks for one approval, at the end. With it a tag also asks before the macOS builds and before the
Windows build. An unsigned release still ships, and every job that skipped signing
says so in a `::warning` on the run's summary page.

| | Windows | macOS |
| --- | --- | --- |
| Service | Microsoft Artifact Signing, an Azure service (formerly Trusted Signing) | Apple Developer Program |
| Cost (check the current price pages) | Basic plan USD 9.99 a month, 5,000 signatures, USD 0.005 for each further one; billed from the day the account is created | USD 99 a year |
| What gets signed | every `.exe`/`.dll` Velopack packs, the package's PowerShell scripts, `Setup.exe`, `Update.exe`, and `bctl-windows-amd64.exe` | every Mach-O file in `BeagleTerm-osx-*.tar.gz`, hardened runtime + timestamp, then notarized |
| Done by | `scripts/azure-signing.ps1` (signtool + the Artifact Signing dlib), through `vpk pack --signTemplate` in `scripts/release-windows.ps1` | `scripts/sign-macos.sh`, from `scripts/release-unix.sh` |
| Checked by | `release-windows.ps1` (`Setup.exe`, and through `scripts/check-signatures.ps1` every Windows program and script in the package, must be `Valid`); the installer smoke, which also keeps the list as `signatures.tsv` | `sign-macos.sh` (`codesign --verify --strict`, `spctl --assess`); the installer smoke (`codesign --verify --deep --strict`, `spctl` must say *Notarized Developer ID*) |
| Effect | SmartScreen shows the publisher instead of "Unknown publisher"; it can still warn until the publisher and the file have a reputation | Gatekeeper opens a browser-downloaded copy without the quarantine workaround |

Apple's secrets go in **standardbeagle/beagle-term > Settings > Environments > `release` > Environment secrets**,
never in repository secrets; Windows needs no secret, only five environment **variables** on the same page. The
`release` environment waits for a reviewer before any job that reads them starts, and a dry run never enters it.
It admits only the branch `main` and tags `v*` (Deployment branches and tags, on the same page): Azure trusts every
job in this environment, so without that limit an approved job from any branch could sign as the company. `gh api
repos/standardbeagle/beagle-term/environments/release/deployment-branch-policies` shows the limit.

When the settings of a platform are in place, switch signing on under **Settings > Secrets and variables > Actions >
Variables**: `RELEASE_SIGNING` = `on`. Any other value, or no such variable, means off. The update feed's own
signature is separate: the `publish` job always makes it.

## Windows: Microsoft Artifact Signing

Checked against Microsoft's [quickstart](https://learn.microsoft.com/en-us/azure/artifact-signing/quickstart) and
[FAQ](https://learn.microsoft.com/en-us/azure/artifact-signing/faq) on 2026-12-24.

You need a **paid** Azure subscription (Microsoft refuses free, trial and sponsored ones for signing) and an
organization that Microsoft can verify. The quickstart lists the countries it accepts, and what an
individual needs instead. Check two rights before paying: to register the provider, create the account and
assign the roles in steps 3 and 7 (**Owner** of the subscription can, and so can Contributor together with User
Access Administrator), and to register applications in Microsoft Entra (step 6).

1. **Register the resource provider.** Azure portal > Subscriptions > your subscription > Settings > Resource
   providers > `Microsoft.CodeSigning` > Register. Wait for the status **Registered**.
2. **Create the account.** Portal > search "Artifact Signing Accounts" > Create. Pick a resource group, a name (3 to
   24 letters and digits, starting with a letter but not with `one`, unique across Azure; this is
   `AZURE_SIGNING_ACCOUNT`), a region, and the Basic pricing. The region decides the endpoint, for example
   `https://eus.codesigning.azure.net` for East US (this is `AZURE_SIGNING_ENDPOINT`). **Billing starts here**, a full
   month at a time and not pro rata, also while the identity validation is still waiting. An account cannot move to
   another resource group, subscription or tenant.
3. **Give yourself the identity verifier role.** On the account: Access control (IAM) > Add role assignment >
   **Artifact Signing Identity Verifier** > your own user. Without it, New Identity stays greyed out.
4. **Validate the identity.** Account > Objects > Identity validations > Organization > New Identity > **Public**.
   This works in the portal only.
   - Enter the legal name and address exactly as registered, the website, and the business identifier the form asks for
     (Microsoft's guide does not say which number that is). The name validated here is the
     publisher Windows shows; it cannot be customized, and a mistake means a new request.
   - The primary and the secondary email must differ and be on the same domain, owned by the organization, and
     accept external email with links. The primary one must be a mailbox a person reads; the representative signs in
     with it. The links sent there expire after seven days, and then a new request is needed (not a new account).
   - First and last name are those of the representative, exactly as on their government ID. When the status says
     **Action Required**, that person proves who they are: Microsoft's partner checks the ID with a
     phone, and the result is shared from Microsoft Authenticator.
   - Microsoft may ask for documents: registration or articles of incorporation with the name and address as
     submitted, or a domain invoice that names the organization, the contact and every domain in the request.
     They must be issued in the last 12 months and, if they expire, be valid for two more. There are three
     attempts to upload them.
   - It takes **1 to 30 business days**, longer if documents are requested, and cannot be sped up. The status must
     read **Completed** before the next step. If Microsoft cannot verify the organization, delete the account so
     that it is not billed further.
5. **Create the certificate profile.** Account > Objects > Certificate profiles > Create > **Public Trust** > a name
   of 5 to 100 characters, starting with a letter (this is `AZURE_SIGNING_PROFILE`) > under Verified CN and O, pick
   the completed identity validation. Leave Program Type on None, and street address and postal code unticked, or they
   are in every signed file.
6. **Create the identity CI signs as.** Microsoft Entra ID > App registrations > New registration, name it
   `beagle-term-release-signing`, single tenant. From its Overview note the **Directory (tenant) ID**
   (`AZURE_TENANT_ID`) and **Application (client) ID** (`AZURE_CLIENT_ID`). Create no client secret: the release job
   signs in with a token from GitHub. Certificates & secrets > Federated credentials > Add credential >
   **Other issuer**:
   - Issuer `https://token.actions.githubusercontent.com`
   - Subject identifier `repo:standardbeagle@17860505/beagle-term@1483071060:environment:release`
   - Audience as it is (`api://AzureADTokenExchange`)

   Not the "GitHub Actions" scenario: this repository uses GitHub's newer
   [subject format with number codes](https://docs.github.com/en/actions/reference/security/oidc#immutable-subject-claims),
   and Azure refuses a subject that does not match exactly. `gh api
   repos/standardbeagle/beagle-term/actions/oidc/customization/sub` shows the prefix in use.
7. **Let it sign.** Artifact Signing account > Access control (IAM) > Add role assignment > **Artifact Signing
   Certificate Profile Signer** > Select members > search for the app registration by name (it may not be in
   the list before you search). This covers every certificate profile of the account, also later ones, so keep this
   account for BeagleTerm. To allow one profile only, assign it at the profile's scope instead of on the account:
   `az role assignment create --role "Artifact Signing Certificate Profile Signer" --assignee <application ID>
   --scope <the profile's resource ID>`.
8. **Add the five variables** to the `release` environment, under Environment variables:

   | Variable | Value |
   | --- | --- |
   | `AZURE_TENANT_ID` | step 6 |
   | `AZURE_CLIENT_ID` | step 6 |
   | `AZURE_SIGNING_ENDPOINT` | step 2, e.g. `https://eus.codesigning.azure.net` |
   | `AZURE_SIGNING_ACCOUNT` | step 2 |
   | `AZURE_SIGNING_PROFILE` | step 5 |

   Setting only some of them fails the release on purpose ("half configured"), rather than shipping unsigned
   by accident.
9. **Prove it.** Actions > **Signing check** > Run workflow (on `main`; it skips itself elsewhere), and approve it.
   It signs a small library and a script, waits until GitHub's first token has run out, signs again, and publishes
   nothing. Then switch signing on.

The certificates live for days and renew themselves; each signature carries a timestamp from
`http://timestamp.acs.microsoft.com`, so it stays valid after its certificate expires. The **identity validation**
expires too: it can be renewed from 60 days before, Microsoft mails a reminder, a renewal can take another
1 to 30 business days, and signing stops if it lapses (then a new validation is needed).

Signing removes "Unknown publisher" at once. The SmartScreen warning fades only as reputation accrues, which
[Microsoft says](https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/smartscreen-reputation) can take
several weeks and hundreds of installs; new versions signed by the same publisher can build on it. An EV
certificate no longer skips the warning.

## macOS: Developer ID and notarization

1. **Enrol** in the Apple Developer Program at <https://developer.apple.com/programs/enroll/> as an organization
   (needs a D-U-N-S number for the company; it is free, takes up to 5 business days, and reaches Apple up to 2 more
   business days later) or as an individual.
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
it never signs. For Windows, run the **Signing check** workflow (step 9), or the release script by hand as a person
who has the signer role: `az login`, set the five variables, then
`pwsh scripts/release-windows.ps1 -Version 0.0.1-test -PrivateKeyPath <key>`. For macOS, export the Apple values and
run `scripts/sign-macos.sh publish/osx-arm64` after `scripts/release-unix.sh 0.0.1-test osx-arm64` on a Mac.

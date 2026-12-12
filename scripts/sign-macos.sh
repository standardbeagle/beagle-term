#!/usr/bin/env bash
# Developer ID sign and notarize a macOS app directory (scripts/release-unix.sh calls it on a Mac).
#
#   scripts/sign-macos.sh <app-dir>
#
# Needs, from the `release` environment's secrets (docs/release/signing.md):
#   APPLE_CERT_P12        the "Developer ID Application" certificate and key, base64 of a .p12
#   APPLE_CERT_PASSWORD   the .p12's password
#   APPLE_ID              the Apple Account that submits for notarization
#   APPLE_TEAM_ID         the 10-character team id
#   APPLE_APP_PASSWORD    an app-specific password for APPLE_ID
#
# Every Mach-O file is signed with the hardened runtime and a secure timestamp, using
# packaging/macos/entitlements.plist (the JIT and executable-memory exceptions .NET needs). The
# directory is then zipped and submitted to Apple's notary service, waiting for the verdict; a
# rejection fails the build and prints Apple's log. A bare directory of binaries cannot be stapled
# (stapling needs a bundle, disk image or installer package), so Gatekeeper confirms the notarization
# online the first time a quarantined copy runs; install.sh's curl download is not quarantined at all.
set -euo pipefail

APP="${1:?usage: $0 <app-dir>}"
REPO_ROOT="$(cd "$(dirname "$0")/.." && pwd)"
ENTITLEMENTS="$REPO_ROOT/packaging/macos/entitlements.plist"
for v in APPLE_CERT_P12 APPLE_CERT_PASSWORD APPLE_ID APPLE_TEAM_ID APPLE_APP_PASSWORD; do
    [ -n "${!v:-}" ] || { echo "ERROR: $v is not set" >&2; exit 2; }
done

work="$(mktemp -d)"
keychain="$work/signing.keychain-db"
kcpass="$(uuidgen)"
cleanup() {
    security delete-keychain "$keychain" >/dev/null 2>&1 || true
    rm -rf "$work"
}
trap cleanup EXIT

echo "==> Importing the Developer ID certificate into a temporary keychain"
printf '%s' "$APPLE_CERT_P12" | base64 --decode > "$work/cert.p12"
security create-keychain -p "$kcpass" "$keychain"
security set-keychain-settings -lut 21600 "$keychain"
security unlock-keychain -p "$kcpass" "$keychain"
security import "$work/cert.p12" -k "$keychain" -P "$APPLE_CERT_PASSWORD" -T /usr/bin/codesign >/dev/null
security set-key-partition-list -S apple-tool:,apple: -s -k "$kcpass" "$keychain" >/dev/null
# The temporary keychain first in the search list, so codesign finds the identity.
security list-keychains -d user -s "$keychain" $(security list-keychains -d user | tr -d '"')
identity="$(security find-identity -v -p codesigning "$keychain" | awk -F'"' '/Developer ID Application/ { print $2; exit }')"
[ -n "$identity" ] || { echo "ERROR: no 'Developer ID Application' identity in APPLE_CERT_P12" >&2; exit 1; }
echo "  identity: $identity"

echo "==> Signing every Mach-O file (hardened runtime, timestamp)"
count=0
# Deepest first: a library is signed before anything that loads it.
while IFS= read -r f; do
    if file -b "$f" | grep -q 'Mach-O'; then
        codesign --force --timestamp --options runtime --entitlements "$ENTITLEMENTS" \
            --keychain "$keychain" --sign "$identity" "$f"
        count=$((count + 1))
    fi
done < <(find "$APP" -type f | awk '{ print gsub("/", "/") "\t" $0 }' | sort -rn | cut -f2-)
echo "  signed $count files"

echo "==> Verifying"
fails=0
while IFS= read -r -d '' f; do
    if file -b "$f" | grep -q 'Mach-O'; then
        codesign --verify --strict "$f" || { echo "  NOT VALID: ${f#"$APP"/}"; fails=1; }
    fi
done < <(find "$APP" -type f -print0)
[ "$fails" = 0 ] || { echo "ERROR: signatures do not verify" >&2; exit 1; }

echo "==> Notarizing (this waits for Apple's verdict)"
zip="$work/notarize.zip"
ditto -c -k --keepParent "$APP" "$zip"
out="$(xcrun notarytool submit "$zip" --apple-id "$APPLE_ID" --team-id "$APPLE_TEAM_ID" \
    --password "$APPLE_APP_PASSWORD" --wait --timeout 60m --output-format json)" || true
echo "$out"
id="$(printf '%s' "$out" | sed -n 's/.*"id"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' | head -n 1)"
status="$(printf '%s' "$out" | sed -n 's/.*"status"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' | head -n 1)"
if [ "$status" != Accepted ]; then
    [ -n "$id" ] && xcrun notarytool log "$id" --apple-id "$APPLE_ID" --team-id "$APPLE_TEAM_ID" --password "$APPLE_APP_PASSWORD" || true
    echo "ERROR: notarization status '$status'" >&2
    exit 1
fi
echo "==> Notarized (submission $id)"
spctl --assess --type execute -vv "$APP/BeagleTerm" || { echo "ERROR: Gatekeeper does not accept the signed app" >&2; exit 1; }

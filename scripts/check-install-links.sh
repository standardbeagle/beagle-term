#!/usr/bin/env bash
# The install links in the docs, in one place: which release they name, and whether they answer.
#
#   scripts/check-install-links.sh             list every release link; fail on a releases/latest
#                                              download link or one naming another tag (offline)
#   scripts/check-install-links.sh --online    also fetch each link and fail on anything but 200
#   scripts/check-install-links.sh --bump <tag>  rewrite RELEASE_TAG here and in every doc below
#
# RELEASE_TAG is the one place the docs' version is set. Bump it with --bump, never by hand in the
# docs: the check then fails on any link the bump missed.
#
# TODO(first stable release): GitHub's releases/latest skips prereleases, which is why the links
# name a tag (it answered 404 while every release was a beta). At the first stable release, point
# the links in FILES at releases/latest/download/ (the Windows assets lose their "beta-" prefix:
# BeagleTerm-win-Setup.exe), drop the "Links name the beta for now" notes, and make this check fail
# on a tag link instead of a latest one.
set -euo pipefail

RELEASE_TAG="v1.2.0-beta.4"
REPO="https://github.com/standardbeagle/beagle-term-releases/releases"
root="$(cd "$(dirname "$0")/.." && pwd)"
FILES=(
    README.md
    docs/getting-started/installation.md
    site/src/content/docs/guide/install.md
    site/src/content/docs/download.md
    scripts/install-bctl.sh
    scripts/install.sh
    scripts/install.ps1
)

if [ "${1:-}" = --bump ]; then
    new="${2:?usage: $0 --bump <tag>}"
    case "$new" in v[0-9]*) ;; *) echo "tag must look like v1.2.3 or v1.2.3-beta.N" >&2; exit 2 ;; esac
    for f in "${FILES[@]}" scripts/check-install-links.sh; do
        # "since <tag>" and "starting with <tag>" are history: they keep the release they name.
        sed -E -i.bak "/([Ss]ince|[Ss]tarting with) ${RELEASE_TAG//./\\.}/!s/${RELEASE_TAG//./\\.}/$new/g" "$root/$f" && rm -f "$root/$f.bak"
    done
    echo "bumped $RELEASE_TAG -> $new in ${#FILES[@]} docs and this script; run it again to check"
    exit 0
fi
online=false; [ "${1:-}" = --online ] && online=true

bad=0
links=()
for f in "${FILES[@]}"; do
    [ -f "$root/$f" ] || { echo "MISSING FILE $f"; bad=1; continue; }
    while IFS= read -r url; do
        [ "$url" = "$REPO/download/" ] || links+=("$url")
        case "$url" in
            "$REPO"/latest/download/*)
                echo "LATEST  $f: $url  (404 while every release is a prerelease)"; bad=1 ;;
            "$REPO"/download/)
                echo "ok      $f: $url\$TAG...  (the tag is the reader's to fill in)"; continue ;;
            "$REPO"/download/"$RELEASE_TAG"/*|"$REPO"/tag/"$RELEASE_TAG") echo "ok      $f: $url" ;;
            "$REPO"/download/v*|"$REPO"/tag/v*)
                echo "OTHER   $f: $url  (expected tag $RELEASE_TAG)"; bad=1 ;;
            *) echo "ok      $f: $url" ;;
        esac
    done < <(grep -oE "$REPO(/[A-Za-z0-9._/-]*)?" "$root/$f" | sed 's/[.)]*$//' | sort -u)
done

if $online; then
    echo
    mapfile -t uniq < <(printf '%s\n' "${links[@]}" | sort -u)
    for url in "${uniq[@]}"; do
        case "$url" in */download/*) ;; */releases|*/tag/*) ;; *) continue ;; esac
        code="$(curl -sS -o /dev/null -L -r 0-0 -w '%{http_code}' "$url" || echo 000)"
        case "$code" in 200|206) echo "$code     $url" ;; *) echo "$code     $url  FAILED"; bad=1 ;; esac
    done
fi

[ "$bad" = 0 ] && echo "install links: all name $RELEASE_TAG" || { echo "install links: FAILED"; exit 1; }

#!/usr/bin/env bash
# Commit one generated package manifest into a tap/bucket repository, from the release workflow.
#
#   TOKEN=<pat> scripts/push-package-manifest.sh <owner/repo> <local-file> <path-in-repo> <commit-message> <secret-name>
#
# TOKEN is a fine-grained PAT with contents:write on <owner/repo> only. Without it (the secret is not set)
# this prints a notice naming <secret-name> and exits 0: a release never fails because a package manager is
# not set up yet. A repository that does not exist is the same notice. Nothing else is ever pushed.
set -euo pipefail

repo="${1:?owner/repo}"; file="${2:?local file}"; dest="${3:?path in repo}"; msg="${4:?commit message}"; secret="${5:?secret name}"

if [ -z "${TOKEN:-}" ]; then
    echo "::notice title=$repo::$secret is not set: $dest was not published (it is in this run's package-manifests artifact; see docs/release/package-managers.md)."
    exit 0
fi
[ -f "$file" ] || { echo "::error::no $file" >&2; exit 1; }

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
url="https://x-access-token:${TOKEN}@github.com/$repo.git"
if ! git clone --quiet --depth 1 "$url" "$work/repo" 2>/dev/null; then
    echo "::notice title=$repo::$repo cannot be cloned with $secret (does the repository exist yet?): $dest was not published."
    exit 0
fi
mkdir -p "$work/repo/$(dirname "$dest")"
cp -f "$file" "$work/repo/$dest"
cd "$work/repo"
git add -- "$dest"
if git diff --cached --quiet; then
    echo "$repo: $dest is already current"
    exit 0
fi
git -c user.name="BeagleTerm release" -c user.email="releases@users.noreply.github.com" commit --quiet -m "$msg"
git push --quiet origin HEAD
echo "$repo: pushed $dest ($msg)"

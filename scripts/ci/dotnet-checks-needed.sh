#!/usr/bin/env bash
# Does a pull request need the .NET suite? Prints GITHUB_OUTPUT lines:
#   relevant=true|false  the Windows .NET job (dotnet-tests.yml `test`) has something to check
#   scan=true|false      only the tree-scanning tests have (Linux `test-scanners`; meaningful when relevant=false)
#   reason=...
# The workflow checks this file and dotnet-suite-reads.txt out from the BASE commit, so a pull request cannot
# loosen the rule for itself.
#
# The suite's inputs are the .NET sources and everything around them (src/, tests/, third_party/XTerm.NET/,
# scripts/, tools/lint/, the repo's build files). Two trees under them are not .NET: the frontend
# (src/BeagleTerm.Frontend/) and the E2E specs (tests/playwright/). A change there runs the Windows job only if
# a test reads that path (`read` lines in dotnet-suite-reads.txt); otherwise it runs only the tests that scan
# those trees as text (`scan` lines), on Linux. Paths are matched by prefix: the old rule's case patterns
# (`src/*`) matched across `/`, so every frontend or spec change ran the whole Windows suite.
#
# Errs toward running: an API error, 3000+ files, or a missing list answers relevant=true.
#
# Usage: GH_TOKEN=... dotnet-checks-needed.sh <owner/repo> <pr-number>
set -uo pipefail

repo=${1:?repo}
pr=${2:?pr}
here=$(cd "$(dirname "$0")" && pwd)
list="$here/dotnet-suite-reads.txt"

answer() { printf 'relevant=%s\nscan=%s\nreason=%s\n' "$1" "$2" "$3"; exit 0; }

[ -f "$list" ] || answer true false "no dotnet-suite-reads.txt beside the rule"
reads=$(awk '$1 == "read" { print $2 }' "$list")

rows=$(gh api --paginate "repos/$repo/pulls/$pr/files" \
  --jq '.[] | [.filename, (.previous_filename // "-")] | @tsv') \
  || answer true false "could not list the pull request's files"
count=$(printf '%s\n' "$rows" | grep -c .)
[ "$count" -ge 3000 ] && answer true false "3000+ files: the list may be truncated"

# 0: not an input. 1: an input of the Windows job (prints why). 2: under a non-.NET tree, read by no test.
classify() {
  local f=$1 r
  case "$f" in
    src/BeagleTerm.Frontend/*|tests/playwright/*)
      while IFS= read -r r; do
        [ -n "$r" ] || continue
        case "$r" in
          */) [ "${f#"$r"}" != "$f" ] && { echo "read by a test: $f"; return 1; } ;;
          *) [ "$f" = "$r" ] && { echo "read by a test: $f"; return 1; } ;;
        esac
      done <<< "$reads"
      return 2 ;;
  esac
  case "$f" in
    src/*|tests/*|third_party/XTerm.NET/*|scripts/*|tools/lint/*) echo "input: $f"; return 1 ;;
    Directory.Build.props|Directory.Build.targets|Directory.Packages.props|global.json|nuget.config|.tman.kdl) echo "input: $f"; return 1 ;;
    .github/workflows/dotnet-tests.yml) echo "input: $f"; return 1 ;;
  esac
  return 0
}

scan=false
while IFS=$'\t' read -r file old; do
  [ -n "$file" ] || continue
  for f in "$file" "$old"; do
    [ "$f" = "-" ] && continue
    why=$(classify "$f"); rc=$?
    [ $rc -eq 1 ] && answer true true "$why"
    [ $rc -eq 2 ] && scan=true
  done
done <<< "$rows"

if [ "$scan" = true ]; then
  answer false true "only frontend/E2E files no test reads: the tree scans run on Linux"
fi
answer false false "touches nothing the .NET suite checks"

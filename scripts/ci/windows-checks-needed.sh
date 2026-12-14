#!/usr/bin/env bash
# Does a pull request change Windows-specific code? Prints `windows=true|false` and `reason=...`
# (GITHUB_OUTPUT lines). The self-hosted Windows runners are also the E2E boxes, so the Windows
# CI jobs (dotnet-tests.yml `test`, e2e.yml `smoke (windows-latest)`) run on a pull request only
# when it is labelled `merge-ready` or when this says it touches Windows-specific code. The
# workflows check this file out from the BASE commit, so a pull request cannot loosen the rule
# for itself; a change to it is Windows-specific (scripts/ci/*), as is a change to any workflow.
#
# Errs toward running: any doubt (an API error, 3000+ files, a code file whose diff GitHub will
# not show because it is too large) answers true. Lockfiles are judged by path only; their text
# names every platform's native packages, and prose (*.md) is not code.
#
# Rule, either of:
#   path (case-insensitive): *windows* *win32* *conpty* *pseudoconsole* *.ps1 *.psm1 *.psd1
#     *hiddenconsole* *localsessionbridge* *photino* *webview* *apphost* *velopack*
#     *nativesignals* *wix* *.wxs *.wxi *msix* *appx* *.exe *.dll installers/win* packaging/win*
#     .github/workflows/* .github/actions/* scripts/ci/*  (a rename's old path counts too)
#   diff text (added, removed or context lines of the hunks):
#     OperatingSystem.IsWindows  #if WINDOWS  SupportedOSPlatform("windows")  OSPlatform.Windows
#     win-x64  net*-windows  ConPty  PseudoConsole  WebView2  kernel32 user32 advapi32 ntdll
#
# Before the rule: a pull request from a fork always runs them (on GitHub-hosted Windows, never
# a self-hosted runner), and so does one labelled merge-ready.
#
# Usage: GH_TOKEN=... [FORK=true] [MERGE_READY=true] windows-checks-needed.sh <owner/repo> <pr-number>
set -uo pipefail

repo=${1:?repo}
pr=${2:?pr}

answer() { printf 'windows=%s\nreason=%s\n' "$1" "$2"; exit 0; }

[ "${FORK:-}" = true ] && answer true "pull request from a fork: GitHub-hosted Windows"
[ "${MERGE_READY:-}" = true ] && answer true "labelled merge-ready"

rows=$(gh api --paginate "repos/$repo/pulls/$pr/files" \
  --jq '.[] | [.filename, (.previous_filename // "-"), (if .patch == null then "-" else (.patch | @base64) end)] | @tsv') \
  || answer true "could not list the pull request's files"
count=$(printf '%s\n' "$rows" | grep -c .)
[ "$count" -ge 3000 ] && answer true "3000+ files: the list may be truncated"

path_rule() {
  shopt -s nocasematch
  case "$1" in
    *windows*|*win32*|*conpty*|*pseudoconsole*|*.ps1|*.psm1|*.psd1) return 0 ;;
    *hiddenconsole*|*localsessionbridge*|*photino*|*webview*|*apphost*|*velopack*|*nativesignals*) return 0 ;;
    *wix*|*.wxs|*.wxi|*msix*|*appx*|*.exe|*.dll|installers/win*|packaging/win*) return 0 ;;
    .github/workflows/*|.github/actions/*|scripts/ci/*) return 0 ;;
  esac
  return 1
}

content_rule='OperatingSystem\.IsWindows|#if[[:space:]]+WINDOWS|SupportedOSPlatform\("windows|OSPlatform\.Windows|win-x64|net[0-9.]+-windows|ConPty|PseudoConsole|WebView2|kernel32|user32|advapi32|ntdll'

while IFS=$'\t' read -r file old patch; do
  [ -n "$file" ] || continue
  path_rule "$file" && answer true "path: $file"
  [ "$old" != "-" ] && path_rule "$old" && answer true "path: $old (renamed to $file)"
  if [ "$patch" = "-" ]; then
    case "$file" in
      *.cs|*.csproj|*.props|*.targets|*.go|*.sh|*.ts|*.js|*.mjs|*.svelte|*.json|*.yml|*.yaml|*.kdl|*.xml)
        answer true "no diff text for $file (too large to show)" ;;
    esac
    continue
  fi
  # A lockfile names every platform's native packages (@esbuild/win32-x64 ...): not Windows code.
  # Prose about Windows is not Windows code either.
  case "$file" in *.lock|*-lock.yaml|*lock.json|*.md|*.mdx) continue ;; esac
  text=$(printf '%s' "$patch" | base64 -d 2>/dev/null) || answer true "could not read the diff of $file"
  if grep -qiE "$content_rule" <<< "$text"; then
    answer true "diff text: $file"
  fi
done <<< "$rows"

answer false "no Windows-specific path or diff text in $count file(s)"

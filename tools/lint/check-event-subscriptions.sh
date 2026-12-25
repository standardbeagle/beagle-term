#!/usr/bin/env bash
# check-event-subscriptions.sh
#
# Lint that flags bare C# event subscriptions (`X.SomeEvent += handler`) on
# singleton/long-lived objects which are prone to leak listeners across GUI
# reconnects. See .claude/rules/event-subscriptions.md for the rule.
#
# Rules:
#   1. Subscriptions inside an `EventSubscriptionTracker.Track(...)` callsite
#      are fine. Those lines have `() =>` BEFORE the `+=`
#      (`() => X.Event += h`), so the filter excludes `() =>.*+=` — NOT any line
#      containing `() =>`. A bare `X.Event += () => Refresh()` (handler lambda,
#      `+=` before `() =>`) is therefore still inspected, not skipped.
#   2. Subscriptions listed in event-subscription-allowlist.txt are exempt. Each
#      entry is keyed on `<relative-path>::<normalized-subscription-text>`, NOT a
#      line number — line numbers drift on unrelated edits and cause false CI
#      failures / silent misses. The normalized subscription text is stable.
#      An entry that matches no callsite is STALE and fails the lint too: the
#      list only shrinks. The `# max-entries: N` line in the list is its ceiling:
#      more entries fail, and so do fewer until N is lowered to match.
#   3. Only src/** is scanned — tests/** is out of scope.
#
# Exit code:
#   0 = no new unguarded subscriptions
#   1 = unguarded subscriptions found outside the allowlist, stale allowlist entries,
#       or an entry count that differs from the list's max-entries
#   2 = usage / environment error
#
# Usage: ./tools/lint/check-event-subscriptions.sh [--inventory | --keys]
#   --inventory  Print every matching callsite (readable, ignores allowlist), exit 0.
#   --keys       Print the deterministic de-duplicated allowlist keys, exit 0.
#                Use to regenerate / diff the allowlist.
#
# Dependencies: GNU grep. Prefers `rg` if present. In CI, run on Linux
# (GitHub Actions ubuntu-latest); the Windows dev loop should use
# `bash tools/lint/check-event-subscriptions.sh` from a proper Git-Bash/WSL
# shell, not the PS `bash` shim.

set -u

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"
ALLOWLIST="$SCRIPT_DIR/event-subscription-allowlist.txt"

cd "$REPO_ROOT" || exit 2

MODE=${1:-check}

# Match `.Event += handler`, `.Event += async ...`, AND `.Event += (` lambda
# subscriptions. The trailing class includes `(` so bare param-lambda subscriptions
# (`+= (_, e) =>`) are caught; tracker wrappers are still excluded by the `() =>` filter.
# The member name must start with a LETTER: a `_`-prefixed member is a private field by this
# codebase's convention (events are PascalCase, and no event in src/ is named `_x`), so
# `other._dropped += _dropped` is arithmetic on a counter, not a subscription. Keep this in
# step with the .ps1 pattern.
PATTERN='\.[A-Za-z][A-Za-z0-9_]*[[:space:]]*\+=[[:space:]]*[A-Za-z_(]'

TMP=$(mktemp 2>/dev/null || echo "/tmp/event-subscription-lint.$$")
trap 'rm -f "$TMP"' EXIT
: > "$TMP"

# Raw callsites as `path:line:sourcetext`. Skip tracker wrappers (`() =>` before `+=`).
if command -v rg >/dev/null 2>&1; then
  rg -n --no-heading --type=cs "$PATTERN" src 2>/dev/null \
    | grep -vE '\(\) =>.*\+=' \
    > "$TMP" || true
else
  # Portable fallback: grep -r with --include (works on GNU grep).
  grep -rn --include='*.cs' -E "$PATTERN" src 2>/dev/null \
    | grep -vE '\(\) =>.*\+=' \
    > "$TMP" || true
fi

# Build the stable key for a raw `path:line:sourcetext` record:
#   <relpath>::<normalized-subscription-text>
# where the path is slash-normalized and the text is trimmed + whitespace-collapsed.
# Emitted via stdout by the caller; keeps .sh and .ps1 key schemes identical.
compute_key() {
  local raw="$1" path rest text norm
  path=${raw%%:*}          # path
  rest=${raw#*:}           # line:text
  # drop the line number (text itself may contain colons, so only strip one field)
  text=${rest#*:}          # sourcetext
  path=${path//\\//}       # slash-normalize path only (not code text)
  # trim + collapse internal whitespace
  norm=$(printf '%s' "$text" | sed -E 's/^[[:space:]]+//; s/[[:space:]]+$//; s/[[:space:]]+/ /g')
  printf '%s::%s' "$path" "$norm"
}

if [ "$MODE" = "--inventory" ]; then
  TOTAL=0
  while IFS= read -r line; do
    [ -z "$line" ] && continue
    TOTAL=$((TOTAL+1))
    # readable form: slash-normalized path:line:trimmed-text
    path=${line%%:*}; rest=${line#*:}; lineno=${rest%%:*}; text=${rest#*:}
    path=${path//\\//}
    text=$(printf '%s' "$text" | sed -E 's/^[[:space:]]+//')
    echo "$path:$lineno:$text"
  done < "$TMP"
  echo ""
  echo "Total callsites: $TOTAL"
  exit 0
fi

if [ "$MODE" = "--keys" ]; then
  # Ordinal (byte-order) sort via LC_ALL=C so the output is identical to the
  # .ps1 `-Keys` mode (which sorts with StringComparer.Ordinal).
  while IFS= read -r line; do
    [ -z "$line" ] && continue
    compute_key "$line"
    echo ""
  done < "$TMP" | grep -v '^$' | LC_ALL=C sort -u
  exit 0
fi

# Allowlist key = everything before the first `  #` (two-space + hash) rationale
# delimiter, trimmed. Normalized keys never contain a literal `  #`.
ALLOWED_KEYS=""
if [ -f "$ALLOWLIST" ]; then
  ALLOWED_KEYS=$(grep -v '^[[:space:]]*#' "$ALLOWLIST" | grep -v '^[[:space:]]*$' \
    | sed -E 's/  #.*$//; s/[[:space:]]+$//' || true)
fi

VIOLATIONS=""
LIVE_KEYS=""
TOTAL=0
declare -A SEEN_VIOLATION=()
while IFS= read -r line; do
  [ -z "$line" ] && continue
  TOTAL=$((TOTAL+1))
  key=$(compute_key "$line")
  LIVE_KEYS="$LIVE_KEYS$key"$'\n'
  if ! printf '%s\n' "$ALLOWED_KEYS" | grep -Fxq -- "$key"; then
    if [ -z "${SEEN_VIOLATION[$key]:-}" ]; then
      SEEN_VIOLATION[$key]=1
      # report a readable form
      path=${line%%:*}; rest=${line#*:}; lineno=${rest%%:*}; text=${rest#*:}
      path=${path//\\//}
      text=$(printf '%s' "$text" | sed -E 's/^[[:space:]]+//')
      VIOLATIONS="$VIOLATIONS$path:$lineno:$text"$'\n'
    fi
  fi
done < "$TMP"

# An entry that matches no callsite is stale: the code it excused was fixed, moved or renamed.
# Left in place it only grows the list and can silently excuse a NEW subscription that happens
# to reuse the text. The list may only shrink, so a stale entry fails like a violation (the
# test-hygiene allowlist works the same way).
STALE=""
while IFS= read -r allowed; do
  [ -z "$allowed" ] && continue
  if ! printf '%s' "$LIVE_KEYS" | grep -Fxq -- "$allowed"; then
    STALE="$STALE$allowed"$'\n'
  fi
done <<< "$ALLOWED_KEYS"

FAILED=0
if [ -n "${VIOLATIONS//[[:space:]]/}" ]; then
  echo "ERROR: Unguarded event subscriptions found outside allowlist."
  echo "       A publisher that outlives its subscriber keeps it: after each reconnect the"
  echo "       event is handled once more, and the old listener is never freed."
  echo "       Wrap them with EventSubscriptionTracker.Track(subscribe, unsubscribe)."
  echo "       An entry whose text you changed is updated in place in"
  echo "       tools/lint/event-subscription-allowlist.txt; the list does not grow."
  echo ""
  echo "$VIOLATIONS"
  FAILED=1
fi

if [ -n "${STALE//[[:space:]]/}" ]; then
  echo "ERROR: Stale allowlist entries match no callsite. Delete them from"
  echo "       tools/lint/event-subscription-allowlist.txt:"
  echo ""
  echo "$STALE"
  FAILED=1
fi

ENTRIES=$(printf '%s\n' "$ALLOWED_KEYS" | grep -c .)
MAX_ENTRIES=$(sed -nE 's/^# max-entries: ([0-9]{1,6})[[:space:]]*$/\1/p' "$ALLOWLIST" 2>/dev/null)
case "$MAX_ENTRIES" in
  ''|*[!0-9]*)
    echo "ERROR: tools/lint/event-subscription-allowlist.txt needs exactly one '# max-entries: N' line."
    FAILED=1 ;;
  *)
    if [ "$ENTRIES" -gt "$MAX_ENTRIES" ]; then
      echo "ERROR: The allowlist holds $ENTRIES entries and may hold $MAX_ENTRIES. It only shrinks:"
      echo "       wrap the new subscription with EventSubscriptionTracker.Track(subscribe, unsubscribe)."
      FAILED=1
    elif [ "$ENTRIES" -lt "$MAX_ENTRIES" ]; then
      echo "ERROR: The allowlist shrank to $ENTRIES entries. Lower its max-entries line from $MAX_ENTRIES to $ENTRIES."
      FAILED=1
    fi ;;
esac

[ "$FAILED" -eq 0 ] || exit 1

echo "OK: all $TOTAL event subscription callsites are either tracker-guarded or allowlisted."
exit 0

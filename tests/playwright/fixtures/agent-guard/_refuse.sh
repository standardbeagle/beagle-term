#!/bin/sh
# E2E: a browser test never starts a real agent CLI (AgentStandIns). Each guarded name has a stub here
# that runs this, second on the backend's PATH after ../agent-shims, so a bare `codex` typed in a shell
# stops here instead of reaching the one installed on the machine. Same words as AgentStandIns.MessageFor.
message="E2E: '$1' has no stand-in here, and a browser test never starts a real agent CLI. Add one to tests/playwright/fixtures/agent-shims, or opt in by name with BEAGLE_E2E_REAL_AGENTS=$1."
printf '%s\n' "$message" >&2
if [ -n "$BEAGLE_E2E_AGENT_REFUSALS" ]; then
  mkdir -p "$(dirname -- "$BEAGLE_E2E_AGENT_REFUSALS")"
  printf '%s\t%s\t%s\n' "$(date -u +%Y-%m-%dT%H:%M:%SZ)" "$1" "$message" >> "$BEAGLE_E2E_AGENT_REFUSALS"
fi
exit 127

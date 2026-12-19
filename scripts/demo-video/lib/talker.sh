#!/usr/bin/env bash
# A scripted stand-in agent that talks to the user through BeagleTerm instead of its terminal:
# a question in the notice queue, an interview page, a plan to approve, a live table and chart, and
# a teammate in a pane it messages and reads. Every call is a real `beaglectl` call from inside a
# BeagleTerm terminal (its identity is the terminal's BEAGLE_PROCESS_TOKEN); only the "thinking" is
# canned. Installed in the demo stack as `release-agent`.
set -u
# A tile opens in the home directory; the demo's work happens in its project (one repository, one
# project in the dock and the project view). A terminal already inside a repository stays there.
git rev-parse --git-dir >/dev/null 2>&1 || cd "$HOME/beagle-demo" 2>/dev/null || true
dim=$'\e[2m'; bold=$'\e[1m'; orange=$'\e[38;5;208m'; green=$'\e[32m'; cyan=$'\e[36m'; off=$'\e[0m'
say() { printf '%s⏺%s %s\n' "$cyan" "$off" "$1"; }
run() { printf '  %s$ %s%s\n' "$dim" "$*" "$off"; }
got() { printf '  %s⎿  %s%s\n' "$green" "$1" "$off"; }
pause() { sleep "${1:-1.2}"; }
h() { printf '%s' "${2:-"{}"}" | beaglectl activity hook "$1" >/dev/null 2>&1; }

printf '%s✻%s %sRelease agent%s %s· a scripted stand-in, no model%s\n\n' "$orange" "$off" "$bold" "$off" "$dim" "$off"
h session-start '{"source":"startup"}'; h user-prompt-submit

# 1. A question with options, answered in place in the window.
say "Before I roll out 0.3.0 I need one decision from you."
run "beaglectl notice post --title 'Which region goes first?' --option eu=… --option us=… --option ap=…"
id=$(beaglectl notice post --title "Which region goes first?" \
  --summary "The 0.3.0 rollout goes one region at a time." \
  --body $'Traffic is lowest in **EU West** right now, so a bad deploy there hurts the fewest people.\n\nPick where the canary starts.' \
  --option "eu=EU West:lowest traffic now" --option "us=US East:most users, best monitoring" --option "ap=AP South" \
  --recommend eu)
region=$(beaglectl notice wait "$id" --timeout 10m | head -1)
got "You chose: ${region:-none}"
pause

# 2. An interview round: several decisions at once, with my recommendation on each.
say "A few more choices, as one page."
run "beaglectl interview ask rollout --questions -"
answers=$(beaglectl interview ask rollout --title "Rollout details" --wait 600 --questions - <<'JSON'
[
  {"id": "pace", "title": "How fast should the rollout go?", "recommended": "slow", "options": [
    {"id": "slow", "label": "10% → 50% → 100% over a day"},
    {"id": "fast", "label": "All at once"}]},
  {"id": "flag", "title": "Ship the new retry policy behind a flag?", "kind": "confirm", "recommended": "yes"},
  {"id": "notify", "title": "Who hears about it?", "kind": "multi", "recommended": ["oncall"], "options": [
    {"id": "oncall", "label": "On-call"}, {"id": "support", "label": "Support"}, {"id": "all", "label": "Everyone"}]}
]
JSON
)
# The reply carries the answers with their labels resolved, one line each in `text`.
while IFS= read -r line; do [ -n "$line" ] && got "$line"; done < <(python3 -c 'import json,sys; print(json.loads(sys.argv[1]).get("text") or "answered")' "$answers" 2>/dev/null || echo answered)
beaglectl interview done --id rollout "Got it — writing the plan." >/dev/null 2>&1
pause

# 3. A plan to approve.
say "Here's the plan. I'll wait for your go."
run "beaglectl surface ask plan - --title 'Approve the rollout plan'"
verdict=$(beaglectl surface ask plan --title "Approve the rollout plan" --wait 600 - <<EOF2
### Roll out 0.3.0, ${region:-eu} first

1. Deploy to **${region:-eu}** canary (10%), watch error rate for 30 min
2. Widen to 50%, then 100% if p95 stays under 300 ms
3. Retry policy ships **behind a flag**, on for canary only
4. On-call is paged on any rollback
EOF2
)
got "Plan: ${verdict:-answered}"
pause

# 4. Results as a table and a chart, kept up to date beside the terminal.
say "Canary numbers so far:"
run "beaglectl surface post results --kind table …"
beaglectl surface post results --kind table --title "Canary checks" --data '{"columns":[{"key":"check","label":"Check"},{"key":"status","label":"Status"},{"key":"value","label":"Value"}],"rows":[{"check":"Error rate","status":"ok","value":"0.04%"},{"check":"p95 latency","status":"ok","value":"212 ms"},{"check":"Retries / min","status":"ok","value":"3"},{"check":"Rollbacks","status":"ok","value":"0"}]}' >/dev/null
run "beaglectl surface post latency --kind chart …"
beaglectl surface post latency --kind chart --title "p95 latency (ms), last 6 hours" --data '{"type":"line","series":[{"name":"before","points":[["-6h",290],["-5h",305],["-4h",298],["-3h",310],["-2h",301],["-1h",296]]},{"name":"0.3.0 canary","points":[["-6h",290],["-5h",270],["-4h",241],["-3h",226],["-2h",219],["-1h",212]]}]}' >/dev/null
pause 2

# 5. A teammate in a pane, given work by message and read back.
say "I'll have a teammate update the docs while I watch the canary."
run "tmux split-window -h claude --role docs"
pane=$(tmux split-window -h -P -F '#{pane_id}' "claude --role docs" 2>/dev/null)
got "teammate in pane ${pane:-?}"
tmux select-layout even-horizontal >/dev/null 2>&1 || true
# The window shrinks an idle pane to a strip; a program-sized split keeps its sizes, so the
# teammate's answer stays readable beside the agent.
tmux resize-pane -t "$pane" -x 45% >/dev/null 2>&1 || true
sleep 4
run "tmux send-keys -t $pane 'Update the README for the ${region:-eu} rollout' Enter"
tmux send-keys -t "$pane" "Update the README for the ${region:-eu} rollout" Enter >/dev/null 2>&1 || true
run "tmux capture-pane -p -t $pane   # until it answers"
last=
for _ in $(seq 1 60); do
  last=$(tmux capture-pane -p -t "$pane" 2>/dev/null | grep -E 'Done: ' | tail -1 | sed 's/^[^A-Za-z]*//')
  [ -n "$last" ] && break; sleep 1
done
got "teammate: ${last:-done}"
h stop
say "Canary is healthy. I'll check back in 30 minutes."
exec bash --norc -c 'read -r -s -n1'

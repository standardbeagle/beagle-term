#!/usr/bin/env bash
# A scripted stand-in for a coding agent, installed in the demo stack as `claude` so BeagleTerm
# treats it as one (agent detection is by program name). It never calls a model: every line it
# prints and every pause is written below, so a take is the same every time.
#
#   claude --role api "Add retry with backoff to the payments client"
#
# It reports its state the way Claude Code's hooks do (`bctl activity hook ...`, `bctl
# turn hook ...`), prints Claude's busy marker while it works, asks a permission question with a
# numbered menu, runs "tests" that it reports as checks, and then waits at a `>` prompt for more.
# Run again after a restart (same role), it says so and waits for the prompt BeagleTerm types.
set -u
# A tile opens in the home directory; the demo's work happens in its project (one repository, one
# project in the dock and the project view). A terminal already inside a repository stays there.
git rev-parse --git-dir >/dev/null 2>&1 || cd "$HOME/beagle-demo" 2>/dev/null || true
role=api
state_dir="${TMPDIR:-/tmp}/fake-agent"; mkdir -p "$state_dir"
# `claude --resume <id>` (the line the `quit` role prints as it exits, in Claude Code's wording) or
# `--session-id <id>` again for a conversation that already ran: BeagleTerm's Resume on an exited
# tile runs one of those, and the agent comes back as the role it was.
resume_id= session_id= rest=()
while [ $# -gt 0 ]; do
  case $1 in
    --role) role=$2; shift 2 ;;
    --resume|-r) resume_id=$2; shift 2 ;;
    --session-id) session_id=$2; shift 2 ;;
    *) rest+=("$1"); shift ;;
  esac
done
[ -n "$session_id" ] && [ -e "$state_dir/session-$session_id" ] && resume_id=$session_id
[ -n "$resume_id" ] && role=$(cat "$state_dir/session-$resume_id" 2>/dev/null || echo "$role")
task="${rest[*]:-}"
marker="$state_dir/${session_id:-$role}.ran"

dim=$'\e[2m'; bold=$'\e[1m'; orange=$'\e[38;5;208m'; green=$'\e[32m'; cyan=$'\e[36m'; red=$'\e[91m'; off=$'\e[0m'
h() { printf '%s' "${2:-"{}"}" | bctl activity hook "$1" >/dev/null 2>&1; }
t() { printf '%s' "${2:-"{}"}" | bctl turn hook "$1" >/dev/null 2>&1; }
json() { python3 -c 'import json,sys; print(json.dumps(sys.argv[1]))' "$1"; }

busy() { printf '\r%s✻ %s… (esc to interrupt)%s\e[K' "$orange" "$1" "$off"; }
say() { printf '\r\e[K%s⏺%s %s\n' "$cyan" "$off" "$1"; }
sub() { printf '\r\e[K  %s⎿  %s%s\n' "$dim" "$1" "$off"; }
step() { busy "${2:-Working}"; sleep "${3:-1.6}"; sub "$1"; }
wrote() { t post-tool-use "{\"tool_name\":\"Write\",\"tool_input\":{\"file_path\":$(json "$1")}}"; sub "Wrote $1"; }

# A test run the daemon records as a check: running now, finished with a JUnit report.
check_run() {  # check_run <tool> <seconds> <passed> [failing-test]
  local tool=$1 secs=$2 passed=$3 fail=${4:-} id xml
  id=$(bctl check report --json --kind test --tool "$tool" --state running --command "$tool run" 2>/dev/null \
       | python3 -c 'import json,sys; print(json.load(sys.stdin).get("id",""))' 2>/dev/null)
  local i; for ((i = 0; i < secs * 2; i++)); do busy "Running $tool"; sleep 0.5; done
  xml="$state_dir/$role-junit.xml"
  {
    echo '<?xml version="1.0"?><testsuites><testsuite name="checkout">'
    for ((i = 1; i <= passed; i++)); do echo "<testcase classname=\"checkout\" name=\"case_$i\" time=\"0.01\"/>"; done
    [ -n "$fail" ] && echo "<testcase classname=\"checkout\" name=\"$fail\" time=\"0.4\"><failure message=\"timeout after 2s\"/></testcase>"
    echo '</testsuite></testsuites>'
  } > "$xml"
  if [ -n "$id" ]; then bctl check report --id "$id" --state "$([ -n "$fail" ] && echo failed || echo passed)" --file "$xml" >/dev/null 2>&1; fi
  if [ -n "$fail" ]; then sub "${red}$tool: $passed passed, 1 failed ($fail)${off}"; else sub "${green}$tool: $passed passed${off}"; fi
}

ask() {  # ask <question> <tool line>: Claude's permission menu, answered in the terminal
  h notification "{\"notification_type\":\"permission_prompt\",\"message\":$(json "Claude needs your permission: $1")}"
  printf '\r\e[K\n%s╭──────────────────────────────────────────────╮%s\n' "$orange" "$off"
  printf '%s│%s %s%s\n' "$orange" "$off" "$bold$2$off" ""
  printf '%s│%s\n%s│%s Do you want to proceed?\n' "$orange" "$off" "$orange" "$off"
  printf '%s│%s %s❯ 1. Yes%s\n%s│%s   2. No, and tell me what to do differently\n' "$orange" "$off" "$bold" "$off" "$orange" "$off"
  printf '%s╰──────────────────────────────────────────────╯%s\n' "$orange" "$off"
  local a; IFS= read -r -n1 a
  printf '\r\e[7A\e[J'   # the question leaves the screen once it is answered, as Claude Code's does
  say "$2"
  h post-tool-use
}

# Wait for the film (`cue` in lib/stack.mjs), so that a step happens with its sentence and not after a guessed pause; on its own it goes on after a minute.
cued() { local i; for ((i = 0; i < 600; i++)); do [ -e "$HOME/.cache/demo-cue/$1" ] && return; sleep 0.1; done; }
turn_start() { h user-prompt-submit; t user-prompt-submit "{\"prompt\":$(json "$1")}"; printf '%s> %s%s\n' "$bold" "$1" "$off"; }
turn_end() { say "$1"; h stop; t stop; }

# A line the user typed at the prompt: the turn's line takes its place on the screen.
typed() { printf '\e[A\r\e[K'; turn_start "$1"; }

prompt_loop() {
  while :; do
    printf '\n%s>%s ' "$bold" "$off"
    IFS= read -r line || exit 0
    [ -z "$line" ] && continue
    typed "$line"
    if [ -n "$resumed" ]; then
      step "Reading the last change" "Thinking" 1.4
      step "Picking up where it stopped" "Working" 1.8
      case $role in
        api) wrote src/payments/retry.ts; check_run vitest 3 41 ;;
        *) step "Done with the rest" "Working" 1.6 ;;
      esac
      turn_end "Back on track. Nothing was lost."
    else
      # A fresh agent given work at its prompt (a teammate handed a task by message).
      step "Reading README.md" "Thinking" 1.4
      wrote README.md
      turn_end "Done: README covers the rollout and the retry flag."
    fi
  done
}

# Its title names the role, as Claude Code titles its terminal with its task: the dock card reads
# "claude · api", and a segment finds this terminal by it (`findTerminal(['claude', 'api'])`).
printf '\e]0;claude · %s\a' "$role"
# An empty line first: the window lays its "earlier output" button over the top one, and this one says what the film shows.
printf '\n%s✻%s %sDemo agent%s %s· %s · scripted stand-in, no model%s\n\n' "$orange" "$off" "$bold" "$off" "$dim" "$role" "$off"

resumed=
if [ -n "$resume_id" ]; then
  resumed=1
  h session-start '{"source":"resume"}'
  say "Resumed session ${resume_id:0:8} in ${PWD/#$HOME/\~}. Nothing was lost."
  prompt_loop
fi
if [ -e "$marker" ]; then
  resumed=1
  # A restart brought this terminal back: wait at the prompt for whatever is typed.
  h session-start '{"source":"resume"}'
  say "Session resumed in ${PWD/#$HOME/\~}."
  prompt_loop
fi
touch "$marker"
h session-start '{"source":"startup"}'
[ -z "$task" ] && prompt_loop
turn_start "$task"

case $role in
  api)
    step "Reading src/payments/client.ts" "Thinking" 1.8
    step "Found 3 call sites without a timeout" "Reading" 2
    wrote src/payments/retry.ts
    step "Exponential backoff: 200ms, 400ms, 800ms, then fail" "Writing" 2
    wrote src/payments/client.ts
    ask "Bash(npm test -- payments)" "Bash(npm test -- payments)"
    check_run vitest 4 40 "retries_on_502"
    step "The 502 case waits 2.4s; the test allows 2s" "Thinking" 2
    wrote src/payments/client.test.ts
    check_run vitest 3 41
    turn_end "Done. 3 files changed, 41 tests pass."
    ;;
  docs)
    step "Reading README.md" "Thinking" 1.6
    step "The retry options are undocumented" "Reading" 1.8
    wrote README.md
    turn_end "README updated with the retry options."
    ;;
  migrate)
    step "Reading db/migrations" "Thinking" 1.6
    step "Planning the orders table split" "Working" 1.6
    # Then nothing for a long time: still "working", but silent. BeagleTerm calls that stalled.
    busy "Waiting on the database lock"
    sleep 100000
    ;;
  lint)
    step "Running the linter" "Working" 1.6
    step "12 files, no problems" "Working" 1.4
    turn_end "Lint is clean."
    sleep 2
    printf '%sagent exited%s\n' "$dim" "$off"
    exit 0
    ;;
  quit)
    # Finishes, then quits the way Claude Code does: printing the line that resumes it.
    step "Reading CHANGELOG.md" "Thinking" 1.4
    wrote CHANGELOG.md
    turn_end "Changelog updated for 0.2.0."
    sleep 1.5
    sid=${session_id:-7c9e6679-7425-40de-944b-e07fc1f90ae7}
    printf '%s' "$role" > "$state_dir/session-$sid"
    h session-end
    printf '\n%sResume this session with:%s\nclaude --resume %s\n' "$dim" "$off" "$sid"
    exit 0
    ;;
  release)
    # Its report ends in three questions nobody finds; asked again, it asks them in the window, waits for each
    # answer and goes on with what the user chose (the film asks-with-buttons).
    step "Reading CHANGELOG.md and 14 commits since 0.2.0" "Thinking" 1.2
    say "$(fold -s -w 50 "$(dirname "$(readlink -f "$0")")/release-report.txt" | sed '2,$s/^/  /')"
    h stop; t stop
    printf '\n%s>%s ' "$bold" "$off"; IFS= read -r line || exit 0
    typed "$line"
    say "One decision first, in the window."
    id=$(bctl notice post --title "Which region gets 0.3.0 first?" \
      --summary "The release goes out one region at a time." \
      --body "A bad deploy hurts the fewest people where traffic is lowest." \
      --option "eu=EU West:lowest traffic right now" --option "us=US East:most users, best monitoring" --option "ap=AP South:its peak starts in an hour" \
      --recommend eu)
    region=$(bctl notice wait "$id" --timeout 10m | head -1)
    case $region in eu) place="EU West" ;; us) place="US East" ;; ap) place="AP South" ;; *) place="no region" ;; esac
    sub "$off${green}You chose: $place${off}"
    say "Two more, on one page."
    answers=$(bctl interview ask rollout --title "Two details of the rollout" --wait 600 --questions - <<'JSON'
[
  {"id": "pace", "title": "How fast should it go out?", "recommended": "slow", "options": [
    {"id": "slow", "label": "10%, 50%, everyone"},
    {"id": "fast", "label": "Everyone at once"}]},
  {"id": "flag", "title": "Keep the new retries behind a flag?", "kind": "confirm", "recommended": "yes"}
]
JSON
)
    while IFS= read -r line; do [ -n "$line" ] && sub "$off${green}${line##*\?: }${off}"; done < <(python3 -c 'import json,sys; print(json.loads(sys.argv[1]).get("text") or "")' "$answers" 2>/dev/null)
    bctl interview done --id rollout "Thanks. The plan is next." >/dev/null 2>&1
    say "Here is the plan. I wait for your go."
    verdict=$(bctl surface ask plan --title "Approve the 0.3.0 rollout plan?" --wait 600 - <<EOF2
1. **$place** first, for 10% of its users
2. Watch the error rate for 30 minutes
3. Then 50%, then everyone
4. New retries stay behind a flag
EOF2
)
    sub "$off${green}Plan: ${verdict:-no answer}${off}"
    case ${verdict,,} in *approve*) ;; *) turn_end "Nothing released."; prompt_loop ;; esac
    wrote release/0.3.0.md
    busy "Thinking"; cued checks
    check_run vitest 2 41
    turn_end "0.3.0 is ready for $place."
    ;;
  measure)
    # Claims something, and on "show me" measures it for real (lib/measure-search.mjs): the chart and the table are redrawn
    # after every size. The index it praised is built again for every request and loses; kept, it wins (the film show-me).
    here=$(dirname "$(readlink -f "$0")")
    step "Reading src/search.mjs" "Thinking" 1.2
    say "Yes. It uses an index, so it is much faster."
    h stop; t stop
    printf '\n%s>%s ' "$bold" "$off"; IFS= read -r line || exit 0
    typed "$line"
    say "Measuring both, from 10 to 30,000 entries."
    node "$here/measure-search.mjs" "$state_dir/measured.json" | while IFS= read -r line; do sub "$line"; done
    [ "${PIPESTATUS[0]}" = 0 ] || { say "The measuring failed."; exit 1; }
    busy "Thinking"; cued verdict
    say "I was wrong. The new search is slower at every size."
    say "It rebuilds the index for every request."
    busy "Thinking"; cued plan
    sub "Writing a plan"
    verdict=$(bctl surface ask plan --title "Fix the new search?" --wait 600 - <<'EOF2'
1. Build the index **once**, when the list is loaded
2. Keep it for every request after that
3. Measure again, all three in one chart
EOF2
)
    sub "$off${green}Plan: ${verdict:-no answer}${off}"
    case ${verdict,,} in *approve*) ;; *) turn_end "Nothing changed."; prompt_loop ;; esac
    wrote src/search.mjs
    node "$here/measure-search.mjs" "$state_dir/measured.json" kept | while IFS= read -r line; do sub "$line"; done
    [ "${PIPESTATUS[0]}" = 0 ] || { say "The measuring failed."; exit 1; }
    turn_end "Now it is faster, and the chart shows it."
    ;;
  app)
    # Builds a small web page, serves it, opens it in a panel beside its terminal and tries it there. The page's fault, the
    # error in its console and the result after the fix are real: it stops if the panel says anything else (the film app-in-a-panel).
    here=$(dirname "$(readlink -f "$0")"); site="$state_dir/split"; mkdir -p "$site"
    try() { bctl browser click --selector '#split' >/dev/null 2>&1; sleep 1; bctl browser text --selector '#each' 2>/dev/null; }
    step "Planning one page: a bill and the number of people" "Thinking" 1.4
    sed -e 's/@BUILD@/1/' -e 's/@TIP@/hidden/' -e 's/@PEOPLE@/count/' "$here/split-the-bill.html" > "$site/index.html"
    wrote split/index.html
    python3 -m http.server 4173 --bind 127.0.0.1 --directory "$site" >/dev/null 2>&1 &
    server=$!; trap 'kill $server 2>/dev/null' EXIT
    for _ in $(seq 50); do curl -fs -m 2 -o /dev/null http://127.0.0.1:4173/ && break; sleep 0.2; done
    { kill -0 "$server" 2>/dev/null && curl -fs -m 2 -o /dev/null http://127.0.0.1:4173/; } || { say "The page's server did not start."; exit 1; }
    say "It runs. I open it beside us and try it."
    bctl browser open http://localhost:4173/ >/dev/null || { say "The panel did not open."; exit 1; }
    bctl browser wait_for --text "Split it" --timeout 20 >/dev/null || { say "The page did not load."; exit 1; }
    cued click
    sub "Clicked Split it"; try >/dev/null; cued console      # the page shows nothing, and the viewer sees that first
    fault=$(bctl browser console --level error 2>/dev/null | grep -oE 'ReferenceError: [a-z]+ is not defined' | head -1)
    [ -n "$fault" ] || { say "No error in the page's console."; exit 1; }
    sub "${off}Read the page's console with BeagleTerm"
    sub "$off$red$fault${off}"
    say "Nothing happened, and the page's console says why. I fix it."
    busy "Thinking"; cued fix
    step "${off}count should be people" "Thinking" 1.5
    sed -e 's/@BUILD@/2/' -e 's/@TIP@/hidden/' -e 's/@PEOPLE@/people/' "$here/split-the-bill.html" > "$site/index.html"
    wrote split/index.html
    bctl browser reload >/dev/null; bctl browser wait_for --selector '[data-build="2"]' --timeout 20 >/dev/null; sub "Reloaded the page"; cued again      # the new page, not the old one still in place
    each=$(try); [[ $each == *'$21.00'* ]] || { say "Still wrong: $each"; exit 1; }
    sub "$off${green}Clicked Split it: \$21.00 each${off}"
    turn_end "It works now. \$84 for four people is \$21.00 each. Try it."
    printf '\n%s>%s ' "$bold" "$off"; IFS= read -r line || exit 0
    typed "$line"
    step "A tip of 0, 10 or 20 percent" "Thinking" 1.4
    sed -e 's/@BUILD@/3/' -e 's/@TIP@//' -e 's/@PEOPLE@/people/' "$here/split-the-bill.html" > "$site/index.html"
    wrote split/index.html
    bctl browser reload >/dev/null; bctl browser wait_for --selector '[data-build="3"]' --timeout 20 >/dev/null; sub "Reloaded the page"
    turn_end "The tip is on the page."
    prompt_loop
    ;;
  *)
    step "Working on it" "Working" 2
    turn_end "Done."
    ;;
esac
prompt_loop

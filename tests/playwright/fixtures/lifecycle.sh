#!/usr/bin/env bash
# Shared lifecycle for the Docker test fixtures (ssh/ and docker/). Sourced, not run.
#
# Every fixture container belongs to ONE test run: it is created by that run, carries the label
# tman.run=<TMAN_RUN_ID> (docker-compose.yml), and is removed when that run ends. The run removes
# it itself (run-e2e.ps1's finally, Playwright's global teardown, with-fixtures.ps1's finally);
# tman removes any container whose labelled run is no longer live, which covers a run that was
# killed before it could. Nothing is reused across runs.
#
# Why: the fixtures used to be long-lived and reused by whatever run came next. Each one runs a
# SessionServer daemon, nothing ever stopped them, and nine of them were found up 13 minutes to
# 2 hours after their runs, holding enough memory to push the dev box toward exhaustion.
#
# On Windows (Git Bash / MSYS) docker lives in WSL; TMAN_RUN_ID is put on WSLENV so the label
# compose writes inside WSL is the run's id and not an empty string.

FIXTURE_LABEL="tman.run"
RUN_ID="${TMAN_RUN_ID:-}"

IS_WINDOWS=false
case "$(uname -s)" in MINGW*|MSYS*) IS_WINDOWS=true ;; esac
if $IS_WINDOWS; then
    case ":${WSLENV:-}:" in
        *:TMAN_RUN_ID:*|*:TMAN_RUN_ID/*) ;;
        *) export WSLENV="TMAN_RUN_ID/u${WSLENV:+:$WSLENV}" ;;
    esac
fi

docker_cmd() {
    if $IS_WINDOWS; then wsl docker "$@"; else docker "$@"; fi
}

# One command line where docker lives (WSL, from Git Bash). A string rather than argv: MSYS
# rewrites a /mnt/... argument to a native wsl.exe into a Windows path.
on_docker_host() {
    if $IS_WINDOWS; then wsl -e bash -c "$1"; else bash -c "$1"; fi
}

# compose_in <fixture dir> <compose args...>
compose_in() {
    local dir="$1"; shift
    if $IS_WINDOWS; then
        wsl -e bash -c "cd /mnt$dir && docker compose $*"
    else
        docker compose -f "$dir/docker-compose.yml" "$@"
    fi
}

warn_if_unowned() {
    [ -z "$RUN_ID" ] || return 0
    echo "    WARNING: TMAN_RUN_ID is not set: this run is not under tman, so if it dies nothing" >&2
    echo "             removes these fixtures. Run it through tman (tman e2e / e2e1 / integration / fixtures)." >&2
}

# Ids of every live tman run this host can see. Under WSL that is both tman instances: the
# Linux one, and the Windows one through interop, which is the one that launches the suites.
# WSL is known by the Windows program itself, never by WSL_DISTRO_NAME: a job over ssh or from a runner has no such
# variable, and one that did not look took a live Windows run's containers for a dead run's (31 December 2026).
tman_live_run_ids() {
    {
        command -v tman >/dev/null 2>&1 && tman list --json 2>/dev/null
        if [ -x /mnt/c/Windows/System32/cmd.exe ]; then
            (cd /mnt/c && /mnt/c/Windows/System32/cmd.exe /d /c "tman list --json" 2>/dev/null </dev/null)
        fi
    } | grep -o '"id": *"[0-9a-f]*"' | grep -o '[0-9a-f]\{6,\}' || true
}

# Containers are removed by ID, never by name: the names are fixed, so between listing and removal
# another run can replace a container with its own of the same name (a run tearing down while the
# next one waits on it), and a name would remove that one.
#
# claim_fixtures <container>...
# Leaves only what this run may use. Containers already owned by this run are kept when every
# one of them is running (FIXTURES_REUSABLE=true: a second setup in the same run, nothing to do).
# Containers of a run that is still live are waited for, up to BEAGLE_FIXTURE_WAIT_MIN (30)
# minutes: fixture names and ports are fixed, so two runs cannot each have their own, and taking
# them over would restart the other run's hosts under its tests. Everything else (a dead run's,
# an unlabelled one from before labels, ours half-down) is removed so the caller starts fresh.
claim_fixtures() {
    local names=("$@") wait_min="${BEAGLE_FIXTURE_WAIT_MIN:-30}" started
    started=$(date +%s)
    FIXTURES_REUSABLE=false
    while :; do
        local listing present=() present_ids=() busy=() foreign_owners=() ours_running=0 live=""
        listing=$(docker_cmd ps -a --format "{{.Names}}|{{.ID}}|{{.State}}|{{.Label \"$FIXTURE_LABEL\"}}" 2>/dev/null || true)
        local n line id state owner
        for n in "${names[@]}"; do
            line=$(grep -m1 "^$n|" <<<"$listing" || true)
            [ -n "$line" ] || continue
            IFS='|' read -r _ id state owner <<<"$line"
            owner=${owner%$'\r'}
            present+=("$n"); present_ids+=("$id")
            if [ -n "$RUN_ID" ] && [ "$owner" = "$RUN_ID" ]; then
                [ "$state" = running ] && ours_running=$((ours_running + 1))
            elif [ -n "$owner" ]; then
                foreign_owners+=("$n:$owner")
            fi
        done

        if [ "${#foreign_owners[@]}" -gt 0 ]; then
            live=$(tman_live_run_ids)
            local entry
            for entry in "${foreign_owners[@]}"; do
                grep -qx "${entry#*:}" <<<"$live" && busy+=("$entry")
            done
        fi

        if [ "${#busy[@]}" -eq 0 ]; then
            if [ "$ours_running" -eq "${#names[@]}" ]; then
                FIXTURES_REUSABLE=true
                return 0
            fi
            if [ "${#present[@]}" -gt 0 ]; then
                echo "    Removing fixture containers no live run owns: ${present[*]}"
                docker_cmd rm -f -v "${present_ids[@]}" >/dev/null
            fi
            return 0
        fi

        if [ $(( $(date +%s) - started )) -ge $(( wait_min * 60 )) ]; then
            echo "    ERROR: the fixtures are still in use by live tman run(s) after $wait_min min: ${busy[*]}" >&2
            echo "           Wait for that run, or end it (tman kill <id>). BEAGLE_FIXTURE_WAIT_MIN sets the wait." >&2
            exit 1
        fi
        echo "    Fixtures in use by live tman run(s) ${busy[*]}; waiting (up to $wait_min min)..."
        sleep 15
    done
}

# release_fixtures [--any] <container>...
# Removes the containers this run owns (an unowned run owns the unlabelled ones). --any removes
# every one named, whoever owns it: the manual purge.
release_fixtures() {
    local any=false
    if [ "${1:-}" = "--any" ]; then any=true; shift; fi
    local listing mine=() mine_ids=() n line id owner
    listing=$(docker_cmd ps -a --format "{{.Names}}|{{.ID}}|{{.Label \"$FIXTURE_LABEL\"}}" 2>/dev/null || true)
    for n in "$@"; do
        line=$(grep -m1 "^$n|" <<<"$listing" || true)
        [ -n "$line" ] || continue
        IFS='|' read -r _ id owner <<<"$line"
        owner=${owner%$'\r'}
        if $any || [ "$owner" = "$RUN_ID" ]; then
            mine+=("$n"); mine_ids+=("$id")
        else
            echo "    Leaving $n: it belongs to tman run '${owner}', not this one"
        fi
    done
    if [ "${#mine[@]}" -gt 0 ]; then
        docker_cmd rm -f -v "${mine_ids[@]}" >/dev/null
        echo "    Removed: ${mine[*]}"
    fi
}

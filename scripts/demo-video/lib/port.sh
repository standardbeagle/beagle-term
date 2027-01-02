# Sourced by record.sh and fleet.sh's rehearse path: claim a frontend port for this stack run.
# Every run on a machine takes a lock on /tmp/bt-demo-stack-<port>.lock (global, not TMPDIR: a
# fleet-run has a private one) and keeps fd 8 open for its lifetime, so two recordings on one runner
# get two ports, two containers (bt-demo-<port>) and never touch each other.
# Sets BEAGLE_DEMO_FRONTEND_PORT and BEAGLE_DEMO_BACKEND_PORT (frontend + 100) unless already set.
claim_demo_port() {
  local p
  if [ -n "${BEAGLE_DEMO_FRONTEND_PORT:-}" ]; then
    exec 8>"/tmp/bt-demo-stack-$BEAGLE_DEMO_FRONTEND_PORT.lock"
    flock -n 8 || { echo "[port] waiting for port $BEAGLE_DEMO_FRONTEND_PORT" >&2
      # As long as the recording that holds it may still need.
      flock -w 1800 8 || { echo "[port] port $BEAGLE_DEMO_FRONTEND_PORT was still taken after 30 minutes" >&2; return 1; }; }
  else
    for p in $(seq 5373 5399); do
      exec 8>"/tmp/bt-demo-stack-$p.lock"
      if flock -n 8; then
        if ! (exec 3<>"/dev/tcp/127.0.0.1/$p") 2>/dev/null; then BEAGLE_DEMO_FRONTEND_PORT=$p; break; fi
        flock -u 8
      fi
    done
    [ -n "${BEAGLE_DEMO_FRONTEND_PORT:-}" ] || { echo "[port] no free port in 5373-5399" >&2; return 1; }
  fi
  export BEAGLE_DEMO_FRONTEND_PORT
  export BEAGLE_DEMO_BACKEND_PORT="${BEAGLE_DEMO_BACKEND_PORT:-$((BEAGLE_DEMO_FRONTEND_PORT + 100))}"
  echo "[port] stack on :$BEAGLE_DEMO_FRONTEND_PORT (backend :$BEAGLE_DEMO_BACKEND_PORT)" >&2
}

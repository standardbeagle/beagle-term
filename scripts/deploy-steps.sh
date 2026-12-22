# Sourced by build.sh and push-windows.sh: `step "<what>"` prints "==> [  12.3s] <what>", seconds since the
# first script of this run started (BEAGLE_STEP_T0 is inherited), so a deploy log says where its time went.
# Bash 5's EPOCHREALTIME when there is one; macOS's bash 3.2 gets whole seconds.
if [ -z "${BEAGLE_STEP_T0:-}" ]; then BEAGLE_STEP_T0="${EPOCHREALTIME:-$(date +%s)}"; fi
export BEAGLE_STEP_T0
step_elapsed() { LC_ALL=C awk -v now="${EPOCHREALTIME:-$(date +%s)}" -v t0="$BEAGLE_STEP_T0" 'BEGIN { sub(",", ".", now); sub(",", ".", t0); printf "%6.1f", now - t0 }'; }
step() { printf '==> [%ss] %s\n' "$(step_elapsed)" "$*"; }

# Builds this checkout, installs it here and starts it. Uncommitted changes, or a commit that is not on main:
#   ./run.sh --allow-older
./scripts/build.sh && ./scripts/deploy.sh all "$@"

set -e
cd "$(git rev-parse --show-toplevel)"
tman vitest
tman check
tman gate

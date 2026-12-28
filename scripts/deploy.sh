#!/usr/bin/env bash
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "$0")/.." && pwd)"
PUBLISH_DIR="$REPO_ROOT/publish"
APP_NAME="beagle-term"

# Deploy WSL (linux-x64)
deploy_wsl() {
    local src_dir="$PUBLISH_DIR/linux-x64"
    local src_bin="$src_dir/BeagleTerm"

    if [ ! -f "$src_bin" ]; then
        echo "ERROR: linux-x64 binary not found at $src_bin"
        echo "       Run scripts/build.sh first"
        return 1
    fi

    local app_dir="$HOME/.local/opt/$APP_NAME"
    local bin_link="$HOME/.local/bin/$APP_NAME"

    # Install full app directory (binary + wwwroot + runtimes)
    rm -rf "$app_dir"
    mkdir -p "$app_dir"
    cp -a "$src_dir"/. "$app_dir"/
    rm -f "$app_dir/BeagleTerm.pdb"
    chmod +x "$app_dir/BeagleTerm"

    # Symlink in bin — AppContext.BaseDirectory follows symlinks to the real dir
    mkdir -p "$HOME/.local/bin"
    ln -sf "$app_dir/BeagleTerm" "$bin_link"

    local size
    size=$(du -sh "$app_dir" | cut -f1)
    echo "WSL: installed $app_dir ($size)"
    echo "     symlink $bin_link -> $app_dir/BeagleTerm"

    if ! echo "$PATH" | tr ':' '\n' | grep -qx "$HOME/.local/bin"; then
        echo "  NOTE: ~/.local/bin is not in PATH. Add to your shell profile:"
        echo "    export PATH=\"\$HOME/.local/bin:\$PATH\""
    fi
}

# Deploy Windows (win-x64) from WSL: a push to this machine. push-windows.sh takes the machine's push lock, compares the
# package's commit with the installed one, and lets install-windows.ps1 stage, verify and swap; it closes the running
# window and starts the new one. A build with uncommitted changes, one that is not on main, or an older one is refused
# without --allow-older.
deploy_windows() {
    if [ ! -f "$PUBLISH_DIR/win-x64/BeagleTerm.exe" ]; then
        echo "ERROR: win-x64 binary not found at $PUBLISH_DIR/win-x64/BeagleTerm.exe"
        echo "       Run scripts/build.sh first"
        return 1
    fi
    bash "$REPO_ROOT/scripts/push-windows.sh" --no-build --here "$@"
}

usage() { echo "Usage: $0 [wsl|windows|all] [--allow-older]" >&2; exit 1; }

target=""
windows_options=()
for arg in "$@"; do
    case "$arg" in
        --allow-older) windows_options+=("$arg") ;;
        -*) usage ;;
        *) [ -z "$target" ] || usage; target="$arg" ;;
    esac
done

case "${target:-all}" in
    wsl|linux)
        deploy_wsl
        ;;
    win|windows)
        deploy_windows ${windows_options[@]+"${windows_options[@]}"}
        ;;
    all)
        deploy_wsl
        deploy_windows ${windows_options[@]+"${windows_options[@]}"}
        ;;
    *)
        usage
        ;;
esac

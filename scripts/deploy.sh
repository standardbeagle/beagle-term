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

# Deploy Windows (win-x64) from WSL
deploy_windows() {
    local src_dir="$PUBLISH_DIR/win-x64"
    local src_bin="$src_dir/BeagleTerm.exe"

    if [ ! -f "$src_bin" ]; then
        echo "ERROR: win-x64 binary not found at $src_bin"
        echo "       Run scripts/build.sh first"
        return 1
    fi

    # Resolve Windows home via wslpath
    local win_home
    win_home="$(wslpath "$(cmd.exe /C 'echo %USERPROFILE%' 2>/dev/null | tr -d '\r')")"

    if [ -z "$win_home" ] || [ ! -d "$win_home" ]; then
        echo "ERROR: Could not resolve Windows home directory"
        return 1
    fi

    local app_dir="$win_home/.local/opt/$APP_NAME"
    local bin_dir="$win_home/.local/bin"

    # Install full app directory (binary + wwwroot + runtimes)
    rm -rf "$app_dir"
    mkdir -p "$app_dir"
    cp -a "$src_dir"/. "$app_dir"/
    rm -f "$app_dir/BeagleTerm.pdb"

    # Create .cmd launcher in bin (remove any stale .exe copy first)
    local win_app_dir
    win_app_dir="$(wslpath -w "$app_dir")"
    mkdir -p "$bin_dir"
    rm -f "$bin_dir/$APP_NAME.exe"
    printf '@"%s\\BeagleTerm.exe" %%*\r\n' "$win_app_dir" > "$bin_dir/$APP_NAME.cmd"

    local size
    size=$(du -sh "$app_dir" | cut -f1)
    echo "Windows: installed $app_dir ($size)"
    echo "         launcher $bin_dir/$APP_NAME.cmd"

    local win_bin_dir
    win_bin_dir="$(wslpath -w "$bin_dir")"
    echo "  NOTE: Ensure $win_bin_dir is in your Windows PATH"
    echo "    PowerShell (admin): [Environment]::SetEnvironmentVariable('PATH', \$env:PATH + ';$win_bin_dir', 'User')"
}

case "${1:-all}" in
    wsl|linux)
        deploy_wsl
        ;;
    win|windows)
        deploy_windows
        ;;
    all)
        deploy_wsl
        deploy_windows
        ;;
    *)
        echo "Usage: $0 [wsl|windows|all]"
        exit 1
        ;;
esac

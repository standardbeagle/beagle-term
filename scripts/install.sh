#!/bin/sh
# Install or upgrade BeagleTerm on Linux or macOS, with no questions and no sudo.
#
#   curl -fsSL https://raw.githubusercontent.com/standardbeagle/beagle-term/main/scripts/install.sh | sh
#
# What it does, in order:
#   1. picks the release: the newest one that carries this machine's archive (a prerelease included,
#      since GitHub's releases/latest skips prereleases), or --version <tag>;
#   2. downloads BeagleTerm-<rid>.tar.gz and the release's SHA256SUMS, and refuses a checksum mismatch;
#   3. unpacks into a staging directory beside the install and swaps it into ~/.local/opt/BeagleTerm,
#      so a failed or interrupted run leaves the previous install untouched (a re-run upgrades);
#   4. macOS: clears the quarantine flag on the app (the build is not notarized yet; see below);
#   5. puts launchers in ~/.local/bin (`beagleterm`, and `bctl` from the app, with its old name `beaglectl`), adds ~/.local/bin to
#      PATH in your shell's startup file when it is not there, and adds a menu entry (a .desktop file on
#      Linux, ~/Applications/BeagleTerm.app on macOS);
#   6. only for an archive that is framework-dependent (releases before the archives became
#      self-contained): installs the .NET 10 runtime into ~/.dotnet with Microsoft's dotnet-install.sh;
#   7. starts BeagleTerm.
#
# Options (after `sh -s --` when piped):
#   --version <tag>     install this release, e.g. v1.2.0 (default: the newest release)
#   --prefix <dir>      install directory's parent (default ~/.local/opt; the app goes in <dir>/BeagleTerm)
#   --bin-dir <dir>     where the launchers go (default ~/.local/bin)
#   --no-modify-path    never edit a shell startup file
#   --no-launch         do not start BeagleTerm at the end
#   --dry-run           print what would be done and change nothing
#   --uninstall         remove the app, its launchers and menu entry (your desktops, history and
#                       settings in ~/.config/beagleterm are kept)
#   -h, --help
#
# Environment (for tests and mirrors): BEAGLETERM_BASE_URL=<url> takes the assets from there (any curl URL,
# file:// included) and looks no version up; BEAGLETERM_API_URL=<url> is the release list.
#
# Your data is never touched: an upgrade replaces only the app directory.
set -eu

repo="https://github.com/standardbeagle/beagle-term-releases/releases"
api="${BEAGLETERM_API_URL:-https://api.github.com/repos/standardbeagle/beagle-term-releases/releases?per_page=30}"
version=""
prefix="${HOME}/.local/opt"
bindir="${HOME}/.local/bin"
modify_path=1
launch=1
dry=0
action=install

say() { printf '%s\n' "$*"; }
warn() { printf 'install.sh: %s\n' "$*" >&2; }
fail() { printf 'install.sh: %s\n' "$*" >&2; exit 1; }
run() { if [ "$dry" = 1 ]; then say "  [dry-run] $*"; else "$@"; fi; }
usage() {
    cat <<'EOF'
Install or upgrade BeagleTerm (Linux x64, macOS). Piped: curl -fsSL <url>/install.sh | sh -s -- [options]
  --version <tag>     a release, e.g. v1.2.0 (default: the newest)
  --prefix <dir>      parent of the app directory (default ~/.local/opt)
  --bin-dir <dir>     launchers (default ~/.local/bin)
  --no-modify-path    never edit a shell startup file
  --no-launch         do not start BeagleTerm at the end
  --dry-run           print what would be done, change nothing
  --uninstall         remove the app, launchers and menu entry (keeps your data)
EOF
}

while [ $# -gt 0 ]; do
    case "$1" in
        --version) [ $# -ge 2 ] || fail "--version needs a tag"; version="$2"; shift 2 ;;
        --version=*) version="${1#*=}"; shift ;;
        --prefix) [ $# -ge 2 ] || fail "--prefix needs a directory"; prefix="$2"; shift 2 ;;
        --bin-dir) [ $# -ge 2 ] || fail "--bin-dir needs a directory"; bindir="$2"; shift 2 ;;
        --no-modify-path) modify_path=0; shift ;;
        --no-launch) launch=0; shift ;;
        --dry-run) dry=1; shift ;;
        --uninstall) action=uninstall; shift ;;
        -y|--yes) shift ;;   # accepted for scripts written against older drafts: nothing is ever asked
        -h|--help) usage; exit 0 ;;
        *) fail "unknown option $1 (see --help)" ;;
    esac
done
case "$version" in ''|latest) version="" ;; v*) ;; [0-9]*) version="v$version" ;; esac

app="$prefix/BeagleTerm"
desktop_file="${XDG_DATA_HOME:-$HOME/.local/share}/applications/beagleterm.desktop"
icon_file="${XDG_DATA_HOME:-$HOME/.local/share}/icons/hicolor/256x256/apps/beagleterm.png"
mac_app="$HOME/Applications/BeagleTerm.app"
marker="# Added by the BeagleTerm installer"

os="$(uname -s)"
case "$os" in
    Linux) os=linux ;;
    Darwin) os=darwin ;;
    *) fail "this installer is for Linux and macOS; on Windows run: irm https://raw.githubusercontent.com/standardbeagle/beagle-term/main/scripts/install.ps1 | iex" ;;
esac
case "$(uname -m)" in
    x86_64|amd64) arch=x64 ;;
    aarch64|arm64) arch=arm64 ;;
    *) arch="$(uname -m)" ;;
esac
if [ "$os" = darwin ]; then
    # A shell under Rosetta reports x86_64 on an Apple silicon Mac; the native archive is the right one.
    if [ "$arch" = x64 ] && [ "$(sysctl -n sysctl.proc_translated 2>/dev/null || echo 0)" = 1 ]; then arch=arm64; fi
    rid="osx-$arch"
else
    rid="linux-$arch"
fi

# ---- uninstall ------------------------------------------------------------------------------------
if [ "$action" = uninstall ]; then
    say "Removing BeagleTerm from $app"
    for tool in bctl beaglectl; do
        if [ -L "$bindir/$tool" ]; then
            case "$(readlink "$bindir/$tool")" in "$app"/*) run rm -f "$bindir/$tool" ;; esac
        fi
    done
    if [ -f "$bindir/beagleterm" ] && grep -q 'BeagleTerm installer' "$bindir/beagleterm" 2>/dev/null; then run rm -f "$bindir/beagleterm"; fi
    [ -f "$desktop_file" ] && run rm -f "$desktop_file"
    [ -f "$icon_file" ] && run rm -f "$icon_file"
    [ -d "$mac_app" ] && run rm -rf "$mac_app"
    [ -d "$app" ] && run rm -rf "$app"
    say "Removed. Kept: your desktops, history and settings (~/.config/beagleterm), the PATH line in your"
    say "shell startup file, and any .NET runtime in ~/.dotnet. A session server still running keeps"
    say "running until you log out or run: pkill -f '[B]eagleTerm.SessionServer'"
    exit 0
fi

# ---- install --------------------------------------------------------------------------------------
case "$rid" in
    linux-x64|osx-arm64|osx-x64) ;;
    linux-arm64) fail "BeagleTerm is built for x64 Linux only. The command-line tool runs here: curl -fsSL https://raw.githubusercontent.com/standardbeagle/beagle-term/main/scripts/install-bctl.sh | sh" ;;
    *) fail "unsupported machine $(uname -s) $(uname -m)" ;;
esac
command -v curl >/dev/null 2>&1 || fail "curl is required"
command -v tar >/dev/null 2>&1 || fail "tar is required"
asset="BeagleTerm-$rid.tar.gz"

if [ -n "${BEAGLETERM_BASE_URL:-}" ]; then
    base="$BEAGLETERM_BASE_URL"
    [ -n "$version" ] || version="(from $base)"
else
    if [ -z "$version" ]; then
        # The newest release that carries this platform's archive: the list is newest first, and each asset's
        # browser_download_url names its tag. No jq; compact or pretty JSON alike.
        version="$(curl -fsSL -H 'Accept: application/vnd.github+json' "$api" 2>/dev/null \
            | grep -o "releases/download/[^/\"]*/$asset\"" | head -n 1 \
            | sed 's#releases/download/\([^/]*\)/.*#\1#')" || version=""
        if [ -z "$version" ]; then
            # The API allows 60 anonymous requests an hour per address, which people behind one address share.
            # The release feed has no such limit but names only tags, newest first: ask for each one's archive
            # (GitHub answers a redirect when it has it, 404 when not).
            for tag in $(curl -fsSL "$repo.atom" 2>/dev/null | grep -o 'href="[^"]*/releases/tag/[^"]*"' \
                | sed 's#.*/releases/tag/\([^"]*\)"#\1#'); do
                if curl -fsI -o /dev/null "$repo/download/$tag/$asset" 2>/dev/null; then version="$tag"; break; fi
            done
        fi
        [ -n "$version" ] || fail "could not find a release with $asset at $api or $repo.atom (offline, GitHub's rate limit, or no release for this platform yet). Pick one with --version <tag>; the releases are listed at $repo"
    fi
    base="$repo/download/$version"
fi

say "BeagleTerm $version for $rid"
say "  app:       $app"
say "  launchers: $bindir/beagleterm, $bindir/bctl"

# Room for the download, the staging copy and the old install while it is swapped (about 3x the archive).
need_kb=900000
probe="$prefix"; while [ ! -d "$probe" ] && [ "$probe" != / ]; do probe="$(dirname "$probe")"; done
avail_kb="$(df -Pk "$probe" 2>/dev/null | awk 'NR==2 {print $4}')" || avail_kb=""
if [ -n "$avail_kb" ] && [ "$avail_kb" -lt "$need_kb" ] 2>/dev/null; then
    fail "not enough free space under $prefix: $((avail_kb / 1024)) MB free, about $((need_kb / 1024)) MB needed"
fi

if [ "$dry" = 1 ]; then
    say "  [dry-run] download $base/$asset and $base/SHA256SUMS, verify the checksum"
    say "  [dry-run] unpack into $prefix/.BeagleTerm.new, then swap it into $app"
else
    tmp="$(mktemp -d "${TMPDIR:-/tmp}/beagleterm-install.XXXXXX")"
    stage="$prefix/.BeagleTerm.new"
    old="$prefix/.BeagleTerm.old"
    cleanup() { rm -rf "$tmp" "$stage" 2>/dev/null || true; }
    trap cleanup EXIT INT TERM

    say "Downloading $asset"
    curl -fSL --retry 3 --progress-bar "$base/$asset" -o "$tmp/$asset" || fail "could not download $base/$asset"
    curl -fsSL --retry 3 "$base/SHA256SUMS" -o "$tmp/SHA256SUMS" || fail "could not download $base/SHA256SUMS"
    want="$(awk -v f="$asset" '$2 == f || $2 == "*" f { print $1 }' "$tmp/SHA256SUMS")"
    [ -n "$want" ] || fail "SHA256SUMS has no entry for $asset"
    if command -v sha256sum >/dev/null 2>&1; then got="$(sha256sum "$tmp/$asset" | awk '{ print $1 }')"
    else got="$(shasum -a 256 "$tmp/$asset" | awk '{ print $1 }')"; fi
    [ "$got" = "$want" ] || fail "checksum mismatch for $asset (expected $want, got $got); nothing was installed"
    say "Checksum verified"

    rm -rf "$stage"
    mkdir -p "$stage" || fail "cannot write to $prefix"
    tar xzf "$tmp/$asset" -C "$stage" || fail "could not unpack $asset; nothing was installed"
    [ -x "$stage/BeagleTerm/BeagleTerm" ] || fail "$asset has no BeagleTerm/BeagleTerm; nothing was installed"
    if [ "$os" = darwin ]; then
        # The archive is not notarized yet, so a quarantined copy would be refused by Gatekeeper. curl sets no
        # quarantine, but a copy that came through a browser or AirDrop would carry it: clear it either way.
        say "Clearing the macOS quarantine flag (BeagleTerm is not notarized yet; this is what lets it start)"
        xattr -dr com.apple.quarantine "$stage/BeagleTerm" 2>/dev/null || true
    fi

    # Swap: the old install moves aside, the new one moves in, the old one goes. A running BeagleTerm keeps the
    # files it has open; the next start runs the new version.
    rm -rf "$old"
    if [ -d "$app" ]; then mv "$app" "$old" || fail "could not move the previous install aside"; fi
    if ! mv "$stage/BeagleTerm" "$app"; then
        [ -d "$old" ] && mv "$old" "$app"
        fail "could not move the new version into $app; the previous install was restored"
    fi
    rm -rf "$old" "$stage"
    say "Installed into $app"
fi

# ---- .NET (framework-dependent archives only) -------------------------------------------------------
self_contained=1
if [ "$dry" = 0 ] && [ ! -f "$app/libcoreclr.so" ] && [ ! -f "$app/libcoreclr.dylib" ]; then self_contained=0; fi
dotnet_root=""
if [ "$self_contained" = 0 ]; then
    has_runtime() { "$1" --list-runtimes 2>/dev/null | grep -q '^Microsoft.NETCore.App 10\.'; }
    if command -v dotnet >/dev/null 2>&1 && has_runtime dotnet; then
        :
    elif [ -x "$HOME/.dotnet/dotnet" ] && has_runtime "$HOME/.dotnet/dotnet"; then
        dotnet_root="$HOME/.dotnet"
    else
        say "This release needs the .NET 10 runtime; installing it into ~/.dotnet (Microsoft's dotnet-install.sh, no sudo)"
        curl -fsSL https://dot.net/v1/dotnet-install.sh -o "$tmp/dotnet-install.sh" || fail "could not download dotnet-install.sh"
        bash "$tmp/dotnet-install.sh" --runtime dotnet --channel 10.0 --install-dir "$HOME/.dotnet" >/dev/null \
            || fail "dotnet-install.sh failed; install the .NET 10 runtime and run this again"
        dotnet_root="$HOME/.dotnet"
    fi
fi

# ---- launchers, PATH, menu entry ------------------------------------------------------------------
run mkdir -p "$bindir"
if [ "$dry" = 1 ]; then
    say "  [dry-run] write $bindir/beagleterm and link $bindir/bctl -> $app/bctl, $bindir/beaglectl -> $app/beaglectl"
else
    {
        echo '#!/bin/sh'
        echo "# Written by the BeagleTerm installer (install.sh); a re-run rewrites it."
        if [ -n "$dotnet_root" ]; then
            echo "export DOTNET_ROOT=\"$dotnet_root\""
            echo "PATH=\"$dotnet_root:\$PATH\"; export PATH"
        fi
        echo "exec \"$app/BeagleTerm\" \"\$@\""
    } > "$bindir/beagleterm.tmp"
    chmod +x "$bindir/beagleterm.tmp"
    mv -f "$bindir/beagleterm.tmp" "$bindir/beagleterm"
    ln -sf "$app/bctl" "$bindir/bctl"
    # The tool's old name: a shim in the app that runs bctl, for scripts and hooks not yet moved to bctl.
    if [ -e "$app/beaglectl" ]; then ln -sf "$app/beaglectl" "$bindir/beaglectl"; fi
fi

if [ "$os" = linux ]; then
    if [ "$dry" = 1 ]; then say "  [dry-run] write $desktop_file"; else
        mkdir -p "$(dirname "$desktop_file")" "$(dirname "$icon_file")"
        [ -f "$app/beagle-term.png" ] && cp -f "$app/beagle-term.png" "$icon_file"
        icon=beagleterm; [ -f "$icon_file" ] || icon="utilities-terminal"
        cat > "$desktop_file" <<EOF
[Desktop Entry]
Type=Application
Name=BeagleTerm
Comment=Terminal whose sessions outlive the window
Exec=$bindir/beagleterm
Icon=$icon
Terminal=false
Categories=System;TerminalEmulator;
StartupWMClass=BeagleTerm
EOF
        command -v update-desktop-database >/dev/null 2>&1 && update-desktop-database "$(dirname "$desktop_file")" >/dev/null 2>&1 || true
    fi
else
    if [ "$dry" = 1 ]; then say "  [dry-run] write $mac_app (opens $app/BeagleTerm)"; else
        # A launcher bundle, so BeagleTerm is in Launchpad, Spotlight and the Dock. It is a script written on this
        # Mac (never quarantined), so Gatekeeper has nothing to say about it.
        rm -rf "$mac_app"
        mkdir -p "$mac_app/Contents/MacOS" "$mac_app/Contents/Resources"
        cat > "$mac_app/Contents/Info.plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
  <key>CFBundleName</key><string>BeagleTerm</string>
  <key>CFBundleDisplayName</key><string>BeagleTerm</string>
  <key>CFBundleIdentifier</key><string>com.standardbeagle.beagleterm.launcher</string>
  <key>CFBundleExecutable</key><string>BeagleTerm</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleIconFile</key><string>BeagleTerm</string>
  <key>LSMinimumSystemVersion</key><string>12.0</string>
</dict></plist>
EOF
        printf '#!/bin/sh\nexec "%s" "$@"\n' "$bindir/beagleterm" > "$mac_app/Contents/MacOS/BeagleTerm"
        chmod +x "$mac_app/Contents/MacOS/BeagleTerm"
        if [ -f "$app/beagle-term.png" ]; then
            sips -s format icns "$app/beagle-term.png" --out "$mac_app/Contents/Resources/BeagleTerm.icns" >/dev/null 2>&1 || true
        fi
    fi
fi

path_note=""
case ":$PATH:" in
    *":$bindir:"*) ;;
    *)
        if [ "$modify_path" = 1 ]; then
            # The startup file the user's login shell reads. Appended once (the marker), never rewritten.
            case "${SHELL:-}" in
                */zsh) rcs="$HOME/.zshrc" ;;
                */bash) if [ "$os" = darwin ]; then rcs="$HOME/.bash_profile"; else rcs="$HOME/.bashrc"; fi ;;
                */fish) rcs="" ;;
                *) rcs="$HOME/.profile" ;;
            esac
            if [ -z "$rcs" ]; then
                if [ "$dry" = 1 ]; then say "  [dry-run] fish_add_path $bindir"
                elif command -v fish >/dev/null 2>&1; then fish -c "fish_add_path -U '$bindir'" 2>/dev/null || true; fi
                path_note="$bindir was added to fish's PATH"
            elif grep -qF "$marker" "$rcs" 2>/dev/null; then
                path_note="open a new terminal (or: export PATH=\"$bindir:\$PATH\") to use beagleterm and bctl"
            else
                if [ "$dry" = 1 ]; then say "  [dry-run] append PATH line to $rcs"; else
                    printf '\n%s\nexport PATH="%s:$PATH"\n' "$marker" "$bindir" >> "$rcs"
                fi
                path_note="added $bindir to PATH in $rcs; open a new terminal (or: export PATH=\"$bindir:\$PATH\")"
            fi
        else
            path_note="$bindir is not on your PATH (--no-modify-path): add it to use beagleterm and bctl"
        fi ;;
esac

# ---- what is still missing (never installed with sudo from here) --------------------------------------
if [ "$os" = linux ] && [ "$dry" = 0 ]; then
    if ! { ldconfig -p 2>/dev/null | grep -q 'libwebkit2gtk-4\.1'; } \
        && ! ls /usr/lib*/libwebkit2gtk-4.1.so* /usr/lib/*/libwebkit2gtk-4.1.so* >/dev/null 2>&1; then
        warn "the window needs WebKitGTK 4.1, which is not installed. Install it once with your package manager:"
        if command -v apt-get >/dev/null 2>&1; then warn "  sudo apt install libwebkit2gtk-4.1-0 libnotify4"
        elif command -v dnf >/dev/null 2>&1; then warn "  sudo dnf install webkit2gtk4.1 libnotify"
        elif command -v pacman >/dev/null 2>&1; then warn "  sudo pacman -S webkit2gtk-4.1 libnotify"
        elif command -v zypper >/dev/null 2>&1; then warn "  sudo zypper install libwebkit2gtk-4_1-0 libnotify4"
        else warn "  (package: WebKitGTK 4.1 and libnotify)"; fi
        launch=0
    fi
fi

say ""
if [ "$dry" = 1 ]; then say "Dry run: nothing was changed."; exit 0; fi
say "BeagleTerm is installed. Start it from your app menu, or run: beagleterm"
[ -n "$path_note" ] && say "  ($path_note)"
say "Next: type  /wsl  or  /workspace user@host  in its prompt to open a session on another machine,"
say "and run  claude  (or another agent) in any terminal. Guide: https://dev.standardbeagle.com/beagle-term/guide/first-session/"
say "Re-run this command at any time to upgrade."

if [ "$launch" = 1 ] && [ "$dry" = 0 ]; then
    if [ "$os" = linux ] && [ -z "${DISPLAY:-}" ] && [ -z "${WAYLAND_DISPLAY:-}" ]; then
        :   # no desktop session here (SSH, a container): nothing to show a window on
    elif [ "$os" = darwin ]; then
        open "$mac_app" >/dev/null 2>&1 || ( nohup "$bindir/beagleterm" >/dev/null 2>&1 & )
    else
        ( nohup "$bindir/beagleterm" >/dev/null 2>&1 & )
    fi
fi

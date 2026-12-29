#!/usr/bin/env bash
# Installs the programs the cli-apps suite drives, at pinned versions, into one directory of its own.
#
#   cli-apps/setup.sh                 # everything
#   cli-apps/setup.sh yazi chafa      # only these
#   cli-apps/setup.sh --list
#
# Where: cli-apps/.programs (ignored by git), or BEAGLE_CLI_APPS_DIR. No root, nothing outside that directory.
# Every download is checked against a SHA-256 kept here or in locks/. A program that is already there at its pinned
# version is left alone. One that fails does not stop the others: its reason goes to failed/<program>.txt, which its
# specs show when they skip, and this script exits 1.
set -euo pipefail

here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
dir=${BEAGLE_CLI_APPS_DIR:-$here/.programs}
gh=https://github.com
all=(yazi chafa timg viu kitten ranger ncspot nvim image.nvim snacks.nvim btop lazygit fzf media notcurses)

if [[ ${1:-} == --list ]]; then printf '%s\n' "${all[@]}"; exit 0; fi
# Internal: this script calls itself with it for one program (see install_one).
only_recipe=''
if [[ ${1:-} == --recipe ]]; then only_recipe=$2; shift 2; set -- "$only_recipe"; fi
if [[ $(uname -sm) != 'Linux x86_64' ]]; then echo "setup.sh: only Linux on x86_64 is supported, this is $(uname -sm)" >&2; exit 2; fi
for tool in curl sha256sum tar unzip bzip2; do
  command -v "$tool" > /dev/null || { echo "setup.sh: $tool is needed" >&2; exit 2; }
done
wanted=("$@"); [[ $# -gt 0 ]] || wanted=("${all[@]}")
for name in "${wanted[@]}"; do
  [[ " ${all[*]} " == *" $name "* ]] || { echo "setup.sh: no program '$name'; --list names them" >&2; exit 2; }
done

if [[ -d $dir && ! -d $dir/installed && $(ls -A "$dir") ]]; then
  echo "setup.sh: $dir holds other files; name a directory for this alone in BEAGLE_CLI_APPS_DIR" >&2; exit 2
fi
mkdir -p "$dir"/{bin,apps,downloads,installed,failed,logs}
dir=$(cd "$dir" && pwd)
# The start scripts in bin/ and the programs' own build files hold this path unquoted.
[[ $dir =~ ^[A-Za-z0-9/._@+-]+$ ]] || { echo "setup.sh: the path $dir has a space or a special character; set BEAGLE_CLI_APPS_DIR" >&2; exit 2; }

# fetch <sha256> <url> <file name>: prints the path of the checked download.
fetch() {
  local file=$dir/downloads/$3
  if ! echo "$1  $file" | sha256sum --check > /dev/null 2>&1; then
    curl -fsSL --retry 3 --connect-timeout 20 --max-time 600 -o "$file.part" "$2" || { echo "could not download $2" >&2; return 1; }
    echo "$1  $file.part" | sha256sum --check > /dev/null 2>&1 || { echo "$2 does not have the SHA-256 it is pinned to" >&2; return 1; }
    mv "$file.part" "$file"
  fi
  echo "$file"
}

# fresh <program>: an empty directory for it.
fresh() { rm -rf "${dir:?}/apps/$1"; mkdir -p "$dir/apps/$1"; echo "$dir/apps/$1"; }

# launcher <name> <command line>: bin/<name> runs it with the arguments it is given.
launcher() {
  printf '#!/bin/sh\nexec %s "$@"\n' "$2" > "$dir/bin/$1.part"
  chmod +x "$dir/bin/$1.part"
  mv "$dir/bin/$1.part" "$dir/bin/$1"
}

# conda <environment> <lock file>: the packages the lock names, no solving.
conda() {
  rm -rf "${dir:?}/apps/$1"
  if [[ ! -x $dir/apps/micromamba/bin/micromamba ]]; then
    local a to
    a=$(fetch ac4e93e4e20c41525042e7c789efc6a3a615a954dfed52afebe83ddafe4199ad \
      https://conda.anaconda.org/conda-forge/linux-64/micromamba-2.10.0-1.tar.bz2 micromamba-2.10.0-1.tar.bz2)
    to=$(fresh micromamba)
    tar xjf "$a" -C "$to" bin/micromamba
  fi
  mamba create --yes --quiet --no-rc \
    --prefix "$dir/apps/$1" --file "$here/locks/$2"
}

# mamba <arguments>: micromamba, whose lists and caches otherwise go to the home folder.
mamba() {
  local cache=$dir/apps/conda-cache
  mkdir -p "$cache"
  HOME=$cache XDG_CACHE_HOME=$cache "$dir/apps/micromamba/bin/micromamba" "$1" --root-prefix "$cache" "${@:2}"
}

install_yazi() { # 26.9.1
  local a to
  a=$(fetch 9b9c39decccf8cb0ff53a7d637d38f8a79d93bbd0099f4ea9c619ef6bb392f5d \
    $gh/sxyazi/yazi/releases/download/v26.9.1/yazi-x86_64-unknown-linux-musl.zip yazi-26.9.1.zip)
  to=$(fresh yazi)
  unzip -q "$a" -d "$to"
  launcher yazi "$to/yazi-x86_64-unknown-linux-musl/yazi"
}

install_chafa() { # 1.18.3
  local a to
  a=$(fetch 36b48db32ad54dcd2c54ae8876caad2dfc24873e590de71027060fdb4f452b46 \
    https://hpjansson.org/chafa/releases/static/chafa-1.18.3-1-x86_64-linux-gnu.tar.gz chafa-1.18.3.tar.gz)
  to=$(fresh chafa)
  tar xzf "$a" -C "$to" --strip-components=1
  launcher chafa "$to/chafa"
}

install_timg() { # 1.6.3
  local a to
  a=$(fetch 25fd93a0384588aced0a83887838b829ff8456e32588a367b38e7cc762ead9cf \
    $gh/hzeller/timg/releases/download/v1.6.3/timg-v1.6.3-x86_64.AppImage timg-1.6.3.AppImage)
  to=$(fresh timg)
  install -m 755 "$a" "$to/timg.AppImage"
  (cd "$to" && ./timg.AppImage --appimage-extract > /dev/null) # unpacked, so that it runs without FUSE
  launcher timg "$to/squashfs-root/AppRun"
}

install_viu() { # 1.8.0
  local a to
  a=$(fetch 82082009a6d19553d7a329411296ab14c9090c2a04745c8da7e6f99ec7f459c1 \
    $gh/atanunq/viu/releases/download/v1.8.0/viu-x86_64-unknown-linux-musl viu-1.8.0)
  to=$(fresh viu)
  install -m 755 "$a" "$to/viu"
  launcher viu "$to/viu"
}

install_kitten() { # kitty 0.51.1
  local a to
  a=$(fetch 086a767464c1cbbbe93ed0fcd656047d9771fb6b79d30cd00f5a81f8d2525d1d \
    $gh/kovidgoyal/kitty/releases/download/v0.51.1/kitten-linux-amd64 kitten-0.51.1)
  to=$(fresh kitten)
  install -m 755 "$a" "$to/kitten"
  launcher kitten "$to/kitten"
}

install_ranger() { # 1.9.4, on the Python of `media`
  local a to
  a=$(fetch bee308b636137b9135111fc795a57cdbb95257f2670101042ac3d7747dec32c8 \
    https://files.pythonhosted.org/packages/source/r/ranger-fm/ranger_fm-1.9.4.tar.gz ranger-1.9.4.tar.gz)
  to=$(fresh ranger)
  tar xzf "$a" -C "$to" --strip-components=1
  # The release archive has no start script; this is what its installed one does.
  launcher ranger "env PYTHONPATH=$to $dir/apps/media/bin/python3 -c 'import sys, ranger; sys.exit(ranger.main())'"
}

install_ncspot() { # 1.5.1
  local a to
  a=$(fetch cc9fa6a146efeaf2582c19ea05c7632bf97014274bfc9b3f2101a21176d0978b \
    $gh/hrkfdn/ncspot/releases/download/v1.5.1/ncspot-v1.5.1-linux-x86_64.tar.gz ncspot-1.5.1.tar.gz)
  to=$(fresh ncspot)
  tar xzf "$a" -C "$to"
  launcher ncspot "$to/ncspot"
}

install_nvim() { # 0.13.0
  local a to
  a=$(fetch c5729f72f4e1928b5a986237f6b9e0751471724734389c3d6110dab857a805a0 \
    $gh/neovim/neovim/releases/download/v0.13.0/nvim-linux-x86_64.tar.gz nvim-0.13.0.tar.gz)
  to=$(fresh nvim)
  tar xzf "$a" -C "$to" --strip-components=1
  launcher nvim "$to/bin/nvim"
}

install_image.nvim() { # 1.5.1; loaded from apps/image.nvim by the spec
  local a to
  a=$(fetch 629a61b2067b9c1f563474d1ec002e5023a86b56388ea442a893c0b2d4608949 \
    $gh/3rd/image.nvim/archive/refs/tags/v1.5.1.tar.gz image.nvim-1.5.1.tar.gz)
  to=$(fresh image.nvim)
  tar xzf "$a" -C "$to" --strip-components=1
}

install_snacks.nvim() { # 2.32.0; loaded from apps/snacks.nvim by the spec
  local a to
  a=$(fetch dc13d4688739b4763713e89406f73c4d9bfcfec3725a976ddf82acb17a0848fd \
    $gh/folke/snacks.nvim/archive/refs/tags/v2.32.0.tar.gz snacks.nvim-2.32.0.tar.gz)
  to=$(fresh snacks.nvim)
  tar xzf "$a" -C "$to" --strip-components=1
}

install_btop() { # 1.4.8
  local a to
  a=$(fetch af589cf82cc9ea9c29ce050b9239a13bef2d1492256d476156e1054a42ce89ad \
    $gh/aristocratos/btop/releases/download/v1.4.8/btop-x86_64-unknown-linux-musl.tar.gz btop-1.4.8.tar.gz)
  to=$(fresh btop)
  tar xzf "$a" -C "$to"
  launcher btop "$to/btop/bin/btop"
}

install_lazygit() { # 0.69.0
  local a to
  a=$(fetch d4455e225c3bf0647175fec5469ba0bd0e356f165d6606c0ea7691d7d1f08108 \
    $gh/jesseduffield/lazygit/releases/download/v0.69.0/lazygit_0.69.0_linux_x86_64.tar.gz lazygit-0.69.0.tar.gz)
  to=$(fresh lazygit)
  tar xzf "$a" -C "$to"
  launcher lazygit "$to/lazygit"
}

install_fzf() { # 0.77.0, with the image preview script of the same release
  local a script to
  a=$(fetch 20d43040c0e5f188a0c7b24590dd77b7a8ad511dadd37407312ecbdeb7a28831 \
    $gh/junegunn/fzf/releases/download/v0.77.0/fzf-0.77.0-linux_amd64.tar.gz fzf-0.77.0.tar.gz)
  script=$(fetch d90c017e9dc82aab73423cb82e459cb69d9846fde085ebf1b2b66c4911c04f27 \
    https://raw.githubusercontent.com/junegunn/fzf/v0.77.0/bin/fzf-preview.sh fzf-preview-0.77.0.sh)
  to=$(fresh fzf)
  tar xzf "$a" -C "$to"
  install -m 755 "$script" "$to/fzf-preview.sh"
  launcher fzf "$to/fzf"
  launcher fzf-preview.sh "$to/fzf-preview.sh"
}

install_media() { # mpv 0.42.0, ImageMagick 7.1.2-31, file, Python 3.13
  conda media media.lock
  local tool
  for tool in mpv magick file; do launcher "$tool" "$dir/apps/media/bin/$tool"; done
}

install_notcurses() { # 3.0.18; no Linux binaries are published, so it is built here
  local a src env=$dir/apps/notcurses-env
  conda notcurses-env notcurses.lock
  a=$(fetch 229c6ee7448019c1a4b277df2c47ec0bf3a2ea18bde4f91d96232fc9387a4ea1 \
    $gh/dankamongmen/notcurses/archive/refs/tags/v3.0.18.tar.gz notcurses-3.0.18.tar.gz)
  src=$(fresh notcurses-src)
  tar xzf "$a" -C "$src" --strip-components=1
  # `run` sets the environment's compiler and flags; $CMAKE_ARGS is one of them.
  mamba run --prefix "$env" bash -euc '
    cd "$1"
    cmake -S . -B build -G Ninja $CMAKE_ARGS -DCMAKE_BUILD_TYPE=Release -DCMAKE_PREFIX_PATH="$2" \
      -DCMAKE_INSTALL_PREFIX="$2" -DCMAKE_INSTALL_LIBDIR=lib -DCMAKE_INSTALL_RPATH="$2/lib" \
      -DUSE_PANDOC=OFF -DUSE_DOXYGEN=OFF -DUSE_POC=OFF -DUSE_STATIC=OFF -DBUILD_TESTING=OFF
    cmake --build build --parallel "${CMAKE_BUILD_PARALLEL_LEVEL:-2}"
    cmake --install build
  ' build "$src" "$env"
  rm -rf "${dir:?}/apps/notcurses-src"
  launcher notcurses-info "$env/bin/notcurses-info"
  launcher ncplayer "$env/bin/ncplayer"
}

# The recipe is the version: a changed function, or lock, installs again.
recipe() { { declare -f "install_$1" fetch fresh launcher; case $1 in media|notcurses) declare -f conda mamba; cat "$here/locks/$1.lock";; esac; } | sha256sum | cut -d' ' -f1; }

install_one() {
  local name=$1 stamp=$dir/installed/$1 log=$dir/logs/$1.log
  if [[ -f $stamp && $(cat "$stamp") == "$(recipe "$name")" ]]; then echo "  $name: already there"; return 0; fi
  rm -f "$stamp"
  # A process of its own: `set -e` does not hold inside a function that is called in a condition.
  if bash "$here/setup.sh" --recipe "$name" > "$log" 2>&1; then
    recipe "$name" > "$stamp"
    rm -f "$dir/failed/$name.txt"
    echo "  $name: installed"
  else
    echo "installing it failed: $(grep -v '^[[:space:]]*$' "$log" | tail -1)" > "$dir/failed/$name.txt"
    echo "  $name: FAILED, see $log" >&2
    return 1
  fi
}

if [[ $only_recipe ]]; then "install_$only_recipe"; exit; fi

echo "Installing into $dir"
rm -rf "${dir:?}/apps/micromamba" # the conda recipes fetch the pinned one
# All at once: each writes only its own directories, and most of the time is downloads. The two conda environments share
# micromamba and a package cache, so they go one after the other.
pids=() failures=0 conda_wanted=()
for name in "${wanted[@]}"; do
  case $name in
    media|notcurses) conda_wanted+=("$name") ;;
    *) install_one "$name" & pids+=($!) ;;
  esac
done
for name in "${conda_wanted[@]}"; do install_one "$name" || failures=$((failures + 1)); done
rm -rf "${dir:?}/apps/conda-cache" # over 1 GB of archives; the environments do not need it
for pid in "${pids[@]}"; do wait "$pid" || failures=$((failures + 1)); done
if [[ $failures -gt 0 ]]; then echo "$failures program(s) not installed; their specs skip and say why" >&2; exit 1; fi
echo "Done. Run the suite with: pnpm test:cli-apps"

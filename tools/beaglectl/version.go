package main

import (
	"runtime/debug"
	"strings"
)

// unstampedVersion is what `version` holds when no build stamped one. The packages and the release
// binaries set it with `-ldflags "-X main.version=<v>"` (scripts/build.sh, release.yml).
const unstampedVersion = "0.1.0"

// A `go install github.com/standardbeagle/beagle-term/tools/beaglectl@<ref>` build has no ldflags,
// but the go command records the module version it fetched (a tag such as v1.4.0, or a pseudo-version
// for a commit). Report that rather than a made-up 0.1.0. A local `go build` records "(devel)", and
// keeps the default.
func init() {
	if version != unstampedVersion {
		return
	}
	if v := moduleVersion(debug.ReadBuildInfo); v != "" {
		version = v
	}
}

func moduleVersion(read func() (*debug.BuildInfo, bool)) string {
	info, ok := read()
	if !ok || info == nil {
		return ""
	}
	v := info.Main.Version
	if v == "" || v == "(devel)" {
		return ""
	}
	return strings.TrimPrefix(v, "v")
}

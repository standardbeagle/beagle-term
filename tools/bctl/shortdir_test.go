package main

import (
	"os"
	"runtime"
	"testing"
)

// shortTempDir is t.TempDir() for anything that binds a Unix socket, or computes a socket path,
// under it: a fresh directory, removed when the test ends, short enough that a socket under it
// fits sun_path (108 bytes on Linux, 104 on macOS) with room for the deepest name a test uses
// (beagle-term-<instance>/session-server.sock.key).
//
// t.TempDir() is <TMPDIR>/<test name, up to 64 bytes><digits>/001, and a task runner's TMPDIR is
// itself nested (fleet-run's /tmp/fr.XXXXXX/t, then tman's tman-XXXXXX/t inside it), so a bind
// there failed with "bind: invalid argument" and discovery refused the runtime dir as too long.
// Like SocketPathBuilder's short-folder fallback: TMPDIR while it is short, else /tmp.
//
// This file holds the helper ALONE: it is the Go tree's one place allowed to name the shared temp
// directory (test-hygiene R9's TempHelpers), so nothing else may live here. Its test is in
// shortdir_fit_test.go, under the rule like every other test.
func shortTempDir(t *testing.T) string {
	t.Helper()
	root := os.TempDir()
	if len(root) > shortRootMax && runtime.GOOS != "windows" {
		root = "/tmp"
	}
	dir, err := os.MkdirTemp(root, "bt")
	if err != nil {
		t.Fatalf("short temp dir: %v", err)
	}
	t.Cleanup(func() { os.RemoveAll(dir) })
	return dir
}

// shortRootMax leaves the directory at most ~53 bytes (root + /btNNNNNNNNNN), so 50 remain for
// what a test puts under it within macOS's 104.
const shortRootMax = 40

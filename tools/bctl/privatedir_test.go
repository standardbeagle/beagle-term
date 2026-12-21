package main

import (
	"os"
	"testing"
)

// privateTempDir is t.TempDir() made 0700, as the daemon makes its socket directory: bctl connects to no socket in a
// directory others could write in (safesock.go), and t.TempDir's mode follows the umask.
func privateTempDir(t *testing.T) string {
	t.Helper()
	dir := t.TempDir()
	if err := os.Chmod(dir, 0o700); err != nil {
		t.Fatal(err)
	}
	return dir
}

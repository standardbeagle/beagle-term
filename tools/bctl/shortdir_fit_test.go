package main

import (
	"runtime"
	"testing"
)

func TestShortTempDirFitsASocketUnderAnyTMPDIR(t *testing.T) {
	if runtime.GOOS == "windows" {
		t.Skip("the short fallback is for Unix runners")
	}
	// A deep TMPDIR like a task runner's; only its length matters (shortTempDir falls back past 40 bytes).
	t.Setenv("TMPDIR", "/work/fr.Nm7MAN/t/tman-Kwz8vj/t/a-runner-temp-dir-much-longer-than-any-socket-allows")
	dir := shortTempDir(t)
	if n := len(dir + "/beagle-term-dev/session-server.sock.key"); n > 104 {
		t.Fatalf("socket path under %s is %d bytes", dir, n)
	}
}

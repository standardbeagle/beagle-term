package main

import (
	"os"
	"strconv"
	"sync"
)

// A long-lived beaglectl (`beaglectl mcp`, started once per agent session) keeps running the build it
// was started from after an upgrade replaces its install. Its tools then lag the window and daemon it
// talks to: a verb, an argument or a value they now take is unknown to it. staleBinaryNote says so,
// so a refusal that comes from that lag tells the agent the fix (reconnect the MCP server) instead of
// reading as a bug in the window.

var startExe struct {
	once sync.Once
	path string
	info os.FileInfo
}

// noteStartExe records which file this process was started from. Called at startup; it is also
// called lazily, which is only right as long as no upgrade has happened yet — hence the startup call.
func noteStartExe() {
	startExe.once.Do(func() {
		p, err := os.Executable()
		if err != nil {
			return
		}
		if fi, err := os.Stat(p); err == nil {
			startExe.path, startExe.info = p, fi
		}
	})
}

// exeReplacedAt reports whether the file at path is no longer the file described by started.
func exeReplacedAt(path string, started os.FileInfo) bool {
	if path == "" || started == nil {
		return false
	}
	now, err := os.Stat(path)
	if err != nil {
		return os.IsNotExist(err)
	}
	return !os.SameFile(started, now) || !now.ModTime().Equal(started.ModTime()) || now.Size() != started.Size()
}

// staleBinaryNote is "" while this process still runs the beaglectl installed at its path.
func staleBinaryNote() string {
	noteStartExe()
	if !exeReplacedAt(startExe.path, startExe.info) {
		return ""
	}
	return "This beaglectl (pid " + strconv.Itoa(os.Getpid()) + ") is older than the one now installed at " + startExe.path +
		": an upgrade replaced it after it started. Reconnect the beagleterm MCP server (/mcp) to use the current one"
}

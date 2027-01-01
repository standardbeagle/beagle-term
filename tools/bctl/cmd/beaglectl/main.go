// Command beaglectl is the compatibility shim for the tool's old name. The tool is bctl now
// (pronounced "beagle control", or "B control"); this runs the bctl beside it with the same
// arguments, standard streams and exit code, so the hooks, MCP registrations and scripts that still
// say beaglectl keep working while they move over. It says so on stderr at most once a day, and
// never for `beaglectl mcp`, whose stdio belongs to the MCP client.
//
// It holds no logic of its own: delete it once nothing calls beaglectl.
package main

import (
	"fmt"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"time"

	"github.com/standardbeagle/beagle-term/tools/bctl/internal/passthrough"
)

const (
	newName = "bctl"
	oldName = "beaglectl"
	// noticeEvery bounds the deprecation line: a hook runs on every prompt and tool call, and one
	// line a day is enough to be seen without filling a transcript.
	noticeEvery = 24 * time.Hour
)

func main() {
	target, err := findBctl()
	if err != nil {
		fmt.Fprintf(os.Stderr, "%s: %v\n", oldName, err)
		os.Exit(127)
	}
	args := os.Args[1:]
	if wantsNotice(args) && noticeDue(stampFile(), time.Now()) {
		fmt.Fprintf(os.Stderr, "%s: this command is %s now (pronounced beagle control, or B control); run %s - the name %s goes away in a later release.\n",
			oldName, newName, newName, oldName)
	}
	os.Exit(passthrough.Run(oldName, target, args))
}

// findBctl returns the bctl that ships beside this shim (every package installs the two together),
// else the one on PATH.
func findBctl() (string, error) {
	name := newName
	if runtime.GOOS == "windows" {
		name += ".exe"
	}
	if self, err := os.Executable(); err == nil {
		if resolved, err := filepath.EvalSymlinks(self); err == nil {
			self = resolved
		}
		candidate := filepath.Join(filepath.Dir(self), name)
		if info, err := os.Stat(candidate); err == nil && !info.IsDir() {
			return candidate, nil
		}
	}
	if p, err := exec.LookPath(newName); err == nil {
		return p, nil
	}
	return "", fmt.Errorf("%s was renamed %s, and no %s was found beside this program or on PATH; reinstall BeagleTerm", oldName, newName, newName)
}

// wantsNotice reports whether this call may print the deprecation line: never for the MCP server,
// whose client owns the process's streams.
func wantsNotice(args []string) bool {
	return len(args) == 0 || args[0] != "mcp"
}

// stampFile is where the time of the last notice is kept ("" when there is no cache directory).
func stampFile() string {
	dir, err := os.UserCacheDir()
	if err != nil || dir == "" {
		return ""
	}
	return filepath.Join(dir, newName, "beaglectl-notice")
}

// noticeDue reports whether the line is due (none in the last noticeEvery) and, when it is, records
// now. Without a usable stamp file it stays quiet rather than print on every call.
func noticeDue(stamp string, now time.Time) bool {
	if stamp == "" {
		return false
	}
	if info, err := os.Stat(stamp); err == nil && now.Sub(info.ModTime()) < noticeEvery {
		return false
	}
	if err := os.MkdirAll(filepath.Dir(stamp), 0o700); err != nil {
		return false
	}
	if err := os.WriteFile(stamp, nil, 0o600); err != nil {
		return false
	}
	_ = os.Chtimes(stamp, now, now)
	return true
}

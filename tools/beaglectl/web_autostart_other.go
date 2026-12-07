//go:build !windows

package main

import (
	"os"
	"runtime"
)

func defaultAutostartStore() autostartStore {
	return newFileAutostartStore(runtime.GOOS, homeDir(), os.Getenv("XDG_CONFIG_HOME"))
}

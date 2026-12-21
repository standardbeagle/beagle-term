//go:build !windows

package main

import (
	"os"
	"os/exec"
	"strings"
	"syscall"
)

// guardExec replaces this process with argv: the tool keeps the terminal's pid, signals and exit status.
func guardExec(argv []string, env []string) error {
	path := argv[0]
	if !strings.ContainsRune(path, os.PathSeparator) {
		p, err := exec.LookPath(path)
		if err != nil {
			return err
		}
		path = p
	}
	return syscall.Exec(path, argv, env)
}

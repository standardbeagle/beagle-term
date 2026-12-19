//go:build !windows

package main

import (
	"fmt"
	"os"
	"syscall"
)

// run replaces this process with bctl: same pid, streams, signals and exit code, as if bctl had
// been started directly. It returns only when the exec itself fails.
func run(target string, args []string) int {
	err := syscall.Exec(target, append([]string{target}, args...), os.Environ())
	fmt.Fprintf(os.Stderr, "%s: could not run %s: %v\n", oldName, target, err)
	return 126
}

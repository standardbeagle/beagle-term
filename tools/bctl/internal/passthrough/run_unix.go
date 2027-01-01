//go:build !windows

package passthrough

import (
	"fmt"
	"os"
	"syscall"
)

// Run replaces this process with target: same pid, streams, signals and exit code, as if target had
// been started directly. It returns only when the exec itself fails, which it says as shim.
func Run(shim, target string, args []string) int {
	err := syscall.Exec(target, append([]string{target}, args...), os.Environ())
	fmt.Fprintf(os.Stderr, "%s: could not run %s: %v\n", shim, target, err)
	return 126
}

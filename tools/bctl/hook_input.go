package main

import "io"

// hookInputLimit bounds what a hook reads from its stdin.
var hookInputLimit int64 = 4 << 20

// readHookInput reads a hook's stdin, at most limit bytes.
func readHookInput(in io.Reader, limit int64) ([]byte, error) {
	return io.ReadAll(io.LimitReader(in, limit))
}

package main

import (
	"fmt"
	"io"
)

// hookInputLimit bounds what a hook reads from its stdin (an agent's hook payload: a prompt, a tool call).
var hookInputLimit int64 = 4 << 20

// readHookInput reads a hook's stdin, at most limit bytes. More than that is an error naming the limit: it used to
// be cut short silently and then read as a truncated payload or reported as "not JSON".
func readHookInput(in io.Reader, limit int64) ([]byte, error) {
	raw, err := io.ReadAll(io.LimitReader(in, limit+1))
	if err != nil {
		return nil, err
	}
	if int64(len(raw)) > limit {
		return nil, fmt.Errorf("hook input is over %d bytes", limit)
	}
	return raw, nil
}

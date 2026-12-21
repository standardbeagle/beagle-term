package main

import (
	"bufio"
	"errors"
	"fmt"
)

// The daemon reads at most JsonRpcProtocol.MaxFrameChars UTF-16 units in one frame and drops the connection past it.
// bctl holds its own frames to the same limit.

// maxRequestChars is the longest request, in UTF-16 units, bctl sends (a test narrows it).
var maxRequestChars = 128 * 1024 * 1024

// maxReplyBytes is the longest line bctl reads, from the daemon or from an MCP client: a 128M-unit frame is at most
// three UTF-8 bytes a unit (a test narrows it).
var maxReplyBytes = 3 * 128 * 1024 * 1024

// errFrameTooLarge is what an oversized frame, either way, is reported as.
var errFrameTooLarge = errors.New("frame too large")

// readBoundedLine reads one line (without needing it whole in the reader's buffer) and refuses one longer than
// maxReplyBytes. A line refused that way leaves the stream mid-frame: the caller must not read it again.
func readBoundedLine(r *bufio.Reader) ([]byte, error) {
	var line []byte
	for {
		chunk, err := r.ReadSlice('\n')
		if len(line)+len(chunk) > maxReplyBytes {
			return nil, fmt.Errorf("%w: a line over %d bytes", errFrameTooLarge, maxReplyBytes)
		}
		line = append(line, chunk...)
		if err == bufio.ErrBufferFull {
			continue
		}
		return line, err
	}
}

// utf16Units is the length of s as the daemon counts it (a .NET string's Length).
func utf16Units(s []byte) int {
	n := 0
	for _, r := range string(s) {
		if r >= 0x10000 {
			n += 2
		} else {
			n++
		}
	}
	return n
}

// requestTooLarge is the error for a request of units UTF-16 units, or nil when it fits.
func requestTooLarge(method string, data []byte) error {
	if len(data) <= maxRequestChars {
		return nil // a UTF-8 byte count is never below the UTF-16 unit count
	}
	if units := utf16Units(data); units > maxRequestChars {
		return fmt.Errorf("%w: the %s request is %d characters; the session server reads at most %d in one frame (send less, or in parts)",
			errFrameTooLarge, method, units, maxRequestChars)
	}
	return nil
}

//go:build linux

package main

import (
	"io"
	"os"
	"syscall"
)

// writeTerminalDevice writes s to a terminal device without making it this process's controlling terminal: a
// hook with no controlling terminal is a session leader, and a plain open of a tty would acquire one.
func writeTerminalDevice(dev, s string) error {
	f, err := os.OpenFile(dev, os.O_WRONLY|syscall.O_NOCTTY, 0)
	if err != nil {
		return err
	}
	defer f.Close()
	_, err = io.WriteString(f, s)
	return err
}

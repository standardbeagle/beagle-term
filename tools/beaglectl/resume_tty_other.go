//go:build !linux

package main

import "errors"

// writeTerminalDevice is Linux-only: elsewhere the hook has no /proc to find claude's terminal by.
func writeTerminalDevice(dev, s string) error {
	return errors.New("not supported on this host")
}

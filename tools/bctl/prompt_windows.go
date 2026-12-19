//go:build windows

package main

import (
	"bufio"
	"fmt"
	"os"
	"strings"
	"syscall"
	"unsafe"
)

var (
	kernel32           = syscall.NewLazyDLL("kernel32.dll")
	procGetConsoleMode = kernel32.NewProc("GetConsoleMode")
	procSetConsoleMode = kernel32.NewProc("SetConsoleMode")
)

const enableEchoInput = 0x0004

// promptHidden reads one line from the console with echo off (see the Unix version for why).
func promptHidden(prompt string) (string, error) {
	in, err := os.OpenFile("CONIN$", os.O_RDWR, 0)
	if err != nil {
		return "", fmt.Errorf("no console to prompt on; pipe the value on stdin or use --from-env")
	}
	defer in.Close()
	outf, err := os.OpenFile("CONOUT$", os.O_RDWR, 0)
	if err != nil {
		return "", fmt.Errorf("no console to prompt on; pipe the value on stdin or use --from-env")
	}
	defer outf.Close()
	var mode uint32
	h := in.Fd()
	if r, _, _ := procGetConsoleMode.Call(h, uintptr(unsafe.Pointer(&mode))); r == 0 {
		return "", fmt.Errorf("could not turn off echo; pipe the value on stdin or use --from-env")
	}
	if r, _, _ := procSetConsoleMode.Call(h, uintptr(mode&^enableEchoInput)); r == 0 {
		return "", fmt.Errorf("could not turn off echo; pipe the value on stdin or use --from-env")
	}
	defer func() {
		procSetConsoleMode.Call(h, uintptr(mode))
		fmt.Fprintln(outf)
	}()
	fmt.Fprint(outf, prompt)
	line, err := bufio.NewReader(in).ReadString('\n')
	if err != nil && line == "" {
		return "", err
	}
	return strings.TrimRight(line, "\r\n"), nil
}

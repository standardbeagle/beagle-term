//go:build windows

package main

import (
	"syscall"
	"unsafe"
)

// webDetachAttr: its own process group, so this console's Ctrl+C does not reach the web host, and no
// console window (beagle-web is a console app; CREATE_NO_WINDOW keeps it from opening one).
func webDetachAttr() *syscall.SysProcAttr {
	const createNoWindow = 0x08000000
	return &syscall.SysProcAttr{CreationFlags: syscall.CREATE_NEW_PROCESS_GROUP | createNoWindow}
}

var (
	webKernel32              = syscall.NewLazyDLL("kernel32.dll")
	procOpenEventW           = webKernel32.NewProc("OpenEventW")
	procSetEvent             = webKernel32.NewProc("SetEvent")
	procProcessIdToSessionId = webKernel32.NewProc("ProcessIdToSessionId")
)

func sessionOf(pid uint32) (int, bool) {
	var session uint32
	r, _, _ := procProcessIdToSessionId.Call(uintptr(pid), uintptr(unsafe.Pointer(&session)))
	return int(session), r != 0
}

// requestWebStop sets the web host's exit event (WebHostExitEvent): Windows has no SIGTERM, and a console app
// started with no window has no Ctrl+C to receive. False when it has none (a build from before the event), and
// the caller kills it instead.
func requestWebStop(pid int) bool {
	const eventModifyState = 0x0002
	target, ok := sessionOf(uint32(pid))
	if !ok {
		return false
	}
	self, ok := sessionOf(uint32(syscall.Getpid()))
	if !ok {
		return false
	}
	name, err := syscall.UTF16PtrFromString(webExitEventName(pid, target, self))
	if err != nil {
		return false
	}
	h, _, _ := procOpenEventW.Call(eventModifyState, 0, uintptr(unsafe.Pointer(name)))
	if h == 0 {
		return false
	}
	defer syscall.CloseHandle(syscall.Handle(h))
	r, _, _ := procSetEvent.Call(h)
	return r != 0
}

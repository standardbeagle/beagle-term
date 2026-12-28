package main

import (
	"os"
	"os/exec"
	"os/signal"
	"syscall"
)

// leaveInterruptToChild keeps Ctrl+C from ending bctl while it waits for a child in the same terminal, so
// that the child's own answer to it counts. Call the result once the child has ended.
//
// Never signal.Ignore: an ignored signal stays ignored through exec, a handled one is reset to its default,
// so the child and all it starts could not be stopped with Ctrl+C. One that is ignored already (a job a
// shell started in the background) stays so, for the child too.
func leaveInterruptToChild() func() {
	if signal.Ignored(os.Interrupt) {
		return func() {}
	}
	// Never read: Notify drops what does not fit, and its handler is all that is wanted.
	caught := make(chan os.Signal, 1)
	signal.Notify(caught, os.Interrupt)
	return func() { signal.Stop(caught) }
}

// childExitCode is what a shell reports for a child that ended with an error: its own code, or 128 + the signal
// that ended it (130 after Ctrl+C).
func childExitCode(ended *exec.ExitError) int {
	if ws, ok := ended.Sys().(syscall.WaitStatus); ok && ws.Signaled() {
		return 128 + int(ws.Signal())
	}
	return ended.ExitCode()
}

package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"time"
)

// The hub step guard's client (`bctl guard run <tool> -- args`), started by the shims the session server puts first on
// a terminal's PATH where tman holds runs small. The rule is the daemon's (HubStepGuard: who started the step, what it
// weighs, what to run): this finds the real tool, asks guard.check, and does what the answer says. It decides nothing,
// and a daemon that does not answer runs the tool as it is: a broken guard must never stop a terminal.

const (
	guardDirEnv     = "BEAGLE_HUB_GUARD_DIR"
	guardAskTimeout = 5 * time.Second
	guardRefused    = 126
)

// guardAnswer is guard.check's reply.
type guardAnswer struct {
	Action   string   `json:"action"`
	Exec     []string `json:"exec"`
	Message  string   `json:"message"`
	ExitCode *int     `json:"exitCode"`
}

func cmdGuard(args []string) {
	if len(args) < 2 || args[0] != "run" {
		fmt.Fprintln(os.Stderr, "usage: bctl guard run <tool> -- [args...]   (the hub step guard's shims call this)")
		os.Exit(2)
	}
	tool, rest := args[1], args[2:]
	if len(rest) > 0 && rest[0] == "--" {
		rest = rest[1:]
	}
	os.Exit(guardRun(tool, rest, os.Getenv, guardAsk, guardExec, func(string, error) {}, os.Stderr))
}

// guardRun is the client's whole job, its effects passed in: find the real tool past the shims, ask, then exec the
// answer, or print the refusal and return its status.
func guardRun(tool string, args []string, getenv func(string) string,
	ask func(params map[string]any) (*guardAnswer, error), execv func(argv []string, env []string) error,
	failOpen func(tool string, err error), stderr io.Writer) int {
	real := guardFindReal(tool, getenv("PATH"), getenv(guardDirEnv))
	if real == "" {
		fmt.Fprintf(stderr, "%s: command not found (past BeagleTerm's hub step guard)\n", tool)
		return 127
	}
	argv := append([]string{real}, args...)
	params := map[string]any{"tool": tool, "real": real, "args": args, "pid": os.Getpid()}
	if t := guardFindReal("tman", getenv("PATH"), getenv(guardDirEnv)); t != "" {
		params["tman"] = t
	}
	if a, err := ask(params); err == nil && a != nil {
		switch {
		case a.Action == "refuse" || len(a.Exec) == 0:
			msg := a.Message
			if msg == "" {
				msg = "refused by BeagleTerm's hub step guard"
			}
			fmt.Fprintf(stderr, "%s: %s\n", tool, msg)
			if a.ExitCode != nil {
				return *a.ExitCode
			}
			return guardRefused
		default:
			argv = a.Exec
		}
	}
	if err := execv(argv, os.Environ()); err != nil {
		fmt.Fprintf(stderr, "%s: %v\n", tool, err)
		return 126
	}
	return 0
}

// guardFindReal is the first executable named tool on path that is not in the shim directory.
func guardFindReal(tool, path, shimDir string) string {
	skip := filepath.Clean(shimDir)
	for _, dir := range filepath.SplitList(path) {
		if dir == "" {
			dir = "."
		}
		if shimDir != "" && filepath.Clean(dir) == skip {
			continue
		}
		p := filepath.Join(dir, tool)
		if fi, err := os.Stat(p); err == nil && !fi.IsDir() && fi.Mode()&0o111 != 0 {
			return p
		}
	}
	return ""
}

// guardAsk asks the terminal's daemon, bounded: no answer in guardAskTimeout is no answer.
func guardAsk(params map[string]any) (*guardAnswer, error) {
	type result struct {
		a   *guardAnswer
		err error
	}
	done := make(chan result, 1)
	go func() {
		c, err := ConnectDaemon()
		if err != nil {
			done <- result{nil, err}
			return
		}
		defer c.Close()
		raw, err := c.Call("guard.check", params)
		if err != nil {
			done <- result{nil, err}
			return
		}
		var a guardAnswer
		if err := json.Unmarshal(raw, &a); err != nil {
			done <- result{nil, err}
			return
		}
		done <- result{&a, nil}
	}()
	select {
	case r := <-done:
		return r.a, r.err
	case <-time.After(guardAskTimeout):
		return nil, errors.New("the session server did not answer")
	}
}

const guardFailOpenLog = "hub-guard-fail-open.jsonl"

// guardLogFailOpen: RED stub.
func guardLogFailOpen(dir, tool string, args []string, cause error, at time.Time, maxBytes int64) error {
	return errors.New("not implemented")
}

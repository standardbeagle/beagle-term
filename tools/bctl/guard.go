package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"slices"
	"strconv"
	"strings"
	"time"
)

// The hub step guard's client (`bctl guard run <tool> -- args`), started by the shims the session server puts first on
// a terminal's PATH where tman holds runs small. The rule is the daemon's (HubStepGuard: who started the step, what it
// weighs, what to run): this finds the real tool, asks guard.check, and does what the answer says. It decides nothing,
// and a daemon that does not answer runs the tool as it is: a broken guard must never stop a terminal.
//
// The next tool on PATH may be another wrapper that looks the tool up from the front of PATH again and so hands the step
// straight back: tman's shims do. So the guard names two tools: real, the next one, and bare, the next one that is no
// wrapper. What must not come back runs bare: the child of the `tman run` the daemon answers with (a new pid, which
// tman's shim does not know again: 17 nested runs of one `go vet .` on the hub, 2026-12-28), a step no daemon answered
// for, and a step this process already handed to real once (guardPassEnv).

const (
	guardDirEnv = "BEAGLE_HUB_GUARD_DIR"
	// guardPassEnv is "<pid> <tool>" of the step this process handed to a wrapper: exec keeps the pid, so a step that
	// comes back carries its own pid, and a child that inherits the variable does not.
	guardPassEnv    = "BEAGLE_HUB_GUARD_PASS"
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
	failOpen := func(tool string, err error) {
		if e := guardLogFailOpen(stateDir(currentPathSettings()), tool, rest, err, time.Now(), guardFailOpenLogBytes); e != nil {
			fmt.Fprintf(os.Stderr, "%s: BeagleTerm's hub step guard could not ask the session server (%v) nor log it (%v); running it as is\n", tool, err, e)
		}
	}
	os.Exit(guardRun(tool, rest, os.Getenv, guardAsk, guardExec, failOpen, os.Stderr))
}

// guardRun is the client's whole job, its effects passed in: find the tool past the shims, ask, then exec the answer, or
// print the refusal and return its status.
func guardRun(tool string, args []string, getenv func(string) string,
	ask func(params map[string]any) (*guardAnswer, error), execv func(argv []string, env []string) error,
	failOpen func(tool string, err error), stderr io.Writer) int {
	bare := guardFindBare(tool, getenv("PATH"), getenv(guardDirEnv))
	if bare == "" {
		fmt.Fprintf(stderr, "%s: command not found (past BeagleTerm's hub step guard)\n", tool)
		return 127
	}
	real := guardFindReal(tool, getenv("PATH"), getenv(guardDirEnv))
	pass := strconv.Itoa(os.Getpid()) + " " + tool
	if getenv(guardPassEnv) == pass {
		real = bare // it came back: judged again, but never handed to the wrapper again
	}
	argv := append([]string{bare}, args...)
	params := map[string]any{"tool": tool, "real": real, "bare": bare, "args": args, "pid": os.Getpid()}
	if t := guardFindReal("tman", getenv("PATH"), getenv(guardDirEnv)); t != "" {
		params["tman"] = t
	}
	a, err := ask(params)
	if err == nil && a == nil {
		err = errors.New("the session server gave no answer")
	}
	if err != nil {
		failOpen(tool, err) // fail open: a broken guard never stops a terminal, but it leaves a trace
	} else {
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
			if i := slices.Index(argv, real); a.Action == "capped" && i >= 0 {
				argv[i] = bare // a daemon from before bare caps real, and bctl is updated without a daemon restart
			}
		}
	}
	env := guardEnvWithout(os.Environ(), guardPassEnv)
	if argv[0] == real && real != bare {
		env = append(env, guardPassEnv+"="+pass)
	}
	if err := execv(argv, env); err != nil {
		fmt.Fprintf(stderr, "%s: %v\n", tool, err)
		return 126
	}
	return 0
}

// guardFindReal is the first executable named tool on path that is not in the shim directory. It may be another wrapper.
func guardFindReal(tool, path, shimDir string) string {
	return guardFind(tool, path, shimDir, func(string) bool { return false })
}

// guardFindBare is the first executable named tool on path that is no wrapper: the tool itself.
func guardFindBare(tool, path, shimDir string) string {
	return guardFind(tool, path, shimDir, guardIsWrapper)
}

// guardIsWrapper says whether the executable at p is a PATH shim that would look the tool up again: one of tman's (by its
// directory, or by its script wherever it was put), or the hub step guard's own of another BeagleTerm instance.
func guardIsWrapper(p string) bool {
	if strings.HasSuffix(filepath.ToSlash(filepath.Dir(p)), "tman/shims") {
		return true
	}
	f, err := os.Open(p)
	if err != nil {
		return false
	}
	defer f.Close()
	head, err := io.ReadAll(io.LimitReader(f, 4096))
	if err != nil {
		return false
	}
	script := string(head)
	return strings.HasPrefix(script, "#!") && (strings.Contains(script, "TMAN_SHIM_PASS") ||
		strings.Contains(script, "tman-wrap") || strings.Contains(script, "BeagleTerm's hub step guard"))
}

// guardEnvWithout is env without the variable name.
func guardEnvWithout(env []string, name string) []string {
	kept := make([]string, 0, len(env)+1)
	for _, e := range env {
		if !strings.HasPrefix(e, name+"=") {
			kept = append(kept, e)
		}
	}
	return kept
}

func guardFind(tool, path, shimDir string, skipFile func(p string) bool) string {
	skip := filepath.Clean(shimDir)
	for _, dir := range filepath.SplitList(path) {
		if dir == "" {
			dir = "."
		}
		if shimDir != "" && filepath.Clean(dir) == skip {
			continue
		}
		p := filepath.Join(dir, tool)
		if fi, err := os.Stat(p); err == nil && !fi.IsDir() && fi.Mode()&0o111 != 0 && !skipFile(p) {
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

// Fail-open log: one JSON line per guarded step that ran without the daemon's answer, in the instance's state
// directory. It is the evidence of a guard that is not guarding (daemon down, too slow, an older daemon without
// guard.check). Bounded: past guardFailOpenLogBytes the file is renamed to .1 (one older generation) and a new one
// started, so it can never fill a disk. Only the tool and its first argument are written: the rest of a command line
// can carry a secret.
const (
	guardFailOpenLog      = "hub-guard-fail-open.jsonl"
	guardFailOpenLogBytes = 1 << 20
)

func guardLogFailOpen(dir, tool string, args []string, cause error, at time.Time, maxBytes int64) error {
	step := ""
	if len(args) > 0 {
		step = args[0]
	}
	line, err := json.Marshal(map[string]string{
		"at": at.UTC().Format(time.RFC3339), "tool": tool, "step": step, "error": cause.Error(), "pid": strconv.Itoa(os.Getpid()),
	})
	if err != nil {
		return err
	}
	if err := os.MkdirAll(dir, 0o700); err != nil {
		return err
	}
	p := filepath.Join(dir, guardFailOpenLog)
	if fi, err := os.Stat(p); err == nil && fi.Size()+int64(len(line))+1 > maxBytes {
		if err := os.Rename(p, p+".1"); err != nil {
			return err
		}
	}
	f, err := os.OpenFile(p, os.O_WRONLY|os.O_APPEND|os.O_CREATE, 0o600)
	if err != nil {
		return err
	}
	if _, err := f.Write(append(line, '\n')); err != nil {
		f.Close()
		return err
	}
	return f.Close()
}

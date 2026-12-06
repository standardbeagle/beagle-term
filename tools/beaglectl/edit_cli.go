package main

// beaglectl edit: the Program Open/Edit Protocol's $EDITOR shim (docs/protocols/program-edit.md, "Program
// behavior: the $EDITOR shim"). EDITOR="beaglectl edit --wait" makes git, crontab, an agent's external editor —
// anything that runs $EDITOR and waits — offer the file in the terminal's own editor instead, and fall back to a
// real editor in the terminal when the protocol is not there.

import (
	"errors"
	"fmt"
	"io"
	"os"
	"os/exec"
	"path/filepath"
	"strconv"
	"strings"
)

const editUsage = `usage: beaglectl edit [--wait] [+LINE] <file>...
       beaglectl edit --against <other file> | --git <revision>  <file>

  --wait   Offer each file for editing and wait until the user closes it (what $EDITOR needs):
           EDITOR="beaglectl edit --wait". Exit 0 when they saved or closed it, 1 when the edit failed
           (the file changed underneath, or the request was withdrawn or expired).
  without --wait, only OFFERS the file (and line) to the user to look at, and returns at once.
  --against PATH  Offer a diff of PATH against the file instead (one file; no --wait).
  --git REV       Offer a diff of the file at Git revision REV (HEAD, main, HEAD~2, ...) against it.

Uses the Program Open/Edit Protocol (PROGRAM_QUESTION_SOCKET / PROGRAM_QUESTION_TOKEN). Where the terminal
does not implement it, runs $PROGRAM_EDIT_EDITOR, else vi, in this terminal instead.`

const editFallbackEnv = "PROGRAM_EDIT_EDITOR"

func cmdEdit(args []string) {
	os.Exit(runEdit(args, os.Getenv, os.Stdout, os.Stderr, runFallbackEditor))
}

// editTarget is one file to edit and the line to start on.
type editTarget struct {
	path string
	line int
}

func runEdit(args []string, getenv func(string) string, out, errOut io.Writer,
	fallback func(getenv func(string) string, args []string) int) int {
	if hasFlag(args, "--help") || hasFlag(args, "-h") {
		fmt.Fprintln(out, editUsage)
		return 0
	}
	wait := hasFlag(args, "--wait") || hasFlag(args, "-w")
	against, args := takeFlagValue(args, "--against")
	gitRev, args := takeFlagValue(args, "--git")
	rest := dropFlag(dropFlag(args, "--wait"), "-w")
	diff := against != "" || gitRev != ""
	if diff && (wait || (against != "" && gitRev != "")) {
		fmt.Fprintln(errOut, "beaglectl edit: a diff is --against PATH or --git REV, without --wait")
		return 64
	}
	if diff && against != "" {
		abs, err := filepath.Abs(against)
		if err != nil {
			fmt.Fprintf(errOut, "beaglectl edit: %s: %v\n", against, err)
			return 1
		}
		against = abs
	}
	var targets []editTarget
	line := 0
	for _, a := range rest {
		if strings.HasPrefix(a, "+") {
			if n, err := strconv.Atoi(a[1:]); err == nil && n > 0 {
				line = n
				continue
			}
		}
		abs, err := filepath.Abs(a)
		if err != nil {
			fmt.Fprintf(errOut, "beaglectl edit: %s: %v\n", a, err)
			return 1
		}
		targets = append(targets, editTarget{path: abs, line: line})
		line = 0
	}
	if len(targets) == 0 || (diff && len(targets) != 1) {
		fmt.Fprintln(errOut, editUsage)
		return 64
	}

	c, err := pqConnect(getenv)
	if err == nil {
		if h, herr := c.hello(); herr != nil || h.Protocols["edit"] == nil {
			c.Close()
			err = errPQUnavailable
		}
	}
	if err != nil {
		if !wait || diff {
			fmt.Fprintf(errOut, "beaglectl edit: %v\n", err)
			return 69
		}
		return fallback(getenv, rest)
	}
	defer c.Close()

	if !wait {
		for _, t := range targets {
			p := map[string]any{"path": t.path, "bind": "process", "pid": askerPid()}
			if t.line > 0 {
				p["line"] = t.line
			}
			switch {
			case against != "":
				p["view"], p["against"] = "diff", map[string]any{"path": against}
			case gitRev != "":
				p["view"], p["against"] = "diff", map[string]any{"git": gitRev}
			}
			if _, err := c.call("edit.open", p); err != nil {
				fmt.Fprintf(errOut, "beaglectl edit: %s: %v\n", t.path, err)
				return 1
			}
		}
		return 0
	}

	// One edit round per file (the protocol edits one file per request); ask for all, then wait for each.
	var ids []string
	for _, t := range targets {
		// An editor creates the file it is asked to edit; the protocol does not, so the shim does.
		if _, err := os.Stat(t.path); errors.Is(err, os.ErrNotExist) {
			f, cerr := os.OpenFile(t.path, os.O_CREATE|os.O_EXCL|os.O_WRONLY, 0o644)
			if cerr != nil {
				fmt.Fprintf(errOut, "beaglectl edit: %s: %v\n", t.path, cerr)
				return 1
			}
			f.Close()
		}
		p := map[string]any{"path": t.path, "title": "Edit " + filepath.Base(t.path)}
		if t.line > 0 {
			p["line"] = t.line
		}
		raw, err := c.call("edit.request", p)
		if err != nil {
			if errors.Is(err, errPQUnavailable) {
				return fallback(getenv, rest)
			}
			fmt.Fprintf(errOut, "beaglectl edit: %s: %v\n", t.path, err)
			return 1
		}
		r, err := decodeRound(raw)
		if err != nil {
			fmt.Fprintf(errOut, "beaglectl edit: unreadable reply: %v\n", err)
			return 1
		}
		ids = append(ids, r.ID)
	}
	fmt.Fprintln(errOut, "beaglectl edit: waiting for you to close the file in the window...")
	code := 0
	for i, id := range ids {
		raw, err := c.call("edit.wait", map[string]any{"id": id})
		if err != nil {
			fmt.Fprintf(errOut, "beaglectl edit: %s: %v\n", targets[i].path, err)
			code = 1
			continue
		}
		r, err := decodeRound(raw)
		if err != nil {
			code = 1
			continue
		}
		switch r.State {
		case "saved", "cancelled":
		default:
			fmt.Fprintf(errOut, "beaglectl edit: %s: %s\n", targets[i].path, r.State)
			code = 1
		}
	}
	return code
}

// runFallbackEditor runs a real editor in this terminal: $PROGRAM_EDIT_EDITOR, else vi — never $EDITOR or
// $VISUAL when they name this shim, which would call itself.
func runFallbackEditor(getenv func(string) string, args []string) int {
	editor := strings.TrimSpace(getenv(editFallbackEnv))
	if editor == "" || namesEditShim(editor) {
		editor = "vi"
	}
	fields := strings.Fields(editor)
	cmd := exec.Command(fields[0], append(fields[1:], args...)...)
	cmd.Stdin, cmd.Stdout, cmd.Stderr = os.Stdin, os.Stdout, os.Stderr
	if err := cmd.Run(); err != nil {
		var exit *exec.ExitError
		if errors.As(err, &exit) {
			return exit.ExitCode()
		}
		fmt.Fprintf(os.Stderr, "beaglectl edit: %v\n", err)
		return 1
	}
	return 0
}

func namesEditShim(editor string) bool {
	f := strings.Fields(editor)
	if len(f) == 0 {
		return false
	}
	base := strings.TrimSuffix(strings.ToLower(filepath.Base(strings.ReplaceAll(f[0], `\`, "/"))), ".exe")
	return (base == "beaglectl" && len(f) > 1 && f[1] == "edit") || base == "program-edit"
}

// takeFlagValue removes `--name value` / `--name=value` from args, returning the value ("" when absent).
func takeFlagValue(args []string, name string) (string, []string) {
	var rest []string
	value := ""
	for i := 0; i < len(args); i++ {
		a := args[i]
		switch {
		case a == name && i+1 < len(args):
			value = args[i+1]
			i++
		case strings.HasPrefix(a, name+"="):
			value = strings.TrimPrefix(a, name+"=")
		default:
			rest = append(rest, a)
		}
	}
	return value, rest
}

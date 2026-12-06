package main

// beaglectl activity status: emit an OSC 7501 Program Status report (docs/features/program-status.md) for a
// script, in-band on the terminal it runs in. Nothing is sent to the daemon: the daemon reads the sequence off
// the terminal's own byte stream, so this works locally, in WSL and over SSH with nothing to reach. Any terminal
// that implements the protocol (Rex, BeagleTerm) shows it; one that does not ignores it.
//
// The report is checked here against the spec's grammar and limits and refused with a reason, rather than
// written for the terminal to discard silently.

import (
	"encoding/base64"
	"fmt"
	"io"
	"os"
	"regexp"
	"strconv"
	"strings"
	"unicode/utf8"
)

const programStatusUsage = `Usage: beaglectl activity status <idle|working|done|blocked|error|clear> [--id ID] [--kind permission|question|auth]
                                  [--progress 0-100] [--app NAME] [--title TEXT] [--msg TEXT] [--print]
       beaglectl activity status --query --print

Writes an OSC 7501 report to /dev/tty (the terminal itself; stdout when there is none, as on Windows).
--print writes it to stdout instead, for a caller that embeds the bytes. Each report replaces its record
whole: repeat --app/--title on every report that should keep them. clear removes the record and every
record beneath it (no --id: every record).`

var (
	programStatusIDRe  = regexp.MustCompile(`^[A-Za-z0-9_.+-]{1,32}(/[A-Za-z0-9_.+-]{1,32}){0,7}$`)
	programStatusAppRe = regexp.MustCompile(`^[A-Za-z0-9_.+-]{1,32}$`)
)

// programStatusReport is one report's fields; empty means absent, progress -1 means indeterminate.
type programStatusReport struct {
	State, ID, Kind, App, Title, Msg string
	Progress                         int
}

// programStatusSequence builds the OSC 7501 sequence for r, or says why the terminal would discard it.
func programStatusSequence(r programStatusReport) (string, error) {
	switch r.State {
	case "idle", "working", "done", "blocked", "error", "clear":
	default:
		return "", fmt.Errorf("state must be idle, working, done, blocked, error or clear, not %q", r.State)
	}
	pairs := []string{"state=" + r.State}
	if r.ID != "" {
		if len(r.ID) > 128 || !programStatusIDRe.MatchString(r.ID) {
			return "", fmt.Errorf("--id must be segments of 1-32 [A-Za-z0-9_.+-] joined by '/', at most 8 deep and 128 bytes: %q", r.ID)
		}
		pairs = append(pairs, "id="+r.ID)
	}
	if r.State == "clear" {
		if r.Kind != "" || r.App != "" || r.Title != "" || r.Msg != "" || r.Progress >= 0 {
			return "", fmt.Errorf("clear takes only --id")
		}
		return "\x1b]7501;" + strings.Join(pairs, ":") + "\x1b\\", nil
	}
	if r.Kind != "" {
		if r.State != "blocked" {
			return "", fmt.Errorf("--kind goes with blocked only")
		}
		switch r.Kind {
		case "permission", "question", "auth":
		default:
			return "", fmt.Errorf("--kind must be permission, question or auth, not %q", r.Kind)
		}
		pairs = append(pairs, "kind="+r.Kind)
	}
	if r.Progress >= 0 {
		if r.State != "working" && r.State != "blocked" {
			return "", fmt.Errorf("--progress goes with working or blocked only")
		}
		if r.Progress > 100 {
			return "", fmt.Errorf("--progress must be 0-100")
		}
		pairs = append(pairs, "progress="+strconv.Itoa(r.Progress))
	}
	if r.App != "" {
		if !programStatusAppRe.MatchString(r.App) {
			return "", fmt.Errorf("--app must be 1-32 of [A-Za-z0-9_.+-] (a stable id such as cargo; --title is the label): %q", r.App)
		}
		pairs = append(pairs, "app="+r.App)
	}
	for _, f := range []struct {
		key, text string
		max       int
	}{{"title", r.Title, 192}, {"msg", r.Msg, 2048}} {
		if f.text == "" {
			continue
		}
		if !utf8.ValidString(f.text) {
			return "", fmt.Errorf("--%s is not UTF-8", f.key)
		}
		if len(f.text) > f.max {
			return "", fmt.Errorf("--%s is %d bytes; at most %d", f.key, len(f.text), f.max)
		}
		for _, c := range f.text {
			if c < 0x20 || c == 0x7f || (c >= 0x80 && c <= 0x9f) {
				return "", fmt.Errorf("--%s must be one line with no control characters", f.key)
			}
		}
		pairs = append(pairs, f.key+"="+base64.StdEncoding.EncodeToString([]byte(f.text)))
	}
	return "\x1b]7501;" + strings.Join(pairs, ":") + "\x1b\\", nil
}

// programStatusQuery is the feature-detection query. The reply arrives on the terminal's input, so only a
// caller that reads its own tty can use it; send CSI c after it to learn quickly when there is no support.
const programStatusQuery = "\x1b]7501;?\x1b\\"

// cmdProgramStatus is `beaglectl activity status`; its exit status.
func cmdProgramStatus(args []string, stdout, stderr io.Writer, openTTY func() (io.WriteCloser, error)) int {
	r := programStatusReport{Progress: -1}
	toStdout, query := false, false
	for i := 0; i < len(args); i++ {
		a := args[i]
		name, value, hasValue := strings.Cut(a, "=")
		next := func() (string, bool) {
			if hasValue {
				return value, true
			}
			if i+1 < len(args) {
				i++
				return args[i], true
			}
			return "", false
		}
		switch name {
		case "--print":
			toStdout = true
		case "--query":
			query = true
		case "-h", "--help":
			fmt.Fprintln(stdout, programStatusUsage)
			return 0
		case "--id", "--kind", "--progress", "--app", "--title", "--msg":
			v, ok := next()
			if !ok {
				fmt.Fprintf(stderr, "beaglectl: %s needs a value\n", name)
				return 2
			}
			switch name {
			case "--id":
				r.ID = v
			case "--kind":
				r.Kind = v
			case "--app":
				r.App = v
			case "--title":
				r.Title = v
			case "--msg":
				r.Msg = v
			case "--progress":
				n, err := strconv.Atoi(v)
				if err != nil || n < 0 {
					fmt.Fprintln(stderr, "beaglectl: --progress must be 0-100")
					return 2
				}
				r.Progress = n
			}
		default:
			if strings.HasPrefix(a, "-") || r.State != "" {
				fmt.Fprintf(stderr, "beaglectl: unexpected %q\n%s\n", a, programStatusUsage)
				return 2
			}
			r.State = a
		}
	}
	var seq string
	if query {
		if r.State != "" {
			fmt.Fprintln(stderr, "beaglectl: --query takes no state")
			return 2
		}
		seq = programStatusQuery
	} else {
		if r.State == "" {
			fmt.Fprintln(stderr, programStatusUsage)
			return 2
		}
		s, err := programStatusSequence(r)
		if err != nil {
			fmt.Fprintf(stderr, "beaglectl: %v\n", err)
			return 2
		}
		seq = s
	}
	var out io.Writer = stdout
	if !toStdout {
		// The terminal itself: a hook's or a pipeline's stdout is usually captured.
		if tty, err := openTTY(); err == nil {
			defer tty.Close()
			out = tty
		}
	}
	if _, err := io.WriteString(out, seq); err != nil {
		fmt.Fprintf(stderr, "beaglectl: %v\n", err)
		return 1
	}
	return 0
}

func openDevTTY() (io.WriteCloser, error) { return os.OpenFile("/dev/tty", os.O_WRONLY, 0) }

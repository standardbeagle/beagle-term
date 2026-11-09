package main

import (
	"encoding/json"
	"fmt"
	"os"
	"strconv"
	"strings"
)

// cmdActivity implements `beaglectl activity list|report`.
//
//	list   [--needs-input] [--host URI]   every live process on the daemon with what it is doing
//	report [--state S] [--evidence T] [--status T] [--progress N] [--notify T [--notify-title T]] [--process ID]
//	                                      an agent's own hook saying what it is doing
//
// `report` is for hooks (Claude Code's Notification and Stop, say). The daemon puts the process's own
// id in BEAGLE_PROCESS_ID, so a hook needs no arguments beyond the state.
func cmdActivity(args []string) {
	if len(args) == 0 {
		fatal("activity requires a subcommand\nUsage: beaglectl activity list [--needs-input] [--host URI] | report --state needs-input|working|idle [--evidence TEXT] [--process ID]")
	}
	sub, rest := args[0], args[1:]
	host, rest := takeHostFlag(rest)
	remaining, pretty, _ := parseFlagsAndArgs(rest)

	switch sub {
	case "list":
		call := func(c *Client) (json.RawMessage, error) {
			return c.Call("process.listActivity", map[string]any{"needsInput": hasFlag(rest, "--needs-input")})
		}
		runActivityCall(host, call, pretty)

	case "report":
		state := flagValue(remaining, "--state")
		process := flagValue(remaining, "--process")
		if process == "" {
			process = os.Getenv("BEAGLE_PROCESS_ID")
		}
		status := flagValue(remaining, "--status")
		progress := flagValue(remaining, "--progress")
		notifyTitle := flagValue(remaining, "--notify-title")
		notifyBody := flagValue(remaining, "--notify")
		if state == "" && status == "" && progress == "" && notifyTitle == "" && notifyBody == "" {
			fatal("activity report needs something to say: --state needs-input|working|idle, --status TEXT, --progress 0-100|clear|indeterminate, or --notify TEXT [--notify-title T]")
		}
		if process == "" {
			fatal("activity report needs a process: pass --process, or run it inside a terminal BeagleTerm started (BEAGLE_PROCESS_ID)")
		}
		params := map[string]any{"processId": process}
		if state != "" {
			params["state"] = state
		}
		if ev := flagValue(remaining, "--evidence"); ev != "" {
			params["evidence"] = ev
		}
		if status != "" {
			params["status"] = status
		}
		switch progress {
		case "":
		case "clear", "indeterminate":
			params["progressState"] = progress
		default:
			pct, err := strconv.Atoi(progress)
			if err != nil || pct < 0 || pct > 100 {
				fatal("--progress must be 0-100, clear or indeterminate")
			}
			params["progressState"] = "normal"
			params["progress"] = pct
		}
		if notifyTitle != "" || notifyBody != "" {
			params["notify"] = map[string]any{"title": notifyTitle, "body": notifyBody}
		}
		parent := os.Getenv(reportToEnv)
		runActivityCall(host, func(c *Client) (json.RawMessage, error) {
			res, err := c.Call("process.reportActivity", params)
			if err == nil && parent != "" && parent != process {
				if line := linkLine(state, flagValue(remaining, "--evidence"), process); line != "" {
					if lerr := tellParent(c, parent, line); lerr != nil {
						// The hook's own report landed; a parent that is gone must not fail it.
						fmt.Fprintf(os.Stderr, "beaglectl: could not tell the parent terminal: %v\n", lerr)
					}
				}
			}
			return res, err
		}, pretty)

	default:
		fatal(fmt.Sprintf("unknown activity subcommand %q", sub))
	}
}

func runActivityCall(host string, call func(*Client) (json.RawMessage, error), pretty bool) {
	client, err := connectForOp(host)
	if err != nil {
		fatal(err.Error())
	}
	defer client.Close()
	result, err := call(client)
	if err != nil {
		fatal(err.Error())
	}
	outputJSON(result, pretty)
}

// flagValue reads `--name value` or `--name=value`; "" when absent.
func flagValue(args []string, name string) string {
	for i, a := range args {
		if a == name && i+1 < len(args) {
			return args[i+1]
		}
		if strings.HasPrefix(a, name+"=") {
			return strings.TrimPrefix(a, name+"=")
		}
	}
	return ""
}

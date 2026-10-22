package main

import (
	"encoding/json"
	"fmt"
	"os"
	"strings"
)

// cmdActivity implements `bterm activity list|report`.
//
//	list   [--needs-input] [--host URI]   every live process on the daemon with what it is doing
//	report --state S [--evidence T] [--process ID]
//	                                      an agent's own hook saying what it is doing
//
// `report` is for hooks (Claude Code's Notification and Stop, say). The daemon puts the process's own
// id in BEAGLE_PROCESS_ID, so a hook needs no arguments beyond the state.
func cmdActivity(args []string) {
	if len(args) == 0 {
		fatal("activity requires a subcommand\nUsage: bterm activity list [--needs-input] [--host URI] | report --state needs-input|working|idle [--evidence TEXT] [--process ID]")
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
		if state == "" {
			fatal("activity report requires --state needs-input|working|idle")
		}
		if process == "" {
			fatal("activity report needs a process: pass --process, or run it inside a terminal BeagleTerm started (BEAGLE_PROCESS_ID)")
		}
		params := map[string]any{"processId": process, "state": state}
		if ev := flagValue(remaining, "--evidence"); ev != "" {
			params["evidence"] = ev
		}
		runActivityCall(host, func(c *Client) (json.RawMessage, error) {
			return c.Call("process.reportActivity", params)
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

package main

import (
	"encoding/json"
	"fmt"
	"io"
	"os"
	"strconv"
	"strings"
)

// cmdActivity implements `beaglectl activity list|report`.
//
//	list   [--needs-input] [--host URI]   every live process on the daemon with what it is doing
//	report [--state S] [--evidence T] [--status T] [--progress N] [--notify T [--notify-title T]] [--process ID]
//	                                      an agent's own hook saying what it is doing
//	hook stop|subagent-stop               Claude Code's Stop / SubagentStop hook: reads the hook's JSON on
//	                                      stdin and reports the background work still running behind the
//	                                      turn, so a turn paused on its own work is not called finished
//
// `report` is for hooks (Claude Code's Notification and Stop, say). The daemon puts the process's own
// id in BEAGLE_PROCESS_ID, so a hook needs no arguments beyond the state.
func cmdActivity(args []string) {
	if len(args) == 0 {
		fatal("activity requires a subcommand\nUsage: beaglectl activity list [--needs-input] [--host URI] | report --state needs-input|working|idle [--evidence TEXT] [--process ID]")
	}
	sub, rest := args[0], args[1:]
	if sub == "hook" {
		// A hook must never fail the agent's turn: whatever happens, it exits 0.
		os.Exit(activityHook(rest, os.Stdin, os.Stderr, func() (hookCaller, error) { return ConnectDaemon() }))
	}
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

// hookCaller is the part of *Client the activity hook uses, so a test can stand in for the daemon.
type hookCaller interface {
	Call(method string, params any) (json.RawMessage, error)
	Close() error
}

// backgroundTask is one entry of Claude Code's Stop / SubagentStop `background_tasks`.
type backgroundTask struct {
	Type        string `json:"type"`
	Status      string `json:"status"`
	Description string `json:"description"`
	Name        string `json:"name"`
	AgentType   string `json:"agent_type"`
}

// maxHookTasks bounds what one report carries; the daemon bounds it again.
const maxHookTasks = 256

// backgroundReportParams reads a Stop / SubagentStop hook's stdin and returns the
// process.reportActivity params that say what still runs behind the turn. ok is false when the
// payload carries no `background_tasks` at all (a Claude Code too old to say): then nothing is
// reported, and the daemon keeps reading the agent's footer. An empty list IS a report — "nothing
// is running" — and is sent. The daemon decides what counts as running; the CLI only relays.
func backgroundReportParams(processID string, in io.Reader) (map[string]any, bool) {
	var h struct {
		BackgroundTasks *[]backgroundTask `json:"background_tasks"`
	}
	if err := json.NewDecoder(io.LimitReader(in, 4<<20)).Decode(&h); err != nil || h.BackgroundTasks == nil {
		return nil, false
	}
	tasks := make([]map[string]any, 0, len(*h.BackgroundTasks))
	for i, t := range *h.BackgroundTasks {
		if i == maxHookTasks {
			break
		}
		task := map[string]any{"type": clipCell(t.Type, 64), "status": clipCell(t.Status, 64)}
		if d := firstNonEmpty(t.Description, t.Name); d != "" {
			task["description"] = clipCell(d, 200)
		}
		if t.AgentType != "" {
			task["agentType"] = clipCell(t.AgentType, 64)
		}
		tasks = append(tasks, task)
	}
	return map[string]any{"processId": processID, "background": map[string]any{"tasks": tasks}}, true
}

// activityHook runs `beaglectl activity hook <event>`; it returns the exit code, which is always 0.
// Outside a BeagleTerm terminal (no BEAGLE_PROCESS_ID / token) it does nothing.
func activityHook(args []string, in io.Reader, errOut io.Writer, connect func() (hookCaller, error)) int {
	if len(args) != 1 || (args[0] != "stop" && args[0] != "subagent-stop") {
		fmt.Fprintln(errOut, "beaglectl: usage: beaglectl activity hook stop|subagent-stop (reads the hook's JSON on stdin)")
		return 0
	}
	process := os.Getenv("BEAGLE_PROCESS_ID")
	if process == "" || os.Getenv(ProcessTokenEnv) == "" {
		return 0
	}
	params, ok := backgroundReportParams(process, in)
	if !ok {
		return 0
	}
	c, err := connect()
	if err != nil {
		fmt.Fprintf(errOut, "beaglectl: activity hook: %v\n", err)
		return 0
	}
	defer c.Close()
	if _, err := c.Call("process.reportActivity", params); err != nil {
		fmt.Fprintf(errOut, "beaglectl: activity hook: %v\n", err)
	}
	return 0
}

package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"strconv"
	"strings"
	"text/tabwriter"
	"time"
)

// bctl containers …: the containers this host's session server stops when nobody uses them, and starts again
// (docs/features/container-idle-stop.md). The daemon owns the rules and the stops (Containers/ContainerIdleStop.cs);
// this file only asks and prints.

const containersUsage = `bctl containers — containers this host's session server stops when nobody uses them

  bctl containers [list] [--json]
        Every running container as a pass would judge it now, and why: used, idle (for how long), due (a pass
        stops it), stays (nothing says that it may be stopped) or unproven (whether it is used can't be told, so
        it stays). Then what was stopped and can be started again. Changes nothing.
  bctl containers start <name> [--json]
        Start one that this server stopped, by its container or compose project name, with the restart policy it
        had. Returns when its health check passes. For any terminal: ask for it before you use it.
  bctl containers stop-idle [--json]
        One pass now, as in auto: stops what is due, up to the limit. The user's or the operator's.
  bctl containers setting [off|report|auto] [--limit N] [--json]
        Show or change the setting. off: never looks. report (default): writes down what it would stop. auto:
        stops it. --limit: at most N projects or single containers in one pass. A change is the user's or the
        operator's.
Which containers may be stopped is in containers.kdl in the server's data folder, or on the container's own
labels. A container is stopped, never removed.
Every command takes --host.`

func init() {
	// The daemon refuses a terminal these by its token, so send it when there is one.
	callerTokenMethods = append(callerTokenMethods, "container.stopIdle", "container.setting")
	declareTargets("containers", map[string]int{"start": 1})
}

type containerGroup struct {
	Group       string   `json:"group"`
	Containers  []string `json:"containers"`
	State       string   `json:"state"`
	Why         string   `json:"why"`
	IdleMinutes float64  `json:"idleMinutes"`
}

type containerStop struct {
	Group       string   `json:"group"`
	State       string   `json:"state"`
	At          int64    `json:"at"`
	Containers  []string `json:"containers"`
	IdleMinutes float64  `json:"idleMinutes"`
	Problem     string   `json:"problem"`
}

type containerList struct {
	Supported   bool             `json:"supported"`
	Installed   bool             `json:"installed"`
	Problem     string           `json:"problem"`
	Mode        string           `json:"mode"`
	Pinned      bool             `json:"pinned"`
	Limit       int              `json:"limit"`
	IdleMinutes float64          `json:"idleMinutes"`
	Groups      []containerGroup `json:"groups"`
	Stops       []containerStop  `json:"stops"`
}

func containersRefusalText(err error) string {
	var rpc *RPCError
	if !errors.As(err, &rpc) {
		return err.Error()
	}
	switch {
	case rpc.Reason() == "terminal-refused":
		return rpc.Message + " (run it from the window, or from a shell that is not one of this host's terminals)"
	case rpc.Code == -32601:
		return "this session server is too old to look after containers; reconnect from the window to update it"
	}
	return rpc.Message
}

func runContainers(c caller, sub string, args []string, asJSON bool, out, errOut io.Writer) int {
	fail := func(format string, a ...any) int {
		return failSaid(errOut, "bctl: ", format, a...)
	}
	// ask calls the daemon, and prints its answer as it came with --json; else show prints it.
	ask := func(method string, params map[string]any, answer any, show func()) int {
		raw, err := c.Call(method, params)
		if err != nil {
			return fail("%s", containersRefusalText(err))
		}
		if asJSON {
			fmt.Fprintln(out, string(raw))
			return 0
		}
		if err := json.Unmarshal(raw, answer); err != nil {
			return fail("containers: the session server's answer can't be read: %v", err)
		}
		show()
		return 0
	}
	switch sub {
	case "list":
		if len(args) != 0 {
			return fail("containers list: unexpected %q (bctl containers --help)", strings.Join(args, " "))
		}
		var r containerList
		return ask("container.list", map[string]any{}, &r, func() { printContainers(out, r) })
	case "start":
		if len(args) != 1 {
			return fail("containers start: takes the name of one container or compose project")
		}
		var r struct {
			Group      string   `json:"group"`
			Containers []string `json:"containers"`
			Ready      bool     `json:"ready"`
		}
		return ask("container.start", map[string]any{"name": args[0]}, &r, func() {
			ready := "ready"
			if !r.Ready {
				ready = "started, but not ready yet: look at its health check before you use it"
			}
			fmt.Fprintf(out, "%s (%s): %s\n", r.Group, strings.Join(r.Containers, ", "), ready)
		})
	case "stop-idle":
		if len(args) != 0 {
			return fail("containers stop-idle: unexpected %q (bctl containers --help)", strings.Join(args, " "))
		}
		var r struct {
			Stopped []containerStop `json:"stopped"`
			GoesOn  bool            `json:"goesOn"`
		}
		return ask("container.stopIdle", map[string]any{}, &r, func() {
			for _, s := range r.Stopped {
				fmt.Fprintf(out, "stopped %s (%s), unused for %.0f minutes\n", s.Group, strings.Join(s.Containers, ", "), s.IdleMinutes)
			}
			if r.GoesOn {
				fmt.Fprintln(out, "still stopping; bctl containers list shows what was stopped")
			} else if len(r.Stopped) == 0 {
				fmt.Fprintln(out, "nothing was due")
			}
		})
	case "setting":
		params := map[string]any{}
		if v, rest := takeStringFlag(args, "--limit"); v != "" || hasFlag(args, "--limit") {
			args = rest
			n, err := strconv.Atoi(v)
			if err != nil || n < 1 {
				return fail("containers setting: --limit takes a number from 1")
			}
			params["limit"] = n
		}
		if len(args) > 1 {
			return fail("containers setting: one of off, report, auto")
		}
		if len(args) == 1 {
			params["mode"] = args[0]
		}
		var r containerList
		return ask("container.setting", params, &r, func() { fmt.Fprintln(out, containersSetting(r)) })
	}
	return fail("containers: unknown subcommand %q (bctl containers --help)", sub)
}

func containersSetting(r containerList) string {
	pinned := ""
	if r.Pinned {
		pinned = ", set by the server's BEAGLE_CONTAINER_STOP"
	}
	return fmt.Sprintf("stopping idle containers: %s%s, at most %d in one pass", r.Mode, pinned, r.Limit)
}

func printContainers(out io.Writer, r containerList) {
	if !r.Supported {
		fmt.Fprintln(out, "this host's session server can't see what a container does (Linux hosts only, WSL and SSH included)")
		return
	}
	fmt.Fprintf(out, "%s, after %.0f minutes unused\n", containersSetting(r), r.IdleMinutes)
	if r.Problem != "" {
		fmt.Fprintln(out, r.Problem)
	}
	if !r.Installed {
		fmt.Fprintln(out, "no docker or podman on this host")
	} else if len(r.Groups) == 0 && r.Problem == "" {
		fmt.Fprintln(out, "no container runs")
	}
	if len(r.Groups) > 0 {
		w := tabwriter.NewWriter(out, 0, 0, 2, ' ', 0)
		fmt.Fprintln(w, "STATE\tIDLE\tCONTAINERS\tWHY")
		for _, g := range r.Groups {
			fmt.Fprintf(w, "%s\t%.0fm\t%s\t%s\n", g.State, g.IdleMinutes, clip(g.Group+" ("+strings.Join(g.Containers, ", ")+")", 70), g.Why)
		}
		_ = w.Flush()
	}
	for _, s := range r.Stops {
		name := s.Group[strings.Index(s.Group, ":")+1:]
		at := clockText(time.UnixMilli(s.At), time.Now())
		problem := ""
		if s.Problem != "" {
			problem = "; " + s.Problem
		}
		switch s.State {
		case "stopped":
			fmt.Fprintf(out, "stopped %s: %s%s; bctl containers start %s\n", at, s.Group, problem, name)
		case "planned":
			fmt.Fprintf(out, "being stopped since %s: %s%s\n", at, s.Group, problem)
		case "reported":
			fmt.Fprintf(out, "would have been stopped %s: %s\n", at, s.Group)
		}
	}
}

func cmdContainers(args []string) {
	if len(args) > 0 && (args[0] == "--help" || args[0] == "-h" || args[0] == "help") {
		fmt.Fprintln(os.Stderr, containersUsage)
		return
	}
	sub := "list"
	if len(args) > 0 && !strings.HasPrefix(args[0], "-") {
		sub, args = args[0], args[1:]
	}
	host, rest := takeHostFlag(args)
	asJSON := hasFlag(rest, "--json")
	rest = dropFlag(rest, "--json")
	c, err := connectForOp(host)
	if err != nil {
		fatal(err.Error())
	}
	defer c.Close()
	os.Exit(runContainers(c, sub, rest, asJSON, os.Stdout, os.Stderr))
}

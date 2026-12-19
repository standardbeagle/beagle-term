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
)

// beaglectl procs …: leftover processes the session server's terminals' agents left behind
//. The daemon owns the rule and the clean-up (Leftovers/LeftoverWatch.cs);
// this file only asks and prints.

const procsUsage = `beaglectl procs — leftover processes of this host's terminals

  beaglectl procs leftover [--json]
        Processes an agent or terminal of this session server left running after it ended: "clear" ones (a
        tail -F, its filter, an agent's tool shell whose reader is gone) are ended by the server itself after a
        grace when the setting is auto; "uncertain" ones (a server, a build) are only reported.
  beaglectl procs leftover --reap [--pid N]... [--json]
        End them now (SIGTERM, then SIGKILL). Without --pid: the clear ones. With --pid: exactly those, if they
        are leftovers now (uncertain ones included) - the user's or the operator's; a terminal is refused.
  beaglectl procs mode [off|report|auto] [--json]
        Show or change the setting. off: never looks. report: reports, ends nothing by itself. auto (default):
        also ends the clear leftovers. Changing it is the user's or the operator's.
Every command takes --host.`

func init() {
	// The daemon refuses a terminal's named reap and setting change by its token, so send it when there is one.
	callerTokenMethods = append(callerTokenMethods, "leftover.reap", "leftover.mode")
	declareTargets("procs", nil, "--pid")
}

type leftoverEntry struct {
	Pid          int     `json:"pid"`
	Command      string  `json:"command"`
	Kind         string  `json:"kind"`
	Reason       string  `json:"reason"`
	Terminal     string  `json:"terminal"`
	AgentSession string  `json:"agentSession"`
	RssBytes     int64   `json:"rssBytes"`
	ForSeconds   float64 `json:"forSeconds"`
}

type reapedEntry struct {
	Pid      int    `json:"pid"`
	Command  string `json:"command"`
	Signal   string `json:"signal"`
	Reason   string `json:"reason"`
	RssBytes int64  `json:"rssBytes"`
}

func procsRefusalText(err error) string {
	var rpc *RPCError
	if !errors.As(err, &rpc) {
		return err.Error()
	}
	switch {
	case rpc.Reason() == "terminal-refused":
		return rpc.Message + " (run it from the window, or from a shell that is not one of this host's terminals)"
	case rpc.Code == -32601:
		return "this session server is older than leftover-process cleanup; reconnect from the window to update it"
	}
	return rpc.Message
}

func runProcs(c caller, sub string, args []string, asJSON bool, out, errOut io.Writer) int {
	fail := func(format string, a ...any) int {
		fmt.Fprintf(errOut, "beaglectl: "+format+"\n", a...)
		return 1
	}
	call := func(method string, params map[string]any) (json.RawMessage, int) {
		raw, err := c.Call(method, params)
		if err != nil {
			return nil, fail("%s", procsRefusalText(err))
		}
		return raw, 0
	}
	switch sub {
	case "leftover", "leftovers":
		reap := hasFlag(args, "--reap")
		args = dropFlag(args, "--reap")
		var pids []int
		for {
			var v string
			v, args = takeStringFlag(args, "--pid")
			if v == "" {
				break
			}
			n, err := strconv.Atoi(v)
			if err != nil || n <= 1 {
				return fail("procs leftover: --pid takes a process id")
			}
			pids = append(pids, n)
		}
		if len(args) != 0 {
			return fail("procs leftover: unexpected %q (beaglectl procs --help)", strings.Join(args, " "))
		}
		if len(pids) > 0 && !reap {
			return fail("procs leftover: --pid goes with --reap")
		}
		if !reap {
			raw, code := call("leftover.list", map[string]any{})
			if code != 0 {
				return code
			}
			if asJSON {
				fmt.Fprintln(out, string(raw))
				return 0
			}
			var r struct {
				Mode      string          `json:"mode"`
				Leftovers []leftoverEntry `json:"leftovers"`
			}
			_ = json.Unmarshal(raw, &r)
			printLeftovers(out, r.Mode, r.Leftovers)
			return 0
		}
		params := map[string]any{}
		if len(pids) > 0 {
			params["pids"] = pids
		}
		raw, code := call("leftover.reap", params)
		if code != 0 {
			return code
		}
		if asJSON {
			fmt.Fprintln(out, string(raw))
			return 0
		}
		var r struct {
			Reaped  []reapedEntry `json:"reaped"`
			Skipped []int         `json:"skipped"`
		}
		_ = json.Unmarshal(raw, &r)
		printReaped(out, r.Reaped, r.Skipped)
		return 0
	case "mode":
		params := map[string]any{}
		if len(args) > 1 {
			return fail("procs mode: one of off, report, auto")
		}
		if len(args) == 1 {
			params["set"] = args[0]
		}
		raw, code := call("leftover.mode", params)
		if code != 0 {
			return code
		}
		if asJSON {
			fmt.Fprintln(out, string(raw))
			return 0
		}
		var r struct {
			Mode   string `json:"mode"`
			Pinned bool   `json:"pinned"`
		}
		_ = json.Unmarshal(raw, &r)
		pinned := ""
		if r.Pinned {
			pinned = " (set by the server's BEAGLE_LEFTOVERS)"
		}
		fmt.Fprintf(out, "leftover processes: %s%s\n", r.Mode, pinned)
		return 0
	}
	return fail("procs: unknown subcommand %q (beaglectl procs --help)", sub)
}

func printLeftovers(out io.Writer, mode string, list []leftoverEntry) {
	if len(list) == 0 {
		fmt.Fprintf(out, "no leftover processes (setting: %s)\n", mode)
		return
	}
	var total int64
	for _, l := range list {
		total += l.RssBytes
	}
	fmt.Fprintf(out, "%d leftover process(es), %.1f MB (setting: %s)\n", len(list), float64(total)/(1024*1024), mode)
	w := tabwriter.NewWriter(out, 0, 0, 2, ' ', 0)
	fmt.Fprintln(w, "PID\tKIND\tRSS\tTERMINAL\tWHY\tCOMMAND")
	for _, l := range list {
		fmt.Fprintf(w, "%d\t%s\t%dK\t%s\t%s\t%s\n", l.Pid, l.Kind, l.RssBytes/1024, dash(l.Terminal), l.Reason, clip(l.Command, 70))
	}
	_ = w.Flush()
}

func printReaped(out io.Writer, reaped []reapedEntry, skipped []int) {
	if len(reaped) == 0 {
		fmt.Fprintln(out, "nothing ended")
	}
	for _, r := range reaped {
		fmt.Fprintf(out, "ended %d (%s, %dK): %s — %s\n", r.Pid, r.Signal, r.RssBytes/1024, clip(r.Command, 70), r.Reason)
	}
	for _, p := range skipped {
		fmt.Fprintf(out, "skipped %d: not a leftover now\n", p)
	}
}

func dash(s string) string {
	if s == "" {
		return "-"
	}
	return s
}

func cmdProcs(args []string) {
	if len(args) == 0 || args[0] == "--help" || args[0] == "-h" || args[0] == "help" {
		fmt.Fprintln(os.Stderr, procsUsage)
		if len(args) == 0 {
			os.Exit(1)
		}
		return
	}
	host, rest := takeHostFlag(args[1:])
	asJSON := hasFlag(rest, "--json")
	rest = dropFlag(rest, "--json")
	c, err := connectForOp(host)
	if err != nil {
		fatal(err.Error())
	}
	defer c.Close()
	os.Exit(runProcs(c, args[0], rest, asJSON, os.Stdout, os.Stderr))
}

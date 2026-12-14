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

// beaglectl shutdown …: a session server's pending stop or replacement (docs/features/shutdown-alerts.md).
//
// The daemon owns the decision: a plan with a reason and a deadline, one mailbox note to every live terminal,
// server.shutdownPending / server.shutdownCancelled / server.shutdownProceeding on the event stream, and each
// terminal's readiness (working / needs-input / idle). This file only asks and prints. `status` is for anyone,
// agents included; `announce` and `cancel` are the user's and the operator's — a terminal's agent is refused by
// the daemon (it must not postpone or trigger the stop of the server it runs under).

const shutdownUsage = `beaglectl shutdown — a session server's pending stop or replacement

  beaglectl shutdown status [--json]
        Is a shutdown pending on this host, why, how long is left, and which terminals are still working.
        Any terminal may ask. Exit 0 either way.
  beaglectl shutdown announce [--reason R] [--grace SECS] [--when-idle] [--until-idle] [--immediately] [--replace] [--json]
        Warn every terminal (a mailbox note from "beagleterm", server.shutdownPending) and start the countdown.
        The daemon proceeds when the grace has passed, or - with --when-idle - as soon as no terminal is working.
        --until-idle: no deadline at all; it proceeds only once no terminal is working OR waiting for input.
        --replace: the daemon only says so; whoever replaces it acts when it proceeds. Without it the daemon
        stops itself. --immediately: no wait. Run it again on a pending plan to switch it to --when-idle or --immediately.
  beaglectl shutdown cancel [--id ID] [--reason R]
        Cancel a pending plan (server.shutdownCancelled). Not once it is proceeding.

For you, an agent: when server.shutdownPending arrives (or beaglectl shutdown status says pending), reach a
stopping point, save your work and state, and go idle. server.shutdownCancelled means carry on.
Only the user's window or an operator shell may announce or cancel; a terminal is refused.
Every command takes --host.`

func init() {
	// The daemon refuses a terminal's announce/cancel by its token, so send it when there is one.
	callerTokenMethods = append(callerTokenMethods, "server.announceShutdown", "server.cancelShutdown")
}

// shutdownTerminal / shutdownPlan are the parts of the daemon's plan the CLI prints.
type shutdownTerminal struct {
	ProcessID string  `json:"processId"`
	PaneID    *string `json:"paneId"`
	Name      string  `json:"name"`
	State     string  `json:"state"`
}

type shutdownPlan struct {
	ID          string             `json:"id"`
	Action      string             `json:"action"`
	Reason      string             `json:"reason"`
	RequestedBy string             `json:"requestedBy"`
	State       string             `json:"state"`
	Trigger     string             `json:"trigger"`
	RemainingMs int64              `json:"remainingMs"`
	GraceSecs   int                `json:"graceSeconds"`
	WhenIdle    bool               `json:"whenIdle"`
	UntilIdle   bool               `json:"untilIdle"`
	Working     int                `json:"working"`
	NeedsInput  int                `json:"needsInput"`
	Terminals   []shutdownTerminal `json:"terminals"`
}

// shutdownRefusalText words a refusal of server.announceShutdown / cancelShutdown / shutdownStatus.
func shutdownRefusalText(err error) string {
	var rpc *RPCError
	if !errors.As(err, &rpc) {
		return err.Error()
	}
	switch {
	case rpc.Reason() == "terminal-refused":
		return rpc.Message + " (run it from the window, or from a shell that is not one of this host's terminals)"
	case rpc.Code == -32601:
		return "this session server is older than shutdown alerts; reconnect from the window to update it"
	}
	return rpc.Message
}

func runShutdown(c caller, sub string, args []string, asJSON bool, out, errOut io.Writer) int {
	fail := func(format string, a ...any) int {
		fmt.Fprintf(errOut, "beaglectl: "+format+"\n", a...)
		return 1
	}
	call := func(method string, params map[string]any) (json.RawMessage, int) {
		raw, err := c.Call(method, params)
		if err != nil {
			return nil, fail("%s", shutdownRefusalText(err))
		}
		return raw, 0
	}
	switch sub {
	case "status":
		if len(args) != 0 {
			return fail("shutdown status: unexpected %q", strings.Join(args, " "))
		}
		raw, code := call("server.shutdownStatus", map[string]any{})
		if code != 0 {
			return code
		}
		if asJSON {
			fmt.Fprintln(out, string(raw))
			return 0
		}
		var r struct {
			Plan *shutdownPlan `json:"plan"`
		}
		_ = json.Unmarshal(raw, &r)
		printShutdownStatus(out, r.Plan)
		return 0
	case "announce":
		params := map[string]any{"action": "stop"}
		var reason, grace string
		reason, args = takeStringFlag(args, "--reason")
		grace, args = takeStringFlag(args, "--grace")
		if reason != "" {
			params["reason"] = reason
		}
		if grace != "" {
			secs, err := strconv.ParseFloat(grace, 64)
			if err != nil || secs < 0 {
				return fail("shutdown announce: --grace is a number of seconds, 0 or more")
			}
			params["graceSeconds"] = secs
		}
		if hasFlag(args, "--when-idle") {
			params["whenIdle"] = true
			args = dropFlag(args, "--when-idle")
		}
		if hasFlag(args, "--until-idle") {
			params["untilIdle"] = true
			args = dropFlag(args, "--until-idle")
		}
		if hasFlag(args, "--immediately") {
			params["immediately"] = true
			args = dropFlag(args, "--immediately")
		}
		if hasFlag(args, "--replace") {
			params["action"] = "replace"
			args = dropFlag(args, "--replace")
		}
		if len(args) != 0 {
			return fail("shutdown announce: unexpected %q (beaglectl shutdown --help)", strings.Join(args, " "))
		}
		raw, code := call("server.announceShutdown", params)
		if code != 0 {
			return code
		}
		if asJSON {
			fmt.Fprintln(out, string(raw))
			return 0
		}
		var r struct {
			AlreadyPending bool          `json:"alreadyPending"`
			Plan           *shutdownPlan `json:"plan"`
		}
		_ = json.Unmarshal(raw, &r)
		if r.AlreadyPending {
			fmt.Fprintln(out, "a shutdown was already in force; joined it")
		}
		printShutdownStatus(out, r.Plan)
		return 0
	case "cancel":
		params := map[string]any{}
		var id, reason string
		id, args = takeStringFlag(args, "--id")
		reason, args = takeStringFlag(args, "--reason")
		if len(args) != 0 {
			return fail("shutdown cancel: unexpected %q (beaglectl shutdown --help)", strings.Join(args, " "))
		}
		if id != "" {
			params["id"] = id
		}
		if reason != "" {
			params["reason"] = reason
		}
		raw, code := call("server.cancelShutdown", params)
		if code != 0 {
			return code
		}
		if asJSON {
			fmt.Fprintln(out, string(raw))
			return 0
		}
		var r struct {
			Cancelled bool   `json:"cancelled"`
			Reason    string `json:"reason"`
			ID        string `json:"id"`
		}
		_ = json.Unmarshal(raw, &r)
		if r.Cancelled {
			fmt.Fprintf(out, "cancelled %s\n", r.ID)
			return 0
		}
		fmt.Fprintf(out, "nothing cancelled: %s\n", shutdownCancelWhy(r.Reason))
		return 1
	}
	return fail("shutdown: unknown subcommand %q (beaglectl shutdown --help)", sub)
}

func shutdownCancelWhy(reason string) string {
	switch reason {
	case "none-pending":
		return "no shutdown is pending"
	case "proceeding":
		return "it is already proceeding"
	case "other-plan":
		return "a different shutdown is pending"
	}
	return reason
}

func printShutdownStatus(out io.Writer, p *shutdownPlan) {
	if p == nil {
		fmt.Fprintln(out, "no shutdown pending")
		return
	}
	what := "stop"
	if p.Action == "replace" {
		what = "replacement"
	}
	if p.UntilIdle {
		fmt.Fprintf(out, "%s %s of this session server: %s (%s; no deadline: once no terminal is working or waiting for input; %d working, %d waiting for input)\n",
			p.State, what, p.Reason, p.ID, p.Working, p.NeedsInput)
	} else {
		left := (p.RemainingMs + 999) / 1000
		wait := ""
		if p.WhenIdle {
			wait = ", sooner once no terminal is working"
		}
		fmt.Fprintf(out, "%s %s of this session server: %s (%s; %ds left%s; %d working)\n",
			p.State, what, p.Reason, p.ID, left, wait, p.Working)
	}
	if len(p.Terminals) == 0 {
		return
	}
	w := tabwriter.NewWriter(out, 0, 0, 2, ' ', 0)
	fmt.Fprintln(w, "STATE\tPANE\tNAME\tID")
	for _, t := range p.Terminals {
		pane := ""
		if t.PaneID != nil {
			pane = *t.PaneID
		}
		fmt.Fprintf(w, "%s\t%s\t%s\t%s\n", t.State, pane, t.Name, t.ProcessID)
	}
	_ = w.Flush()
}

func init() {
	declareTargets("shutdown", nil, "--id") // `cancel --id ""` cancelled whichever plan was in force
}

func cmdShutdown(args []string) {
	if len(args) == 0 || args[0] == "--help" || args[0] == "-h" || args[0] == "help" {
		fmt.Fprintln(os.Stderr, shutdownUsage)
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
	os.Exit(runShutdown(c, args[0], rest, asJSON, os.Stdout, os.Stderr))
}

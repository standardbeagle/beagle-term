package main

import (
	"encoding/json"
	"fmt"
	"io"
	"os"
	"strings"
	"text/tabwriter"
	"time"
)

const machinesUsage = `Usage: bctl machines [--json] [--host <uri>]

The machines work can run on: what each has free, what runs and waits there with when it is likely to
end and start, and when it is taken for maintenance. Expected times are estimates: an end from how long
the same work took before, a start from when the runs before it are likely to end. "No estimate" means
there is nothing to go by. A computer on its own shows what it has free.`

type outlookRun struct {
	State           string `json:"state"`
	Label           string `json:"label"`
	Project         string `json:"project"`
	QueuedAt        int64  `json:"queuedAt"`
	StartedAt       int64  `json:"startedAt"`
	ExpectedStartAt int64  `json:"expectedStartAt"`
	ExpectedEndAt   int64  `json:"expectedEndAt"`
	ExpectedSeconds int64  `json:"expectedSeconds"`
	WaitingOn       string `json:"waitingOn"`
	HoldsPlace      bool   `json:"holdsPlace"`
	HoldsPlaceUntil int64  `json:"holdsPlaceUntil"`
}

type outlookView struct {
	At        int64  `json:"at"`
	Schedules bool   `json:"schedules"`
	Text      string `json:"text"`
	Machines  []struct {
		Name        string       `json:"name"`
		State       string       `json:"state"`
		Text        string       `json:"text"`
		AsOf        int64        `json:"asOf"`
		Cores       *float64     `json:"cores"`
		MemMb       *int64       `json:"memMb"`
		FreeCores   *float64     `json:"freeCores"`
		FreeMemMb   *int64       `json:"freeMemMb"`
		Runs        []outlookRun `json:"runs"`
		RunsTotal   int          `json:"runsTotal"`
		Maintenance []struct {
			From  int64  `json:"from"`
			Until int64  `json:"until"`
			What  string `json:"what"`
		} `json:"maintenance"`
	} `json:"machines"`
}

// The keys of the outlook that are times.
var outlookTimes = []string{"at", "asOf", "queuedAt", "startedAt", "expectedStartAt", "expectedEndAt", "holdsPlaceUntil", "from", "until"}

func cmdMachines(args []string) {
	if len(args) > 0 && (args[0] == "--help" || args[0] == "-h" || args[0] == "help") {
		fmt.Fprintln(os.Stderr, machinesUsage)
		return
	}
	host, rest := takeHostFlag(args)
	c, err := connectForOp(host)
	if err != nil {
		fatal(err.Error())
	}
	defer c.Close()
	os.Exit(runMachines(c, rest, os.Stdout, os.Stderr))
}

func runMachines(c caller, args []string, out, errOut io.Writer) int {
	asJSON := hasFlag(args, "--json")
	if args = dropFlag(args, "--json"); len(args) != 0 {
		fmt.Fprintf(errOut, "bctl: machines: unexpected %q (bctl machines --help)\n", strings.Join(args, " "))
		return 1
	}
	raw, err := c.Call("machines.outlook", nil)
	if err != nil {
		fmt.Fprintf(errOut, "bctl: machines: %v\n", err)
		return 1
	}
	if asJSON {
		fmt.Fprintln(out, string(raw))
		return 0
	}
	var v outlookView
	if err := json.Unmarshal(raw, &v); err != nil {
		fmt.Fprintf(errOut, "bctl: machines: unreadable answer: %v\n", err)
		return 1
	}
	renderOutlook(out, v)
	return 0
}

// room is cores and memory in words; what is not known is said to be.
func room(cores *float64, memMb *int64) string {
	if cores == nil && memMb == nil {
		return "unknown"
	}
	c, m := "?", "?"
	if cores != nil {
		c = fmt.Sprintf("%.4g", *cores)
	}
	if memMb != nil {
		m = fmt.Sprintf("%.1f", float64(*memMb)/1024)
	}
	return c + " cores, " + m + " GB"
}

func renderOutlook(out io.Writer, v outlookView) {
	now := time.UnixMilli(v.At)
	clock := func(ms int64) string { return clockText(time.UnixMilli(ms), now) }
	if v.Text != "" {
		fmt.Fprintln(out, stripControl(v.Text))
	}
	for i, m := range v.Machines {
		if i > 0 {
			fmt.Fprintln(out)
		}
		line := stripControl(m.Name) + ": "
		switch m.State {
		case "ok":
			line += room(m.FreeCores, m.FreeMemMb) + " free of " + room(m.Cores, m.MemMb)
		case "away":
			line += "not reachable"
			if m.AsOf > 0 {
				line += ", last seen " + clock(m.AsOf)
			}
		default:
			line += "what it has free is unknown"
		}
		if m.Text != "" {
			line += " (" + oneLine(stripControl(m.Text), 300) + ")"
		}
		fmt.Fprintln(out, line)
		w := tabwriter.NewWriter(out, 0, 4, 2, ' ', 0)
		for _, r := range m.Runs {
			fmt.Fprintf(w, "  %s\t%s\t%s\t%s\n", stripControl(r.State), oneLine(stripControl(r.Label), 40), oneLine(stripControl(r.Project), 30), outlookWhen(r, m.State == "ok", v.At, clock))
		}
		w.Flush()
		if n := m.RunsTotal - len(m.Runs); n > 0 {
			fmt.Fprintf(out, "  and %d more\n", n)
		}
		for _, x := range m.Maintenance {
			what := "maintenance"
			if x.What != "" {
				what += " (" + stripControl(x.What) + ")"
			}
			fmt.Fprintf(out, "  %s %s to %s\n", what, clock(x.From), clock(x.Until))
		}
	}
	if !v.Schedules {
		fmt.Fprintln(out, "Nothing here schedules runs, so none are listed")
	}
}

func outlookWhen(r outlookRun, current bool, now int64, clock func(int64) string) string {
	var parts []string
	switch {
	case !current:
		parts = append(parts, "last known")
	case r.State == "held":
		parts = append(parts, "held until it is released")
	case r.State == "running" && r.ExpectedEndAt > 0:
		parts = append(parts, "expected to end about "+clock(r.ExpectedEndAt))
	case r.State == "running" && r.StartedAt > 0 && r.ExpectedSeconds > 0 && r.StartedAt+r.ExpectedSeconds*1000 <= now:
		parts = append(parts, "running longer than it usually does")
	case r.State == "running":
		parts = append(parts, "no estimate of its end")
	case r.ExpectedStartAt > 0:
		text := "expected to start about " + clock(r.ExpectedStartAt)
		if r.ExpectedEndAt > 0 {
			text += " and end about " + clock(r.ExpectedEndAt)
		}
		parts = append(parts, text)
	default:
		parts = append(parts, "no estimate of its start")
	}
	if r.State == "waiting" && r.WaitingOn != "" {
		parts = append(parts, "waiting on "+oneLine(stripControl(r.WaitingOn), 60))
	}
	if r.HoldsPlace {
		text := "later runs wait for it"
		if r.HoldsPlaceUntil > 0 {
			text += " until " + clock(r.HoldsPlaceUntil)
		}
		parts = append(parts, text)
	}
	return strings.Join(parts, ", ")
}

func machinesMCPTools() []mcpTool {
	return []mcpTool{{
		Name: "machine_outlook",
		Description: "The machines work can run on: what each has free (freeCores, freeMemMb), what runs and waits there, and maintenance " +
			"in the next 7 days. Each time has a twin ending in Local, in the user's time zone. expectedEndAt is an " +
			"estimate from how long the same work took before (expectedSeconds, from basisRuns runs); expectedStartAt is one from when " +
			"the runs before it are likely to end. Neither is a promise, and absent means there is no basis. State held: a lease or " +
			"reservation that takes the room without running anything. " +
			"holdsPlace: later runs that would delay it wait. A machine whose state is away shows what was last known (asOf). " +
			"schedules false: this computer schedules nothing, so only what it has free is given. A figure that is absent is unknown, not zero.",
		InputSchema: schema(map[string]map[string]any{
			"host": str("A connected host's URI (wsl://..., ssh://...); omit for this terminal's own host."),
		}),
		Annotations: readOnly,
		handler: func(s *mcpServer, a map[string]any) (string, error) {
			return s.withClient(a, func(c *Client) (string, error) {
				raw, err := c.Call("machines.outlook", nil)
				if err != nil {
					return "", err
				}
				return withLocalTimes(raw, time.Now(), outlookTimes...), nil
			})
		},
	}}
}

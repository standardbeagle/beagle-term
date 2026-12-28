package main

import (
	"encoding/json"
	"fmt"
	"io"
	"os"
	"strings"
	"time"
)

const accountsUsage = `Usage: bctl accounts [--json] [--host <uri>]

What each AI account has left of its limits, of every provider this host can read: the limit that ends
first, when it fills up again, and when a limit runs out before its own refill at the pace measured,
which is an estimate. An account that cannot be read now shows what was last known, with the time. The providers
are asked at most every 5 minutes. (bctl claude accounts is about switching between Claude accounts.)`

type accountsView struct {
	At        int64  `json:"at"`
	Available bool   `json:"available"`
	Text      string `json:"text"`
	Accounts  []struct {
		Provider   string   `json:"provider"`
		Name       string   `json:"name"`
		State      string   `json:"state"`
		AsOf       int64    `json:"asOf"`
		LeftPct    *float64 `json:"leftPct"`
		RefillsAt  int64    `json:"refillsAt"`
		EmptyFrom  int64    `json:"emptyFrom"`
		EmptyUntil int64    `json:"emptyUntil"`
		EmptyLimit string   `json:"emptyLimit"`
		Limits     []struct {
			Name      string  `json:"name"`
			LeftPct   float64 `json:"leftPct"`
			RefillsAt int64   `json:"refillsAt"`
		} `json:"limits"`
	} `json:"accounts"`
}

// The keys of the outlook that are times.
var accountTimes = []string{"at", "asOf", "refillsAt", "emptyFrom", "emptyUntil"}

func cmdAccounts(args []string) {
	if len(args) > 0 && (args[0] == "--help" || args[0] == "-h" || args[0] == "help") {
		fmt.Fprintln(os.Stderr, accountsUsage)
		return
	}
	host, rest := takeHostFlag(args)
	c, err := connectForOp(host)
	if err != nil {
		fatal(err.Error())
	}
	defer c.Close()
	os.Exit(runAccounts(c, rest, os.Stdout, os.Stderr))
}

func runAccounts(c caller, args []string, out, errOut io.Writer) int {
	asJSON := hasFlag(args, "--json")
	if args = dropFlag(args, "--json"); len(args) != 0 {
		fmt.Fprintf(errOut, "bctl: accounts: unexpected %q (bctl accounts --help)\n", strings.Join(args, " "))
		return 1
	}
	raw, err := c.Call("accounts.outlook", nil)
	if err != nil {
		fmt.Fprintf(errOut, "bctl: accounts: %v\n", err)
		return 1
	}
	if asJSON {
		fmt.Fprintln(out, string(raw))
		return 0
	}
	var v accountsView
	if err := json.Unmarshal(raw, &v); err != nil {
		fmt.Fprintf(errOut, "bctl: accounts: unreadable answer: %v\n", err)
		return 1
	}
	renderAccounts(out, v)
	return 0
}

func renderAccounts(out io.Writer, v accountsView) {
	now := time.UnixMilli(v.At)
	clock := func(ms int64) string { return clockText(time.UnixMilli(ms), now) }
	refill := func(ms int64) string {
		switch {
		case ms <= 0:
			return ""
		case ms <= v.At:
			return ", should have filled up " + clock(ms)
		}
		return ", fills up " + clock(ms)
	}
	if v.Text != "" {
		fmt.Fprintln(out, stripControl(v.Text))
	}
	for _, a := range v.Accounts {
		line := oneLine(stripControl(a.Provider), 40) + " " + oneLine(stripControl(a.Name), 80) + ": "
		if a.LeftPct == nil {
			fmt.Fprintln(out, line+"what it has left is unknown")
			continue
		}
		line += fmt.Sprintf("%.0f%% left", *a.LeftPct) + refill(a.RefillsAt)
		which := ""
		if len(a.Limits) > 1 && a.EmptyLimit != "" {
			which = "the " + oneLine(stripControl(a.EmptyLimit), 40) + " limit is "
		}
		switch {
		case a.EmptyFrom > 0 && a.EmptyUntil > 0:
			line += ", " + which + "likely to run out between " + clock(a.EmptyFrom) + " and " + clock(a.EmptyUntil)
		case a.EmptyFrom > 0 && which != "":
			line += ", " + which + "at risk of running out from " + clock(a.EmptyFrom)
		case a.EmptyFrom > 0:
			line += ", may run out from " + clock(a.EmptyFrom)
		}
		if a.State == "old" {
			line += " (last known"
			if a.AsOf > 0 {
				line += ", read " + clock(a.AsOf)
			}
			line += ")"
		}
		fmt.Fprintln(out, line)
		if len(a.Limits) > 1 {
			for _, l := range a.Limits {
				fmt.Fprintf(out, "  %s: %.0f%% left%s\n", oneLine(stripControl(l.Name), 40), l.LeftPct, refill(l.RefillsAt))
			}
		}
	}
}

func accountsMCPTools() []mcpTool {
	return []mcpTool{{
		Name: "account_outlook",
		Description: "What each AI account has left of its limits, of every provider the host can read (Claude, Codex and others): leftPct " +
			"and refillsAt are of the limit that ends first, limits has them all. emptyFrom to emptyUntil is when emptyLimit, " +
			"which can be another limit, is likely to run out at the pace measured, an estimate; absent means it lasts until its refill or the pace is not known, and emptyFrom alone that it " +
			"may last at a slower pace. State old: it could not be read now, and the figures are the last known, from asOf. State unknown: " +
			"nothing says what it has left. A figure that is absent is unknown, not zero. available false: nothing on the host reads limits. " +
			"Names are short names, not sign-in addresses. Each time has a twin ending in Local, in the user's time zone. The providers are asked at most every 5 minutes.",
		InputSchema: schema(map[string]map[string]any{
			"host": str("A connected host's URI (wsl://..., ssh://...); omit for this terminal's own host."),
		}),
		Annotations: readOnly,
		handler: func(s *mcpServer, a map[string]any) (string, error) {
			return s.withClient(a, func(c *Client) (string, error) {
				raw, err := c.Call("accounts.outlook", nil)
				if err != nil {
					return "", err
				}
				return withLocalTimes(raw, time.Now(), accountTimes...), nil
			})
		},
	}}
}

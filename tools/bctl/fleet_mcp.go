package main

import (
	"encoding/json"
	"fmt"
	"os"
	"time"
)

// fleetMCPTools are fleet_lease / fleet_renew / fleet_release / fleet_status. They always go to this
// terminal's own daemon: the lease is held by the terminal the MCP server runs in, proven by its token.
func fleetMCPTools() []mcpTool {
	own := func(s *mcpServer, fn func(c *Client) (string, error)) (string, error) {
		return s.withClient(map[string]any{}, fn)
	}
	noHost := func(props map[string]map[string]any, required ...string) map[string]any {
		sc := schema(props, required...)
		delete(sc["properties"].(map[string]any), "host")
		return sc
	}
	return []mcpTool{
		{
			Name: "fleet_lease",
			Description: "Take a turn on a shared machine (e.g. the Windows E2E boxes) by name or by kind (first free one of that kind; " +
				"waiters are served first come, first served). Waits up to wait_seconds; if it is still taken the reply is the queued " +
				"lease - call fleet_lease again with its lease_id within 2 minutes to keep your place. Once held, the lease lasts " +
				"hold_minutes (renew with fleet_renew), and ends on fleet_release or when this terminal exits. Nobody else can release it.",
			InputSchema: noHost(map[string]map[string]any{
				"target":       str("A resource name (basebox-win) or kind (e2e-windows); see fleet_status."),
				"reason":       str("What you need it for, shown to the user and other agents."),
				"wait_seconds": num("How long to wait for it now (0-600, default 60)."),
				"hold_minutes": num("How long the lease lasts once held without a renew (1-720, default 30)."),
				"lease_id":     str("Keep waiting on a lease an earlier fleet_lease left queued."),
			}),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				return own(s, func(c *Client) (string, error) {
					return mcpFleetLease(c, a, time.Now)
				})
			},
		},
		{
			Name:        "fleet_renew",
			Description: "Extend a lease this terminal holds (or all of them) by hold_minutes from now.",
			InputSchema: noHost(map[string]map[string]any{
				"lease_id":     str("The lease; omit for every lease this terminal holds."),
				"hold_minutes": num("Minutes from now (1-720, default 30)."),
			}),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				return own(s, func(c *Client) (string, error) {
					hold := clampMinutes(numArg(a, "hold_minutes", 30))
					ids := []string{strArg(a, "lease_id")}
					if ids[0] == "" {
						f := &fleetCLI{c: c}
						mine, err := f.myLeases()
						if err != nil {
							return "", err
						}
						ids = nil
						for _, l := range mine {
							ids = append(ids, l.ID)
						}
						if len(ids) == 0 {
							return "", fmt.Errorf("this terminal holds no lease")
						}
					}
					var out []json.RawMessage
					for _, id := range ids {
						r, err := c.Call("fleet.renew", map[string]any{"leaseId": id, "ttlMs": hold.Milliseconds()})
						if err != nil {
							return "", err
						}
						out = append(out, r)
					}
					b, _ := json.Marshal(out)
					return string(b), nil
				})
			},
		},
		{
			Name:        "fleet_release",
			Description: "End a lease this terminal holds or waits on: pass the lease_id fleet_lease gave you. Omitted, it ends this terminal's lease only when there is exactly one; with several it is refused and lists them, since other agents in this terminal may be using them. all=true ends every one. Release as soon as you are done: others are waiting.",
			InputSchema: noHost(map[string]map[string]any{
				"lease_id": str("The lease to end (from fleet_lease). Omit to end this terminal's only lease."),
				"all":      flag("End every lease this terminal holds or waits on, including other agents' in this terminal."),
			}),
			Annotations: destructive,
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				return own(s, func(c *Client) (string, error) {
					p := map[string]any{"only": true}
					if id := strArg(a, "lease_id"); id != "" {
						p = map[string]any{"leaseId": id}
					} else if boolArg(a, "all") {
						p = map[string]any{"all": true}
					}
					r, err := c.Call("fleet.release", p)
					return string(r), err
				})
			},
		},
		{
			Name:        "fleet_status",
			Description: "The shared machines, who holds each (terminal, host, reason, since when) and who is waiting; leases marked mine are this terminal's.",
			InputSchema: noHost(map[string]map[string]any{}),
			Annotations: readOnly,
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				return own(s, func(c *Client) (string, error) {
					r, err := c.Call("fleet.status", map[string]any{})
					return string(r), err
				})
			},
		},
		{
			Name: "fleet_allocation",
			Description: "What every machine in the fleet is running: each machine's tman queues (budget, booked, free, waiting) and its free disk " +
				"(volumes with the daemon's level, and a disk alert under the floor; absent = unknown), " +
				"every allocation (tman runs, holds BeagleTerm took for agent terminals and subagents, reservations, leases) with its " +
				"owner and the actions you may take on it, the agents tree, and physical hosts. Check it before starting heavy work.",
			InputSchema: noHost(map[string]map[string]any{}),
			Annotations: readOnly,
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				return own(s, func(c *Client) (string, error) {
					r, err := c.Call("fleet.allocation", map[string]any{})
					return string(r), err
				})
			},
		},
		{
			Name: "fleet_stats",
			Description: "The fleet's builds, tests and CI over time, per host per day: runs by kind; outcomes (passed; verdicts = failing tests, lint or builds, the work's " +
				"result and a success for the fleet; fleetFaults = infraFailures by cause + cancelledBySystem, the fleet's own failures, with infraFailureRate; " +
				"unclassifiedFailures from before outcomes were recorded); cancelled runs (ended while queued), cpu-hours, booked " +
				"core-hours, median and p90 queue wait, utilisation of the cores, and the trend (are we doing more work at the " +
				"same or a lower wait), and how far bookings overstate use (bookedOverUsedCores, bookedOverPeakMem). The daemon reads every machine's tman records into an hourly history.",
			InputSchema: noHost(map[string]map[string]any{
				"days": num("Days to cover, ending today (1-400, default 14)."),
			}),
			Annotations: readOnly,
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				return own(s, func(c *Client) (string, error) {
					p := map[string]any{}
					if d := numArg(a, "days", 0); d > 0 {
						p["days"] = int(d)
					}
					r, err := c.Call("fleet.stats", p)
					return string(r), err
				})
			},
		},
		{
			Name: "fleet_reserve",
			Description: "Book capacity in a machine's tman for this terminal (default: this host) before heavy work - a kind " +
				"(agent, subagent, build, test, e2e, review, lint, other) and optionally cores / mem_mb / slots. Waits up to " +
				"wait_seconds for tman to admit it; the reply's allocation.state says held or waiting. It ends on fleet_unreserve, " +
				"when this terminal exits, or when the user cancels it.",
			InputSchema: noHost(map[string]map[string]any{
				"kind":         str("What the capacity is for: agent, subagent, build, test, e2e, review, lint or other."),
				"machine":      str("The machine (see fleet_allocation); omit for this host."),
				"queue":        str("A tman queue on that machine; omit for the kind's default."),
				"cores":        num("Cores to book."),
				"mem_mb":       num("Memory to book, in MB."),
				"slots":        num("Slots to book in a queue that budgets slots."),
				"reason":       str("What you need it for, shown to the user."),
				"wait_seconds": num("How long to wait for admission (0-600, default 0 = do not wait)."),
			}, "kind"),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				return own(s, func(c *Client) (string, error) {
					p := map[string]any{"kind": strArg(a, "kind")}
					for _, k := range []string{"machine", "queue", "reason"} {
						if v := strArg(a, k); v != "" {
							p[k] = v
						}
					}
					if v := numArg(a, "cores", 0); v > 0 {
						p["cores"] = v
					}
					if v := numArg(a, "mem_mb", 0); v > 0 {
						p["memMb"] = int64(v)
					}
					if v := numArg(a, "slots", 0); v > 0 {
						p["slots"] = int(v)
					}
					if session := os.Getenv("CLAUDE_CODE_SESSION_ID"); session != "" {
						p["agentSession"] = session
					}
					if wait := min(max(numArg(a, "wait_seconds", 0), 0), 600); wait > 0 {
						p["wait"] = true
						p["waitMs"] = int64(wait * 1000)
					}
					r, err := c.Call("fleet.reserve", p)
					return string(r), err
				})
			},
		},
		{
			Name:        "fleet_unreserve",
			Description: "End a reservation this terminal made (omit allocation_id for all of them). Release as soon as the work is done.",
			InputSchema: noHost(map[string]map[string]any{"allocation_id": str("The reservation; omit for all of this terminal's.")}),
			Annotations: destructive,
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				return own(s, func(c *Client) (string, error) {
					p := map[string]any{"all": true}
					if id := strArg(a, "allocation_id"); id != "" {
						p = map[string]any{"allocationId": id}
					}
					r, err := c.Call("fleet.unreserve", p)
					return string(r), err
				})
			},
		},
		{
			Name: "fleet_cancel",
			Description: "End an allocation this terminal or its agent session owns - a hold, a tman run, a lease (ids from fleet_allocation). " +
				"Another agent's allocation is refused; only the user, from the window, may cancel anyone's.",
			InputSchema: noHost(map[string]map[string]any{
				"allocation_id": str("The allocation's id."),
				"machine":       str("Its machine, when the id came from a tman run."),
			}, "allocation_id"),
			Annotations: destructive,
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				return own(s, func(c *Client) (string, error) {
					p := map[string]any{"allocationId": strArg(a, "allocation_id")}
					if m := strArg(a, "machine"); m != "" {
						p["machine"] = m
					}
					r, err := c.Call("fleet.cancel", p)
					return string(r), err
				})
			},
		},
		{
			Name: "fleet_start_now",
			Description: "Start a waiting tman run of yours now, past the line and the bookings - for a false bottleneck (fleet_allocation " +
				"marks a waiter bottleneck:\"false\" when it fits the room the machine really has but waits on bookings). tman still checks " +
				"the real free memory and cores with its pressure guard and memory floor: if they do not fit yet it keeps waiting, and the " +
				"reply's waitingOn (and the run's, in fleet_allocation) says on what. Another agent's run is refused; only the user may start anyone's.",
			InputSchema: noHost(map[string]map[string]any{
				"allocation_id": str("The waiting run's id (fleet_allocation)."),
				"machine":       str("Its machine, when the id could be on more than one."),
				"reason":        str("Why it should start now; recorded by tman (measured.jsonl)."),
			}, "allocation_id"),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				return own(s, func(c *Client) (string, error) {
					p := map[string]any{"allocationId": strArg(a, "allocation_id")}
					if m := strArg(a, "machine"); m != "" {
						p["machine"] = m
					}
					if r := strArg(a, "reason"); r != "" {
						p["reason"] = r
					}
					r, err := c.Call("fleet.startNow", p)
					return string(r), err
				})
			},
		},
		{
			Name: "fleet_prio",
			Description: "Move waiting work up or down tman's line: priority -9..9, each step places it 5 minutes earlier (or later) than it " +
				"joined - aging, not a lane. Give allocation_id for one waiting run of yours, or project (a repo name) for every waiting run " +
				"of that project on every machine and its runs from now on (where the hub keeps project priorities; the reply's future says " +
				"whether it did). An agent may move its own runs and may only LOWER its OWN project (the one its terminal or a run of its own is in; " +
				"yield, e.g. when BeagleTerm says a machine is short and asks to scale back): the value must not be above what the project or " +
				"any of its waiting runs has now (not-lower), and is refused when that cannot be read (priority-unknown). Raising a project, " +
				"another project or another agent's run is the user's.",
			InputSchema: noHost(map[string]map[string]any{
				"allocation_id": str("One waiting run's id (fleet_allocation)."),
				"machine":       str("Its machine, when the id could be on more than one."),
				"project":       str("A project (repo name) instead of one run."),
				"priority":      num("-9..9; 0 is the default."),
			}, "priority"),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				return own(s, func(c *Client) (string, error) {
					n := numArg(a, "priority", 0)
					if n != float64(int(n)) || n < -9 || n > 9 {
						return "", fmt.Errorf("priority must be a whole number from -9 to 9")
					}
					p := map[string]any{"priority": int(n)}
					if proj := strArg(a, "project"); proj != "" {
						p["repo"] = proj
					} else if id := strArg(a, "allocation_id"); id != "" {
						p["allocationId"] = id
						if m := strArg(a, "machine"); m != "" {
							p["machine"] = m
						}
					} else {
						return "", fmt.Errorf("give allocation_id (one run) or project")
					}
					r, err := c.Call("fleet.prio", p)
					return string(r), err
				})
			},
		},
		{
			Name: "fleet_overuse_reply",
			Description: "Answer BeagleTerm's message that a run you started uses more cores or memory than it booked, or that a lease you hold looks stuck. " +
				"incident is the id in the message. action: killed (you ended it), finishing (let it end), fixed-future " +
				"(future runs book what they need), restarting (killed and re-run fixed), needs-user (the user should decide). " +
				"needs-user asks the user now; the others stand the question down unless the machine is running out of memory.",
			InputSchema: noHost(map[string]map[string]any{
				"incident": str("The incident id from the message (ov-... or sl-...)."),
				"action":   {"type": "string", "enum": overuseActions, "description": "What you did or decided."},
				"note":     str("One line for the user: why, or what you changed."),
			}, "incident", "action"),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				return own(s, func(c *Client) (string, error) {
					p := map[string]any{"incident": strArg(a, "incident"), "action": strArg(a, "action")}
					if n := strArg(a, "note"); n != "" {
						p["note"] = n
					}
					r, err := c.Call("fleet.overuseReply", p)
					return string(r), err
				})
			},
		},
	}
}

func clampMinutes(m float64) time.Duration {
	if m < 1 {
		m = 1
	}
	if m > 720 {
		m = 720
	}
	return time.Duration(m * float64(time.Minute))
}

func mcpFleetLease(c fleetConn, a map[string]any, now func() time.Time) (string, error) {
	wait := numArg(a, "wait_seconds", 60)
	if wait < 0 {
		wait = 0
	}
	if wait > 600 {
		wait = 600
	}
	hold := clampMinutes(numArg(a, "hold_minutes", 30))
	var l fleetLease
	if id := strArg(a, "lease_id"); id != "" {
		l = fleetLease{ID: id, State: "queued"}
	} else {
		target, err := requireStr(a, "target")
		if err != nil {
			return "", err
		}
		p := map[string]any{"target": target, "ttlMs": fleetHeartbeatTTL.Milliseconds()}
		if r := strArg(a, "reason"); r != "" {
			p["reason"] = r
		}
		raw, err := c.Call("fleet.lease", p)
		if err != nil {
			return "", err
		}
		if l, err = leaseOf(raw); err != nil {
			return "", err
		}
	}
	deadline := now().Add(time.Duration(wait * float64(time.Second)))
	for first := true; l.State != "held"; first = false {
		left := deadline.Sub(now())
		if left <= 0 && !first {
			break
		}
		params := map[string]any{"leaseId": l.ID, "ttlMs": fleetHeartbeatTTL.Milliseconds()}
		if left > 0 {
			params["waitMs"] = min(left, fleetWaitSlice).Milliseconds()
		}
		raw, err := c.Call("fleet.renew", params)
		if err != nil {
			return "", err
		}
		if l, err = leaseOf(raw); err != nil {
			return "", err
		}
		if left <= 0 {
			break
		}
	}
	note := fmt.Sprintf("Still queued (%s in line). Call fleet_lease with lease_id %q within 2 minutes to keep your place, or fleet_release to give it up.",
		ordinal(l.Position), l.ID)
	if l.State == "held" {
		if raw, err := c.Call("fleet.renew", map[string]any{"leaseId": l.ID, "ttlMs": hold.Milliseconds()}); err == nil {
			if renewed, perr := leaseOf(raw); perr == nil {
				l = renewed
			}
		}
		note = fmt.Sprintf("%s is yours until %s. Renew with fleet_renew, release with fleet_release when done; it also ends when this terminal exits.",
			l.Resource, time.UnixMilli(l.ExpiresAt).UTC().Format(time.RFC3339))
	}
	b, _ := json.Marshal(map[string]any{"lease": l, "note": note})
	return string(b), nil
}

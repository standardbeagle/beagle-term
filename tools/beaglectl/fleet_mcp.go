package main

import (
	"encoding/json"
	"fmt"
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
			Description: "End a lease this terminal holds or waits on (omit lease_id for all of them). Release as soon as you are done: others are waiting.",
			InputSchema: noHost(map[string]map[string]any{"lease_id": str("The lease; omit for all of this terminal's.")}),
			Annotations: destructive,
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				return own(s, func(c *Client) (string, error) {
					p := map[string]any{"all": true}
					if id := strArg(a, "lease_id"); id != "" {
						p = map[string]any{"leaseId": id}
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

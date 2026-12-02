package main

// Fleet allocation (docs/features/fleet-allocation.md): what every machine's tman is running, the
// holds BeagleTerm takes for agents, and the leases - one snapshot, owned by the daemon. This file is
// a wrapper: it passes facts (what to reserve, which allocation to end) and prints what the daemon
// decided. The rules - who may cancel what, when force is needed - are the daemon's.

import (
	"encoding/json"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"sort"
	"strconv"
	"strings"
	"sync"
	"time"
)

type fleetCost struct {
	Cores float64 `json:"cores"`
	MemMb int64   `json:"memMb"`
	Slots *int    `json:"slots,omitempty"`
}

type fleetQueueView struct {
	Name          string    `json:"name"`
	Budget        fleetCost `json:"budget"`
	Booked        fleetCost `json:"booked"`
	Free          fleetCost `json:"free"`
	AdmittedCount int       `json:"admittedCount"`
	WaitingCount  int       `json:"waitingCount"`
}

type fleetMachineView struct {
	Name        string           `json:"name"`
	Role        string           `json:"role"`
	Reach       string           `json:"reach"`
	State       string           `json:"state"`
	Error       string           `json:"error"`
	Host        string           `json:"host"`
	Os          string           `json:"os"`
	Surface     string           `json:"surface"`
	Capacity    *fleetCost       `json:"capacity"`
	UserReserve *fleetCost       `json:"userReserve"`
	Queues      []fleetQueueView `json:"queues"`
}

type fleetOwnerView struct {
	Host      string `json:"host"`
	ProcessID string `json:"processId"`
	Name      string `json:"name"`
}

type fleetAllocation struct {
	ID         string          `json:"id"`
	Machine    string          `json:"machine"`
	Queue      string          `json:"queue"`
	Kind       string          `json:"kind"`
	State      string          `json:"state"`
	Name       string          `json:"name"`
	Program    string          `json:"program"`
	AgentLabel string          `json:"agentLabel"`
	Owner      *fleetOwnerView `json:"owner"`
	Cores      *float64        `json:"cores"`
	MemMb      *int64          `json:"memMb"`
	Slots      *int            `json:"slots"`
	Position   *int            `json:"position"`
	QueuedAt   *int64          `json:"queuedAt"`
	AdmittedAt *int64          `json:"admittedAt"`
	Source     string          `json:"source"`
	Reason     string          `json:"reason"`
	Actions    []string        `json:"actions"`
}

type fleetSnapshot struct {
	Rev              int64              `json:"rev"`
	At               int64              `json:"at"`
	Machines         []fleetMachineView `json:"machines"`
	Allocations      []fleetAllocation  `json:"allocations"`
	InventoryProblem string             `json:"inventoryProblem"`
}

const fleetTopEvery = 2 * time.Second

// top prints the snapshot: machines with their queues, then every allocation.
func (f *fleetCLI) top(args []string) int {
	watch := hasFlag(args, "--watch") || hasFlag(args, "-w")
	asJSON := hasFlag(args, "--json")
	var lastRev int64 = -1
	for {
		raw, err := f.c.Call("fleet.allocation", map[string]any{})
		if err != nil {
			return f.failRPC("top", err)
		}
		if asJSON {
			if !watch {
				fmt.Fprintln(f.out, string(raw))
				return 0
			}
		}
		var s fleetSnapshot
		if err := json.Unmarshal(raw, &s); err != nil {
			return f.fail("unexpected reply: %.200s", string(raw))
		}
		if s.Rev != lastRev {
			lastRev = s.Rev
			if asJSON {
				fmt.Fprintln(f.out, strings.TrimSpace(string(raw)))
			} else {
				if watch {
					io.WriteString(f.out, "\x1b[H\x1b[2J")
				}
				renderFleetTop(f.out, s, f.now())
			}
		}
		if !watch {
			return 0
		}
		time.Sleep(fleetTopEvery)
	}
}

func renderFleetTop(w io.Writer, s fleetSnapshot, now time.Time) {
	if s.InventoryProblem != "" {
		fmt.Fprintf(w, "inventory: %s\n", s.InventoryProblem)
	}
	fmt.Fprintf(w, "%-20s %-8s %-12s %-14s %s\n", "MACHINE", "ROLE", "STATE", "HOST", "QUEUES (booked/budget, waiting)")
	for _, m := range s.Machines {
		var qs []string
		for _, q := range m.Queues {
			part := fmt.Sprintf("%s %s/%s", q.Name, trimFloat(q.Booked.Cores), trimFloat(q.Budget.Cores))
			if q.Budget.Slots != nil {
				booked := 0
				if q.Booked.Slots != nil {
					booked = *q.Booked.Slots
				}
				part = fmt.Sprintf("%s %d/%d slots", q.Name, booked, *q.Budget.Slots)
			}
			if q.WaitingCount > 0 {
				part += fmt.Sprintf(" +%d", q.WaitingCount)
			}
			qs = append(qs, part)
		}
		state := m.State
		if m.Error != "" && m.State != "ok" {
			state += " (" + m.Error + ")"
		}
		fmt.Fprintf(w, "%-20s %-8s %-12s %-14s %s\n", m.Name, m.Role, state, m.Host, strings.Join(qs, "; "))
	}
	if len(s.Allocations) == 0 {
		fmt.Fprintln(w, "\nNothing allocated.")
		return
	}
	allocs := append([]fleetAllocation(nil), s.Allocations...)
	sort.SliceStable(allocs, func(i, j int) bool {
		if allocs[i].Machine != allocs[j].Machine {
			return allocs[i].Machine < allocs[j].Machine
		}
		return allocs[i].State < allocs[j].State
	})
	fmt.Fprintf(w, "\n%-22s %-16s %-9s %-9s %-10s %-24s %s\n", "ID", "MACHINE", "KIND", "STATE", "COST", "WHAT", "WHO / SINCE")
	for _, a := range allocs {
		cost := ""
		switch {
		case a.Slots != nil:
			cost = fmt.Sprintf("%d slot", *a.Slots)
		case a.Cores != nil:
			cost = trimFloat(*a.Cores) + "c"
			if a.MemMb != nil {
				cost += fmt.Sprintf(" %dM", *a.MemMb)
			}
		}
		what := firstNonEmpty(a.AgentLabel, a.Name, a.Program, a.Reason)
		who := ""
		if a.Owner != nil {
			who = firstNonEmpty(a.Owner.Name, a.Owner.ProcessID) + "@" + a.Owner.Host
		}
		since := a.AdmittedAt
		if since == nil {
			since = a.QueuedAt
		}
		if since != nil {
			who += " " + now.Sub(time.UnixMilli(*since)).Truncate(time.Second).String()
		}
		state := a.State
		if a.State == "waiting" && a.Position != nil {
			state = fmt.Sprintf("wait#%d", *a.Position)
		}
		fmt.Fprintf(w, "%-22s %-16s %-9s %-9s %-10s %-24s %s\n", a.ID, a.Machine, a.Kind, state, cost, clipCell(what, 24), strings.TrimSpace(who))
	}
}

func trimFloat(v float64) string { return strconv.FormatFloat(v, 'f', -1, 64) }

func clipCell(s string, n int) string {
	if len(s) <= n {
		return s
	}
	return s[:n-1] + "~"
}

func allocationOf(raw json.RawMessage, key string) (fleetAllocation, error) {
	var r map[string]json.RawMessage
	if err := json.Unmarshal(raw, &r); err != nil {
		return fleetAllocation{}, fmt.Errorf("unexpected reply: %.200s", string(raw))
	}
	var a fleetAllocation
	if err := json.Unmarshal(r[key], &a); err != nil || a.ID == "" {
		return fleetAllocation{}, fmt.Errorf("unexpected reply: %.200s", string(raw))
	}
	return a, nil
}

// reserveParams turns `fleet reserve` flags into the daemon's fields; the daemon validates them.
func reserveParams(args []string) (map[string]any, time.Duration, error) {
	p := map[string]any{}
	set := func(flag, key string) {
		if v := flagValue(args, flag); v != "" {
			p[key] = v
		}
	}
	set("--machine", "machine")
	set("--kind", "kind")
	set("--queue", "queue")
	set("--reason", "reason")
	set("--agent", "agentLabel")
	set("--parent", "parent")
	if v := flagValue(args, "--cores"); v != "" {
		n, err := strconv.ParseFloat(v, 64)
		if err != nil {
			return nil, 0, fmt.Errorf("--cores %q is not a number", v)
		}
		p["cores"] = n
	}
	if v := flagValue(args, "--mem"); v != "" {
		n, err := parseMemMb(v)
		if err != nil {
			return nil, 0, err
		}
		p["memMb"] = n
	}
	if v := flagValue(args, "--slots"); v != "" {
		n, err := strconv.Atoi(v)
		if err != nil {
			return nil, 0, fmt.Errorf("--slots %q is not a number", v)
		}
		p["slots"] = n
	}
	if s := os.Getenv("CLAUDE_CODE_SESSION_ID"); s != "" {
		p["agentSession"] = s
	}
	var wait time.Duration
	if hasFlag(args, "--wait") {
		t, err := parseFleetDuration(flagValue(args, "--timeout"), 10*time.Minute)
		if err != nil {
			return nil, 0, err
		}
		wait = t
	}
	return p, wait, nil
}

// parseMemMb reads 512, 512M, 2G.
func parseMemMb(v string) (int64, error) {
	s := strings.ToUpper(strings.TrimSpace(v))
	mul := int64(1)
	switch {
	case strings.HasSuffix(s, "G"), strings.HasSuffix(s, "GB"):
		mul = 1024
		s = strings.TrimRight(s, "GB")
	case strings.HasSuffix(s, "M"), strings.HasSuffix(s, "MB"):
		s = strings.TrimRight(s, "MB")
	}
	n, err := strconv.ParseFloat(s, 64)
	if err != nil || n <= 0 {
		return 0, fmt.Errorf("--mem %q is not a size (512M, 2G)", v)
	}
	return int64(n * float64(mul)), nil
}

// reserveWaiting asks the daemon to reserve and, with wait, holds the one request open: it is
// answered at admission or when the wait runs out (still waiting: the reply says so).
func (f *fleetCLI) reserveWaiting(p map[string]any, wait time.Duration) (fleetAllocation, error) {
	if wait > 0 {
		p["wait"] = true
		// One request for the whole wait: the daemon heartbeats it, and a deadline here is on silence.
		p["waitMs"] = wait.Milliseconds()
	}
	raw, err := f.c.Call("fleet.reserve", p)
	if err != nil {
		return fleetAllocation{}, err
	}
	a, err := allocationOf(raw, "allocation")
	if err != nil {
		return a, err
	}
	return a, nil
}

func (f *fleetCLI) reserve(args []string) int {
	p, wait, err := reserveParams(args)
	if err != nil {
		return f.fail("%v", err)
	}
	if _, ok := p["kind"]; !ok {
		return f.fail("reserve needs --kind (agent, subagent, build, test, e2e, review, lint, other)")
	}
	a, err := f.reserveWaiting(p, wait)
	if err != nil {
		return f.failRPC("reserve", err)
	}
	if hasFlag(args, "--json") {
		b, _ := json.Marshal(a)
		fmt.Fprintln(f.out, string(b))
	} else {
		fmt.Fprintf(f.out, "%s\t%s\t%s\n", a.ID, a.Machine, a.State)
	}
	if wait > 0 && a.State != "held" {
		return 124
	}
	return 0
}

func (f *fleetCLI) unreserve(args []string) int {
	p := map[string]any{"all": true}
	if len(args) > 0 && !strings.HasPrefix(args[0], "-") {
		p = map[string]any{"allocationId": args[0]}
	}
	raw, err := f.c.Call("fleet.unreserve", p)
	if err != nil {
		return f.failRPC("unreserve", err)
	}
	var r struct {
		Released []fleetAllocation `json:"released"`
	}
	_ = json.Unmarshal(raw, &r)
	if len(r.Released) == 0 {
		fmt.Fprintln(f.errOut, "beaglectl: fleet: this terminal held no reservation")
	}
	for _, a := range r.Released {
		fmt.Fprintf(f.out, "released %s (%s on %s)\n", a.ID, a.Kind, a.Machine)
	}
	return 0
}

func (f *fleetCLI) cancel(args []string) int {
	if len(args) == 0 || strings.HasPrefix(args[0], "-") {
		return f.fail("cancel needs an allocation id (beaglectl fleet top)")
	}
	p := map[string]any{"allocationId": args[0]}
	if m := flagValue(args, "--machine"); m != "" {
		p["machine"] = m
	}
	if _, err := f.c.Call("fleet.cancel", p); err != nil {
		return f.failRPC("cancel", err)
	}
	fmt.Fprintf(f.out, "cancelled %s\n", args[0])
	return 0
}

// ---- Claude Code subagent hooks (opt-in: BEAGLE_FLEET_SUBAGENTS=1) -------------------------------
//
// PreToolUse on Agent|Task reserves a subagent slot for the terminal the agent runs in, waiting for
// it; SubagentStop releases one. The two events share no id (PreToolUse has tool_use_id,
// SubagentStop agent_id), so the hook keeps a first-in first-out list per Claude session in a small
// file under the user's cache directory. A hook never blocks the agent: every failure exits 0.

type hookInput struct {
	SessionID string `json:"session_id"`
	ToolUseID string `json:"tool_use_id"`
	ToolName  string `json:"tool_name"`
	AgentID   string `json:"agent_id"`
	AgentType string `json:"agent_type"`
	ToolInput struct {
		Description  string `json:"description"`
		SubagentType string `json:"subagent_type"`
	} `json:"tool_input"`
}

func fleetHooksEnabled() bool {
	v := strings.ToLower(os.Getenv("BEAGLE_FLEET_SUBAGENTS"))
	return v == "1" || v == "on" || v == "true"
}

var fleetHookMu sync.Mutex

func fleetHookFile(session string) (string, error) {
	if session == "" || strings.ContainsAny(session, `/\.:`) || len(session) > 128 {
		return "", fmt.Errorf("no usable session id")
	}
	dir, err := os.UserCacheDir()
	if err != nil {
		return "", err
	}
	dir = filepath.Join(dir, "beaglectl", "fleet-hooks")
	if err := os.MkdirAll(dir, 0o700); err != nil {
		return "", err
	}
	return filepath.Join(dir, session+".json"), nil
}

func readHookIDs(path string) []string {
	var ids []string
	if b, err := os.ReadFile(path); err == nil {
		_ = json.Unmarshal(b, &ids)
	}
	return ids
}

func writeHookIDs(path string, ids []string) {
	if len(ids) == 0 {
		_ = os.Remove(path)
		return
	}
	if len(ids) > 64 {
		ids = ids[len(ids)-64:]
	}
	b, _ := json.Marshal(ids)
	tmp := path + ".tmp"
	if os.WriteFile(tmp, b, 0o600) == nil {
		_ = os.Rename(tmp, path)
	}
}

// hook runs one hook event. in is the hook's stdin JSON.
func (f *fleetCLI) hook(event string, in io.Reader) int {
	var h hookInput
	if err := json.NewDecoder(io.LimitReader(in, 1<<20)).Decode(&h); err != nil {
		return 0
	}
	path, err := fleetHookFile(h.SessionID)
	if err != nil {
		return 0
	}
	switch event {
	case "pre-agent":
		p := map[string]any{"kind": "subagent", "agentSession": h.SessionID,
			"agentLabel": clipCell(firstNonEmpty(h.ToolInput.SubagentType, "subagent"), 64)}
		if d := h.ToolInput.Description; d != "" {
			p["reason"] = clipCell(d, 200)
		}
		timeout, _ := parseFleetDuration(os.Getenv("BEAGLE_FLEET_SUBAGENT_WAIT"), 10*time.Minute)
		a, err := f.reserveWaiting(p, timeout)
		if err != nil {
			fmt.Fprintf(f.errOut, "beaglectl: fleet: no subagent slot taken: %v\n", err)
			return 0
		}
		if a.State != "held" {
			// Waited the whole timeout: give the place back and let the subagent run anyway.
			_, _ = f.c.Call("fleet.unreserve", map[string]any{"allocationId": a.ID})
			fmt.Fprintln(f.errOut, "beaglectl: fleet: no subagent slot freed in time; starting without one")
			return 0
		}
		fleetHookMu.Lock()
		writeHookIDs(path, append(readHookIDs(path), a.ID))
		fleetHookMu.Unlock()
	case "subagent-stop":
		fleetHookMu.Lock()
		ids := readHookIDs(path)
		var id string
		if len(ids) > 0 {
			id, ids = ids[0], ids[1:]
		}
		writeHookIDs(path, ids)
		fleetHookMu.Unlock()
		if id != "" {
			_, _ = f.c.Call("fleet.unreserve", map[string]any{"allocationId": id})
		}
	}
	return 0
}

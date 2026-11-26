package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"sort"
	"strconv"
	"strings"
	"time"
)

// beaglectl top: every terminal on the daemon with what it is doing (from the daemon) and what it
// costs (from /proc on the daemon's host): CPU and memory of its whole process tree, its project and
// branch, and the ports it listens on. Shown as surfaces beside this terminal, refreshed until the
// table is dismissed; --once prints one snapshot for agents and scripts.

const topUsage = `beaglectl top — terminals, their process trees, projects and ports, beside this terminal

  beaglectl top [--interval 2] [--host h]   Show and refresh until you dismiss the table
  beaglectl top --once [--json]             Print one snapshot (CPU over a 1 s sample)

Resources come from /proc, so they are shown only when beaglectl runs on the daemon's host
(Linux or WSL). A port's Open button opens http://localhost:<port> through the window, which
forwards it from a WSL or SSH host.`

const (
	topHistory   = 60
	topMaxOpens  = 12
	topMaxPorts  = 8
	topChartTerm = 8
)

type topTerminal struct {
	ProcessID string  `json:"processId"`
	Name      string  `json:"name"`
	State     string  `json:"state"`
	Pid       int     `json:"pid,omitempty"`
	Procs     int     `json:"procs,omitempty"`
	CPU       float64 `json:"cpuPercent"`
	RSS       uint64  `json:"rssBytes"`
	Cwd       string  `json:"cwd,omitempty"`
	Project   string  `json:"project,omitempty"`
	Branch    string  `json:"branch,omitempty"`
	Ports     []int   `json:"ports,omitempty"`
}

// topProbe reads the host. Every field may return nothing (no /proc).
type topProbe struct {
	stats     func() map[int]procStat
	listening func() map[uint64]int
	ports     func(pid int, listening map[uint64]int) []int
	cwd       func(pid int) string
	git       func(dir string) (string, string)
}

func procProbe(root string) topProbe {
	return topProbe{
		stats:     func() map[int]procStat { return readAllStats(root) },
		listening: func() map[uint64]int { return listeningInodes(root) },
		ports:     func(pid int, l map[uint64]int) []int { return socketPorts(root, pid, l) },
		cwd:       func(pid int) string { return processCwd(root, pid) },
		git:       gitProject,
	}
}

type topActivity struct {
	ProcessID string `json:"processId"`
	Name      string `json:"name"`
	Command   string `json:"command"`
	State     string `json:"state"`
	Pid       *int   `json:"pid"`
}

// topSampler turns successive activity lists and /proc reads into snapshots, keeping each
// terminal's previous CPU ticks for the rate.
type topSampler struct {
	probe    topProbe
	local    bool
	prev     map[string]uint64
	prevAt   time.Time
	history  map[string][][2]float64
	startAt  time.Time
	stateNow func() time.Time
}

func newTopSampler(probe topProbe, local bool, now func() time.Time) *topSampler {
	return &topSampler{probe: probe, local: local, prev: map[string]uint64{}, history: map[string][][2]float64{},
		startAt: now(), stateNow: now}
}

func (s *topSampler) sample(rows []topActivity) []topTerminal {
	now := s.stateNow()
	var stats map[int]procStat
	var listening map[uint64]int
	if s.local {
		stats = s.probe.stats()
		if stats != nil {
			listening = s.probe.listening()
		}
	}
	dt := now.Sub(s.prevAt).Seconds()
	ticks := map[string]uint64{}
	out := make([]topTerminal, 0, len(rows))
	for _, r := range rows {
		t := topTerminal{ProcessID: r.ProcessID, Name: r.Name, State: r.State}
		if t.Name == "" {
			t.Name = r.Command
		}
		if r.Pid != nil && *r.Pid > 0 && stats != nil {
			t.Pid = *r.Pid
			tree := descendants(stats, t.Pid)
			t.Procs = len(tree)
			var sum uint64
			seenPort := map[int]bool{}
			for _, p := range tree {
				st := stats[p]
				sum += st.Ticks
				t.RSS += st.RSS
				for _, port := range s.probe.ports(p, listening) {
					if !seenPort[port] && len(t.Ports) < topMaxPorts {
						seenPort[port] = true
						t.Ports = append(t.Ports, port)
					}
				}
			}
			sort.Ints(t.Ports)
			ticks[r.ProcessID] = sum
			if before, ok := s.prev[r.ProcessID]; ok && dt > 0 && sum >= before {
				t.CPU = float64(sum-before) / clockTicks / dt * 100
			}
			// The deepest process's directory is where the work is (an editor or a server in a
			// subdirectory), falling back to the shell's.
			for i := len(tree) - 1; i >= 0 && t.Cwd == ""; i-- {
				t.Cwd = s.probe.cwd(tree[i])
			}
			if t.Cwd != "" {
				t.Project, t.Branch = s.probe.git(t.Cwd)
			}
		}
		h := append(s.history[r.ProcessID], [2]float64{now.Sub(s.startAt).Seconds(), t.CPU})
		if len(h) > topHistory {
			h = h[len(h)-topHistory:]
		}
		s.history[r.ProcessID] = h
		out = append(out, t)
	}
	for id := range s.history {
		if _, live := ticks[id]; !live && !containsTerm(out, id) {
			delete(s.history, id)
		}
	}
	s.prev, s.prevAt = ticks, now
	sort.SliceStable(out, func(i, j int) bool { return out[i].CPU > out[j].CPU })
	return out
}

func containsTerm(ts []topTerminal, id string) bool {
	for _, t := range ts {
		if t.ProcessID == id {
			return true
		}
	}
	return false
}

func formatBytes(b uint64) string {
	switch {
	case b >= 1<<30:
		return fmt.Sprintf("%.1f GiB", float64(b)/(1<<30))
	case b >= 1<<20:
		return fmt.Sprintf("%.0f MiB", float64(b)/(1<<20))
	case b == 0:
		return ""
	}
	return fmt.Sprintf("%d KiB", b>>10)
}

func portList(ports []int) string {
	s := make([]string, len(ports))
	for i, p := range ports {
		s[i] = strconv.Itoa(p)
	}
	return strings.Join(s, " ")
}

// topSurfaces builds the posts for one snapshot: the table (which carries the port Open buttons),
// a CPU chart, and the terminals grouped by project.
func topSurfaces(ts []topTerminal, history map[string][][2]float64, withResources bool) []map[string]any {
	rows := make([]any, 0, len(ts))
	var actions []any
	opened := map[int]bool{}
	for _, t := range ts {
		row := map[string]any{"name": t.Name, "state": t.State, "id": t.ProcessID}
		if withResources {
			row["cpu"] = fmt.Sprintf("%.0f%%", t.CPU)
			row["mem"] = formatBytes(t.RSS)
			row["procs"] = t.Procs
			row["project"] = filepath.Base(t.Project)
			if t.Project == "" {
				row["project"] = ""
			}
			row["branch"] = t.Branch
			row["ports"] = portList(t.Ports)
		}
		rows = append(rows, row)
		for _, p := range t.Ports {
			if !opened[p] && len(actions) < topMaxOpens {
				opened[p] = true
				actions = append(actions, map[string]any{"id": fmt.Sprintf("open-%d", p), "label": fmt.Sprintf("Open :%d", p),
					"effect": map[string]any{"type": "open", "target": fmt.Sprintf("http://localhost:%d", p)}})
			}
		}
	}
	columns := []any{map[string]any{"key": "name", "label": "Terminal"}, map[string]any{"key": "state", "label": "State"}}
	if withResources {
		for _, c := range [][2]string{{"cpu", "CPU"}, {"mem", "Memory"}, {"procs", "Procs"}, {"project", "Project"}, {"branch", "Branch"}, {"ports", "Ports"}} {
			columns = append(columns, map[string]any{"key": c[0], "label": c[1]})
		}
	}
	columns = append(columns, map[string]any{"key": "id", "label": "Id"})
	if actions == nil {
		actions = []any{}
	}
	title := fmt.Sprintf("Terminals (%d)", len(ts))
	if !withResources {
		title += " — no resources: the daemon is on another host"
	}
	posts := []map[string]any{{"id": "top", "kind": "table", "title": title, "placement": "panel",
		"data": map[string]any{"columns": columns, "rows": rows}, "actions": actions}}
	if !withResources {
		return posts
	}

	var series []any
	for i, t := range ts {
		if i >= topChartTerm {
			break
		}
		pts := make([]any, 0, len(history[t.ProcessID]))
		for _, p := range history[t.ProcessID] {
			pts = append(pts, []any{p[0], p[1]})
		}
		series = append(series, map[string]any{"name": t.Name, "points": pts})
	}
	if len(series) > 0 {
		posts = append(posts, map[string]any{"id": "top-cpu", "kind": "chart", "title": "CPU % (busiest terminals)",
			"data": map[string]any{"type": "line", "series": series}})
	}

	byProject := map[string][]topTerminal{}
	for _, t := range ts {
		if t.Project != "" {
			byProject[t.Project] = append(byProject[t.Project], t)
		}
	}
	projects := make([]string, 0, len(byProject))
	for p := range byProject {
		projects = append(projects, p)
	}
	sort.Strings(projects)
	items := make([]any, 0, len(projects))
	for _, p := range projects {
		var names, branches []string
		var cpu float64
		var rss uint64
		seenBranch := map[string]bool{}
		for _, t := range byProject[p] {
			names = append(names, t.Name)
			cpu += t.CPU
			rss += t.RSS
			if t.Branch != "" && !seenBranch[t.Branch] {
				seenBranch[t.Branch] = true
				branches = append(branches, t.Branch)
			}
		}
		items = append(items, map[string]any{"id": p, "label": filepath.Base(p) + "  " + strings.Join(branches, ", "),
			"detail": fmt.Sprintf("%s · %s", strings.Join(names, ", "), p),
			"badge":  fmt.Sprintf("%.0f%% · %s", cpu, formatBytes(rss))})
	}
	if len(items) > 0 {
		posts = append(posts, map[string]any{"id": "top-projects", "kind": "list", "title": fmt.Sprintf("Projects (%d)", len(items)),
			"data": map[string]any{"items": items}})
	}
	return posts
}

func listActivity(c caller) ([]topActivity, error) {
	raw, err := c.Call("process.listActivity", map[string]any{})
	if err != nil {
		return nil, errors.New(msgRefusalText(err))
	}
	var reply struct {
		Processes []topActivity `json:"processes"`
	}
	if err := json.Unmarshal(raw, &reply); err != nil {
		return nil, err
	}
	return reply.Processes, nil
}

func cmdTop(args []string) {
	if hasFlag(args, "--help") || hasFlag(args, "-h") {
		fmt.Fprintln(os.Stderr, topUsage)
		return
	}
	host, rest := takeHostFlag(args)
	c, err := connectForOp(host)
	if err != nil {
		fatal(err.Error())
	}
	defer c.Close()
	sampler := newTopSampler(procProbe("/proc"), host == "", time.Now)
	os.Exit(runTop(c, sampler, rest, host != "", os.Getenv, time.Sleep, os.Stdout, os.Stderr))
}

func runTop(c caller, s *topSampler, args []string, remote bool, getenv func(string) string,
	sleep func(time.Duration), out, errOut io.Writer) int {
	fail := func(format string, a ...any) int {
		fmt.Fprintf(errOut, "beaglectl: "+format+"\n", a...)
		return 1
	}
	asJSON := hasFlag(args, "--json")
	args = dropFlag(args, "--json")
	once := hasFlag(args, "--once")
	args = dropFlag(args, "--once")
	interval := 2.0
	iv, args := takeStringFlag(args, "--interval")
	if iv != "" {
		var err error
		if interval, err = strconv.ParseFloat(iv, 64); err != nil || interval < 0.5 || interval > 60 {
			return fail("--interval must be 0.5-60 seconds")
		}
	}
	as, args := takeStringFlag(args, "--as")
	if len(args) > 0 {
		return fail("usage: beaglectl top [--once] [--json] [--interval s]")
	}
	withResources := s.local && s.probe.stats() != nil

	if once {
		rows, err := listActivity(c)
		if err != nil {
			return fail("%v", err)
		}
		s.sample(rows)
		sleep(time.Second)
		if rows, err = listActivity(c); err != nil {
			return fail("%v", err)
		}
		ts := s.sample(rows)
		if asJSON {
			b, _ := json.Marshal(map[string]any{"terminals": ts, "resources": withResources})
			fmt.Fprintln(out, string(b))
			return 0
		}
		for _, t := range ts {
			fmt.Fprintf(out, "%-24s %-11s %5.0f%% %9s  %-20s %-16s %s\n", t.Name, t.State, t.CPU, formatBytes(t.RSS),
				filepath.Base(t.Project), t.Branch, portList(t.Ports))
		}
		return 0
	}

	self, err := resolveSelf(getenv, as, remote)
	if err != nil {
		return fail("%v", err)
	}
	if self == "" {
		return fail("not in a BeagleTerm terminal: pass --as <%%N|processId>, or use --once")
	}
	posted := map[string]bool{}
	defer func() {
		for id := range posted {
			_, _ = c.Call("surface.close", map[string]any{"as": self, "id": id})
		}
	}()
	// Presses left from an earlier run would end this one at once.
	_, _ = c.Call("surface.waitEvent", map[string]any{"as": self, "surfaceId": "top", "waitMs": 0})
	for {
		rows, err := listActivity(c)
		if err != nil {
			return fail("%v", err)
		}
		ts := s.sample(rows)
		live := map[string]bool{}
		for _, p := range topSurfaces(ts, s.history, withResources) {
			p["as"], p["carrier"] = self, "rpc"
			id := p["id"].(string)
			if _, err := c.Call("surface.post", p); err != nil {
				return fail("%s", msgRefusalText(err))
			}
			posted[id], live[id] = true, true
		}
		for id := range posted {
			if !live[id] {
				_, _ = c.Call("surface.close", map[string]any{"as": self, "id": id})
				delete(posted, id)
			}
		}
		// The wait is the refresh interval: a dismissal ends it early.
		raw, err := c.Call("surface.waitEvent", map[string]any{"as": self, "surfaceId": "top", "waitMs": int(interval * 1000)})
		if err != nil {
			return fail("%s", msgRefusalText(err))
		}
		var reply struct {
			Events []surfaceEvent `json:"events"`
		}
		_ = json.Unmarshal(raw, &reply)
		for _, ev := range reply.Events {
			if ev.Type == "dismissed" {
				return 0
			}
		}
	}
}

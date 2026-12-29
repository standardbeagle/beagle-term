package main

// Fleet allocation (docs/features/fleet-allocation.md): what every machine's tman is running, the
// holds BeagleTerm takes for agents, and the leases - one snapshot, owned by the daemon. This file is
// a wrapper: it passes facts (what to reserve, which allocation to end) and prints what the daemon
// decided. The rules - who may cancel what, when force is needed - are the daemon's.

import (
	"encoding/json"
	"fmt"
	"io"
	"math"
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
	// The part of Booked for work that runs on the machine's other surface (a WSL queue's hold for a Windows CI job).
	ForPeer *fleetCost `json:"forPeer"`
}

type fleetMachineView struct {
	Name  string `json:"name"`
	Role  string `json:"role"`
	Reach string `json:"reach"`
	State string `json:"state"`
	Error string `json:"error"`
	// While it does not answer: since when, when it last did (0: it never answered this daemon), and when it was last asked.
	DownSince  int64 `json:"downSince"`
	AnsweredAt int64 `json:"answeredAt"`
	PolledAt   int64 `json:"polledAt"`
	// How far its clock is ahead of the daemon's (behind: negative); the daemon corrects its times.
	// Why its queue has no cores to give: the machine's other surface has them.
	NoCoresWhy        string `json:"noCoresWhy"`
	ClockAheadSeconds int64  `json:"clockAheadSeconds"`
	// While it does not answer: what was started from here and ran or waited there when it last did.
	Away        *fleetAwayView   `json:"away"`
	Host        string           `json:"host"`
	Os          string           `json:"os"`
	Surface     string           `json:"surface"`
	Capacity    *fleetCost       `json:"capacity"`
	UserReserve *fleetCost       `json:"userReserve"`
	Queues      []fleetQueueView `json:"queues"`
	// What the machine's other surface has booked for work that runs on this one.
	FromPeer *fleetCost `json:"fromPeer"`
	// The filesystem holding its home, with the daemon's level; absent when it could not be read (unknown).
	Volumes []fleetVolumeView `json:"volumes"`
	// The inventory says its disk is not to be read.
	DiskNotMeasured bool `json:"diskNotMeasured"`
	// The daemon's verdicts on it (a "disk" alert under the floor); absent when none.
	Alerts []fleetAlertView `json:"alerts"`
}

// ageText is a duration the way the window writes it, in one word: 45s, 12m, 1h2m, 3d4h.
func ageText(d time.Duration) string {
	switch {
	case d < 0:
		return "0s"
	case d < time.Minute:
		return fmt.Sprintf("%ds", int(d.Seconds()))
	case d < time.Hour:
		return fmt.Sprintf("%dm", int(d.Minutes()))
	case d < 48*time.Hour:
		return fmt.Sprintf("%dh%dm", int(d.Hours()), int(d.Minutes())%60)
	}
	return fmt.Sprintf("%dd%dh", int(d.Hours())/24, int(d.Hours())%24)
}

type fleetAwayView struct {
	LastSeenAt int64 `json:"lastSeenAt"`
	Omitted    int   `json:"omitted"`
	Runs       []struct {
		ID    string `json:"id"`
		State string `json:"state"`
		Name  string `json:"name"`
		Repo  string `json:"repo"`
	} `json:"runs"`
}

// renderAwayRuns gives each run of a machine that does not answer a line under it, as it was when the machine last did.
func renderAwayRuns(w io.Writer, m fleetMachineView, now time.Time) {
	if m.Away == nil {
		return
	}
	seen := userFormats().clock(time.UnixMilli(m.Away.LastSeenAt), now)
	for _, r := range m.Away.Runs {
		what := firstNonEmpty(r.Name, r.ID)
		if r.Repo != "" {
			what += " " + r.Repo
		}
		was := "was running on"
		if r.State == "waiting" {
			was = "waiting for"
		}
		fmt.Fprintf(w, "  %s: %s %s, last seen %s\n", what, was, m.Name, seen)
	}
	if m.Away.Omitted > 0 {
		fmt.Fprintf(w, "  and %d more\n", m.Away.Omitted)
	}
}

// stateCell is a machine's state for a table's column: how long it has been gone where the daemon says.
func stateCell(m fleetMachineView, now time.Time) string {
	if m.State == "unreachable" && m.DownSince > 0 {
		return "offline " + ageText(now.Sub(time.UnixMilli(m.DownSince)))
	}
	return m.State
}

// renderSilentMachines gives each machine that does not answer a line of its own under the table: since when, how old what is
// shown of it is, and what its last read said.
func renderSilentMachines(w io.Writer, machines []fleetMachineView, now time.Time) {
	for _, m := range machines {
		if s := m.ClockAheadSeconds; s != 0 {
			way := "ahead"
			if s < 0 {
				s, way = -s, "behind"
			}
			fmt.Fprintf(w, "%s: its clock is %s %s; the times here are corrected\n", m.Name, ageText(time.Duration(s)*time.Second), way)
		}
		if m.NoCoresWhy != "" {
			fmt.Fprintf(w, "%s: no cores to give now: %s\n", m.Name, m.NoCoresWhy)
		}
		if m.State == "ok" && m.Error != "" {
			fmt.Fprintf(w, "%s: %s\n", m.Name, m.Error)
		}
		if m.State == "ok" || m.State == "unknown" && m.Error == "" {
			continue
		}
		line := m.Name + " " + m.State
		if m.DownSince > 0 {
			since := time.UnixMilli(m.DownSince)
			clock, age := userFormats().clock(since, now), ageText(now.Sub(since))
			switch {
			case m.State == "stale":
				line = fmt.Sprintf("%s not answering for %s; shown as of %s ago", m.Name, age, ageText(now.Sub(time.UnixMilli(m.AnsweredAt))))
			case m.AnsweredAt == 0:
				line = fmt.Sprintf("%s offline, no answer yet in %s", m.Name, age)
			default:
				line = fmt.Sprintf("%s offline since %s (%s)", m.Name, clock, age)
			}
		}
		if m.Error != "" {
			line += ": " + m.Error
		}
		fmt.Fprintln(w, line)
		renderAwayRuns(w, m, now)
	}
}

type fleetVolumeView struct {
	Mount   string `json:"mount"`
	TotalMb int64  `json:"totalMb"`
	FreeMb  int64  `json:"freeMb"`
	Level   string `json:"level"`
}

type fleetAlertView struct {
	Kind   string `json:"kind"`
	Level  string `json:"level"`
	Reason string `json:"reason"`
}

// mbText is a size the way the window writes it: MB under a gigabyte, else GB to one place.
func mbText(mb int64) string {
	if mb < 1024 {
		return fmt.Sprintf("%d MB", mb)
	}
	return strconv.FormatFloat(float64(mb)/1024, 'f', 1, 64) + " GB"
}

// worstVolume is the machine's volume that most needs a look: an "error" level first, then a "warning", then the
// least free. ok is false when the daemon could not read its disk.
func worstVolume(m fleetMachineView) (fleetVolumeView, bool) {
	if len(m.Volumes) == 0 {
		return fleetVolumeView{}, false
	}
	rank := func(l string) int {
		switch l {
		case "error":
			return 0
		case "warning":
			return 1
		}
		return 2
	}
	v := m.Volumes[0]
	for _, x := range m.Volumes[1:] {
		if rank(x.Level) < rank(v.Level) || (rank(x.Level) == rank(v.Level) && x.FreeMb < v.FreeMb) {
			v = x
		}
	}
	return v, true
}

// diskCell is a machine's free disk for a table, with the daemon's level when it is not ok, "not measured" when the
// inventory says not to read it, or "unknown" when the daemon could not - never a blank that reads as fine.
func diskCell(m fleetMachineView) string {
	v, ok := worstVolume(m)
	if !ok {
		if m.DiskNotMeasured {
			return "not measured"
		}
		return "unknown"
	}
	cell := mbText(v.FreeMb) + " free"
	if v.Level == "warning" || v.Level == "error" {
		cell += " [" + v.Level + "]"
	}
	return cell
}

// renderMachineAlerts prints the daemon's verdicts on each machine, one line each ("warning runner-a disk: ...").
func renderMachineAlerts(w io.Writer, machines []fleetMachineView) {
	for _, m := range machines {
		for _, a := range m.Alerts {
			fmt.Fprintf(w, "%s %s %s: %s\n", a.Level, m.Name, a.Kind, a.Reason)
		}
	}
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
	// The tman run on the same machine it runs inside: a part of that run.
	TmanParentID string   `json:"tmanParentId"`
	TmanID       string   `json:"tmanId"` // differs from ID on a hold BeagleTerm supervises
	Reason       string   `json:"reason"`
	Actions      []string `json:"actions"`
	Group        string   `json:"group"`
	Attention    string   `json:"attention"`
	Repo         string   `json:"repo"`
	// Repo is only the folder it started in: the run names no project.
	RepoIsFolder bool        `json:"repoIsFolder"`
	Stuck        *fleetStuck `json:"stuck"`
	Hold         bool        `json:"hold"`
	Service      bool        `json:"service"`
	// Where the run came from, when the daemon could trace it.
	Origin *fleetOriginView `json:"origin"`
	// A waiter's: what its queue lacks for it, whether only bookings hold it ("false") or the room is not there
	// ("shortage"), its place (-9..9), and a start-now asked for with what that still waits on.
	WaitReason string `json:"waitReason"`
	Bottleneck string `json:"bottleneck"`
	Priority   int    `json:"priority"`
	StartNowAt int64  `json:"startNowAt"`
	WaitingOn  string `json:"waitingOn"`
	// What its history says; absent where it says nothing.
	PredictedWallSeconds float64 `json:"predictedWallSeconds"`
	// The daemon's verdict: under way for longer than its usual length.
	PastUsual        bool  `json:"pastUsual"`
	EstimatedEndAt   int64 `json:"estimatedEndAt"`
	EstimatedStartAt int64 `json:"estimatedStartAt"`
	// The daemon's over-use case on it, when there is one.
	Overuse json.RawMessage `json:"overuse"`
}

type fleetOriginView struct {
	Host    string `json:"host"`
	Agent   string `json:"agent"`
	Name    string `json:"name"`
	Desktop string `json:"desktop"`
}

// fleetStuck is the daemon's mark on a lease that looks stuck (docs/features/fleet-leases.md).
type fleetStuck struct {
	Since     int64  `json:"since"`
	Measured  bool   `json:"measured"`
	Stage     string `json:"stage"`
	Incident  string `json:"incident"`
	Waiting   int    `json:"waiting"`
	Reply     string `json:"reply"`
	ReplyNote string `json:"replyNote"`
}

// renderStuckLeases prints one line per lease the daemon finds stuck: which machine, who holds it, since when, who waits.
func renderStuckLeases(w io.Writer, allocs []fleetAllocation, now time.Time) {
	for _, a := range allocs {
		if a.Stuck == nil {
			continue
		}
		who := "an unknown terminal"
		if a.Owner != nil {
			who = firstNonEmpty(a.Owner.Name, a.Owner.ProcessID) + "@" + a.Owner.Host
		}
		since := time.UnixMilli(a.Stuck.Since)
		what := "its command has done nothing"
		if !a.Stuck.Measured {
			what = "nothing has run there"
		}
		line := fmt.Sprintf("%s: the lease held by %s looks stuck: %s since %s (%s)", a.Machine, oneLine(stripControl(who), 80), what,
			userFormats().clock(since, now), ageText(now.Sub(since)))
		if a.Stuck.Waiting > 0 {
			line += fmt.Sprintf("; %d waiting", a.Stuck.Waiting)
		}
		switch {
		case a.Stuck.Reply != "":
			line += "; its agent answered " + a.Stuck.Reply
			if a.Stuck.ReplyNote != "" {
				line += ": " + oneLine(stripControl(a.Stuck.ReplyNote), 120)
			}
		case a.Stuck.Stage == "started":
			line += "; its agent could not be told yet"
		case a.Stuck.Stage == "asked":
			line += "; the user was asked"
		case a.Stuck.Stage == "told":
			line += "; its agent was told"
		}
		fmt.Fprintf(w, "%s [%s]\n", line, a.Stuck.Incident)
	}
}

type fleetSnapshot struct {
	Rev              int64              `json:"rev"`
	At               int64              `json:"at"`
	Machines         []fleetMachineView `json:"machines"`
	Allocations      []fleetAllocation  `json:"allocations"`
	InventoryProblem string             `json:"inventoryProblem"`
	// Allocations the daemon left out of the list.
	Omitted int `json:"allocationsOmitted"`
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
	fmt.Fprintf(w, "%-20s %-8s %-13s %-14s %-24s %s\n", "MACHINE", "ROLE", "STATE", "HOST", "DISK", "QUEUES (booked/budget now, waiting)")
	for _, m := range s.Machines {
		var qs []string
		for i, q := range m.Queues {
			booked := q.Booked.Cores
			if q.ForPeer != nil {
				booked -= q.ForPeer.Cores
			}
			part := fmt.Sprintf("%s %s/%s", q.Name, coresText(booked), coresText(q.Budget.Cores))
			if q.ForPeer != nil {
				part += fmt.Sprintf(" (+%s for %s)", coresText(q.ForPeer.Cores), siblingOf(s.Machines, m, false))
			}
			if i == 0 && m.FromPeer != nil {
				part += fmt.Sprintf(" (+%s booked by %s)", coresText(m.FromPeer.Cores), siblingOf(s.Machines, m, true))
			}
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
		fmt.Fprintf(w, "%-20s %-8s %-13s %-14s %-24s %s\n", m.Name, m.Role, stateCell(m, now), m.Host, diskCell(m), strings.Join(qs, "; "))
	}
	renderSilentMachines(w, s.Machines, now)
	renderStuckLeases(w, s.Allocations, now)
	renderMachineAlerts(w, s.Machines)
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
	allocs, inside := nestUnderParents(allocs)
	fmt.Fprintf(w, "\n%-22s %-16s %-9s %-9s %-18s %-40s %s\n", "ID", "MACHINE", "KIND", "STATE", "COST", "WHAT", "WHEN / WHO")
	for _, a := range allocs {
		what := firstNonEmpty(a.AgentLabel, a.Name, a.Program, a.Reason)
		if depth := inside[allocKey{a.Machine, a.ID}]; depth > 0 {
			// Its labels are the outer run's: only its own name tells the two apart.
			what = strings.Repeat("  ", depth-1) + "- " + firstNonEmpty(a.Name, a.Program, a.AgentLabel, a.Reason)
		}
		if a.Repo != "" {
			what += " " + repoCell(a)
		}
		state := a.State
		if a.State == "waiting" && a.Position != nil {
			state = fmt.Sprintf("wait#%d", *a.Position)
		}
		fmt.Fprintf(w, "%-22s %-16s %-9s %-9s %-18s %-40s %s\n", a.ID, a.Machine, a.Kind, state, costCell(a), clipCell(what, 40),
			strings.Join(append(allocationWhen(a, now), allocationWho(a)...), " · "))
	}
	if s.Omitted > 0 {
		fmt.Fprintf(w, "%d more not shown: the daemon lists %d at most\n", s.Omitted, len(s.Allocations))
	}
}

type allocKey struct{ machine, id string }

// nestUnderParents puts each run that runs inside another listed one right under it, and says how deep each is. What
// names a run that is not listed stays where it was; runs that only name each other come last.
func nestUnderParents(allocs []fleetAllocation) ([]fleetAllocation, map[allocKey]int) {
	listed := make(map[allocKey]allocKey, len(allocs)) // by tman's id, which is what a run names
	for _, a := range allocs {
		listed[allocKey{a.Machine, firstNonEmpty(a.TmanID, a.ID)}] = allocKey{a.Machine, a.ID}
	}
	children := map[allocKey][]fleetAllocation{}
	var roots []fleetAllocation
	for _, a := range allocs {
		parent, ok := listed[allocKey{a.Machine, a.TmanParentID}]
		if a.TmanParentID != "" && ok && parent.id != a.ID {
			children[parent] = append(children[parent], a)
		} else {
			roots = append(roots, a)
		}
	}
	out := make([]fleetAllocation, 0, len(allocs))
	depths := map[allocKey]int{}
	placed := map[allocKey]bool{}
	var place func(a fleetAllocation, depth int)
	place = func(a fleetAllocation, depth int) {
		key := allocKey{a.Machine, a.ID}
		if placed[key] {
			return
		}
		placed[key] = true
		depths[key] = depth
		out = append(out, a)
		for _, c := range children[key] {
			place(c, depth+1)
		}
	}
	for _, a := range roots {
		place(a, 0)
	}
	for _, a := range allocs { // a ring of parents has no root
		place(a, 0)
	}
	return out, depths
}

// repoCell is the project a run says it is, or the folder it started in, called one.
func repoCell(a fleetAllocation) string {
	if a.RepoIsFolder {
		return "folder " + a.Repo
	}
	return a.Repo
}

// costCell is what a run books: cores and memory, and its slots where it books any (tman sends 0 for a run that books none).
func costCell(a fleetAllocation) string {
	var parts []string
	if a.Cores != nil && *a.Cores > 0 {
		parts = append(parts, coresText(*a.Cores)+"c")
	}
	if a.MemMb != nil && *a.MemMb > 0 {
		parts = append(parts, mbText(*a.MemMb))
	}
	if a.Slots != nil && *a.Slots > 0 {
		word := "slots"
		if *a.Slots == 1 {
			word = "slot"
		}
		parts = append(parts, fmt.Sprintf("%d %s", *a.Slots, word))
	}
	if len(parts) == 0 && a.Source == "tman" && a.State == "running" {
		// It runs inside another run's booking, or was started past the queue.
		return "books nothing"
	}
	return strings.Join(parts, " ")
}

// allocationWhen is how long it has run or waited, when it is likely to end or start, and what a waiter waits on: the
// daemon's facts and verdicts, in words.
func allocationWhen(a fleetAllocation, now time.Time) []string {
	waiting := a.State == "waiting" || a.State == "queued"
	since := a.AdmittedAt
	if waiting || since == nil {
		since = a.QueuedAt
	}
	var parts []string
	if since != nil {
		age := ageText(now.Sub(time.UnixMilli(*since)))
		if waiting {
			age = "waiting " + age
		}
		parts = append(parts, age)
	}
	usual := time.Duration(a.PredictedWallSeconds * float64(time.Second))
	switch {
	case waiting && a.EstimatedStartAt > now.UnixMilli():
		parts = append(parts, "starts about "+clockText(time.UnixMilli(a.EstimatedStartAt), now))
	case a.State == "running" && a.EstimatedEndAt > now.UnixMilli():
		parts = append(parts, "ends about "+clockText(time.UnixMilli(a.EstimatedEndAt), now))
	case a.PastUsual && usual > 0:
		parts = append(parts, "past its usual "+ageText(usual))
	}
	if waiting {
		on := firstNonEmpty(a.WaitingOn, a.WaitReason)
		if what, full := strings.CutSuffix(on, " full"); full && a.Bottleneck == "false" && a.StartNowAt == 0 {
			on = "not enough " + what + " left unbooked" // booked, not used: the room is there
		}
		if on != "" {
			parts = append(parts, oneLine(stripControl(on), 80))
		}
		switch {
		case a.StartNowAt > 0:
			parts = append(parts, "start-now asked for")
		case a.Bottleneck == "false":
			parts = append(parts, "but there is room for it now (the user can start it)")
		}
		if a.Priority != 0 {
			parts = append(parts, fmt.Sprintf("priority %+d", a.Priority))
		}
	}
	if a.Attention != "" {
		// The daemon's verdict: this run has waited past the threshold (activity state "stalled").
		if waiting && a.Attention == "stalled" {
			parts = append(parts, "a long wait")
		} else {
			parts = append(parts, a.Attention)
		}
	}
	if a.Overuse != nil {
		parts = append(parts, "using more than it booked")
	}
	return parts
}

// allocationWho is the terminal it belongs to: its holder, else where the daemon traced it to.
func allocationWho(a fleetAllocation) []string {
	name, host := "", ""
	if o := a.Owner; o != nil {
		name, host = o.Name, o.Host
	}
	if o := a.Origin; name == "" && o != nil {
		name, host = firstNonEmpty(o.Name, o.Agent, o.Desktop), o.Host
	}
	if o := a.Owner; name == "" && o != nil { // nobody knows its name
		name, host = o.ProcessID, o.Host
	}
	switch {
	case name == "":
		return nil
	case host == "":
		return []string{stripControl(name)}
	}
	return []string{stripControl(name) + "@" + host}
}

// coresText is a count of cores as the window writes it: one decimal at most, so a sum of tenths is not 1.9000000000000008.
// Under a tenth it keeps two: a server booked at 0.04 is not booked at nothing.
func coresText(v float64) string {
	if v > 0 && v < 0.1 {
		return trimFloat(math.Round(v*100) / 100)
	}
	return trimFloat(math.Round(v*10) / 10)
}

// siblingOf names the machine's other surface, under the other OS: the first on its host, or with booker the ones whose queues
// hold bookings for it.
func siblingOf(machines []fleetMachineView, m fleetMachineView, booker bool) string {
	var names []string
	for _, x := range machines {
		if x.Host != m.Host || x.Os == m.Os {
			continue
		}
		if !booker {
			return x.Name
		}
		for _, q := range x.Queues {
			if q.ForPeer != nil {
				names = append(names, x.Name)
				break
			}
		}
	}
	if len(names) == 0 {
		return "its other side"
	}
	return strings.Join(names, ", ")
}

func trimFloat(v float64) string { return strconv.FormatFloat(v, 'f', -1, 64) }

func clipCell(s string, n int) string {
	r := []rune(s)
	if len(r) <= n {
		return s
	}
	return string(r[:n-1]) + "~"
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
		fmt.Fprintln(f.errOut, "bctl: fleet: this terminal held no reservation")
	}
	for _, a := range r.Released {
		fmt.Fprintf(f.out, "released %s (%s on %s)\n", a.ID, a.Kind, a.Machine)
	}
	return 0
}

func (f *fleetCLI) cancel(args []string) int {
	if len(args) == 0 || strings.HasPrefix(args[0], "-") {
		return f.fail("cancel needs an allocation id (bctl fleet top)")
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

// fleetQueueChange is one run tman changed, as fleet.prio answers it.
type fleetQueueChange struct {
	ID       string `json:"id"`
	Name     string `json:"name"`
	Queue    string `json:"queue"`
	Priority *int   `json:"priority"`
	Machine  string `json:"machine"`
}

// prio sets a waiting run's priority, or a project's (every waiting run of it, and its future runs where the hub keeps
// them): -9..9, each step 5 minutes earlier or later in line. An agent may LOWER its own waiting run or its own project
// (yield); raising either, or moving another's run, is the user's, from the window.
func (f *fleetCLI) prio(args []string) int {
	const usage = "usage: bctl fleet prio <allocation-id> <n> [--machine m] | bctl fleet prio --project <repo> <n>   (n is -9..9)"
	p := map[string]any{}
	var nArg string
	positional := positionalArgs(args, "--machine", "--project")
	if project := flagValue(args, "--project"); project != "" {
		if len(positional) != 1 {
			return f.fail(usage)
		}
		p["repo"] = project
		nArg = positional[0]
	} else {
		if len(positional) != 2 {
			return f.fail(usage)
		}
		p["allocationId"] = positional[0]
		nArg = positional[1]
		if m := flagValue(args, "--machine"); m != "" {
			p["machine"] = m
		}
	}
	n, err := strconv.Atoi(nArg)
	if err != nil || n < -9 || n > 9 {
		return f.fail(usage)
	}
	p["priority"] = n
	raw, err := f.c.Call("fleet.prio", p)
	if err != nil {
		return f.failRPC("prio", err)
	}
	if hasFlag(args, "--json") {
		fmt.Fprintln(f.out, string(raw))
		return 0
	}
	var r struct {
		Changed []fleetQueueChange `json:"changed"`
		Future  bool               `json:"future"`
	}
	_ = json.Unmarshal(raw, &r)
	for _, c := range r.Changed {
		fmt.Fprintf(f.out, "%s\t%s\tpriority %d\n", c.ID, c.Machine, n)
	}
	if _, ok := p["repo"]; ok {
		if r.Future {
			fmt.Fprintf(f.out, "project %s: priority %d for its waiting runs and its runs from now on\n", p["repo"], n)
		} else {
			fmt.Fprintf(f.out, "project %s: priority %d for its waiting runs (the hub was not reached, so future runs keep their own)\n", p["repo"], n)
		}
	}
	return 0
}

// positionalArgs are the arguments that are neither a flag nor the value of one of valueFlags.
func positionalArgs(args []string, valueFlags ...string) []string {
	var out []string
	for i := 0; i < len(args); i++ {
		a := args[i]
		if contains(valueFlags, a) {
			i++
			continue
		}
		if strings.HasPrefix(a, "--") {
			continue
		}
		out = append(out, a)
	}
	return out
}

// overuseActions are the answers the daemon accepts (FleetOveruse.Actions); it is the judge, this only spares a round trip.
var overuseActions = []string{"killed", "finishing", "fixed-future", "restarting", "needs-user"}

func (f *fleetCLI) overuse(args []string) int {
	if len(args) < 2 || args[0] != "reply" || strings.HasPrefix(args[1], "-") {
		return f.fail("usage: bctl fleet overuse reply <incident> --action %s [--note text]", strings.Join(overuseActions, "|"))
	}
	incident, rest := args[1], args[2:]
	action := flagValue(rest, "--action")
	if !contains(overuseActions, action) {
		return f.fail("--action must be one of %s", strings.Join(overuseActions, ", "))
	}
	p := map[string]any{"incident": incident, "action": action}
	if note := flagValue(rest, "--note"); note != "" {
		p["note"] = note
	}
	raw, err := f.c.Call("fleet.overuseReply", p)
	if err != nil {
		return f.failRPC("overuse reply", err)
	}
	var r struct {
		Stage string `json:"stage"`
		Open  bool   `json:"open"`
	}
	_ = json.Unmarshal(raw, &r)
	if !r.Open {
		fmt.Fprintf(f.out, "%s: recorded %s (the incident had already ended)\n", incident, action)
		return 0
	}
	fmt.Fprintf(f.out, "%s: recorded %s (%s)\n", incident, action, r.Stage)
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
	cache := dir
	dir = filepath.Join(cache, cliName, "fleet-hooks")
	if err := os.MkdirAll(dir, 0o700); err != nil {
		return "", err
	}
	file := filepath.Join(dir, session+".json")
	// A session that took its slots under the old name keeps them: its pre-agent hook wrote the ids
	// under the legacy directory, and this subagent-stop must find them to give them back.
	if _, err := os.Stat(file); os.IsNotExist(err) {
		_ = os.Rename(filepath.Join(cache, legacyCLIName, "fleet-hooks", session+".json"), file)
	}
	return file, nil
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
			fmt.Fprintf(f.errOut, "bctl: fleet: no subagent slot taken: %v\n", err)
			return 0
		}
		if a.State != "held" {
			// Waited the whole timeout: give the place back and let the subagent run anyway.
			_, _ = f.c.Call("fleet.unreserve", map[string]any{"allocationId": a.ID})
			fmt.Fprintln(f.errOut, "bctl: fleet: no subagent slot freed in time; starting without one")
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

// ---- fleet stats: the efficiency view of the fleet's builds, tests and CI (docs/features/fleet-allocation.md,
// "Run history"). The daemon that aggregates the fleet reads every machine's tman records, keeps an hourly
// rollup and sums it per host per day; this prints what it answered and decides nothing.

type fleetRunDay struct {
	Date            string         `json:"date"`
	Runs            int            `json:"runs"`
	Kinds           map[string]int `json:"kinds"`
	Failures        int            `json:"failures"`
	Cancelled       int            `json:"cancelled"`
	CPUHours        float64        `json:"cpuHours"`
	WallHours       float64        `json:"wallHours"`
	BookedCoreHours float64        `json:"bookedCoreHours"`
	Waited          int            `json:"waited"`
	WaitP50Seconds  *float64       `json:"waitP50Seconds"`
	WaitP90Seconds  *float64       `json:"waitP90Seconds"`
	WaitMaxSeconds  *float64       `json:"waitMaxSeconds"`
	CapacityCores   *float64       `json:"capacityCores"`
	UsedCores       *float64       `json:"usedCores"`
	Utilisation     *float64       `json:"utilisation"`
	// Outcomes (the daemon's classification; this only prints it). FleetFaults is nil from a daemon that predates them.
	Passed               int            `json:"passed"`
	Verdicts             int            `json:"verdicts"`
	InfraFailures        int            `json:"infraFailures"`
	InfraCauses          map[string]int `json:"infraCauses"`
	CancelledBySystem    int            `json:"cancelledBySystem"`
	Unknown              int            `json:"unknown"`
	FleetFaults          *int           `json:"fleetFaults"`
	InfraFailureRate     *float64       `json:"infraFailureRate"`
	UnclassifiedRuns     int            `json:"unclassifiedRuns"`
	UnclassifiedFailures int            `json:"unclassifiedFailures"`
	BookedOverUsedCores  *float64       `json:"bookedOverUsedCores"`
	BookedOverPeakMem    *float64       `json:"bookedOverPeakMem"`
	// Of BookedCoreHours: work whose CPU tman could not see, in how many runs. Not in CPUHours, the ratios or the utilisation.
	UnmeasuredCoreHours float64 `json:"unmeasuredCoreHours"`
	UnmeasuredRuns      int     `json:"unmeasuredRuns"`
	// "other" runs of hours counted while a container's standing hold was one too: up to that many of Runs are not work.
	OtherMayBeHolds int `json:"otherMayBeHolds"`
	// Today's runs that have not ended: in UsedCores and Utilisation, not in Runs or CPUHours. The second: whose CPU tman cannot see.
	UnderWayRuns       int `json:"underWayRuns"`
	UnderWayUnmeasured int `json:"underWayUnmeasured"`
}

// fleetBusy is the whole machine's processors now, Windows and WSL together; for the fleet, the machines that count.
type fleetBusy struct {
	State         string   `json:"state"`
	Cores         *float64 `json:"cores"`
	CapacityCores *float64 `json:"capacityCores"`
	Share         *float64 `json:"share"`
	At            *int64   `json:"at"`
	Reason        string   `json:"reason"`
}

// faults is the fleet's own failures, and the failures it cannot split (from hours recorded before outcomes, or a
// daemon that predates them): those are failing tests and fleet faults together, and are printed apart as "+N?".
func (d fleetRunDay) faults() (int, int) {
	if d.FleetFaults == nil {
		return 0, d.Failures
	}
	return *d.FleetFaults, d.UnclassifiedFailures
}

type fleetRunHostStats struct {
	Host          string        `json:"host"`
	Machines      []string      `json:"machines"`
	CapacityCores *float64      `json:"capacityCores"`
	Days          []fleetRunDay `json:"days"`
	Total         fleetRunDay   `json:"total"`
	Busy          *fleetBusy    `json:"busy"` // nil from a daemon that does not say
	LeftOut       string        `json:"leftOut"`
}

type fleetRunTrend struct {
	Verdict              string   `json:"verdict"`
	WindowDays           int      `json:"windowDays"`
	RunsPerDayBefore     *float64 `json:"runsPerDayBefore"`
	RunsPerDayRecent     *float64 `json:"runsPerDayRecent"`
	CPUHoursPerDayBefore *float64 `json:"cpuHoursPerDayBefore"`
	CPUHoursPerDayRecent *float64 `json:"cpuHoursPerDayRecent"`
	WaitP90Before        *float64 `json:"waitP90Before"`
	WaitP90Recent        *float64 `json:"waitP90Recent"`
}

type fleetRunCollection struct {
	Machine     string `json:"machine"`
	CollectedAt *int64 `json:"collectedAt"`
	Error       string `json:"error"`
	Counted     int    `json:"counted"`
	// The daemon's verdict: this machine's latest work may be missing from the figures.
	Behind bool `json:"behind"`
}

type fleetRunStats struct {
	Days          int                  `json:"days"`
	From          string               `json:"from"`
	To            string               `json:"to"`
	TimeZone      string               `json:"timeZone"`
	At            int64                `json:"at"`
	Hosts         []fleetRunHostStats  `json:"hosts"`
	Fleet         fleetRunHostStats    `json:"fleet"`
	Trend         fleetRunTrend        `json:"trend"`
	Collection    []fleetRunCollection `json:"collection"`
	StoredHours   int                  `json:"storedHours"`
	RetentionDays int                  `json:"retentionDays"`
}

// stats prints the daemon's efficiency view: per day for the fleet, then per host.
func (f *fleetCLI) stats(args []string) int {
	params := map[string]any{}
	if v := flagValue(args, "--days"); v != "" {
		n, err := strconv.Atoi(v)
		if err != nil || n < 1 {
			return f.fail("stats: --days takes a number of days (1-400), not %q", v)
		}
		params["days"] = n
	}
	raw, err := f.c.Call("fleet.stats", params)
	if err != nil {
		return f.failRPC("stats", err)
	}
	if hasFlag(args, "--json") {
		fmt.Fprintln(f.out, strings.TrimSpace(string(raw)))
		return 0
	}
	var s fleetRunStats
	if err := json.Unmarshal(raw, &s); err != nil {
		return f.fail("unexpected reply: %.200s", string(raw))
	}
	renderFleetStats(f.out, s)
	return 0
}

// trendWords says the daemon's verdict for a person.
var trendWords = map[string]string{
	"more-efficient":  "more efficient: more work done without clearly longer waits, or the same work with clearly shorter ones",
	"less-efficient":  "less efficient: clearly longer waits without more work done",
	"mixed":           "mixed: more work but longer waits, or less work with shorter waits",
	"steady":          "steady: no more work than before, and about the same waits",
	"not-comparable":  "can't tell yet: older days may count containers' holds as runs, and the answer depends on how many",
	"not-enough-data": "not enough history yet (two complete days with runs on each side)",
}

func renderFleetStats(w io.Writer, s fleetRunStats) {
	fmt.Fprintf(w, "Fleet runs %s to %s (%s)\n", calendarDay(s.From, s.yearly()), calendarDay(s.To, s.yearly()), s.TimeZone)
	renderBusyNow(w, s)
	if missing := missingWork(s); len(missing) > 0 {
		fmt.Fprintf(w, "Missing recent work: %s\n", strings.Join(missing, "; "))
	}
	fmt.Fprintln(w)
	renderStatsDays(w, "fleet", s.Fleet, s.yearly(), s.At)
	t := s.Trend
	fmt.Fprintf(w, "\nTrend: %s\n", firstNonEmpty(trendWords[t.Verdict], t.Verdict))
	if t.RunsPerDayBefore != nil && t.RunsPerDayRecent != nil {
		fmt.Fprintf(w, "  last %d complete days vs the %d before: runs/day %s -> %s, cpu-h/day %s -> %s, p90 wait %s -> %s\n",
			t.WindowDays, t.WindowDays, statsNum(t.RunsPerDayBefore), statsNum(t.RunsPerDayRecent),
			statsNum(t.CPUHoursPerDayBefore), statsNum(t.CPUHoursPerDayRecent), statsSecs(t.WaitP90Before), statsSecs(t.WaitP90Recent))
	}
	hosts := append([]fleetRunHostStats(nil), s.Hosts...)
	sort.SliceStable(hosts, func(i, j int) bool { return hosts[i].Host < hosts[j].Host })
	for _, h := range hosts {
		fmt.Fprintln(w)
		renderStatsDays(w, h.Host, h, s.yearly(), s.At)
	}
	fmt.Fprintf(w, "\n%d stored hours, kept %d days.\n", s.StoredHours, s.RetentionDays)
}

// renderBusyNow says how busy the machines are now beside today's average, and which are not in either.
func renderBusyNow(w io.Writer, s fleetRunStats) {
	b := s.Fleet.Busy
	if b == nil {
		return
	}
	fmt.Fprintf(w, "Busy now: %s", busyWords(b, s.At))
	if n := len(s.Fleet.Days); n > 0 {
		today := s.Fleet.Days[n-1]
		fmt.Fprintf(w, "; tman's runs today, on average: %s", statsPct(today.Utilisation))
		if today.UnderWayRuns > 0 {
			fmt.Fprintf(w, ", %d under way included", today.UnderWayRuns)
		}
		if today.UnderWayUnmeasured > 0 {
			fmt.Fprintf(w, " (%d more whose CPU tman cannot see)", today.UnderWayUnmeasured)
		}
	}
	fmt.Fprintln(w)
	if b.State == "measured" && b.Reason != "" {
		fmt.Fprintf(w, "Not known now: %s\n", b.Reason)
	}
	var out []string
	for _, h := range s.Hosts {
		if h.LeftOut != "" {
			out = append(out, fmt.Sprintf("%s (%s)", h.Host, h.LeftOut))
		}
	}
	if len(out) > 0 {
		fmt.Fprintf(w, "Not in the share: %s\n", strings.Join(out, "; "))
	}
}

func busyWords(b *fleetBusy, now int64) string {
	if b.State != "measured" || b.Cores == nil || b.CapacityCores == nil {
		return "unknown: " + b.Reason
	}
	words := fmt.Sprintf("%s (%s of %s cores, Windows and WSL together", statsPct(b.Share), trimFloat(*b.Cores), trimFloat(*b.CapacityCores))
	if b.At != nil {
		words += fmt.Sprintf(", read %s ago", (time.Duration(now-*b.At) * time.Millisecond).Round(time.Second))
	}
	return words + ")"
}

// missingWork names each machine whose latest runs may not be in the figures, why when the daemon knows, and how old what
// is counted is. An error on a machine read lately (one bad answer) is said too.
func missingWork(s fleetRunStats) []string {
	var out []string
	for _, c := range s.Collection {
		if !c.Behind && c.Error == "" && c.CollectedAt != nil {
			continue
		}
		age := "never read"
		if c.CollectedAt != nil {
			age = "last read under a minute ago"
			if d := time.Duration(s.At-*c.CollectedAt) * time.Millisecond; d >= time.Minute {
				age = "last read " + strings.TrimSuffix(d.Truncate(time.Minute).String(), "0s") + " ago"
			}
		}
		if c.Error != "" {
			age = c.Error + "; " + age
		}
		out = append(out, fmt.Sprintf("%s (%s)", c.Machine, age))
	}
	return out
}

// yearly says whether the days reach into two years, and so need theirs said: up to 400 are asked for at once.
func (s fleetRunStats) yearly() bool {
	return len(s.From) >= 4 && len(s.To) >= 4 && s.From[:4] != s.To[:4]
}

func renderStatsDays(w io.Writer, title string, h fleetRunHostStats, yearly bool, at int64) {
	cores := ""
	if h.CapacityCores != nil {
		cores = fmt.Sprintf(" (%s cores)", trimFloat(*h.CapacityCores))
	}
	fmt.Fprintf(w, "%s%s\n", strings.ToUpper(title), cores)
	if h.Busy != nil && title != "fleet" {
		fmt.Fprintf(w, "  busy now: %s\n", busyWords(h.Busy, at))
	}
	// INFRA is the fleet's own failures (infra + cancelled by the system); VERDICT is failing tests, lint and builds:
	// the work's result, a success for the fleet.
	dayWidth := 10
	if yearly {
		dayWidth = 15
	}
	fmt.Fprintf(w, "  %-*s %5s %7s %6s %7s %5s %8s %8s %6s %6s %8s %8s %6s  %s\n", dayWidth, "DAY", "RUNS", "INFRA", "INFRA%", "VERDICT", "CANCL",
		"CPU-H", "BOOKED-H", "BK/CPU", "BK/MEM", "P50", "P90", "UTIL", "KINDS")
	unsplit := false
	row := func(label string, d fleetRunDay) {
		faults, old := d.faults()
		infra := strconv.Itoa(faults)
		if old > 0 {
			infra += fmt.Sprintf("+%d?", old)
			unsplit = true
		}
		fmt.Fprintf(w, "  %-*s %5d %7s %6s %7d %5d %8s %8s %6s %6s %8s %8s %6s  %s\n", dayWidth, label, d.Runs, infra, statsPct(d.InfraFailureRate),
			d.Verdicts, d.Cancelled, trimFloat(d.CPUHours), trimFloat(d.BookedCoreHours), statsRatio(d.BookedOverUsedCores),
			statsRatio(d.BookedOverPeakMem), statsSecs(d.WaitP50Seconds), statsSecs(d.WaitP90Seconds), statsPct(d.Utilisation), statsKinds(d.Kinds))
	}
	for _, d := range h.Days {
		row(calendarDay(d.Date, yearly), d)
	}
	row("total", h.Total)
	if len(h.Total.InfraCauses) > 0 {
		fmt.Fprintf(w, "  fleet faults by cause: %s\n", statsKinds(h.Total.InfraCauses))
	}
	if h.Total.Unknown > 0 {
		fmt.Fprintf(w, "  %d runs ended without an exit status anybody saw: neither passed nor failed\n", h.Total.Unknown)
	}
	if h.Total.UnmeasuredRuns > 0 {
		fmt.Fprintf(w, "  %s of the booked hours are %d runs whose CPU tman cannot see (Windows jobs booked from WSL): not in BK/CPU or UTIL\n",
			trimFloat(h.Total.UnmeasuredCoreHours), h.Total.UnmeasuredRuns)
	}
	if h.Total.OtherMayBeHolds > 0 {
		fmt.Fprintf(w, "  up to %d of the \"other\" runs may be containers' holds, not work: hours counted before those were left out\n", h.Total.OtherMayBeHolds)
	}
	if unsplit {
		fmt.Fprintln(w, "  +N?: failures recorded before runs were classified (failing tests and fleet faults together, not split)")
	}
}

// statsRatio prints how many times what ran a booking was (2.1x = booked twice what was used).
func statsRatio(v *float64) string {
	if v == nil {
		return "-"
	}
	return trimFloat(*v) + "x"
}

func statsKinds(k map[string]int) string {
	names := make([]string, 0, len(k))
	for n := range k {
		names = append(names, n)
	}
	sort.Strings(names)
	parts := make([]string, 0, len(names))
	for _, n := range names {
		parts = append(parts, fmt.Sprintf("%s %d", n, k[n]))
	}
	return strings.Join(parts, ", ")
}

func statsNum(v *float64) string {
	if v == nil {
		return "-"
	}
	return trimFloat(*v)
}

func statsPct(v *float64) string {
	if v == nil {
		return "-"
	}
	return fmt.Sprintf("%.0f%%", *v*100)
}

// secs words a wait: 0s, 42s, 5m, 1h08m.
func statsSecs(v *float64) string {
	if v == nil {
		return "-"
	}
	d := time.Duration(*v * float64(time.Second))
	switch {
	case d < time.Minute:
		return fmt.Sprintf("%.0fs", d.Seconds())
	case d < time.Hour:
		return fmt.Sprintf("%.0fm", d.Minutes())
	default:
		return fmt.Sprintf("%dh%02dm", int(d.Hours()), int(d.Minutes())%60)
	}
}

package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"os/exec"
	"os/signal"
	"sort"
	"strings"
	"sync"
	"time"
)

const fleetUsage = `Usage: bctl fleet <lease|renew|release|status|resources|top|stats|reserve|unreserve|cancel|start-now|prio|overuse> ...

Take turns on shared machines (the Windows E2E boxes, a mac, ...). The lease table lives in the
session server beside the BeagleTerm window; from a WSL/SSH terminal the request goes through the
window. A lease is held by THIS terminal: it ends when you release it, when this terminal exits, or
when nobody renews it within its TTL. Nobody else can release it except the user, from the dock.

  bctl fleet lease <name|kind> [--reason r] [--wait 30m] [--hold 30m] [--json] [-- cmd args...]
      Wait for the machine (or the first free one of that kind; waiters are served first come,
      first served) and hold it.
      With "-- cmd": run cmd holding the lease (BEAGLE_FLEET_RESOURCE and BEAGLE_FLEET_LEASE are
      set), renew it every 30s, release it when cmd exits, and exit with cmd's status.
      Without: print the machine's name and keep the lease for --hold (default 30m) - renew it with
      "bctl fleet renew" before then, end it with "bctl fleet release".
      --wait 0 fails at once when nothing is free. Exit 124 when the wait ran out.
  bctl fleet renew [lease-id] [--hold 30m]   Extend this terminal's leases (or one)
  bctl fleet release [lease-id | --all]     End one lease. With no id: this terminal's lease when
      it has exactly one; with several it is refused and lists them (other agents in this terminal may
      be using them), so name yours. --all ends every lease this terminal holds or waits on.
  bctl fleet status [--json]                 Machines, who holds them, who is waiting
  bctl fleet resources [list] [--json]
  bctl fleet resources add <name> --kind <kind> [--capacity N]
  bctl fleet resources remove <name>

Allocation - what every machine's tman runs, and the holds BeagleTerm takes for agents:
  bctl fleet top [--json] [--watch]          Machines, their queues, and every allocation
  bctl fleet stats [--days N] [--json]       Builds, tests and CI per host per day (default 14 days):
      runs, cpu-hours, booked core-hours, median and p90 queue wait, utilisation of the cores, and
      whether the fleet is doing more work at the same or a lower wait (the trend)
  bctl fleet reserve --kind <kind> [--machine m] [--queue q] [--cores N] [--mem 2G] [--slots N]
                          [--reason r] [--wait [--timeout 10m]] [--json]
      Book capacity in a machine's tman for THIS terminal (default: this host). It ends on
      "bctl fleet unreserve", when this terminal exits, or when the user cancels it.
      --wait blocks until tman admits it; exit 124 when the timeout ran out first.
  bctl fleet unreserve [allocation-id]       End this terminal's reservations (or one)
  bctl fleet cancel <allocation-id> [--machine m]
      End an allocation this terminal (or its agent session) owns: a hold, a tman run, a lease.
  bctl fleet start-now <allocation-id> [--machine m] [--reason r] [--json]
      Start a waiting tman run of yours now, past the line and the bookings - for a false bottleneck
      (fleet top marks it: it fits the room the machine really has). tman still checks the real free
      memory and cores with its pressure guard; if they do not fit yet it keeps waiting and says on what.
  bctl fleet prio <allocation-id> <n> [--machine m] [--json]
  bctl fleet prio --project <repo> <n> [--json]
      Move a waiting run of yours up (n > 0) or down the line, -9..9 (each step is 5 minutes). --project
      moves every waiting run of the project on every machine, and its runs from now on where the hub
      keeps project priorities; an agent may only lower its own project
      (yield): never above what the project or any waiting run of it has now. Anything else is the user's.
  bctl fleet overuse reply <incident> --action killed|finishing|fixed-future|restarting|needs-user [--note text]
      Answer BeagleTerm's message that a run you started uses more than it booked (the incident id is in
      the message). needs-user puts it to the user now; any other answer stands the question down unless
      the machine is running out of memory. With no answer in 5 minutes while it harms other work, the user is asked.
  bctl fleet hook pre-agent|subagent-stop    Claude Code hooks (the beagleterm plugin's); they act
      only when BEAGLE_FLEET_SUBAGENTS=1 and never block the agent`

const (
	fleetHeartbeatTTL = 2 * time.Minute
	fleetHeartbeat    = 30 * time.Second
	fleetWaitSlice    = 25 * time.Second
	fleetDefaultWait  = 30 * time.Minute
	fleetDefaultHold  = 30 * time.Minute
	// fleetReleaseGrace is how long a release keeps asking a window that does not answer.
	fleetReleaseGrace = time.Minute
)

// fleetConn is the one call fleet makes; the tests fake it.
type fleetConn interface {
	Call(method string, params any) (json.RawMessage, error)
}

type fleetHolder struct {
	Host      string `json:"host"`
	ProcessID string `json:"processId"`
	Name      string `json:"name"`
}

type fleetLease struct {
	ID          string      `json:"id"`
	Target      string      `json:"target"`
	Resource    string      `json:"resource"`
	Kind        string      `json:"kind"`
	State       string      `json:"state"`
	Reason      string      `json:"reason"`
	Holder      fleetHolder `json:"holder"`
	RequestedAt int64       `json:"requestedAt"`
	GrantedAt   int64       `json:"grantedAt"`
	ExpiresAt   int64       `json:"expiresAt"`
	Position    int         `json:"position"`
	Mine        bool        `json:"mine"`
}

type fleetResource struct {
	Name     string   `json:"name"`
	Kind     string   `json:"kind"`
	Capacity int      `json:"capacity"`
	Held     []string `json:"held"`
}

type fleetStatus struct {
	Owner     string          `json:"owner"`
	Resources []fleetResource `json:"resources"`
	Leases    []fleetLease    `json:"leases"`
}

// fleetCLI is one fleet command once connected. The clock and the child are injectable for tests.
type fleetCLI struct {
	c         fleetConn
	out       io.Writer
	errOut    io.Writer
	now       func() time.Time
	runChild  func(argv []string, env []string) int
	heartbeat time.Duration
	// worked says whether this command's own process tree did anything since it was last asked, and whether that can be
	// told at all; nil where it cannot (treeActivity).
	worked func() (active, known bool)
	// Work the daemon has not been told of: a renewal that failed keeps it for the next.
	unsaid bool
	// sleep waits between attempts at a window that did not answer; nil means time.Sleep.
	sleep func(time.Duration)
}

// windowBlipReasons are refusals that say nothing about the lease, only that the window it lives with
// was out of reach for a moment: its computer slept, its connection to this host dropped, or it was busy
// past the relay budget. A wait that hits one keeps waiting (until --wait runs out) instead of failing
// the lease and leaving its place in the queue to expire.
var windowBlipReasons = map[string]bool{"no-window": true, "timeout": true, "window-gone": true, "unreachable": true}

// windowBlip reports whether err is a refusal from windowBlipReasons.
func windowBlip(err error) bool {
	var rpcErr *RPCError
	return errors.As(err, &rpcErr) && windowBlipReasons[rpcErr.Reason()]
}

func (f *fleetCLI) pause(d time.Duration) {
	if f.sleep != nil {
		f.sleep(d)
		return
	}
	time.Sleep(d)
}

// callThroughBlips calls method until it answers, it is refused for a reason that is not a window blip,
// or deadline passes. Only for calls that are safe to repeat (renew, release): a repeated fleet.lease
// could queue twice.
func (f *fleetCLI) callThroughBlips(method string, params map[string]any, deadline time.Time, what string) (json.RawMessage, error) {
	backoff := 2 * time.Second
	said := ""
	for {
		raw, err := f.c.Call(method, params)
		if err == nil || !windowBlip(err) {
			return raw, err
		}
		left := deadline.Sub(f.now())
		if left <= 0 {
			return nil, err
		}
		var rpcErr *RPCError
		errors.As(err, &rpcErr)
		if rpcErr.Reason() != said {
			fmt.Fprintf(f.errOut, "bctl: fleet: %s: %s; trying again until %s\n", what, rpcErr.Message, userFormats().clock(deadline, f.now()))
			said = rpcErr.Reason()
		}
		f.pause(min(backoff, left))
		backoff = min(backoff*2, 30*time.Second)
	}
}

func init() {
	declareTargets("fleet", map[string]int{"lease": 1, "renew": 1, "release": 1, "unreserve": 1, "cancel": 1,
		"overuse": 2}) // overuse reply <incident>
	declareTargetIDs("lease_id", "allocation_id") // left out, some tools act on all of the terminal's
}

func cmdFleet(args []string) {
	if len(args) == 0 || args[0] == "--help" || args[0] == "-h" || args[0] == "help" {
		io.WriteString(os.Stderr, fleetUsage+"\n")
		if len(args) == 0 {
			os.Exit(1)
		}
		return
	}
	if args[0] == "hook" {
		os.Exit(fleetHook(args[1:]))
	}
	// Always this terminal's own daemon: it is the one its token proves anything to.
	c, err := ConnectDaemon()
	if err != nil {
		fatal(err.Error())
	}
	rc := &redialConn{c: c, dial: ConnectDaemon}
	defer rc.Close()
	f := &fleetCLI{c: rc, out: os.Stdout, errOut: os.Stderr, now: time.Now, runChild: runFleetChild, heartbeat: fleetHeartbeat}
	os.Exit(f.run(args))
}

// redialConn is the daemon connection of a fleet command that may outlive it: a lease held for an hour
// renews every 30s over one socket, and when that socket broke (the daemon restarted, the relay dropped)
// every renew and the final release failed, so the lease expired under the running command or stayed
// held after it. A call that fails on the connection itself (not a refusal) dials again and is asked once
// more, except fleet.lease, whose request may already have queued: repeating it could queue twice.
type redialConn struct {
	mu   sync.Mutex
	c    *Client
	dial func() (*Client, error)
}

func (r *redialConn) Call(method string, params any) (json.RawMessage, error) {
	r.mu.Lock()
	defer r.mu.Unlock()
	raw, err := r.c.Call(method, params)
	var rpcErr *RPCError
	if err == nil || errors.As(err, &rpcErr) || method == "fleet.lease" {
		return raw, err
	}
	fresh, derr := r.dial()
	if derr != nil {
		return nil, fmt.Errorf("%w (and dialling the daemon again failed: %v)", err, derr)
	}
	r.c.Close()
	r.c = fresh
	return r.c.Call(method, params)
}

func (r *redialConn) Close() error {
	r.mu.Lock()
	defer r.mu.Unlock()
	return r.c.Close()
}

// runFleetChild runs argv attached to this terminal. Ctrl+C reaches the child (same process group);
// this process ignores it, so it is still here to release the lease when the child is gone.
//
// The child must never outlive the lease. A TERM or HUP aimed at this process (an agent's task being
// stopped, a closed terminal) used to kill it at once: the lease was never released, so it stayed held
// for its full TTL, while the child ran on holding nothing, and the table showed the machine free.
// Now the signal is passed to the child and this process waits for it, so the release below still
// runs. A SIGKILL cannot be caught, so on Linux the child is also told to end when this process dies
// (childEndsWithParent); the lease then expires on its TTL with nothing running under it.
func runFleetChild(argv []string, env []string) int {
	signal.Ignore(os.Interrupt)
	defer signal.Reset(os.Interrupt)
	cmd := exec.Command(argv[0], argv[1:]...)
	cmd.Stdin, cmd.Stdout, cmd.Stderr = os.Stdin, os.Stdout, os.Stderr
	cmd.Env = append(os.Environ(), env...)
	unlock := childEndsWithParent(cmd)
	defer unlock()
	ended := make(chan os.Signal, 2)
	signal.Notify(ended, endSignals...)
	defer signal.Stop(ended)
	if err := cmd.Start(); err != nil {
		fmt.Fprintf(os.Stderr, "bctl: fleet: %v\n", err)
		return 127
	}
	done := make(chan error, 1)
	go func() { done <- cmd.Wait() }()
	var got os.Signal
	for {
		select {
		case sig := <-ended:
			if got == nil {
				got = sig
			}
			_ = cmd.Process.Signal(sig)
		case err := <-done:
			if got != nil {
				return signalExitCode(got)
			}
			if err != nil {
				var exitErr *exec.ExitError
				if errors.As(err, &exitErr) {
					return exitErr.ExitCode()
				}
				fmt.Fprintf(os.Stderr, "bctl: fleet: %v\n", err)
				return 127
			}
			return 0
		}
	}
}

func (f *fleetCLI) fail(format string, a ...any) int {
	fmt.Fprintf(f.errOut, "bctl: fleet: "+format+"\n", a...)
	return 1
}

// failRPC words a daemon refusal; the daemon's message is already a sentence for a person.
func (f *fleetCLI) failRPC(what string, err error) int {
	var rpcErr *RPCError
	if errors.As(err, &rpcErr) {
		return f.fail("%s: %s", what, rpcErr.Message)
	}
	return f.fail("%s: %v", what, err)
}

func (f *fleetCLI) run(args []string) int {
	sub, rest := args[0], args[1:]
	switch sub {
	case "lease":
		return f.lease(rest)
	case "renew":
		return f.renew(rest)
	case "release":
		return f.release(rest)
	case "status":
		return f.status(rest)
	case "resources":
		return f.resources(rest)
	case "top":
		return f.top(rest)
	case "stats":
		return f.stats(rest)
	case "reserve":
		return f.reserve(rest)
	case "unreserve":
		return f.unreserve(rest)
	case "cancel":
		return f.cancel(rest)
	case "start-now":
		return f.startNow(rest)
	case "prio":
		return f.prio(rest)
	case "overuse":
		return f.overuse(rest)
	default:
		fmt.Fprintf(f.errOut, "bctl: fleet: unknown command %q\n%s\n", sub, fleetUsage)
		return 1
	}
}

func parseFleetDuration(s string, def time.Duration) (time.Duration, error) {
	if s == "" {
		return def, nil
	}
	d, err := time.ParseDuration(s)
	if err != nil || d < 0 {
		return 0, fmt.Errorf("not a duration: %q (use 30s, 10m, 2h)", s)
	}
	return d, nil
}

func leaseOf(raw json.RawMessage) (fleetLease, error) {
	var r struct {
		Lease fleetLease `json:"lease"`
	}
	if err := json.Unmarshal(raw, &r); err != nil || r.Lease.ID == "" {
		return fleetLease{}, fmt.Errorf("unexpected reply: %s", string(raw))
	}
	return r.Lease, nil
}

func (f *fleetCLI) lease(args []string) int {
	var cmd []string
	for i, a := range args {
		if a == "--" {
			cmd, args = args[i+1:], args[:i]
			break
		}
	}
	asJSON := hasFlag(args, "--json")
	args = dropFlag(args, "--json")
	reason, args := takeStringFlag(args, "--reason")
	waitS, args := takeStringFlag(args, "--wait")
	holdS, args := takeStringFlag(args, "--hold")
	if len(args) != 1 || strings.HasPrefix(args[0], "-") {
		io.WriteString(f.errOut, fleetUsage+"\n")
		return 1
	}
	target := args[0]
	wait, err := parseFleetDuration(waitS, fleetDefaultWait)
	if err != nil {
		return f.fail("%v", err)
	}
	hold, err := parseFleetDuration(holdS, fleetDefaultHold)
	if err != nil {
		return f.fail("%v", err)
	}

	// whileConnected: this command is the waiter, so its place in line ends shortly after its connection
	// does (killed, Ctrl+C) instead of keeping a queue position, and then the machine, for a whole TTL.
	params := map[string]any{"target": target, "ttlMs": fleetHeartbeatTTL.Milliseconds(), "whileConnected": true}
	if reason != "" {
		params["reason"] = reason
	}
	raw, err := f.c.Call("fleet.lease", params)
	if err != nil {
		return f.failRPC("lease "+target, err)
	}
	l, err := leaseOf(raw)
	if err != nil {
		return f.fail("%v", err)
	}

	// Wait our turn, renewing as we go: a waiter that stops asking loses its place by TTL.
	deadline := f.now().Add(wait)
	lastPos := -1
	for l.State != "held" {
		left := deadline.Sub(f.now())
		if left <= 0 {
			f.releaseQuietly(l.ID)
			fmt.Fprintf(f.errOut, "bctl: fleet: %s is still taken after %s; gave up the place in the queue\n", target, wait)
			return 124
		}
		if l.Position != lastPos {
			fmt.Fprintf(f.errOut, "bctl: fleet: waiting for %s (%s in line)\n", target, ordinal(l.Position))
			lastPos = l.Position
		}
		slice := min(left, fleetWaitSlice)
		raw, err = f.callThroughBlips("fleet.renew", map[string]any{"leaseId": l.ID, "ttlMs": fleetHeartbeatTTL.Milliseconds(), "waitMs": slice.Milliseconds(), "whileConnected": true},
			deadline, "waiting for "+target)
		if err != nil {
			return f.failRPC("waiting for "+target, err)
		}
		if l, err = leaseOf(raw); err != nil {
			return f.fail("%v", err)
		}
	}

	if len(cmd) == 0 {
		// Printing mode: the lease outlives this command, so give it the hold the user asked for.
		if raw, err = f.c.Call("fleet.renew", map[string]any{"leaseId": l.ID, "ttlMs": hold.Milliseconds()}); err == nil {
			if renewed, perr := leaseOf(raw); perr == nil {
				l = renewed
			}
		} else {
			fmt.Fprintf(f.errOut, "bctl: fleet: could not extend the lease to %s; it lasts %s unless renewed\n", hold, fleetHeartbeatTTL)
		}
		if asJSON {
			b, _ := json.Marshal(l)
			fmt.Fprintln(f.out, string(b))
		} else {
			fmt.Fprintln(f.out, l.Resource)
		}
		fmt.Fprintf(f.errOut, "bctl: fleet: %s is yours (lease %s) until %s.\n"+
			"  Renew before then: bctl fleet renew %s [--hold 30m]\n"+
			"  Release when done: bctl fleet release %s\n"+
			"  It also ends when this terminal exits.\n",
			l.Resource, l.ID, userFormats().clock(time.UnixMilli(l.ExpiresAt), f.now()), l.ID, l.ID)
		return 0
	}

	fmt.Fprintf(f.errOut, "bctl: fleet: %s is yours (lease %s); running %s\n", l.Resource, l.ID, cmd[0])
	if f.worked == nil {
		f.worked = (&treeActivity{root: "/proc", pid: os.Getpid()}).worked
	}
	stop := make(chan struct{})
	var wg sync.WaitGroup
	var mu sync.Mutex
	current := l
	wg.Add(1)
	go func() {
		defer wg.Done()
		t := time.NewTicker(f.heartbeat)
		defer t.Stop()
		for {
			select {
			case <-stop:
				return
			case <-t.C:
				mu.Lock()
				current = f.keepAlive(current)
				mu.Unlock()
			}
		}
	}()
	code := f.runChild(cmd, []string{"BEAGLE_FLEET_RESOURCE=" + l.Resource, "BEAGLE_FLEET_LEASE=" + l.ID})
	close(stop)
	wg.Wait()
	f.releaseQuietly(current.ID)
	return code
}

// keepAlive renews a held lease. A lease the table no longer knows (its daemon restarted, or it
// expired) is asked for again by its machine's name, so the command keeps the machine it is using
// when nobody else took it in between; it says so either way.
func (f *fleetCLI) keepAlive(l fleetLease) fleetLease {
	params := map[string]any{"leaseId": l.ID, "ttlMs": fleetHeartbeatTTL.Milliseconds(), "whileConnected": true}
	if f.worked != nil {
		if active, known := f.worked(); known {
			f.unsaid = f.unsaid || active
			params["active"] = f.unsaid
		}
	}
	_, err := f.c.Call("fleet.renew", params)
	if err == nil {
		f.unsaid = false
		return l
	}
	var rpcErr *RPCError
	if !errors.As(err, &rpcErr) || rpcErr.Reason() != "not-found" {
		fmt.Fprintf(f.errOut, "bctl: fleet: renewing %s failed (%v); trying again in %s\n", l.Resource, err, f.heartbeat)
		return l
	}
	raw, err := f.c.Call("fleet.lease", map[string]any{"target": l.Resource, "reason": l.Reason, "ttlMs": fleetHeartbeatTTL.Milliseconds(), "whileConnected": true})
	if err != nil {
		fmt.Fprintf(f.errOut, "bctl: fleet: the lease on %s was lost and could not be taken again: %v\n", l.Resource, err)
		return l
	}
	again, perr := leaseOf(raw)
	if perr != nil {
		return l
	}
	if again.State == "held" {
		fmt.Fprintf(f.errOut, "bctl: fleet: the lease on %s was lost (the lease table restarted?); it is held again as %s\n", l.Resource, again.ID)
	} else {
		fmt.Fprintf(f.errOut, "bctl: fleet: WARNING: the lease on %s was lost and someone else holds it now; waiting in line as %s\n", l.Resource, again.ID)
	}
	return again
}

func (f *fleetCLI) releaseQuietly(id string) {
	// A window blip at the end must not strand the machine for the lease's TTL: keep asking briefly.
	if _, err := f.callThroughBlips("fleet.release", map[string]any{"leaseId": id}, f.now().Add(fleetReleaseGrace), "releasing lease "+id); err != nil {
		var rpcErr *RPCError
		if errors.As(err, &rpcErr) && rpcErr.Reason() == "not-found" {
			return
		}
		fmt.Fprintf(f.errOut, "bctl: fleet: releasing lease %s failed (%v); it expires on its own\n", id, err)
	}
}

func ordinal(n int) string {
	switch {
	case n <= 0:
		return "next"
	case n%10 == 1 && n%100 != 11:
		return fmt.Sprintf("%dst", n)
	case n%10 == 2 && n%100 != 12:
		return fmt.Sprintf("%dnd", n)
	case n%10 == 3 && n%100 != 13:
		return fmt.Sprintf("%drd", n)
	}
	return fmt.Sprintf("%dth", n)
}

func (f *fleetCLI) myLeases() ([]fleetLease, error) {
	raw, err := f.c.Call("fleet.status", map[string]any{})
	if err != nil {
		return nil, err
	}
	var s fleetStatus
	if err := json.Unmarshal(raw, &s); err != nil {
		return nil, err
	}
	var mine []fleetLease
	for _, l := range s.Leases {
		if l.Mine {
			mine = append(mine, l)
		}
	}
	return mine, nil
}

func (f *fleetCLI) renew(args []string) int {
	holdS, args := takeStringFlag(args, "--hold")
	hold, err := parseFleetDuration(holdS, fleetDefaultHold)
	if err != nil {
		return f.fail("%v", err)
	}
	ids := args
	if len(ids) == 0 {
		mine, err := f.myLeases()
		if err != nil {
			return f.failRPC("status", err)
		}
		for _, l := range mine {
			ids = append(ids, l.ID)
		}
		if len(ids) == 0 {
			return f.fail("this terminal holds no lease")
		}
	}
	code := 0
	for _, id := range ids {
		raw, err := f.c.Call("fleet.renew", map[string]any{"leaseId": id, "ttlMs": hold.Milliseconds()})
		if err != nil {
			code = f.failRPC("renew "+id, err)
			continue
		}
		if l, err := leaseOf(raw); err == nil {
			fmt.Fprintf(f.out, "%s\t%s\t%s until %s\n", l.ID, l.Resource, l.State, userFormats().clock(time.UnixMilli(l.ExpiresAt), f.now()))
		}
	}
	return code
}

func (f *fleetCLI) release(args []string) int {
	// The daemon decides what a release with no id may end (only a sole lease); this passes what was asked.
	all := false
	var ids []string
	for _, a := range args {
		if a == "--all" {
			all = true
		} else {
			ids = append(ids, a)
		}
	}
	var params map[string]any
	switch {
	case all && len(ids) == 0:
		params = map[string]any{"all": true}
	case len(ids) == 0:
		params = map[string]any{"only": true}
	case len(ids) == 1 && !all:
		params = map[string]any{"leaseId": ids[0]}
	default:
		io.WriteString(f.errOut, fleetUsage+"\n")
		return 1
	}
	raw, err := f.c.Call("fleet.release", params)
	if err != nil {
		return f.failRPC("release", err)
	}
	var r struct {
		Released []fleetLease `json:"released"`
	}
	_ = json.Unmarshal(raw, &r)
	if len(r.Released) == 0 {
		fmt.Fprintln(f.errOut, "bctl: fleet: this terminal held no lease")
	}
	for _, l := range r.Released {
		fmt.Fprintf(f.out, "released %s (%s)\n", l.ID, firstNonEmpty(l.Resource, l.Target))
	}
	return 0
}

func firstNonEmpty(s ...string) string {
	for _, v := range s {
		if v != "" {
			return v
		}
	}
	return ""
}

func (f *fleetCLI) status(args []string) int {
	raw, err := f.c.Call("fleet.status", map[string]any{})
	if err != nil {
		return f.failRPC("status", err)
	}
	if hasFlag(args, "--json") {
		fmt.Fprintln(f.out, string(raw))
		return 0
	}
	var s fleetStatus
	if err := json.Unmarshal(raw, &s); err != nil {
		return f.fail("unexpected reply: %s", string(raw))
	}
	if len(s.Resources) == 0 {
		fmt.Fprintln(f.out, "No fleet resources. Add one: bctl fleet resources add <name> --kind <kind>")
		f.statusMachines()
		return 0
	}
	byID := map[string]fleetLease{}
	for _, l := range s.Leases {
		byID[l.ID] = l
	}
	now := f.now()
	fmt.Fprintf(f.out, "%-24s %-16s %s\n", "RESOURCE", "KIND", "HELD BY")
	for _, r := range s.Resources {
		holders := "free"
		if len(r.Held) > 0 {
			var parts []string
			for _, id := range r.Held {
				parts = append(parts, describeHolder(byID[id], now))
			}
			holders = strings.Join(parts, "; ")
		}
		fmt.Fprintf(f.out, "%-24s %-16s %s\n", r.Name, r.Kind, holders)
	}
	var queued []fleetLease
	for _, l := range s.Leases {
		if l.State == "queued" {
			queued = append(queued, l)
		}
	}
	sort.Slice(queued, func(i, j int) bool { return queued[i].Position < queued[j].Position })
	for _, l := range queued {
		fmt.Fprintf(f.out, "waiting #%d for %s: %s\n", l.Position, l.Target, describeHolder(l, now))
	}
	f.statusMachines()
	return 0
}

// statusMachines prints every fleet machine's free disk and the daemon's warnings, from the aggregating daemon's
// snapshot (fleet.allocation, as `fleet top` reads it). The level and the alert are the daemon's; a disk it could
// not read prints as unknown. When the snapshot cannot be had that is said: the leases above still stand.
func (f *fleetCLI) statusMachines() {
	raw, err := f.c.Call("fleet.allocation", map[string]any{})
	var s fleetSnapshot
	if err == nil {
		err = json.Unmarshal(raw, &s)
	}
	if err != nil {
		fmt.Fprintf(f.out, "\nMachines: could not be read (%v)\n", err)
		return
	}
	if len(s.Machines) == 0 {
		fmt.Fprintln(f.out, "\nMachines: the session server named none")
		return
	}
	fmt.Fprintf(f.out, "\n%-20s %-13s %s\n", "MACHINE", "STATE", "DISK FREE")
	now := f.now()
	for _, m := range s.Machines {
		disk := diskCell(m)
		if v, ok := worstVolume(m); ok && v.TotalMb > 0 {
			disk = fmt.Sprintf("%s free of %s on %s", mbText(v.FreeMb), mbText(v.TotalMb), v.Mount)
			if v.Level == "warning" || v.Level == "error" {
				disk += " [" + v.Level + "]"
			}
		}
		fmt.Fprintf(f.out, "%-20s %-13s %s\n", m.Name, stateCell(m, now), disk)
	}
	renderSilentMachines(f.out, s.Machines, now)
	renderStuckLeases(f.out, s.Allocations, now)
	renderMachineAlerts(f.out, s.Machines)
}

func describeHolder(l fleetLease, now time.Time) string {
	who := firstNonEmpty(l.Holder.Name, l.Holder.ProcessID)
	if l.Holder.Host != "" && l.Holder.Host != "local" {
		who += " @" + l.Holder.Host
	}
	if l.Mine {
		who += " (you)"
	}
	since := l.GrantedAt
	if since == 0 {
		since = l.RequestedAt
	}
	s := fmt.Sprintf("%s, %s", who, now.Sub(time.UnixMilli(since)).Round(time.Second))
	if l.Reason != "" {
		s += ": " + l.Reason
	}
	return s
}

func (f *fleetCLI) resources(args []string) int {
	asJSON := hasFlag(args, "--json")
	args = dropFlag(args, "--json")
	sub := "list"
	if len(args) > 0 {
		sub, args = args[0], args[1:]
	}
	var raw json.RawMessage
	var err error
	switch sub {
	case "list":
		raw, err = f.c.Call("fleet.resources", map[string]any{})
	case "add":
		kind, rest := takeStringFlag(args, "--kind")
		capacity, rest, cerr := takeIntFlag(rest, "--capacity")
		if cerr != nil {
			return f.fail("%v", cerr)
		}
		if len(rest) != 1 || kind == "" {
			return f.fail("usage: bctl fleet resources add <name> --kind <kind> [--capacity N]")
		}
		p := map[string]any{"name": rest[0], "kind": kind}
		if capacity != nil {
			p["capacity"] = *capacity
		}
		raw, err = f.c.Call("fleet.addResource", p)
	case "remove", "rm":
		if len(args) != 1 {
			return f.fail("usage: bctl fleet resources remove <name>")
		}
		raw, err = f.c.Call("fleet.removeResource", map[string]any{"name": args[0]})
	default:
		return f.fail("unknown resources command %q (list, add, remove)", sub)
	}
	if err != nil {
		return f.failRPC("resources "+sub, err)
	}
	if asJSON {
		fmt.Fprintln(f.out, string(raw))
		return 0
	}
	var r struct {
		Removed   *bool           `json:"removed"`
		Resources []fleetResource `json:"resources"`
	}
	_ = json.Unmarshal(raw, &r)
	if r.Removed != nil && !*r.Removed {
		fmt.Fprintf(f.errOut, "bctl: fleet: no resource named %s\n", args[0])
	}
	for _, res := range r.Resources {
		fmt.Fprintf(f.out, "%-24s %-16s capacity %d\n", res.Name, res.Kind, res.Capacity)
	}
	return 0
}

// fleetHook is `fleet hook <event>`: silent and connection-free unless opted in and inside a terminal.
func fleetHook(args []string) int {
	if len(args) != 1 || !fleetHooksEnabled() || os.Getenv("BEAGLE_PROCESS_TOKEN") == "" {
		return 0
	}
	c, err := ConnectDaemon()
	if err != nil {
		return 0
	}
	defer c.Close()
	f := &fleetCLI{c: c, out: os.Stdout, errOut: os.Stderr, now: time.Now, runChild: runFleetChild, heartbeat: fleetHeartbeat}
	return f.hook(args[0], os.Stdin)
}

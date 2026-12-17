package main

import (
	"bytes"
	"encoding/json"
	"strings"
	"sync"
	"testing"
	"time"
)

// fakeFleet answers fleet.* from a script: each method has a queue of replies (the last repeats),
// and a reply starting with "!" is an RPC error whose data.reason is the rest.
type fakeFleet struct {
	mu      sync.Mutex
	replies map[string][]string
	calls   []string
	params  []map[string]any
}

func (f *fakeFleet) Call(method string, params any) (json.RawMessage, error) {
	f.mu.Lock()
	defer f.mu.Unlock()
	f.calls = append(f.calls, method)
	raw, _ := json.Marshal(params)
	var p map[string]any
	_ = json.Unmarshal(raw, &p)
	f.params = append(f.params, p)
	q := f.replies[method]
	if len(q) == 0 {
		return json.RawMessage(`{}`), nil
	}
	r := q[0]
	if len(q) > 1 {
		f.replies[method] = q[1:]
	}
	if reason, ok := strings.CutPrefix(r, "!"); ok {
		data, _ := json.Marshal(map[string]string{"reason": reason})
		return nil, &RPCError{Code: -32602, Message: "refused: " + reason, Data: data}
	}
	return json.RawMessage(r), nil
}

func (f *fakeFleet) callsOf(method string) []map[string]any {
	f.mu.Lock()
	defer f.mu.Unlock()
	var out []map[string]any
	for i, m := range f.calls {
		if m == method {
			out = append(out, f.params[i])
		}
	}
	return out
}

func lease(id, state, resource string, pos int) string {
	return `{"lease":{"id":"` + id + `","target":"e2e-windows","resource":"` + resource + `","state":"` + state +
		`","position":` + itoa(pos) + `,"expiresAt":1764400000000,"holder":{"host":"local","processId":"p1"},"mine":true}}`
}

func newFleetCLI(f fleetConn) (*fleetCLI, *bytes.Buffer, *bytes.Buffer) {
	var out, errOut bytes.Buffer
	return &fleetCLI{c: f, out: &out, errOut: &errOut, now: time.Now, heartbeat: time.Hour,
		runChild: func([]string, []string) int { return 0 }}, &out, &errOut
}

func TestFleetLease_Free_PrintsTheMachine_AndExtendsItToTheHold(t *testing.T) {
	f := &fakeFleet{replies: map[string][]string{
		"fleet.lease": {lease("l1", "held", "basebox-win", 0)},
		"fleet.renew": {lease("l1", "held", "basebox-win", 0)},
	}}
	cli, out, errOut := newFleetCLI(f)
	if code := cli.run([]string{"lease", "e2e-windows", "--reason", "e2e run", "--hold", "45m"}); code != 0 {
		t.Fatalf("exit %d: %s", code, errOut)
	}
	if strings.TrimSpace(out.String()) != "basebox-win" {
		t.Fatalf("out %q", out)
	}
	req := f.callsOf("fleet.lease")[0]
	if req["target"] != "e2e-windows" || req["reason"] != "e2e run" || req["ttlMs"] != float64(120000) {
		t.Fatalf("lease params %v", req)
	}
	renew := f.callsOf("fleet.renew")[0]
	if renew["leaseId"] != "l1" || renew["ttlMs"] != float64(45*60*1000) {
		t.Fatalf("renew params %v", renew)
	}
	if !strings.Contains(errOut.String(), "beaglectl fleet renew l1") || !strings.Contains(errOut.String(), "beaglectl fleet release l1") {
		t.Fatalf("no renew/release guidance: %s", errOut)
	}
}

func TestFleetLease_Queued_WaitsByRenewing_ThenRunsTheCommand_AndReleases(t *testing.T) {
	f := &fakeFleet{replies: map[string][]string{
		"fleet.lease": {lease("l2", "queued", "", 2)},
		"fleet.renew": {lease("l2", "queued", "", 1), lease("l2", "held", "basebox2-win", 0)},
	}}
	cli, _, errOut := newFleetCLI(f)
	var gotArgv, gotEnv []string
	cli.runChild = func(argv, env []string) int { gotArgv, gotEnv = argv, env; return 3 }
	if code := cli.run([]string{"lease", "e2e-windows", "--", "pwsh", "-File", "run-e2e.ps1"}); code != 3 {
		t.Fatalf("exit %d (want the child's 3): %s", code, errOut)
	}
	renews := f.callsOf("fleet.renew")
	if len(renews) != 2 || renews[0]["waitMs"] == nil || renews[0]["leaseId"] != "l2" {
		t.Fatalf("renews %v", renews)
	}
	// The command is the waiter: its place in line is tied to its connection, so a killed command gives it up.
	if f.callsOf("fleet.lease")[0]["whileConnected"] != true || renews[0]["whileConnected"] != true {
		t.Fatalf("the wait is not tied to the connection: lease %v renew %v", f.callsOf("fleet.lease")[0], renews[0])
	}
	if strings.Join(gotArgv, " ") != "pwsh -File run-e2e.ps1" ||
		strings.Join(gotEnv, " ") != "BEAGLE_FLEET_RESOURCE=basebox2-win BEAGLE_FLEET_LEASE=l2" {
		t.Fatalf("child %v %v", gotArgv, gotEnv)
	}
	rel := f.callsOf("fleet.release")
	if len(rel) != 1 || rel[0]["leaseId"] != "l2" {
		t.Fatalf("release %v", rel)
	}
	if !strings.Contains(errOut.String(), "2nd in line") {
		t.Fatalf("no queue position: %s", errOut)
	}
}

func TestFleetLease_WaitRunsOut_GivesUpItsPlace_Exit124(t *testing.T) {
	f := &fakeFleet{replies: map[string][]string{"fleet.lease": {lease("l3", "queued", "", 1)}}}
	cli, _, errOut := newFleetCLI(f)
	if code := cli.run([]string{"lease", "basebox-win", "--wait", "0"}); code != 124 {
		t.Fatalf("exit %d: %s", code, errOut)
	}
	if rel := f.callsOf("fleet.release"); len(rel) != 1 || rel[0]["leaseId"] != "l3" {
		t.Fatalf("release %v", rel)
	}
	if len(f.callsOf("fleet.renew")) != 0 {
		t.Fatal("--wait 0 waited")
	}
}

func TestFleetLease_ARefusalIsTheDaemonsSentence(t *testing.T) {
	f := &fakeFleet{replies: map[string][]string{"fleet.lease": {"!no-identity"}}}
	cli, _, errOut := newFleetCLI(f)
	if code := cli.run([]string{"lease", "e2e-windows"}); code != 1 || !strings.Contains(errOut.String(), "refused: no-identity") {
		t.Fatalf("exit %d: %s", code, errOut)
	}
}

func TestFleetKeepAlive_ALostLease_IsTakenAgainByTheMachinesName(t *testing.T) {
	f := &fakeFleet{replies: map[string][]string{
		"fleet.renew": {"!not-found"},
		"fleet.lease": {lease("l9", "held", "basebox-win", 0)},
	}}
	cli, _, errOut := newFleetCLI(f)
	got := cli.keepAlive(fleetLease{ID: "l1", Resource: "basebox-win", State: "held"})
	if got.ID != "l9" || f.callsOf("fleet.lease")[0]["target"] != "basebox-win" {
		t.Fatalf("%+v %v", got, f.calls)
	}
	if !strings.Contains(errOut.String(), "held again as l9") {
		t.Fatalf("not said: %s", errOut)
	}
}

func TestFleetRelease_NoIdAsksForTheOnlyLease_AllNeedsTheFlag(t *testing.T) {
	f := &fakeFleet{replies: map[string][]string{"fleet.release": {`{"released":[{"id":"l1","resource":"basebox-win"}]}`}}}
	cli, out, _ := newFleetCLI(f)
	// No id: the daemon ends the terminal's lease only if it is the only one; this never says "all".
	if code := cli.run([]string{"release"}); code != 0 || f.params[0]["only"] != true || f.params[0]["all"] != nil {
		t.Fatalf("exit %d params %v", code, f.params)
	}
	if !strings.Contains(out.String(), "released l1 (basebox-win)") {
		t.Fatalf("out %q", out)
	}
	cli.run([]string{"release", "l7"})
	if f.params[1]["leaseId"] != "l7" || f.params[1]["all"] != nil || f.params[1]["only"] != nil {
		t.Fatalf("params %v", f.params[1])
	}
	cli.run([]string{"release", "--all"})
	if f.params[2]["all"] != true || f.params[2]["only"] != nil || f.params[2]["leaseId"] != nil {
		t.Fatalf("params %v", f.params[2])
	}
	if code := cli.run([]string{"release", "l7", "--all"}); code != 1 || len(f.params) != 3 {
		t.Fatalf("an id with --all must be refused locally: exit %d, %d calls", code, len(f.params))
	}
}

func TestFleetRelease_PrintsTheDaemonsRefusalAsIs(t *testing.T) {
	f := &fakeFleet{replies: map[string][]string{"fleet.release": {"!ambiguous"}}}
	cli, _, errOut := newFleetCLI(f)
	if code := cli.run([]string{"release"}); code == 0 {
		t.Fatal("a refused release must fail")
	}
	if !strings.Contains(errOut.String(), "refused: ambiguous") {
		t.Fatalf("the daemon's message is not printed: %q", errOut)
	}
}

func TestFleetReleaseTool_NoIdAsksForTheOnlyLease_AllIsExplicit(t *testing.T) {
	var mu sync.Mutex
	var seen []map[string]any
	sock := serveMany(t, func(req map[string]any) []string {
		params, _ := req["params"].(map[string]any)
		mu.Lock()
		seen = append(seen, params)
		mu.Unlock()
		return reply(req, `{"released":[]}`)
	})
	// One call per run: the server may handle the lines of one run concurrently.
	runMCP(t, sock, call(1, "fleet_release", `{}`))
	runMCP(t, sock, call(2, "fleet_release", `{"all":true}`))
	runMCP(t, sock, call(3, "fleet_release", `{"lease_id":"l4"}`))
	mu.Lock()
	defer mu.Unlock()
	if len(seen) != 3 {
		t.Fatalf("calls %v", seen)
	}
	if seen[0]["only"] != true || seen[0]["all"] != nil {
		t.Errorf("no lease_id must send only: %v", seen[0])
	}
	if seen[1]["all"] != true || seen[1]["only"] != nil {
		t.Errorf("all=true must send all: %v", seen[1])
	}
	if seen[2]["leaseId"] != "l4" || seen[2]["all"] != nil || seen[2]["only"] != nil {
		t.Errorf("lease_id must send just it: %v", seen[2])
	}
}

func TestFleetStatus_ShowsHoldersAndTheQueue(t *testing.T) {
	now := time.UnixMilli(1764400000000)
	f := &fakeFleet{replies: map[string][]string{"fleet.status": {`{"owner":"desk","resources":[
		{"name":"basebox-win","kind":"e2e-windows","capacity":1,"held":["l1"]},
		{"name":"basebox2-win","kind":"e2e-windows","capacity":1,"held":[]}],
		"leases":[{"id":"l1","state":"held","resource":"basebox-win","reason":"e2e","grantedAt":1764399940000,
		  "holder":{"host":"beagle@buildhost3:22","processId":"p4","name":"claude"}},
		 {"id":"l2","state":"queued","target":"basebox-win","position":1,"requestedAt":1764399990000,"mine":true,
		  "holder":{"host":"local","processId":"p5","name":"codex"}}]}`}}}
	cli, out, _ := newFleetCLI(f)
	cli.now = func() time.Time { return now }
	if code := cli.run([]string{"status"}); code != 0 {
		t.Fatal(code)
	}
	s := out.String()
	for _, want := range []string{"claude @beagle@buildhost3:22, 1m0s: e2e", "basebox2-win", "free", "waiting #1 for basebox-win: codex (you), 10s"} {
		if !strings.Contains(s, want) {
			t.Errorf("missing %q in:\n%s", want, s)
		}
	}
}

func TestFleetStatus_PrintsEveryMachinesFreeDisk_AndTheDaemonsWarning(t *testing.T) {
	f := &fakeFleet{replies: map[string][]string{
		"fleet.status":     {`{"owner":"desk","resources":[],"leases":[]}`},
		"fleet.allocation": {diskSnapshot},
	}}
	cli, out, _ := newFleetCLI(f)
	if code := cli.run([]string{"status"}); code != 0 {
		t.Fatal(code)
	}
	s := out.String()
	for _, want := range []string{
		"DISK FREE",
		"675 MB free of 467.9 GB on / [error]",
		"600.0 GB free of 1024.0 GB on /home",
		"error runner-a disk: / 675 MB free (0.1%)",
	} {
		if !strings.Contains(s, want) {
			t.Errorf("missing %q in:\n%s", want, s)
		}
	}
	for _, line := range strings.Split(s, "\n") {
		if strings.HasPrefix(line, "runner-win") && !strings.HasSuffix(strings.TrimSpace(line), "unknown") {
			t.Errorf("a disk the daemon could not read must read unknown: %q", line)
		}
	}
}

func TestFleetStatus_WithoutASnapshot_StillPrintsTheLeases(t *testing.T) {
	f := &fakeFleet{replies: map[string][]string{
		"fleet.status":     {`{"owner":"desk","resources":[{"name":"box","kind":"e2e","capacity":1,"held":[]}],"leases":[]}`},
		"fleet.allocation": {"!not-found"},
	}}
	cli, out, _ := newFleetCLI(f)
	if code := cli.run([]string{"status"}); code != 0 {
		t.Fatal(code)
	}
	if s := out.String(); !strings.Contains(s, "box") || strings.Contains(s, "DISK") {
		t.Errorf("unexpected:\n%s", s)
	}
}

func TestFleetResources_AddRemove(t *testing.T) {
	f := &fakeFleet{}
	cli, _, errOut := newFleetCLI(f)
	if code := cli.run([]string{"resources", "add", "mac-mini", "--kind", "e2e-macos", "--capacity", "2"}); code != 0 {
		t.Fatalf("exit %d: %s", code, errOut)
	}
	if p := f.params[0]; f.calls[0] != "fleet.addResource" || p["name"] != "mac-mini" || p["kind"] != "e2e-macos" || p["capacity"] != float64(2) {
		t.Fatalf("%v %v", f.calls, p)
	}
	if code := cli.run([]string{"resources", "add", "mac-mini"}); code != 1 {
		t.Fatal("add without --kind was sent")
	}
	cli.run([]string{"resources", "remove", "mac-mini"})
	if f.calls[len(f.calls)-1] != "fleet.removeResource" {
		t.Fatal(f.calls)
	}
}

func TestFleet_SendsTheCallerToken(t *testing.T) {
	for _, m := range []string{"fleet.lease", "fleet.renew", "fleet.release", "fleet.status"} {
		if !wantsCallerToken(m) {
			t.Errorf("%s does not carry the terminal's token", m)
		}
	}
}

func TestFleetMCP_LeaseWaitsThenHolds_OrHandsBackTheQueuedLease(t *testing.T) {
	f := &fakeFleet{replies: map[string][]string{
		"fleet.lease": {lease("l1", "queued", "", 1)},
		"fleet.renew": {lease("l1", "held", "basebox-win", 0)},
	}}
	out, err := mcpFleetLease(f, map[string]any{"target": "e2e-windows", "wait_seconds": float64(30), "hold_minutes": float64(10)}, time.Now)
	if err != nil || !strings.Contains(out, `"state":"held"`) || !strings.Contains(out, "is yours") {
		t.Fatalf("%s %v", out, err)
	}
	renews := f.callsOf("fleet.renew")
	if len(renews) != 2 || renews[1]["ttlMs"] != float64(10*60*1000) {
		t.Fatalf("renews %v", renews)
	}

	f = &fakeFleet{replies: map[string][]string{"fleet.renew": {lease("l1", "queued", "", 2)}}}
	out, err = mcpFleetLease(f, map[string]any{"lease_id": "l1", "wait_seconds": float64(0)}, time.Now)
	if err != nil || !strings.Contains(out, "Still queued (2nd in line)") || len(f.callsOf("fleet.lease")) != 0 {
		t.Fatalf("%s %v %v", out, err, f.calls)
	}
	if r := f.callsOf("fleet.renew"); len(r) != 1 || r[0]["waitMs"] != nil {
		t.Fatalf("wait 0 waited: %v", r)
	}
}

func TestFleetMCP_ToolsAreListed_AndNeverTakeAHost(t *testing.T) {
	names := map[string]bool{}
	for _, tool := range mcpTools() {
		names[tool.Name] = true
		if strings.HasPrefix(tool.Name, "fleet_") {
			if _, ok := tool.InputSchema["properties"].(map[string]any)["host"]; ok {
				t.Errorf("%s takes a host: a lease is held by this terminal, on its own daemon", tool.Name)
			}
		}
	}
	for _, n := range []string{"fleet_lease", "fleet_renew", "fleet_release", "fleet_status"} {
		if !names[n] {
			t.Errorf("%s not listed", n)
		}
	}
}

// The window the lease table lives with can drop out for a moment (its computer slept, the relay to this
// host reconnected). A queued lease used to fail outright on the first such answer and leave its place to
// expire; it now waits through it, and the queue position it had is kept.
func TestFleetLease_Queued_WaitsThroughAWindowBlip(t *testing.T) {
	f := &fakeFleet{replies: map[string][]string{
		"fleet.lease": {lease("l5", "queued", "", 1)},
		"fleet.renew": {"!no-window", "!timeout", lease("l5", "held", "basebox-win", 0)},
	}}
	cli, _, errOut := newFleetCLI(f)
	var slept []time.Duration
	cli.sleep = func(d time.Duration) { slept = append(slept, d) }
	if code := cli.run([]string{"lease", "e2e-windows", "--", "true"}); code != 0 {
		t.Fatalf("exit %d: %s", code, errOut)
	}
	if len(f.callsOf("fleet.renew")) != 3 || len(slept) != 2 || slept[1] <= slept[0] {
		t.Fatalf("renews %d, pauses %v", len(f.callsOf("fleet.renew")), slept)
	}
	if !strings.Contains(errOut.String(), "trying again until") {
		t.Fatalf("the wait through the blip was not said: %s", errOut)
	}
	if rel := f.callsOf("fleet.release"); len(rel) != 1 || rel[0]["leaseId"] != "l5" {
		t.Fatalf("release %v", rel)
	}
}

// A blip that outlasts --wait is still a failure: the wait is bounded by --wait, not extended by it.
func TestFleetLease_WindowGoneForTheWholeWait_Fails(t *testing.T) {
	f := &fakeFleet{replies: map[string][]string{
		"fleet.lease": {lease("l6", "queued", "", 1)},
		"fleet.renew": {"!no-window"},
	}}
	cli, _, errOut := newFleetCLI(f)
	now := time.UnixMilli(1764400000000)
	cli.now = func() time.Time { return now }
	cli.sleep = func(d time.Duration) { now = now.Add(d) }
	if code := cli.run([]string{"lease", "e2e-windows", "--wait", "1m"}); code == 0 {
		t.Fatalf("a window gone for the whole wait reported success: %s", errOut)
	}
}

// A refusal that is about the lease itself is not retried.
func TestFleetLease_ARealRefusalWhileWaiting_IsNotRetried(t *testing.T) {
	f := &fakeFleet{replies: map[string][]string{
		"fleet.lease": {lease("l7", "queued", "", 1)},
		"fleet.renew": {"!not-yours"},
	}}
	cli, _, errOut := newFleetCLI(f)
	cli.sleep = func(time.Duration) { t.Fatal("slept on a real refusal") }
	if code := cli.run([]string{"lease", "e2e-windows"}); code != 1 {
		t.Fatalf("exit %d: %s", code, errOut)
	}
	if n := len(f.callsOf("fleet.renew")); n != 1 {
		t.Fatalf("renewed %d times", n)
	}
}

// The release at the end asks again when the window blips, so the machine is not held for the TTL.
func TestFleetLease_ReleaseAsksAgainThroughABlip(t *testing.T) {
	f := &fakeFleet{replies: map[string][]string{
		"fleet.lease":   {lease("l8", "held", "basebox-win", 0)},
		"fleet.release": {"!window-gone", `{}`},
	}}
	cli, _, errOut := newFleetCLI(f)
	cli.sleep = func(time.Duration) {}
	if code := cli.run([]string{"lease", "e2e-windows", "--", "true"}); code != 0 {
		t.Fatalf("exit %d: %s", code, errOut)
	}
	if n := len(f.callsOf("fleet.release")); n != 2 {
		t.Fatalf("released %d times: %s", n, errOut)
	}
	if strings.Contains(errOut.String(), "expires on its own") {
		t.Fatalf("gave up on the release: %s", errOut)
	}
}

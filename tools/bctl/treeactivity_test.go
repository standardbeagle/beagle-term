package main

import (
	"bytes"
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

// fakeProc writes one process into a /proc-shaped directory.
func fakeProc(t *testing.T, root string, pid, ppid int, ticks, chars uint64) {
	t.Helper()
	dir := filepath.Join(root, fmt.Sprint(pid))
	if err := os.MkdirAll(dir, 0o755); err != nil {
		t.Fatal(err)
	}
	stat := fmt.Sprintf("%d (cmd) S %d 1 1 0 -1 0 0 0 0 0 %d 0 0 0 20 0 1 0 1 1 1 0\n", pid, ppid, ticks)
	if err := os.WriteFile(filepath.Join(dir, "stat"), []byte(stat), 0o644); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(dir, "io"), []byte(fmt.Sprintf("rchar: %d\nwchar: 0\n", chars)), 0o644); err != nil {
		t.Fatal(err)
	}
}

func TestTreeActivity_SeesCpuBytesAndProcesses_AndNotItself(t *testing.T) {
	root := t.TempDir()
	a := &treeActivity{root: root, pid: 10}
	if _, known := a.worked(); known {
		t.Fatal("known without a /proc")
	}
	look := func(what string, want bool) {
		t.Helper()
		if got, known := a.worked(); !known || got != want {
			t.Fatalf("%s: active=%v known=%v, want %v", what, got, known, want)
		}
	}
	fakeProc(t, root, 10, 1, 100, 100)
	fakeProc(t, root, 11, 10, 50, 5000)
	fakeProc(t, root, 12, 11, 0, 0)
	look("the first look", true)
	fakeProc(t, root, 10, 1, 900, 90000) // the renewing command itself
	fakeProc(t, root, 11, 10, 52, 5100)
	look("a process that only wakes now and then", false)
	fakeProc(t, root, 12, 11, 8, 0)
	look("cpu in a grandchild", true)
	fakeProc(t, root, 12, 11, 8, 4096)
	look("bytes", true)
	fakeProc(t, root, 13, 12, 0, 0)
	look("a new process", true)
	look("nothing", false)
}

func TestKeepAlive_SaysWhetherTheCommandWorked_AndKeepsWhatItCouldNotSay(t *testing.T) {
	f := &fakeFleet{replies: map[string][]string{"fleet.renew": {lease("l1", "held", "box-win", 0), lease("l1", "held", "box-win", 0)}}}
	cli, _, _ := newFleetCLI(f)
	active := true
	cli.worked = func() (bool, bool) { return active, true }
	l := fleetLease{ID: "l1", Resource: "box-win", State: "held"}

	cli.c = failingFleet{}
	cli.keepAlive(l)
	active = false
	cli.c = f
	cli.keepAlive(l)
	cli.keepAlive(l)
	renews := f.callsOf("fleet.renew")
	if len(renews) != 2 || renews[0]["active"] != true || renews[1]["active"] != false {
		t.Fatalf("renews %v", renews)
	}
	cli.worked = func() (bool, bool) { return false, false }
	cli.keepAlive(l)
	if _, said := f.callsOf("fleet.renew")[2]["active"]; said {
		t.Fatal("it claimed to know what it cannot measure")
	}
}

func TestStuckLeases_ArePrintedWithWhoWhatAndSince(t *testing.T) {
	now := time.Date(2026, 12, 24, 15, 0, 0, 0, time.UTC)
	var out bytes.Buffer
	renderStuckLeases(&out, []fleetAllocation{
		{ID: "l1", Machine: "box-win", Owner: &fleetOwnerView{Host: "hub", ProcessID: "p-1", Name: "agent a"},
			Stuck: &fleetStuck{Since: now.Add(-9 * time.Hour).UnixMilli(), Measured: true, Stage: "told", Incident: "sl-1", Waiting: 2}},
		{ID: "l2", Machine: "box2-win"},
	}, now)
	got := out.String()
	for _, want := range []string{"box-win: the lease held by agent a@hub looks stuck", "has done nothing since", "2 waiting", "its agent was told", "[sl-1]"} {
		if !strings.Contains(got, want) {
			t.Fatalf("no %q in %s", want, got)
		}
	}
	if strings.Contains(got, "box2-win") {
		t.Fatalf("a lease that is not stuck is named: %s", got)
	}
}

// failingFleet is a connection that is gone.
type failingFleet struct{}

func (failingFleet) Call(string, any) (json.RawMessage, error) {
	return nil, errors.New("connection lost")
}

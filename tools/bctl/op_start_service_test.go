package main

import "testing"

// A long-lived operation (a watcher, a feed, a local server) is declared by its starter, and the daemon books it as a
// tman service from that fact; a finite one sends nothing and keeps the booking tman measures.
func TestOpStartServiceSendsLongLived(t *testing.T) {
	o, err := parseStartArgs([]string{"--service", "--", "node", "watch.js"})
	if err != nil || !o.longLived {
		t.Fatalf("--service not read: %+v %v", o, err)
	}
	c := &scriptedCaller{results: map[string]string{"sm.connect": `{"sessionManagerId":"sm1"}`, "process.spawn": `{"processId":"p1"}`}}
	if _, _, err := startSpawn(c, spawnSpec{command: o.command, longLived: o.longLived}); err != nil {
		t.Fatal(err)
	}
	if p := lastSpawn(c); p["longLived"] != true {
		t.Fatalf("spawn %v", p)
	}

	c = &scriptedCaller{results: map[string]string{"sm.connect": `{"sessionManagerId":"sm1"}`, "process.spawn": `{"processId":"p2"}`}}
	if _, _, err := startSpawn(c, spawnSpec{command: []string{"make", "test"}}); err != nil {
		t.Fatal(err)
	}
	if _, sent := lastSpawn(c)["longLived"]; sent {
		t.Fatal("a finite operation must not be declared long-lived")
	}
}

// Nothing runs again by itself unless its starter asked: rerun is sent only when given, and beside once both go to
// the daemon, which lets once win.
func TestOpStartSendsRerunOnlyWhenAsked(t *testing.T) {
	for _, c := range []struct {
		name        string
		args        []string
		rerun, once bool
	}{
		{"neither", []string{"--", "make", "test"}, false, false},
		{"rerun", []string{"--rerun", "--", "make", "test"}, true, false},
		{"once", []string{"--once", "--", "make", "test"}, false, true},
		{"both", []string{"--rerun", "--once", "--", "make", "test"}, true, true},
		{"the command's own flag", []string{"--", "tool", "--rerun", "--once"}, false, false},
	} {
		t.Run(c.name, func(t *testing.T) {
			o, err := parseStartArgs(c.args)
			if err != nil || o.rerun != c.rerun || o.once != c.once {
				t.Fatalf("parsed %+v, %v", o, err)
			}
			f := &scriptedCaller{results: map[string]string{"sm.connect": `{"sessionManagerId":"sm1"}`, "process.spawn": `{"processId":"p1"}`}}
			if _, _, err := startSpawn(f, spawnSpec{command: o.command, rerun: o.rerun, once: o.once}); err != nil {
				t.Fatal(err)
			}
			p := lastSpawn(f)
			if _, sent := p["rerun"]; sent != c.rerun || (sent && p["rerun"] != true) {
				t.Errorf("rerun: %v", p)
			}
			if _, sent := p["once"]; sent != c.once || (sent && p["once"] != true) {
				t.Errorf("once: %v", p)
			}
		})
	}
}

func lastSpawn(c *scriptedCaller) map[string]any {
	var p map[string]any
	for _, call := range c.calls {
		if call.Method == "process.spawn" {
			p = call.Params
		}
	}
	return p
}

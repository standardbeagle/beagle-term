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

func lastSpawn(c *scriptedCaller) map[string]any {
	var p map[string]any
	for _, call := range c.calls {
		if call.Method == "process.spawn" {
			p = call.Params
		}
	}
	return p
}

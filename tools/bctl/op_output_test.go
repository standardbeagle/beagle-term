package main

import (
	"encoding/json"
	"reflect"
	"testing"
)

// What a command says of its output goes to the daemon as given, which decides; one that says nothing sends nothing.
func TestOpStartSendsWhatToKeepAndRemove(t *testing.T) {
	o, err := parseStartArgs([]string{"--keep", "out/*.html", "--keep=*.trx", "--remove", "cache", "--", "make", "--keep", "theirs"})
	if err != nil {
		t.Fatal(err)
	}
	c := &scriptedCaller{results: map[string]string{"sm.connect": `{"sessionManagerId":"sm1"}`, "process.spawn": `{"processId":"p1"}`}}
	if _, _, err := startSpawn(c, spawnSpec{command: o.command, keep: o.keep, remove: o.remove}); err != nil {
		t.Fatal(err)
	}
	p := lastSpawn(c)
	if !reflect.DeepEqual(p["keep"], []any{"out/*.html", "*.trx"}) || !reflect.DeepEqual(p["remove"], []any{"cache"}) {
		t.Fatalf("spawn %v", p)
	}
	if !reflect.DeepEqual(o.command, []string{"make", "--keep", "theirs"}) {
		t.Fatalf("command %v", o.command)
	}

	if _, _, err := startSpawn(c, spawnSpec{command: []string{"make"}}); err != nil {
		t.Fatal(err)
	}
	p = lastSpawn(c)
	if _, sent := p["keep"]; sent {
		t.Fatalf("keep sent unasked: %v", p)
	}
	if _, sent := p["remove"]; sent {
		t.Fatalf("remove sent unasked: %v", p)
	}
}

// An older server ignores the question and lists every operation: shown as "to repair", a running one could be cleared.
func TestUnrepairedIsToldFromAnOlderServersList(t *testing.T) {
	for answer, want := range map[string]bool{
		`{"unrepaired":true,"operations":[]}`:     true,
		`{"operations":[{"operationId":"op-1"}]}`: false,
		`{"unrepaired":false,"operations":[]}`:    false,
		`not json`:                                false,
	} {
		if got := listsUnrepaired(json.RawMessage(answer)); got != want {
			t.Errorf("%s: %v", answer, got)
		}
	}
}

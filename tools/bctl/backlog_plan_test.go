package main

import (
	"fmt"
	"strings"
	"testing"
	"time"
)

func TestBacklogPlan_SendsTheMoveAndShowsWhatItChanges(t *testing.T) {
	soon, later := time.Now().Add(2*time.Hour), time.Now().Add(3*time.Hour)
	c := &fakeCaller{answers: map[string][]string{"backlog.plan": {fmt.Sprintf(`{"items":[
	 {"id":"bl_r","project":"k","projectName":"web","title":"Runs","place":null,"ends":{"halfBy":%d,"mostBy":%d}},
	 {"id":"bl_a","project":"k","projectName":"web","title":"Up","place":1,"starts":{"halfBy":%d,"mostBy":%d},"ends":null,"unknown":"no-basis","effect":"earlier","was":{"place":2,"starts":null}},
	 {"id":"bl_p","project":"k","projectName":"web","title":"Held","place":null,"unknown":"paused"}],
	 "affectedElsewhere":2,"assumptions":["2 at once on this host"]}`, soon.UnixMilli(), later.UnixMilli(), soon.UnixMilli(), later.UnixMilli())}}}
	code, out, errOut := runBacklogTest(t, c, backlogTestEnv("", true, nil), "plan", "--project", "web", "--move", "bl_a", "--top", "--priority", "high")
	if code != 0 {
		t.Fatalf("exit %d: %s", code, errOut)
	}
	p := c.last("backlog.plan")
	move, _ := p["move"].(map[string]any)
	if p["project"] != "web" || move["id"] != "bl_a" || move["position"] != "top" || move["priority"] != "high" {
		t.Fatalf("params %v", p)
	}
	now := time.Now()
	for _, want := range []string{
		"ends half by " + clockText(time.UnixMilli(soon.UnixMilli()), now) + ", 8 in 10 by " + clockText(time.UnixMilli(later.UnixMilli()), now),
		"ends no basis yet", "earlier, was number 2", "paused", "also changes 2 in other projects", "2 at once on this host",
	} {
		if !strings.Contains(out, want) {
			t.Errorf("missing %q in\n%s", want, out)
		}
	}
}

func TestBacklogPlan_RefusesAMoveWithoutAPlaceOrAnItem(t *testing.T) {
	for _, args := range [][]string{{"--move", "bl_a"}, {"--top"}, {"--move", "bl_a", "--top", "--bottom"}, {"--move", "bl_a", "--priority", "low"}, {"bl_a"}} {
		c := &fakeCaller{}
		if code, _, errOut := runBacklogTest(t, c, backlogTestEnv("", true, nil), append([]string{"plan"}, args...)...); code != 1 || !strings.Contains(errOut, "usage") || len(c.calls) != 0 {
			t.Errorf("%v: exit %d, %q, %d calls", args, code, errOut, len(c.calls))
		}
	}
}

func TestBacklogMove_PrintsTheMoveThatUndoesIt(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"backlog.reorder": {
		`{"item":{"id":"bl_a"},"undo":{"id":"bl_a","beforeId":"bl_b"}}`,
		`{"item":{"id":"bl_a"},"undo":{"id":"bl_a","position":"bottom","priority":"low"}}`}}}
	for _, want := range []string{"undo: bctl backlog move bl_a --before bl_b\n", "undo: bctl backlog move bl_a --bottom --priority low\n"} {
		if code, out, errOut := runBacklogTest(t, c, backlogTestEnv("", true, nil), "move", "bl_a", "--top"); code != 0 || strings.TrimSpace(out) != "bl_a" || !strings.HasSuffix(errOut, want) {
			t.Errorf("exit %d out %q err %q", code, out, errOut)
		}
	}
}

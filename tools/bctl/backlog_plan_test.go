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
	 "affectedElsewhere":2,"usual":[{"project":"k","agent":"claude","scope":"project","runs":5,"halfSeconds":1800,"mostSeconds":5400,"waitedHalfSeconds":600}],"assumptions":["2 at once on this host"]}`, soon.UnixMilli(), later.UnixMilli(), soon.UnixMilli(), later.UnixMilli())}}}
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
		"web: 5 claude runs measured here: half took up to 30m, 8 in 10 up to 1h30m; half waited 10m or more for you",
	} {
		if !strings.Contains(out, want) {
			t.Errorf("missing %q in\n%s", want, out)
		}
	}
}

func TestBacklogPlan_RefusesAMoveWithoutAPlaceOrAnItem(t *testing.T) {
	for _, args := range [][]string{{"--move", "bl_a"}, {"--top"}, {"--move", "bl_a", "--top", "--bottom"}, {"--move", "bl_a", "--priority", "low"}, {"--move", "bl_a", "--rank", "5"}, {"--move", "bl_a", "--rank", "5", "--priority", "low"}, {"--move", "bl_a", "--top", "--from", "low:5"}, {"--move", "bl_a", "--rank", "x", "--priority", "low"}, {"bl_a"}} {
		c := &fakeCaller{}
		if code, _, errOut := runBacklogTest(t, c, backlogTestEnv("", true, nil), append([]string{"plan"}, args...)...); code != 1 || !strings.Contains(errOut, "usage") || len(c.calls) != 0 {
			t.Errorf("%v: exit %d, %q, %d calls", args, code, errOut, len(c.calls))
		}
	}
}

func TestBacklogMove_PrintsTheMoveThatUndoesIt(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"backlog.reorder": {
		`{"item":{"id":"bl_a","priority":"normal"},"undo":{"id":"bl_a","priority":"low","rank":2048.0009765625,"from":{"priority":"normal","rank":-512.5}}}`}}}
	env := backlogTestEnv("", true, nil)
	env.host = "devbox"
	code, out, errOut := runBacklogTest(t, c, env, "move", "bl_a", "--top")
	if code != 0 || strings.TrimSpace(out) != "bl_a" || !strings.HasSuffix(errOut, "undo: bctl backlog move bl_a --priority low --rank 2048.0009765625 --from normal:-512.5 --host devbox\n") {
		t.Errorf("exit %d out %q err %q", code, out, errOut)
	}
	if code, _, _ := runBacklogTest(t, c, env, "move", "bl_a", "--priority", "low", "--rank", "2048.0009765625", "--from", "normal:-512.5", "--order", "0a1b"); code != 0 {
		t.Fatalf("exit %d", code)
	}
	if p := c.last("backlog.reorder"); fmt.Sprint(p["rank"]) != "2048.0009765625" || p["priority"] != "low" || fmt.Sprint(p["from"]) != "map[priority:normal rank:-512.5]" || p["order"] != "0a1b" {
		t.Errorf("params %v", p)
	}
}

func TestBacklogMove_SaysWhenThePriorityWasIgnored(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"backlog.reorder": {`{"item":{"id":"bl_a","priority":"normal"}}`}}}
	if _, _, errOut := runBacklogTest(t, c, backlogTestEnv("", true, nil), "move", "bl_a", "--top", "--priority", "high"); !strings.Contains(errOut, "still normal") {
		t.Errorf("err %q", errOut)
	}
}

func TestPlanWithLocalTimes_NamesEveryTimeInWords(t *testing.T) {
	now := time.Now()
	raw := fmt.Sprintf(`{"at":%d,"items":[{"id":"a","ends":{"halfBy":%d,"mostBy":null}}]}`, now.UnixMilli(), now.UnixMilli())
	got := withLocalTimes([]byte(raw), now, "at", "halfBy", "mostBy")
	if want := clockText(now, now); !strings.Contains(got, `"atLocal":"`+want) || !strings.Contains(got, `"halfByLocal":"`+want) || strings.Contains(got, "mostByLocal") {
		t.Errorf("got %s", got)
	}
}

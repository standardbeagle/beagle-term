package main

import (
	"encoding/json"
	"strings"
	"testing"
	"time"
)

const goalsAnswer = `{"at":1,"store":"ok","goals":[
 {"goal":{"id":"goal_1","title":"Ship\u001b[31m it","state":"open","dueOn":"2026-12-01"},"pieces":[{"project":"a","piece":"branch:fix/login"}],"piecesTotal":3,"dueBy":5,"overdue":true},
 {"goal":{"id":"goal_2","title":"Tidy up","state":"done"},"pieces":[],"piecesTotal":0}],
 "suggestions":[{"id":"s","piece":"branch:x","title":"Faster start","from":{"processId":"%1","name":"helper"}}]}`

func TestProjectGoals_ListsThemWithTheirWork(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"project.goals": {goalsAnswer}}}
	code, out, errOut := runProjectTest(t, c, false, "goals", "web")
	if code != 0 {
		t.Fatalf("exit %d: %s", code, errOut)
	}
	if p := c.last("project.goals"); p["project"] != "web" {
		t.Errorf("asked %v", p)
	}
	for _, want := range []string{"that day is over, 3 pieces of work  (goal_1)", "  branch:fix/login\n  and 2 more", "Tidy up, done  (goal_2)", "Faster start for branch:x, from helper"} {
		if !strings.Contains(out, want) {
			t.Errorf("missing %q in\n%s", want, out)
		}
	}
	if strings.Contains(out, "\x1b") {
		t.Errorf("a title drives the terminal:\n%s", out)
	}
}

func TestProjectGoals_ThatCannotBeRead_AreNoEmptyList(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"project.goals": {`{"store":"unavailable","text":"This host cannot read its goals now","goals":[]}`}}}
	if code, out, errOut := runProjectTest(t, c, false, "goals"); code != 1 || out != "" || !strings.Contains(errOut, "cannot read its goals") {
		t.Errorf("exit %d, %q, %q", code, out, errOut)
	}
}

func TestProjectSuggestGoal_NamesAGoalOrATitle(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"goal.suggest": {`{"piece":"branch:x","title":"Ship it"}`}}}
	if code, out, errOut := runProjectTest(t, c, false, "suggest-goal", "Ship", "it", "--piece", "branch:x"); code != 0 || !strings.Contains(out, "Suggested Ship it for branch:x") {
		t.Fatalf("exit %d, %q, %q", code, out, errOut)
	}
	if p := c.last("goal.suggest"); p["title"] != "Ship it" || p["piece"] != "branch:x" || len(p) != 2 {
		t.Errorf("asked %v", p)
	}
	for _, args := range [][]string{{"suggest-goal"}, {"suggest-goal", "Ship it", "--goal", "goal_1"}, {"suggest-goal", "--due", "x"}} {
		if code, _, errOut := runProjectTest(t, &fakeCaller{}, false, args...); code != 1 || errOut == "" {
			t.Errorf("%v: exit %d, %q", args, code, errOut)
		}
	}
	if !wantsCallerToken("goal.suggest") {
		t.Error("a suggestion must carry the terminal's token")
	}
}

func TestAPieceLateByItsGoalsDay_NamesTheGoal(t *testing.T) {
	var late workLate
	if err := json.Unmarshal([]byte(`{"state":"late","by":"date","limitAt":3600000,"goal":"Ship\u001b[31m it"}`), &late); err != nil {
		t.Fatal(err)
	}
	if text := late.text(time.UnixMilli(2 * 3600000)); !strings.HasPrefix(text, "late for 1h0m, by the date of Ship") || strings.Contains(text, "\x1b") {
		t.Errorf("said %q", text)
	}
}

func TestGoals_AnAgentReadsAndSuggests_AndNothingMore(t *testing.T) {
	var found []string
	for _, tool := range mcpTools() {
		if strings.Contains(tool.Name, "goal") {
			found = append(found, tool.Name)
		}
	}
	if strings.Join(found, " ") != "project_goals project_goal_suggest" {
		t.Errorf("tools %v", found)
	}
}

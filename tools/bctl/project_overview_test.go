package main

import (
	"strings"
	"testing"
)

const overviewAnswer = `{"at":90000000,"reading":2,"projectsTotal":3,"attention":{"needsYouTotal":1,"forAgentsTotal":2},
 "projects":[
  {"key":"a","name":"web","github":{"state":"rate-limited","text":"GitHub's limit is used up","readAt":82800000},"tasks":{"state":"not-installed","text":"worktrack is not here"},
   "counts":{"needsYou":1,"forAgents":2,"running":1,"queued":0,"unattended":1,"pullRequests":4,"drafts":1,"issues":0,"tasks":null,"late":1,"atLeast":["piecesTotal"]},"piecesTotal":6,
   "next":{"pieceId":"branch:x","title":"Fix login","finish":{"state":"estimated","halfBy":93600000,"mostBy":97200000}},
   "pieces":[{"id":"1","title":"Ship\u001b[31m it","stage":{"at":"branch","state":"waits-for-user","done":[],"since":86400000}},
    {"id":"2","title":"Fix login","pullRequests":[{"number":12}],"stage":{"at":"checks","state":"checks-failed","done":[],"unattended":true},"late":{"state":"late","by":"usual","limitAt":82800000,"samples":9,"waitedMs":3600000}},
    {"id":"4","title":"Slow","stage":{"at":"checks","state":"stalled","done":[],"since":82800000}},
    {"id":"3","title":"Other","stage":{"at":"task","state":"brand-new","done":[]},"late":{"state":"late","by":"date","limitAt":86400000,"milestone":"1.0","ofThoseRead":true}}]},
  {"key":"b","name":"api","github":{},"tasks":{},"counts":{"needsYou":0,"forAgents":0,"running":0,"queued":0,"unattended":0,"pullRequests":null,"drafts":null,"issues":null,"tasks":null},"piecesTotal":0,"pieces":[]}]}`

func TestProjectOverview_SaysWhereEachProjectIs(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"project.overview": {overviewAnswer}}}
	code, out, errOut := runProjectTest(t, c, false, "overview")
	if code != 0 {
		t.Fatalf("exit %d: %s", code, errOut)
	}
	if p := c.last("project.overview"); len(p) != 0 {
		t.Errorf("asked %v", p)
	}
	for _, want := range []string{"1 thing needs you; 2 for an agent", "web: 1 waits for you, 1 under way, 1 late, 2 for an agent to pick up, 1 untouched for a day, 4 open pull requests (1 draft)\n",
		"GitHub: GitHub's limit is used up (shown as of 2h0m ago)", "Next: Fix login, half like it are merged by", "waits for you for 1h", "#12 Fix login",
		"checks failed, untouched for a day or more", "late for 2h0m, open longer than 8 in 10 of the last 9 merged here took (it waited for you for 1h0m or more)", "brand-new, late for 1h0m, by the date of 1.0 (of the issues that were read)", "nothing has moved for 2h", "and at least 2 more", "\napi\n", "GitHub: not read yet", "and 1 more projects", "2 projects are being read now"} {
		if !strings.Contains(out, want) {
			t.Errorf("missing %q in\n%s", want, out)
		}
	}
	for _, no := range []string{"\x1b", "worktrack is not here", "0 open", "nothing open", "out of date"} {
		if strings.Contains(out, no) {
			t.Errorf("%q should not be in\n%s", no, out)
		}
	}
}

func TestProjectOverview_SaysNothingOpen_OnlyWhereItLooked(t *testing.T) {
	for _, c := range []struct{ github, tasks, pullRequests, want, not string }{
		{`{"state":"ok","readAt":90000000}`, `{"state":"not-installed"}`, "0", "web: nothing open\n", "numbers"},
		{`{"state":"ok","readAt":90000000}`, `{"state":"no-workspace"}`, "0", "web: nothing open\n", "numbers"},
		{`{"state":"not-github","text":"This project has no GitHub repository"}`, `{"state":"no-workspace"}`, "null", "web: nothing open\n", "numbers"},
		{`{"state":"not-installed","text":"long"}`, `{"state":"not-installed"}`, "null", "web\n  no GitHub numbers: gh is not on this machine\n", "nothing open"},
		{`{"state":"not-signed-in","text":"gh has no working login"}`, `{"state":"no-workspace"}`, "null", "web\n  GitHub: gh has no working login\n", "nothing open"},
		{`{"state":"ok","readAt":90000000}`, `{"state":"not-connected","text":"long"}`, "0", "web\n  no task numbers: worktrack is not set up on this machine\n", "nothing open"},
		{`{}`, `{}`, "null", "GitHub: not read yet", "nothing open"},
	} {
		answer := `{"at":90000000,"projectsTotal":1,"projects":[{"name":"web","github":` + c.github + `,"tasks":` + c.tasks + `,"counts":{"pullRequests":` + c.pullRequests + `}}]}`
		_, out, _ := runProjectTest(t, &fakeCaller{answers: map[string][]string{"project.overview": {answer}}}, false, "overview")
		if !strings.Contains(out, c.want) || strings.Contains(out, c.not) {
			t.Errorf("github %s, tasks %s: said\n%s", c.github, c.tasks, out)
		}
	}
}

func TestProjectOverview_SaysAtLeast_AndWhatIsNextWithoutATime(t *testing.T) {
	answer := `{"at":90000000,"projectsTotal":1,"attention":{"forAgentsTotal":9,"forAgentsAtLeast":true,"terminalsNotPlaced":1,"projectsNotRead":2},"projects":[{"name":"web",
	 "github":{"state":"ok","readAt":90000000},"tasks":{"state":"ok","readAt":90000000},
	 "counts":{"forAgents":9,"running":1,"pullRequests":400,"tasks":2000,"atLeast":["forAgents","running","tasks"]},
	 "next":{"title":"Fix login","finish":{"state":"no-basis"}}}]}`
	_, out, _ := runProjectTest(t, &fakeCaller{answers: map[string][]string{"project.overview": {answer}}}, false, "overview")
	for _, want := range []string{"; at least 9 for an agent", "web: at least 1 under way, at least 9 for an agent to pick up, 400 open pull requests, at least 2000 open tasks\n",
		"Next: Fix login, in the merge queue\n", "1 terminal stands in a folder that does not answer", "\nThe pull requests of 2 projects are missing or out of date, so there may be more"} {
		if !strings.Contains(out, want) {
			t.Errorf("missing %q in\n%s", want, out)
		}
	}
}

func TestProjectOverview_SaysWhereNothingTellsWhatIsLate(t *testing.T) {
	said := func(late, missing string) string {
		answer := `{"at":90000000,"projectsTotal":1,"projects":[{"name":"web","github":{"state":"ok","readAt":90000000},"tasks":{"state":"no-workspace"},
		 "counts":{"running":2,"late":` + late + `},"pieces":[{"title":"Fix login","stage":{"state":"working"},"late":{"state":"no-basis","missing":"` + missing + `"}}]}]}`
		_, out, _ := runProjectTest(t, &fakeCaller{answers: map[string][]string{"project.overview": {answer}}}, false, "overview")
		return out
	}
	for _, c := range []struct{ late, missing, want, not string }{
		{"null", "too-few-merged", "No basis yet to say what is late\n", "began"},
		{"null", "merged-not-read", "No basis yet to say what is late\n", "began"},
		{"null", "start-unknown", "No basis yet to say what is late\n", "began"},
		{"0", "start-unknown", "being worked on, no basis to say whether it is late: when it began is not known\n", "No basis yet"},
		{"1", "start-not-read", "being worked on, whether it is late is being read\n", "asis"},
	} {
		if out := said(c.late, c.missing); !strings.Contains(out, c.want) || strings.Contains(out, c.not) {
			t.Errorf("late %s, %s: said\n%s", c.late, c.missing, out)
		}
	}
}

func TestProjectOverview_OfAHostWithoutProjects(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"project.overview": {`{"at":1,"reading":0,"projectsTotal":0,"projects":[]}`}}}
	if _, out, _ := runProjectTest(t, c, false, "overview", "--refresh"); out != "No projects on this host yet.\n" {
		t.Errorf("said %q", out)
	}
	if p := c.last("project.overview"); p["refresh"] != true {
		t.Errorf("asked %v", p)
	}
}

func TestProjectOverview_RefusesAProject_AndIsAnMCPTool(t *testing.T) {
	if code, _, errOut := runProjectTest(t, &fakeCaller{}, false, "overview", "web"); code != 1 || errOut == "" {
		t.Errorf("exit %d, %q", code, errOut)
	}
	for _, tool := range mcpTools() {
		if tool.Name == "project_overview" {
			return
		}
	}
	t.Fatal("bctl mcp does not list project_overview")
}

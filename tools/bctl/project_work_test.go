package main

import (
	"path/filepath"
	"strings"
	"testing"
)

const projectWorkOK = `{"at":1766500000000,"key":"origin:github.com/acme/web","name":"web","github":{"state":"ok","repo":"acme/web","url":"https://github.com/acme/web",
 "readAt":1766499700000,"checkedAt":1766499990000,"partial":false,"pullRequestsTotal":70,"issuesTotal":1,
 "pullRequests":[
  {"number":12,"title":"Fix \u001b]0;owned\u0007login","branch":"fix/login","draft":false,"createdAt":1766492800000,"mergeable":"conflicts","review":"required",
   "checks":{"state":"failed","failed":1,"running":2,"failedNames":["unit"]}},
  {"number":13,"title":"Faster start","branch":"feat/start","draft":true,"createdAt":1766499700000,"mergeable":"yes",
   "checks":{"state":"passed"},"mergeQueue":{"position":2,"state":"queued","since":1}}],
 "issues":[{"number":4,"title":"Slow on Windows","createdAt":1766400000000,"assignees":["ann"],"milestone":"1.0"}]},
 "pieces":[{"id":"branch:fix/login","title":"Fix login","branch":"fix/login","pullRequests":[{"number":12}],"issues":[{"number":4,"url":"https://github.com/acme/web/issues/4"},{"number":5,"url":"https://github.com/acme/api/issues/5"}],"issuesMore":true,"finish":{"state":"estimated","longer":31,"halfBy":1766507200000,"mostBy":1766510800000},
   "terminals":[{"processId":"%7","name":"fix the\u0007 login","agent":"claude","state":"working"},{"processId":"%8","state":"ready"}],"backlog":[{"state":"running"}],"tasks":[{"id":"01abc","title":"Passkeys"},{"id":"01gone"}]},
  {"id":"branch:old","title":"old\u0007","branch":"old","mergedBefore":{"number":9},"terminals":[{"processId":"%9","agent":"agy","state":"needs-input"}],
   "earlier":[{"processId":"%3","agent":"codex","now":"left","lastSeenAt":1766499000000},{"processId":"%2","agent":"claude","now":"ended","lastSeenAt":1766400000000}],"earlierTotal":4,"finish":{"state":"longer-than-usual"}}],
 "piecesTotal":3,"usual":{"samples":50,"halfMs":7200000,"mostMs":14400000},
 "tasks":{"state":"ok","readAt":1766499990000,"total":3,"more":true,"workspaces":["web"],"tasks":[
  {"id":"01abc","title":"Sign in \u001b[2Jwith a passkey","status":"doing","priority":"high","createdAt":1766492800000},
  {"id":"01abd","title":"Shorter names","status":"backlog","createdAt":1766492800000}]}}`

func TestProjectWork_DefaultsToTheWorkingDirectoryAndPrintsWhatHoldsEachPullRequest(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"project.work": {projectWorkOK}}}
	code, out, errOut := runProjectTest(t, c, false, "work")
	if code != 0 {
		t.Fatalf("exit %d: %s", code, errOut)
	}
	p := c.calls[0].params
	if p["project"] != absPath(filepath.FromSlash("/work/kw/src")) {
		t.Errorf("project = %v", p["project"])
	}
	if _, sent := p["refresh"]; sent {
		t.Error("refresh sent without --refresh")
	}
	for _, want := range []string{
		"GitHub   acme/web", "Checks   as of 5m ago", "Open pull requests (70, the 2 changed last)", "#12", "2h0m",
		"1 check failed (unit), conflicts, review needed", "draft, 2 in the merge queue, checks passed",
		"Open issues (1)", "Slow on Windows", "ann", "1.0",
		"Work (3, the first 2)", `claude "fix the login" working (%7), shell ready (%8), started by the backlog, PR #12, closes #4, closes acme/api#5, closes more issues, task "Passkeys", task 01gone, half like it are merged by ` + "16:26, 8 in 10 by 17:26 (going by the 31 that took longer than it has)",
		"Of the last 50 merged here, half took up to 2h0m from start to merge and 8 in 10 up to 4h0m",
		"agy needs an answer (%9), codex was on it until 14:10 and runs without this branch now (and 3 before), PR #9 from this branch name was merged, open longer than nearly all merged here",
		"Open tasks in worktrack (more than 3, the first 2)", "doing", "high", "with a passkey", "01abc",
	} {
		if !strings.Contains(out, want) {
			t.Errorf("output lacks %q:\n%s", want, out)
		}
	}
	if strings.ContainsAny(out, "\x1b\x07") {
		t.Errorf("a title's control characters reached the terminal: %q", out)
	}
}

func TestProjectWork_NamesFoldersKeysAndRefresh(t *testing.T) {
	for arg, want := range map[string]string{
		"web": "web", "origin:github.com/acme/web": "origin:github.com/acme/web", ".": absPath("."), "../other": absPath("../other"),
	} {
		c := &fakeCaller{answers: map[string][]string{"project.work": {projectWorkOK}}}
		code, out, _ := runProjectTest(t, c, true, "work", arg, "--refresh")
		if code != 0 || c.calls[0].params["project"] != want || c.calls[0].params["refresh"] != true {
			t.Errorf("%s: %d %v", arg, code, c.calls[0].params)
		}
		if !strings.HasPrefix(out, `{"at"`) {
			t.Errorf("--json prints the daemon's reply as is, got %q", out)
		}
	}
}

func TestProjectWork_SaysWhenNothingMeasuresFinishTimes(t *testing.T) {
	reply := strings.Replace(projectWorkOK, `"usual":{"samples":50,"halfMs":7200000,"mostMs":14400000},`, "", 1)
	c := &fakeCaller{answers: map[string][]string{"project.work": {reply}}}
	_, out, _ := runProjectTest(t, c, false, "work", "web")
	if !strings.Contains(out, "No basis yet for finish times") || strings.Contains(out, "merged here, half took") {
		t.Error(out)
	}
}

func TestProjectWork_DoesNotCallItTooFewWhereTheMergedOnesWereNotRead(t *testing.T) {
	reply := `{"at":90000000,"name":"web","github":{"state":"not-signed-in","text":"Sign in with gh"},"tasks":{"state":"no-workspace"},"piecesTotal":1,
	 "pieces":[{"title":"Fix login","branch":"fix/login","late":{"state":"no-basis","missing":"merged-not-read"}}]}`
	_, out, _ := runProjectTest(t, &fakeCaller{answers: map[string][]string{"project.work": {reply}}}, false, "work", "web")
	if !strings.Contains(out, "what was merged here is not known\n") || strings.Contains(out, "too few") || strings.Contains(out, "began") {
		t.Error(out)
	}
}

func TestProjectWork_SaysWhyThereAreNoTasks(t *testing.T) {
	reply := func(tasks string) string {
		return `{"at":1766500000000,"name":"web","github":{"state":"not-github","text":"This project has no GitHub repository"}` + tasks + `}`
	}
	for _, c := range []struct{ tasks, want, lacks string }{
		{``, "no GitHub", "asks"},
		{`,"tasks":{"state":"not-installed","text":"Worktrack is not on this machine"}`, "Tasks: Worktrack is not on this machine", "Open tasks"},
		{`,"tasks":{"state":"not-connected","text":"Worktrack is not connected"}`, "Tasks: Worktrack is not connected", "Open tasks"},
		{`,"tasks":{"state":"ok","readAt":1766499990000}`, "Open tasks in worktrack (0)", "from"},
		{`,"tasks":{"state":"error","text":"Could not be read","readAt":1766499400000,"total":1,"tasks":[{"id":"1","title":"Old one","status":"todo"}]}`,
			"What follows is from 10m ago\nOpen tasks in worktrack (1)", "more than"},
	} {
		_, out, _ := runProjectTest(t, &fakeCaller{answers: map[string][]string{"project.work": {reply(c.tasks)}}}, false, "work", "web")
		if !strings.Contains(out, c.want) || strings.Contains(out, c.lacks) {
			t.Errorf("%s: %q", c.tasks, out)
		}
	}
}

func TestProjectWork_SaysWhyThereIsNothingOrThatItIsOld(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"project.work": {
		`{"at":1766500000000,"name":"web","github":{"state":"not-signed-in","text":"Run: gh auth login","repo":"acme/web"}}`,
		`{"at":1766500000000,"name":"web","github":{"state":"error","text":"github.com could not be read just now","repo":"acme/web","readAt":1766499400000,"checkedAt":1766499940000,
		  "pullRequestsTotal":1,"pullRequests":[{"number":9,"title":"Old one","createdAt":1766499400000,"checks":{"state":"none"}}]}}`,
		`ERR:No such project on this host|{"reason":"not-found"}`,
		`ERR:Several projects have that name|{"reason":"ambiguous","candidates":[{"key":"origin:github.com/acme/web","name":"web"},{"key":"repo:/w/web","name":"web"}]}`,
	}}}
	_, out, _ := runProjectTest(t, c, false, "work", "web")
	if !strings.Contains(out, "gh auth login") || strings.Contains(out, "Open pull requests") {
		t.Errorf("never read: %q", out)
	}
	_, out, _ = runProjectTest(t, c, false, "work", "web")
	if !strings.Contains(out, "could not be read") || !strings.Contains(out, "from 10m ago") || !strings.Contains(out, "Old one") {
		t.Errorf("old lists: %q", out)
	}
	code, _, errOut := runProjectTest(t, c, false, "work", "nope")
	if code != exitNotFound || !strings.Contains(errOut, "No such project on this host: nope") {
		t.Errorf("not found: %d %q", code, errOut)
	}
	code, _, errOut = runProjectTest(t, c, false, "work", "web")
	if code != 1 || !strings.Contains(errOut, "web (origin:github.com/acme/web), web (repo:/w/web)") {
		t.Errorf("ambiguous: %d %q", code, errOut)
	}
	if code, _, errOut = runProjectTest(t, c, false, "work", "--al"); code != 1 || !strings.Contains(errOut, "unexpected") {
		t.Errorf("unknown flag: %d %q", code, errOut)
	}
}

func TestProjectWorkMCPToolIsListedAndRequiresAProject(t *testing.T) {
	for _, tool := range mcpTools() {
		if tool.Name != "project_work" {
			continue
		}
		if _, err := tool.handler(nil, map[string]any{}); err == nil {
			t.Error("project_work ran with no project")
		}
		return
	}
	t.Fatal("bctl mcp does not list project_work")
}

func TestProjectWork_SaysWhichPullRequestsWereReadBefore(t *testing.T) {
	reply := strings.Replace(projectWorkOK, `"number":12,`, `"number":12,"readAt":1000,`, 1)
	if reply == projectWorkOK {
		t.Fatal("the reply has no pull request 12")
	}
	c := &fakeCaller{answers: map[string][]string{"project.work": {reply}}}
	_, out, _ := runProjectTest(t, c, false, "work", "web")
	if strings.Count(out, ", read ") != 1 || !strings.Contains(out, "those that say when they were read only 10 minutes after that") {
		t.Errorf("one pull request is older than the others:\n%s", out)
	}
}

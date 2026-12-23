package main

import (
	"path/filepath"
	"strings"
	"testing"
)

const projectWorkOK = `{"at":1766500000000,"key":"origin:github.com/acme/web","name":"web","github":{"state":"ok","repo":"acme/web",
 "readAt":1766499700000,"checkedAt":1766499990000,"partial":false,"pullRequestsTotal":70,"issuesTotal":1,
 "pullRequests":[
  {"number":12,"title":"Fix \u001b]0;owned\u0007login","branch":"fix/login","draft":false,"createdAt":1766492800000,"mergeable":"conflicts","review":"required",
   "checks":{"state":"failed","failed":1,"running":2,"failedNames":["unit"]}},
  {"number":13,"title":"Faster start","branch":"feat/start","draft":true,"createdAt":1766499700000,"mergeable":"yes",
   "checks":{"state":"passed"},"mergeQueue":{"position":2,"state":"queued","since":1}}],
 "issues":[{"number":4,"title":"Slow on Windows","createdAt":1766400000000,"assignees":["ann"],"milestone":"1.0"}]}}`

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

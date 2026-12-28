package main

import (
	"strings"
	"testing"
)

const attentionAnswer = `{"at":7200000,"needsYouTotal":4,"forAgentsTotal":2,"projectsNotRead":2,
 "needsYou":[{"kind":"question","title":"Ship it\u001b[31m now?","since":3600000,"project":"web","owner":{"processId":"%1","name":"claude"}},
  {"kind":"waiting","title":"Pick a plan","since":7000000,"guess":true,"owner":{"processId":"%2","name":"codex"}},
  {"kind":"question","title":"Keep it?","since":7100000,"project":"web","itemId":"b1"}],
 "forAgents":[{"kind":"checks-failed","title":"Fix login","since":0,"project":"web","number":12,"readAt":1},
  {"kind":"brand-new","title":"x","since":7000000,"project":"web"}]}`

func TestProjectAttention_SaysWhatWaitsForWhom(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"project.attention": {attentionAnswer}}}
	code, out, errOut := runProjectTest(t, c, false, "attention")
	if code != 0 {
		t.Fatalf("exit %d: %s", code, errOut)
	}
	if p := c.last("project.attention"); len(p) != 0 {
		t.Errorf("asked %v; without a project it asks about the whole host", p)
	}
	for _, want := range []string{"Needs you (4)", "plan of backlog item b1", "question", "1h", "claude (%1)", "waits for you (a guess)", "no project", "and 1 more",
		"An agent should pick this up (2)", "#12 Fix login", "checks failed, as of ", "no owner yet", "brand-new", "2 projects are missing or out of date"} {
		if !strings.Contains(out, want) {
			t.Errorf("missing %q in\n%s", want, out)
		}
	}
	if strings.Contains(out, "\x1b") {
		t.Error("a title's control characters reached the terminal")
	}
}

func TestProjectAttention_ZeroIsSaidAsZero(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"project.attention": {`{"at":1,"name":"web","needsYou":[],"forAgents":[],"projectsNotRead":1}`}}}
	_, out, _ := runProjectTest(t, c, false, "attention", "web", "--refresh")
	if p := c.last("project.attention"); p["project"] != "web" || p["refresh"] != true {
		t.Errorf("asked %v", p)
	}
	for _, want := range []string{"Nothing needs you.", "Nothing waits for an agent.", "web could not be read"} {
		if !strings.Contains(out, want) {
			t.Errorf("missing %q in\n%s", want, out)
		}
	}
}

func TestProjectAttention_RefusesWhatItCannotDo(t *testing.T) {
	c := &fakeCaller{}
	for _, args := range [][]string{{"attention", "a", "b"}, {"attention", "--nope"}, {"attention", "--refresh"}} {
		if code, _, errOut := runProjectTest(t, c, false, args...); code != 1 || errOut == "" {
			t.Errorf("%v: exit %d, %q", args, code, errOut)
		}
	}
	for _, tool := range mcpTools() {
		if tool.Name == "project_attention" {
			if _, err := tool.handler(nil, map[string]any{"refresh": true}); err == nil {
				t.Error("project_attention refreshed no project in particular")
			}
			return
		}
	}
	t.Fatal("bctl mcp does not list project_attention")
}

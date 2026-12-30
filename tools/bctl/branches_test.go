package main

import (
	"bytes"
	"encoding/json"
	"strings"
	"testing"
)

const branchListJSON = `{"project":"p","at":1,"branches":[` +
	`{"name":"bl/one","tip":"0123456789abcdef","standing":"leftover","commits":2,"uncommitted":1,"changedAt":1,"target":"trial","by":"Fix login","worktree":"/work/one","requestTold":true,"request":{"number":7,"state":"closed"}},` +
	`{"name":"two","tip":"fedcba9876543210","standing":"untold","commits":null,"uncommitted":null,"requestTold":false,"request":null}],` +
	`"dropped":[{"branch":"bl/old","reason":"main has it","by":"the user","at":1}]}`

func runBranchesTest(c *fakeCaller, args ...string) (int, string, string) {
	var out, errOut bytes.Buffer
	code := runBranches(c, args, func() (string, error) { return "/work/proj", nil }, &out, &errOut)
	return code, out.String(), errOut.String()
}

func TestBranchesSendWhatTheyAreAsked(t *testing.T) {
	for _, tc := range []struct {
		args   []string
		method string
		want   string
	}{
		{nil, "backlog.branches", `{"project":"/work/proj"}`},
		{[]string{"list", "--project", "web"}, "backlog.branches", `{"project":"web"}`},
		{[]string{"merge", "two"}, "backlog.mergeBranch", `{"branch":"two","project":"/work/proj"}`},
		{[]string{"drop", "bl/one", "--reason", "main has it"}, "backlog.dropBranch", `{"branch":"bl/one","project":"/work/proj","reason":"main has it","tip":"0123456789abcdef"}`},
		{[]string{"drop", "bl/one", "--reason", "x", "--tip", "0123456"}, "backlog.dropBranch", `{"branch":"bl/one","project":"/work/proj","reason":"x","tip":"0123456"}`},
	} {
		c := &fakeCaller{answers: map[string][]string{"backlog.branches": {branchListJSON}, "backlog.mergeBranch": {`{"item":{"id":"bl_a"},"already":true}`},
			"backlog.dropBranch": {`{"drop":{},"later":true}`}}}
		code, _, errOut := runBranchesTest(c, tc.args...)
		got, _ := json.Marshal(c.last(tc.method))
		if code != 0 || string(got) != tc.want {
			t.Errorf("%v: exit %d %q sent %s, want %s", tc.args, code, errOut, got, tc.want)
		}
	}
}

func TestBranchesRefuseBadUsageUnsent(t *testing.T) {
	for _, args := range [][]string{{"merge"}, {"drop", "a"}, {"drop", "a", "--reason", " "}, {"merge", "a", "b"}, {"list", "a"}, {"list", "--reason", "x"}, {"merge", "a", "--project"}, {"prune"}} {
		c := &fakeCaller{}
		if code, _, _ := runBranchesTest(c, args...); code != 2 || len(c.calls) != 0 {
			t.Errorf("%v: exit %d calls %v", args, code, c.calls)
		}
	}
}

func TestBranchesDropNamesABranchThatIsThere(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"backlog.branches": {branchListJSON}}}
	code, _, errOut := runBranchesTest(c, "drop", "gone", "--reason", "x")
	if code != 1 || !strings.Contains(errOut, "gone") || c.last("backlog.dropBranch") != nil {
		t.Errorf("exit %d %q calls %v", code, errOut, c.calls)
	}
}

func TestBranchesListSaysWhatIsLeftAndWhatCouldNotBeRead(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"backlog.branches": {branchListJSON}}}
	code, out, _ := runBranchesTest(c)
	for _, want := range []string{"bl/one  left over\n    2 commits, 1 file not committed, not on trial, #7 closed\n    last changed ", " by Fix login in /work/one\n",
		"two  could not be read\n    its pull request could not be read\n", "bl/old  dropped ", " by the user: main has it\n"} {
		if code != 0 || !strings.Contains(out, want) {
			t.Errorf("exit %d, no %q in %q", code, want, out)
		}
	}
	c = &fakeCaller{answers: map[string][]string{"backlog.branches": {`{"problem":"origin did not answer","branches":[]}`}}}
	if _, out, _ = runBranchesTest(c); strings.Contains(out, "is merged") || !strings.Contains(out, "origin did not answer") {
		t.Errorf("a list that could not be read says %q", out)
	}
}

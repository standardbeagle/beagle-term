package main

import (
	"bytes"
	"encoding/json"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

const lifetimeJSON = `{"path":"/work/wt/fix","exists":true,"record":{"owner":{"kind":"backlog-item","id":"bl_1"},"end":{"kind":"merged","at":null,"why":null},` +
	`"made":"2026-12-31T10:00:00Z","needs":[],"with":[{"kind":"branch","name":"bl/fix"}]},"neededBy":[{"kind":"terminal","name":"t1"}]}`

func runWorktreeTest(c caller, away bool, wd string, args ...string) (int, string, string) {
	var out, errOut bytes.Buffer
	code := runWorktree(c, away, args, func() (string, error) { return wd, nil }, &out, &errOut)
	return code, out.String(), errOut.String()
}

func TestWorktreeShowSaysWhoseItIsWhatEndsItAndWhatNeedsIt(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"lifetime.show": {lifetimeJSON}}}
	code, out, errOut := runWorktreeTest(c, true, "", "show", "/work/wt/fix")
	if code != 0 || c.last("lifetime.show")["path"] != "/work/wt/fix" {
		t.Fatalf("exit %d %q, calls %v", code, errOut, c.calls)
	}
	for _, want := range []string{"the backlog item bl_1", "when its work is merged", "branch bl/fix", "Needed by  terminal t1"} {
		if !strings.Contains(out, want) {
			t.Errorf("%q is not in\n%s", want, out)
		}
	}
	if code, out, _ := runWorktreeTest(c, true, "", "show", "/work/wt/fix", "--json"); code != 0 || strings.TrimSpace(out) != lifetimeJSON {
		t.Errorf("--json: exit %d %s", code, out)
	}
}

func TestWorktreeShowWithoutARecordSaysSo(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"lifetime.show": {`{"path":"/w","exists":false,"record":null,"neededBy":[]}`}}}
	code, out, _ := runWorktreeTest(c, true, "", "show", "/w")
	if code != 0 || !strings.Contains(out, "No record") || !strings.Contains(out, "not there") {
		t.Errorf("exit %d\n%s", code, out)
	}
}

func TestWorktreeShowTakesTheWorktreeYouAreIn(t *testing.T) {
	_, clone := newClone(t, "app")
	sub := filepath.Join(clone, "deep")
	if err := os.Mkdir(sub, 0o755); err != nil {
		t.Fatal(err)
	}
	c := &fakeCaller{answers: map[string][]string{"lifetime.show": {lifetimeJSON}}}
	if code, _, errOut := runWorktreeTest(c, false, sub, "show"); code != 0 {
		t.Fatalf("exit %d %s", code, errOut)
	}
	if got, want := c.last("lifetime.show")["path"], filepath.Clean(gitT(t, clone, "rev-parse", "--show-toplevel")); got != want {
		t.Errorf("asked for %v, want %s", got, want)
	}
}

func TestWorktreeRefusesBadUsageUnsent(t *testing.T) {
	for _, args := range [][]string{{}, {"remove"}, {"show", "a", "b"}, {"show", "--all"}, {"show"}} {
		c := &fakeCaller{}
		if code, _, _ := runWorktreeTest(c, true, "", args...); code != 2 || len(c.calls) != 0 {
			t.Errorf("%v: exit %d calls %v", args, code, c.calls)
		}
	}
}

// olderCaller is a session server from before the records.
type olderCaller struct{ caller }

func (o olderCaller) Call(method string, params any) (json.RawMessage, error) {
	if strings.HasPrefix(method, "lifetime.") {
		return nil, &RPCError{Code: -32601, Message: "Method not found"}
	}
	return o.caller.Call(method, params)
}

func TestWorktreeShowNamesAnOlderServer(t *testing.T) {
	code, _, errOut := runWorktreeTest(olderCaller{&fakeCaller{}}, true, "", "show", "/w")
	if code != 1 || !strings.Contains(errOut, "older") {
		t.Errorf("exit %d %q", code, errOut)
	}
}

package main

import (
	"encoding/json"
	"strings"
	"testing"
)

const mergedListJSON = `{"supported":true,"mode":"auto","pinned":false,"limit":20,"keepFiles":[".env*"],"counts":{"due":1,"stays":1,"unproven":1},"items":[` +
	`{"repository":"/work/app","branch":"bl/one","tip":"a1","worktree":"/work/wt/one","verdict":"due","why":"its item is over"},` +
	`{"repository":"/work/app","branch":"old","tip":"a2","worktree":null,"verdict":"unproven","why":"nobody put down whose it is"},` +
	`{"repository":"/work/app","branch":"bl/two","tip":"a3","worktree":"/work/wt/two","verdict":"stays","why":"its item bl_2 is not over"}],` +
	`"records":[{"id":"merged_1","repository":"/work/app","branch":"bl/three","tip":"a4","worktree":"/work/wt/three","pushed":true,"at":1767088800000,"state":"gone"},` +
	`{"id":"merged_2","repository":"/work/app","branch":"bl/four","tip":"a5","worktree":null,"pushed":false,"at":1767088800000,"state":"broughtBack"},
	{"id":"merged_3","repository":"/work/app","branch":"bl/six","pushed":false,"at":1767088800000,"state":"broughtBack","notPushedBack":true}]}`

func TestMergedCleanup_SaysWhatGoesWhatCannotBeToldAndHowToBringBack(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"mergedCleanup.list": {mergedListJSON}}}
	code, out, _ := runBranchesTest(c, "cleanup")
	for _, want := range []string{"auto, at most 20 in one run", "1 due, 1 unproven, 1 stay", "its item is over", "nobody put down whose it is",
		"removed: bl/three, /work/wt/three, its copy on the remote (/work/app); bctl branches undo merged_1", "brought back: bl/four (/work/app)", "its copy on the remote is not back: bctl branches undo merged_3 tries again"} {
		if code != 0 || !strings.Contains(out, want) {
			t.Errorf("exit %d, no %q in:\n%s", code, want, out)
		}
	}
	if strings.Contains(out, "bl_2 is not over") || strings.Contains(out, "undo merged_2") {
		t.Errorf("what stays is for --all, and what is back can't be brought back:\n%s", out)
	}
	if _, out, _ = runBranchesTest(c, "cleanup", "--all"); !strings.Contains(out, "bl_2 is not over") {
		t.Errorf("--all leaves out what stays:\n%s", out)
	}
}

func TestMergedCleanup_SendsWhatItIsAsked(t *testing.T) {
	for _, tc := range []struct {
		args         []string
		method, want string
	}{
		{[]string{"undo", "merged_1"}, "mergedCleanup.undo", `{"id":"merged_1"}`},
		{[]string{"setting"}, "mergedCleanup.setting", `{}`},
		{[]string{"setting", "report", "--limit", "3"}, "mergedCleanup.setting", `{"limit":3,"mode":"report"}`},
		{[]string{"setting", "--keep-file", "*.key", "--keep-file", ".env"}, "mergedCleanup.setting", `{"keepFiles":["*.key",".env"]}`},
		{[]string{"setting", "--keep-file", "default"}, "mergedCleanup.setting", `{"keepFiles":[]}`},
	} {
		c := &fakeCaller{answers: map[string][]string{"mergedCleanup.setting": {mergedListJSON}}}
		code, _, errOut := runBranchesTest(c, tc.args...)
		if got, _ := json.Marshal(c.last(tc.method)); code != 0 || string(got) != tc.want {
			t.Errorf("%v: exit %d %q sent %s, want %s", tc.args, code, errOut, got, tc.want)
		}
	}
}

func TestMergedCleanup_RefusesBadUsageUnsent(t *testing.T) {
	for _, args := range [][]string{{"undo"}, {"undo", "a", "b"}, {"cleanup", "x"}, {"cleanup", "--limit", "3"}, {"setting", "--limit"}, {"setting", "--limit", "0"}, {"setting", "off", "on"}, {"undo", "a", "--project", "p"}} {
		c := &fakeCaller{}
		if code, _, _ := runBranchesTest(c, args...); code != 2 || len(c.calls) != 0 {
			t.Errorf("%v: exit %d calls %v", args, code, c.calls)
		}
	}
}

func TestMergedCleanup_ARefusalSaysTheWayOn(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"mergedCleanup.undo": {`ERR:A terminal cannot|{"reason":"terminal-refused"}`}}}
	if code, _, errOut := runBranchesTest(c, "undo", "merged_1"); code != 1 || !strings.Contains(errOut, "run it from the window") {
		t.Errorf("exit %d: %s", code, errOut)
	}
}

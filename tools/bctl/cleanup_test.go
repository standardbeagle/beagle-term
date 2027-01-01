package main

import (
	"bytes"
	"encoding/json"
	"slices"
	"strings"
	"testing"
)

const cleanupListAnswer = `{"supported":true,"goesOn":false,"problem":null,"mode":"report","pinned":false,"limit":20,"at":1767088800000,"unread":3,
 "originalHours":12,"counts":{"due":1,"unproven":1,"stays":1,"early":1},"dueBytes":5242880,"dueByAge":1,"items":[
  {"kind":"folder","path":"/work/t/run-1","verdict":"due","why":"the run that made it ended","bytes":5242880},
  {"kind":"folder","path":"/work/t/odd","verdict":"unproven","why":"its files can't be read","bytes":0},
  {"kind":"transcript","path":"/c/one.jsonl","verdict":"stays","why":"a chat has it open","bytes":0},
  {"kind":"folder","path":"/work/t/new","verdict":"early","why":"used 1 hour ago","bytes":0}],
 "records":[
  {"id":"a1","kind":"transcript","path":"/c/two.jsonl","state":"trimmed","changedAt":1767088800000,"why":"","bytes":2097152},
  {"id":"a2","kind":"folder","path":"/work/t/gone","state":"freed","changedAt":1767088800000,"why":"old","bytes":1048576}],
 "freed":3145728,"hours":[]}`

func cleanupCaller(answer string, err error) (*fakeOpCaller, *int) {
	calls := 0
	return &fakeOpCaller{calls: &calls, answers: []func() (json.RawMessage, error){
		func() (json.RawMessage, error) { return json.RawMessage(answer), err }}}, &calls
}

// cleaned runs one command and returns its exit code, what it printed, and what it asked.
func cleaned(answer string, err error, sub string, args ...string) (int, string, *fakeOpCaller, int) {
	c, calls := cleanupCaller(answer, err)
	var out, errOut bytes.Buffer
	code := runCleanup(c, sub, args, false, &out, &errOut)
	return code, out.String() + errOut.String(), c, *calls
}

func TestCleanupList_SaysWhatAPassWouldDoWhatWasDoneAndHowToUndo(t *testing.T) {
	code, out, _, _ := cleaned(cleanupListAnswer, nil, "list")
	if code != 0 {
		t.Fatalf("exit %d: %s", code, out)
	}
	for _, want := range []string{"report, at most 20 in one pass; 3 MiB freed so far", "1 due (5 MiB), 1 unproven, 1 stay, 1 not old enough", "1 of the due ones go by their age alone",
		"3 more were not looked at", "the run that made it ended", "its files can't be read", "bctl cleanup undo a1", "freed 1 MiB: /work/t/gone"} {
		if !strings.Contains(out, want) {
			t.Errorf("no %q in:\n%s", want, out)
		}
	}
	if strings.Contains(out, "a chat has it open") || strings.Contains(out, "/work/t/new") {
		t.Errorf("what stays is for --all:\n%s", out)
	}
	if strings.Contains(out, "undo a2") {
		t.Errorf("a removed folder can't be put back:\n%s", out)
	}
}

func TestCleanupList_APathOrAllShowsWhyThingsStay(t *testing.T) {
	_, out, c, _ := cleaned(cleanupListAnswer, nil, "list", "/c", "--fresh")
	if c.asked[0]["path"] != "/c" || c.asked[0]["fresh"] != true || !strings.Contains(out, "a chat has it open") {
		t.Fatalf("asked %v: %s", c.asked[0], out)
	}
	_, out, c, _ = cleaned(cleanupListAnswer, nil, "list", "--all")
	if _, named := c.asked[0]["path"]; named || !strings.Contains(out, "used 1 hour ago") {
		t.Fatalf("asked %v: %s", c.asked[0], out)
	}
	if code, _, _, calls := cleaned(cleanupListAnswer, nil, "list", "somewhere"); code == 0 || calls != 0 {
		t.Fatal("a path that isn't whole must ask nothing")
	}
}

func TestCleanupList_JSONIsTheAnswerAsItCame(t *testing.T) {
	c, _ := cleanupCaller(cleanupListAnswer, nil)
	var out, errOut bytes.Buffer
	if code := runCleanup(c, "list", nil, true, &out, &errOut); code != 0 || strings.TrimSpace(out.String()) != cleanupListAnswer {
		t.Fatalf("exit %d, %s%s", code, out.String(), errOut.String())
	}
}

func TestCleanupList_NotHereNotYetAndAProblemAreNotNothingToDo(t *testing.T) {
	for answer, want := range map[string]string{
		`{"supported":false}`: "nothing is cleaned up here",
		`{"supported":true,"goesOn":true,"mode":"report","limit":20,"counts":{},"items":[],"records":[]}`:                                       "still looking",
		`{"supported":true,"problem":"cleanups.json can't be read","mode":"auto","limit":20,"counts":{},"items":[],"records":[],"freed":-2048}`: "cleanups.json can't be read",
	} {
		if code, out, _, _ := cleaned(answer, nil, "list"); code != 0 || !strings.Contains(out, want) {
			t.Errorf("exit %d, no %q in %s", code, want, out)
		}
	}
}

func TestCleanupRun_SaysWhatWasDone_NothingDue_AndAPassThatGoesOn(t *testing.T) {
	for answer, want := range map[string]string{
		`{"done":[{"id":"x","path":"/work/t/a","state":"freed","why":"old","bytes":2048}],"goesOn":false}`:         "freed 2 KiB: /work/t/a (old)",
		`{"done":[{"id":"x","path":"/work/t/a","state":"takenBack","problem":"it is open again"}],"goesOn":false}`: "left alone after all: /work/t/a; it is open again",
		`{"done":[],"goesOn":false}`: "nothing was due",
		`{"done":[],"goesOn":true}`:  "still cleaning up",
	} {
		if code, out, _, _ := cleaned(answer, nil, "run"); code != 0 || !strings.Contains(out, want) {
			t.Errorf("exit %d, no %q in %s", code, want, out)
		}
	}
}

func TestCleanupUndo_NamesOne(t *testing.T) {
	code, out, c, _ := cleaned(`{"record":{"id":"a1","path":"/c/two.jsonl","state":"putBack"},"goesOn":false}`, nil, "undo", "a1")
	if code != 0 || c.asked[0]["name"] != "a1" || !strings.Contains(out, "put back: /c/two.jsonl") {
		t.Fatalf("exit %d, asked %v: %s", code, c.asked, out)
	}
	if _, out, _, _ := cleaned(`{"record":null,"goesOn":true}`, nil, "undo", "a1"); !strings.Contains(out, "still being put back") {
		t.Fatal(out)
	}
	if code, _, _, calls := cleaned(`{}`, nil, "undo"); code == 0 || calls != 0 {
		t.Fatal("an undo without a name must ask nothing")
	}
}

func TestCleanupSetting_ShowsAndChangesModeAndLimit(t *testing.T) {
	code, out, c, _ := cleaned(`{"mode":"auto","pinned":true,"limit":2}`, nil, "setting", "auto", "--limit", "2")
	if code != 0 || c.asked[0]["mode"] != "auto" || c.asked[0]["limit"] != 2 || !strings.Contains(out, "auto, set by the server's BEAGLE_DISK_CLEANUP, at most 2") {
		t.Fatalf("exit %d, asked %v: %s", code, c.asked, out)
	}
	for _, args := range [][]string{{"--limit", "0"}, {"--limit"}, {"auto", "off"}} {
		if code, _, _, calls := cleaned(`{}`, nil, "setting", args...); code == 0 || calls != 0 {
			t.Errorf("%v: exit %d after %d calls", args, code, calls)
		}
	}
}

func TestCleanup_ARefusalSaysWhatToDo(t *testing.T) {
	for want, refusal := range map[string]*RPCError{
		"run it from the window": {Code: -32602, Message: "A terminal cannot clean up", Data: json.RawMessage(`{"reason":"terminal-refused"}`)},
		"too old":                {Code: -32601, Message: "Method not found"},
	} {
		if code, out, _, _ := cleaned("", refusal, "run"); code == 0 || !strings.Contains(out, want) {
			t.Errorf("exit %d, no %q in %s", code, want, out)
		}
	}
	// These are refused to a terminal by its token, so it has to be sent.
	for _, m := range []string{"cleanup.run", "cleanup.undo", "cleanup.setting"} {
		if !slices.Contains(callerTokenMethods, m) {
			t.Errorf("%s is asked without the terminal's token", m)
		}
	}
}

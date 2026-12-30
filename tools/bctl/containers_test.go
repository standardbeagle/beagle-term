package main

import (
	"bytes"
	"encoding/json"
	"strings"
	"testing"
)

const containerListAnswer = `{"supported":true,"installed":true,"problem":null,"mode":"report","pinned":false,"limit":5,"idleMinutes":30,
 "groups":[
  {"group":"project:shop","containers":["shop-db","shop-web"],"state":"due","why":"nothing uses it","idleMinutes":42},
  {"group":"container:mail","containers":["mail"],"state":"stays","why":"it is to stay up: the inbox","idleMinutes":0},
  {"group":"container:job","containers":["job"],"state":"unproven","why":"its processor time can't be read","idleMinutes":0}],
 "stops":[
  {"group":"container:cache","state":"stopped","at":1767088800000,"containers":["cache"],"idleMinutes":31},
  {"group":"container:old","state":"started","at":1767088800000,"containers":["old"],"idleMinutes":31},
  {"group":"container:web","state":"planned","at":1767088800000,"containers":["web"],"idleMinutes":31,"problem":"docker stop ended with 1"}]}`

func containersCaller(answer string, err error) (*fakeOpCaller, *int) {
	calls := 0
	return &fakeOpCaller{calls: &calls, answers: []func() (json.RawMessage, error){
		func() (json.RawMessage, error) { return json.RawMessage(answer), err }}}, &calls
}

func TestContainersList_SaysWhatAPassWouldDoWhyEachStaysAndHowToUndo(t *testing.T) {
	c, _ := containersCaller(containerListAnswer, nil)
	var out, errOut bytes.Buffer
	if code := runContainers(c, "list", nil, false, &out, &errOut); code != 0 {
		t.Fatalf("exit %d: %s", code, errOut.String())
	}
	for _, want := range []string{"report, at most 5 in one pass, after 30 minutes unused", "due", "shop-db, shop-web", "42m",
		"it is to stay up: the inbox", "unproven", "bctl containers start cache", "docker stop ended with 1"} {
		if !strings.Contains(out.String(), want) {
			t.Errorf("no %q in:\n%s", want, out.String())
		}
	}
	if strings.Contains(out.String(), "container:old") {
		t.Errorf("one that runs again needs no line:\n%s", out.String())
	}
}

func TestContainersList_JSONIsTheAnswerAsItCame(t *testing.T) {
	c, _ := containersCaller(containerListAnswer, nil)
	var out, errOut bytes.Buffer
	if code := runContainers(c, "list", nil, true, &out, &errOut); code != 0 || strings.TrimSpace(out.String()) != containerListAnswer {
		t.Fatalf("exit %d, %s%s", code, out.String(), errOut.String())
	}
}

func TestContainersList_ARuntimeThatDoesNotAnswerIsNotNoContainers(t *testing.T) {
	c, _ := containersCaller(`{"supported":true,"installed":true,"problem":"the container runtime does not say what runs","mode":"auto","limit":5,"idleMinutes":30,"groups":[],"stops":[]}`, nil)
	var out, errOut bytes.Buffer
	runContainers(c, "list", nil, false, &out, &errOut)
	if !strings.Contains(out.String(), "does not say") || strings.Contains(out.String(), "no container runs") {
		t.Fatal(out.String())
	}
}

func TestContainersStart_NamesOne_AndSaysWhenItIsNotReady(t *testing.T) {
	c, _ := containersCaller(`{"group":"project:shop","containers":["shop-db"],"ready":false}`, nil)
	var out, errOut bytes.Buffer
	if code := runContainers(c, "start", []string{"shop"}, false, &out, &errOut); code != 0 || c.asked[0]["name"] != "shop" {
		t.Fatalf("exit %d, asked %v: %s", code, c.asked, errOut.String())
	}
	if !strings.Contains(out.String(), "not ready yet") {
		t.Fatal(out.String())
	}
	none, calls := containersCaller(`{}`, nil)
	if code := runContainers(none, "start", nil, false, &out, &errOut); code == 0 || *calls != 0 {
		t.Fatalf("exit %d after %d calls: a start without a name must ask nothing", code, *calls)
	}
}

func TestContainersStopIdle_SaysWhatWasStopped_NothingDue_AndAPassThatGoesOn(t *testing.T) {
	for answer, want := range map[string]string{
		`{"stopped":[{"group":"container:db","containers":["db"],"idleMinutes":31}],"goesOn":false}`: "stopped container:db (db), unused for 31 minutes",
		`{"stopped":[],"goesOn":false}`: "nothing was due",
		`{"stopped":[],"goesOn":true}`:  "still stopping",
	} {
		c, _ := containersCaller(answer, nil)
		var out, errOut bytes.Buffer
		if code := runContainers(c, "stop-idle", nil, false, &out, &errOut); code != 0 || !strings.Contains(out.String(), want) {
			t.Errorf("exit %d, no %q in %s%s", code, want, out.String(), errOut.String())
		}
	}
}

func TestContainersSetting_ShowsAndChangesModeAndLimit(t *testing.T) {
	c, _ := containersCaller(`{"mode":"auto","pinned":true,"limit":2}`, nil)
	var out, errOut bytes.Buffer
	if code := runContainers(c, "setting", []string{"auto", "--limit", "2"}, false, &out, &errOut); code != 0 {
		t.Fatalf("exit %d: %s", code, errOut.String())
	}
	if c.asked[0]["mode"] != "auto" || c.asked[0]["limit"] != 2 {
		t.Fatalf("asked %v", c.asked[0])
	}
	if !strings.Contains(out.String(), "auto, set by the server's BEAGLE_CONTAINER_STOP, at most 2") {
		t.Fatal(out.String())
	}
	for _, args := range [][]string{{"--limit", "0"}, {"--limit"}, {"auto", "off"}} {
		bad, calls := containersCaller(`{}`, nil)
		if code := runContainers(bad, "setting", args, false, &out, &errOut); code == 0 || *calls != 0 {
			t.Errorf("%v: exit %d after %d calls", args, code, *calls)
		}
	}
}

func TestContainers_ARefusalSaysWhatToDo(t *testing.T) {
	for want, refusal := range map[string]*RPCError{
		"run it from the window": {Code: -32602, Message: "A terminal cannot stop containers", Data: json.RawMessage(`{"reason":"terminal-refused"}`)},
		"too old":                {Code: -32601, Message: "Method not found"},
	} {
		c, _ := containersCaller("", refusal)
		var out, errOut bytes.Buffer
		if code := runContainers(c, "stop-idle", nil, false, &out, &errOut); code == 0 || !strings.Contains(errOut.String(), want) {
			t.Errorf("exit %d, no %q in %s", code, want, errOut.String())
		}
	}
	// Both are refused to a terminal by its token, so it has to be sent.
	for _, m := range []string{"container.stopIdle", "container.setting"} {
		found := false
		for _, have := range callerTokenMethods {
			found = found || have == m
		}
		if !found {
			t.Errorf("%s is asked without the terminal's token", m)
		}
	}
}

package main

import (
	"encoding/json"
	"reflect"
	"strings"
	"sync"
	"testing"
)

func TestBadgeParamsReadsBadgesActionsAndClears(t *testing.T) {
	badges, clear, err := badgeParams([]string{
		"--badge", "proxy=:3000", "--badge=errors=2", "--badge-action", "proxy=open-proxy",
		"--badge", "url=http://x/?a=b", "--clear-badge", "old", "--clear-badge=older",
	})
	if err != nil {
		t.Fatal(err)
	}
	want := []map[string]any{
		{"key": "proxy", "value": ":3000", "action": "open-proxy"},
		{"key": "errors", "value": "2"},
		// Split at the FIRST '=': a value may hold more.
		{"key": "url", "value": "http://x/?a=b"},
	}
	if !reflect.DeepEqual(badges, want) {
		t.Fatalf("badges = %v", badges)
	}
	if !reflect.DeepEqual(clear, []string{"old", "older"}) {
		t.Fatalf("clear = %v", clear)
	}
}

func TestBadgeParamsClearAllAndNothing(t *testing.T) {
	badges, clear, err := badgeParams([]string{"--clear-badges", "--state", "idle"})
	if err != nil || badges != nil || clear != true {
		t.Fatalf("badges=%v clear=%v err=%v", badges, clear, err)
	}
	badges, clear, err = badgeParams([]string{"--state", "idle"})
	if err != nil || badges != nil || clear != nil {
		t.Fatalf("nothing asked must send nothing: badges=%v clear=%v err=%v", badges, clear, err)
	}
}

func TestBadgeParamsRefusesWhatCannotBeABadge(t *testing.T) {
	for _, args := range [][]string{
		{"--badge", "novalue"},
		{"--badge", "=v"},
		{"--badge", "k="},
		{"--badge", "k=v", "--badge-action", "other=go"},
		{"--badge-action", "k=go"},
	} {
		if _, _, err := badgeParams(args); err == nil {
			t.Errorf("%v: want an error", args)
		}
	}
}

func TestBadgeParamsSameKeyTwiceKeepsOneBadge(t *testing.T) {
	badges, _, err := badgeParams([]string{"--badge", "k=1", "--badge", "k=2"})
	if err != nil || len(badges) != 1 || badges[0]["value"] != "2" {
		t.Fatalf("badges=%v err=%v", badges, err)
	}
}

func TestActivityReportToolIsListed(t *testing.T) {
	for _, tool := range mcpTools() {
		if tool.Name == "activity_report" {
			return
		}
	}
	t.Fatal("activity_report is not listed")
}

func TestActivityReportParams(t *testing.T) {
	p, err := activityReportParams("p-1", map[string]any{
		"state": "working", "evidence": "building",
		"badges": `[{"key":"proxy","value":":3000","action":"open"}]`, "clear_badges": []any{"old"},
	})
	if err != nil {
		t.Fatal(err)
	}
	if p["processId"] != "p-1" || p["state"] != "working" || p["evidence"] != "building" {
		t.Fatalf("params %v", p)
	}
	list, _ := p["badges"].([]any)
	if len(list) != 1 || list[0].(map[string]any)["action"] != "open" {
		t.Fatalf("badges %v", p["badges"])
	}
	if !reflect.DeepEqual(p["clearBadges"], []string{"old"}) {
		t.Fatalf("clearBadges %v", p["clearBadges"])
	}
	if p, _ := activityReportParams("p-1", map[string]any{"clear_all_badges": true, "clear_badges": []any{"x"}}); p["clearBadges"] != true {
		t.Fatalf("clear_all_badges must win: %v", p)
	}
	if _, err := activityReportParams("p-1", map[string]any{}); err == nil {
		t.Fatal("a report that says nothing must be refused")
	}
	if _, err := activityReportParams("p-1", map[string]any{"badges": map[string]any{"key": "k"}}); err == nil {
		t.Fatal("badges that are not an array must be refused")
	}
}

// The tool reports about the terminal it runs in and passes the daemon's refusal on as a tool error.
// (The token rides every process.* call: callerTokenMethods, covered by caller_identity_test.go.)
func TestActivityReportToolSendsItsOwnProcessAndToken(t *testing.T) {
	t.Setenv("BEAGLE_PROCESS_ID", "p-self")
	var mu sync.Mutex
	var got map[string]any
	sock := serveMany(t, func(req map[string]any) []string {
		idb, _ := json.Marshal(req["id"])
		id := string(idb)
		if req["method"] != "process.reportActivity" {
			return []string{`{"jsonrpc":"2.0","id":` + id + `,"result":{}}`}
		}
		mu.Lock()
		got, _ = req["params"].(map[string]any)
		mu.Unlock()
		return []string{`{"jsonrpc":"2.0","id":` + id + `,"error":{"code":-32602,"message":"Refused: that names another terminal; a terminal acts only as itself","data":{"reason":"not-you"}}}`}
	})
	r := runMCP(t, sock, call(1, "activity_report", `{"badges":[{"key":"errors","value":"2"}]}`))
	text, isErr := toolText(t, r["1"])
	mu.Lock()
	defer mu.Unlock()
	if got["processId"] != "p-self" {
		t.Fatalf("params %v", got)
	}
	if !isErr || !strings.Contains(text, "another terminal") {
		t.Fatalf("a refusal must reach the agent as a tool error: %q %v", text, isErr)
	}
}

func TestActivityReportToolOutsideATerminalSaysSo(t *testing.T) {
	t.Setenv("BEAGLE_PROCESS_ID", "")
	sock := serveMany(t, func(map[string]any) []string { return nil })
	text, isErr := toolText(t, runMCP(t, sock, call(1, "activity_report", `{"state":"idle"}`))["1"])
	if !isErr || !strings.Contains(text, "BEAGLE_PROCESS_ID") {
		t.Fatalf("%q %v", text, isErr)
	}
}

// capabilities says badges work only against a daemon that serves process.pressBadge AND declares the
// badges option of process.reportActivity.
func TestCapabilitiesReportsActivityBadgesFromTheDaemon(t *testing.T) {
	with := &scriptedCaller{results: map[string]string{"server.capabilities": `{"methods":["process.pressBadge","process.reportActivity"],"features":["process.reportActivity.badges"]}`}}
	if !buildCapabilities(with, nil, "").Features["activity.badges"] {
		t.Fatal("activity.badges must be true when the daemon serves and declares it")
	}
	without := &scriptedCaller{results: map[string]string{"server.capabilities": `{"methods":["process.pressBadge","process.reportActivity"],"features":[]}`}}
	if buildCapabilities(without, nil, "").Features["activity.badges"] {
		t.Fatal("activity.badges must be false without the daemon's process.reportActivity.badges feature")
	}
}

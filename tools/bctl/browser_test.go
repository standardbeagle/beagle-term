package main

import (
	"encoding/json"
	"path/filepath"
	"strings"
	"testing"
)

func TestBrowserVerbTable_IsConsistent(t *testing.T) {
	seen := map[string]bool{}
	for _, v := range browserVerbs {
		if seen[v.name] {
			t.Fatalf("duplicate verb %s", v.name)
		}
		seen[v.name] = true
		in := map[string]bool{}
		for _, f := range v.fields {
			if browserFields[f] == nil {
				t.Errorf("%s: unknown field %s", v.name, f)
			}
			in[f] = true
		}
		for _, r := range v.require {
			if !in[r] {
				t.Errorf("%s: requires %s but does not accept it", v.name, r)
			}
		}
		if v.primary != "" && !in[v.primary] {
			t.Errorf("%s: primary %s is not an accepted field", v.name, v.primary)
		}
	}
	// Every verb the page bridge implements is reachable.
	for _, want := range []string{"snapshot", "click", "type", "select", "press", "eval", "text", "html", "scroll", "console", "network", "wait_for", "back", "forward", "reload"} {
		if !seen[want] {
			t.Errorf("verb %s is missing", want)
		}
	}
}

func TestBrowserCall_SendsTheVerbOverTheControlSocket(t *testing.T) {
	var seen map[string]any
	sock := serveMany(t, func(req map[string]any) []string {
		id, _ := json.Marshal(req["id"])
		if req["method"] == "auth" {
			return []string{`{"jsonrpc":"2.0","id":` + string(id) + `,"result":{"authenticated":true}}`}
		}
		seen = req
		return []string{`{"jsonrpc":"2.0","id":` + string(id) + `,"result":{"panelId":"p1","url":"http://x/"}}`}
	})
	t.Setenv("BEAGLE_CONTROL_SOCKET", sock)
	t.Setenv("BEAGLE_CONTROL_KEY", "k")
	// No daemon here: the verb falls back to the window's control socket.
	t.Setenv("BEAGLE_DAEMON_SOCKET", filepath.Join(t.TempDir(), "no-daemon.sock"))

	r, err := browserCall("wait_for", "p1", map[string]any{"selector": "#go", "timeoutMs": float64(3000)})
	if err != nil {
		t.Fatal(err)
	}
	if !strings.Contains(string(r), `"panelId":"p1"`) {
		t.Fatalf("reply not passed through: %s", r)
	}
	if seen["method"] != "browser" {
		t.Fatalf("method = %v", seen["method"])
	}
	p := seen["params"].(map[string]any)
	if p["cmd"] != "wait_for" || p["panelId"] != "p1" {
		t.Fatalf("params = %v", p)
	}
	if p["timeoutMs"].(float64) != 8000 {
		t.Fatalf("the call's own deadline must outlast the page's wait, got %v", p["timeoutMs"])
	}
	if p["args"].(map[string]any)["selector"] != "#go" {
		t.Fatalf("args = %v", p["args"])
	}
}

// `browser open --new` (and the MCP ui new: true) asks the session server for another panel; it decides the rest.
func TestOpenReuseArgs_NewIsReuseFalse(t *testing.T) {
	got := openReuseArgs("open", map[string]any{"url": "http://localhost:8765/", "new": true})
	if got["reuse"] != false || got["new"] != nil {
		t.Fatalf("--new must send reuse:false and nothing else: %v", got)
	}
	if got := openReuseArgs("open", map[string]any{"url": "u", "new": false}); got["reuse"] != nil || got["new"] != nil {
		t.Fatalf("new:false leaves the session server's default: %v", got)
	}
	if got := openReuseArgs("open", map[string]any{"url": "u"}); got["reuse"] != nil {
		t.Fatalf("no flag leaves the session server's default: %v", got)
	}
	if got := openReuseArgs("click", map[string]any{"new": true}); got["new"] != true {
		t.Fatalf("other verbs are untouched: %v", got)
	}
}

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

func TestMCP_ListsBrowserToolsBesideTerminalTools(t *testing.T) {
	names := map[string]bool{}
	for _, tl := range mcpTools() {
		if names[tl.Name] {
			t.Fatalf("duplicate tool %s", tl.Name)
		}
		names[tl.Name] = true
	}
	for _, n := range []string{"terminal_list", "browser_open", "browser_snapshot", "browser_click", "browser_wait_for"} {
		if !names[n] {
			t.Errorf("tool %s missing", n)
		}
	}
}

func TestMCP_BrowserClickNeedsTarget(t *testing.T) {
	sock := serveMany(t, func(map[string]any) []string { return nil })
	got := runMCP(t, sock,
		`{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"browser_click","arguments":{}}}`)
	text, isErr := toolText(t, got["1"])
	if !isErr || !strings.Contains(text, "ref or selector") {
		t.Fatalf("want a clear refusal, got %q (isError=%v)", text, isErr)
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

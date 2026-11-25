package main

import (
	"encoding/json"
	"strings"
	"sync"
	"testing"
)

// surfaceDaemon answers surface.* and records every request in order. waitEvent answers with the
// queued reply once the post has been seen, so surface_ask's drain-post-wait order is observable.
func surfaceDaemon(t *testing.T, answer string) (string, func() []map[string]any) {
	t.Helper()
	var mu sync.Mutex
	var seen []map[string]any
	posted := false
	sock := serveMany(t, func(req map[string]any) []string {
		method, _ := req["method"].(string)
		params, _ := req["params"].(map[string]any)
		mu.Lock()
		seen = append(seen, map[string]any{"method": method, "params": params})
		mu.Unlock()
		id, _ := json.Marshal(req["id"])
		result := `{}`
		switch method {
		case "surface.post", "surface.update":
			posted = true
			result = `{"surface":{"id":"x"}}`
		case "surface.close":
			result = `{"closed":true}`
		case "surface.waitEvent":
			if posted && params["waitMs"] != nil {
				result = answer
			} else {
				result = `{"events":[]}`
			}
		default:
			return []string{`{"jsonrpc":"2.0","id":` + string(id) + `,"error":{"code":-32601,"message":"Method not found"}}`}
		}
		return []string{`{"jsonrpc":"2.0","id":` + string(id) + `,"result":` + result + `}`}
	})
	return sock, func() []map[string]any {
		mu.Lock()
		defer mu.Unlock()
		return append([]map[string]any(nil), seen...)
	}
}

func paramsOf(calls []map[string]any, method string) map[string]any {
	for i := len(calls) - 1; i >= 0; i-- {
		if calls[i]["method"] == method {
			p, _ := calls[i]["params"].(map[string]any)
			return p
		}
	}
	return nil
}

func TestSurfaceToolsAreListed(t *testing.T) {
	names := map[string]bool{}
	for _, tool := range mcpTools() {
		names[tool.Name] = true
	}
	for _, want := range []string{"surface_post", "surface_update", "surface_close", "note_pin", "surface_wait_event", "surface_ask"} {
		if !names[want] {
			t.Errorf("missing tool %s", want)
		}
	}
}

func TestSurfacePostSendsAsTheTerminal_AndAcceptsDataAsAJSONString(t *testing.T) {
	withMsgEnv(t, "BEAGLE_PROCESS_ID", "p1")
	sock, calls := surfaceDaemon(t, "")
	r := runMCP(t, sock, call(1, "surface_post",
		`{"id":"build","kind":"table","placement":"pinned","data":"{\"rows\":[{\"a\":1}]}"}`))
	if text, isErr := toolText(t, r["1"]); isErr {
		t.Fatalf("%q", text)
	}
	p := paramsOf(calls(), "surface.post")
	data, _ := p["data"].(map[string]any)
	if p["as"] != "p1" || p["carrier"] != "mcp" || p["kind"] != "table" || p["placement"] != "pinned" || data["rows"] == nil {
		t.Fatalf("params %v", p)
	}
}

func TestSurfacePostRefusesImpersonation(t *testing.T) {
	withMsgEnv(t, "BEAGLE_PROCESS_ID", "p1")
	sock, calls := surfaceDaemon(t, "")
	r := runMCP(t, sock, call(1, "surface_post", `{"id":"x","kind":"markdown","data":{"markdown":"hi"},"as":"p2"}`))
	if text, isErr := toolText(t, r["1"]); !isErr || !strings.Contains(text, "you are p1") {
		t.Fatalf("%q err=%v", text, isErr)
	}
	if len(calls()) != 0 {
		t.Fatal("the daemon must not be asked")
	}
}

func TestNotePinPostsAPinnedMarkdownSurface(t *testing.T) {
	withMsgEnv(t, "TMUX_PANE", "%3")
	sock, calls := surfaceDaemon(t, "")
	runMCP(t, sock, call(1, "note_pin", `{"markdown":"3/5 tests green"}`))
	p := paramsOf(calls(), "surface.post")
	data, _ := p["data"].(map[string]any)
	if p["as"] != "%3" || p["id"] != "note" || p["kind"] != "markdown" || p["placement"] != "pinned" || data["markdown"] != "3/5 tests green" {
		t.Fatalf("params %v", p)
	}
}

func TestSurfaceUpdateNeverChangesTheKind(t *testing.T) {
	withMsgEnv(t, "BEAGLE_PROCESS_ID", "p1")
	sock, calls := surfaceDaemon(t, "")
	runMCP(t, sock, call(1, "surface_update", `{"id":"x","kind":"frame","state":"stale"}`))
	p := paramsOf(calls(), "surface.update")
	if _, has := p["kind"]; has || p["state"] != "stale" {
		t.Fatalf("params %v", p)
	}
}

func TestSurfaceAskDrainsPostsThenWaits_AndReturnsTheAnswer(t *testing.T) {
	withMsgEnv(t, "BEAGLE_PROCESS_ID", "p1")
	sock, calls := surfaceDaemon(t,
		`{"events":[{"type":"action","surfaceId":"plan","actionId":"reject","values":{"comment":"split it"}}]}`)
	r := runMCP(t, sock, call(1, "surface_ask", `{"id":"plan","title":"Ship it?","markdown":"# Plan","wait_seconds":30}`))
	text, isErr := toolText(t, r["1"])
	if isErr || !strings.Contains(text, `"answer":"reject"`) || !strings.Contains(text, `"split it"`) {
		t.Fatalf("%q err=%v", text, isErr)
	}
	c := calls()
	if len(c) != 3 || c[0]["method"] != "surface.waitEvent" || c[1]["method"] != "surface.post" || c[2]["method"] != "surface.waitEvent" {
		t.Fatalf("order %v", c)
	}
	post := paramsOf(c, "surface.post")
	actions, _ := post["actions"].([]any)
	if len(actions) != 2 {
		t.Fatalf("default actions %v", post["actions"])
	}
	if w := c[2]["params"].(map[string]any)["waitMs"]; w != float64(30000) {
		t.Fatalf("waitMs %v", w)
	}
}

func TestSurfaceAskTimesOut(t *testing.T) {
	text, err := askAnswer(json.RawMessage(`{"events":[]}`))
	if err != nil || text != `{"answer":"timeout"}` {
		t.Fatalf("%q %v", text, err)
	}
	text, _ = askAnswer(json.RawMessage(`{"events":[{"type":"dismissed","surfaceId":"plan","actionId":null}]}`))
	if text != `{"answer":"dismissed"}` {
		t.Fatalf("%q", text)
	}
}

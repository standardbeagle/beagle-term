package main

import (
	"encoding/json"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"testing"
)

func noticeDaemon(t *testing.T) (string, func() []map[string]any) {
	t.Helper()
	var mu sync.Mutex
	var seen []map[string]any
	sock := serveMany(t, func(req map[string]any) []string {
		method, _ := req["method"].(string)
		params, _ := req["params"].(map[string]any)
		mu.Lock()
		seen = append(seen, map[string]any{"method": method, "params": params})
		mu.Unlock()
		id, _ := json.Marshal(req["id"])
		switch method {
		case "notice.post":
			if params["project"] == "web" {
				return []string{`{"jsonrpc":"2.0","id":` + string(id) + `,"error":{"code":-32602,"message":"project is ambiguous","data":{"reason":"ambiguous","candidates":[{"key":"k1","name":"web"}]}}}`}
			}
			return reply(req, `{"notice":{"id":"n-1"},"replaced":true}`)
		case "notice.list":
			return reply(req, `{"notices":[]}`)
		}
		return []string{`{"jsonrpc":"2.0","id":` + string(id) + `,"error":{"code":-32601,"message":"Method not found"}}`}
	})
	return sock, func() []map[string]any {
		mu.Lock()
		defer mu.Unlock()
		return append([]map[string]any(nil), seen...)
	}
}

func TestNoticeToolsAreListed(t *testing.T) {
	names := map[string]bool{}
	for _, tool := range mcpTools() {
		names[tool.Name] = true
	}
	for _, want := range []string{"notice_post", "notice_list"} {
		if !names[want] {
			t.Errorf("missing tool %s", want)
		}
	}
}

func TestNoticePostToolSendsEveryFieldAndDefaultsAnActionsEffect(t *testing.T) {
	sock, calls := noticeDaemon(t)
	r := runMCP(t, sock, call(1, "notice_post",
		`{"kind":"action","severity":"error","category":"ci.build","key":"build","title":"Red","body":"x","project":"beagle",`+
			`"actions":[{"id":"retry","label":"Retry","effect":"command:make"},{"id":"ok","label":"OK"}]}`))
	if text, isErr := toolText(t, r["1"]); isErr || !strings.Contains(text, `"replaced":true`) {
		t.Fatalf("%q", text)
	}
	p := paramsOf(calls(), "notice.post")
	cwd, _ := os.Getwd()
	if p["kind"] != "action" || p["severity"] != "error" || p["category"] != "ci.build" || p["key"] != "build" ||
		p["title"] != "Red" || p["body"] != "x" || p["project"] != "beagle" || p["cwd"] != cwd {
		t.Fatalf("params %v", p)
	}
	acts, _ := p["actions"].([]any)
	second, _ := acts[1].(map[string]any)
	if len(acts) != 2 || second["effect"] != "event" {
		t.Fatalf("actions %v", p["actions"])
	}
}

func TestNoticePostToolReadsHTMLFile_AndRefusesBadInputUnsent(t *testing.T) {
	sock, calls := noticeDaemon(t)
	page := filepath.Join(t.TempDir(), "r.html")
	if err := os.WriteFile(page, []byte("<!DOCTYPE html><p>r</p>"), 0o600); err != nil {
		t.Fatal(err)
	}
	pageJSON, _ := json.Marshal(page)
	r := runMCP(t, sock,
		call(1, "notice_post", `{"title":"R","html_file":`+string(pageJSON)+`}`),
		call(2, "notice_post", `{"title":"R","body":"a","html":"<p/>"}`),
		call(3, "notice_post", `{}`),
		call(4, "notice_post", `{"title":"t","actions":[{"id":"a","label":"A","effect":"rm -rf"}]}`),
		call(5, "notice_post", `{"title":"t","actions":"[{\"id\":\"a\",\"label\":\"A\"}]"}`),
		call(6, "notice_post", `{"title":"t","project":"web"}`),
	)
	if text, isErr := toolText(t, r["1"]); isErr {
		t.Fatalf("%q", text)
	}
	for _, id := range []string{"2", "3", "4"} {
		if text, isErr := toolText(t, r[id]); !isErr {
			t.Errorf("call %s must be refused, got %q", id, text)
		}
	}
	if text, isErr := toolText(t, r["5"]); isErr {
		t.Fatalf("actions as a JSON string must be accepted: %q", text)
	}
	if text, isErr := toolText(t, r["6"]); !isErr || !strings.Contains(text, "web (k1)") {
		t.Fatalf("ambiguous: %q", text)
	}
	posts := 0
	for _, c := range calls() {
		if c["method"] == "notice.post" {
			posts++
		}
	}
	if posts != 3 {
		t.Fatalf("only the valid posts reach the daemon, got %d", posts)
	}
	var first map[string]any
	for _, c := range calls() {
		// The server runs tool calls concurrently, so find the html_file post by what it carried.
		if p, _ := c["params"].(map[string]any); c["method"] == "notice.post" && p["title"] == "R" {
			first = p
		}
	}
	if first["html"] != "<!DOCTYPE html><p>r</p>" || first["body"] != nil {
		t.Fatalf("html_file: %v", first)
	}
}

func TestNoticeListToolSendsTheFilters(t *testing.T) {
	sock, calls := noticeDaemon(t)
	r := runMCP(t, sock, call(1, "notice_list", `{"all":true,"unread":true,"limit":900}`))
	if text, isErr := toolText(t, r["1"]); isErr {
		t.Fatalf("%q", text)
	}
	p := paramsOf(calls(), "notice.list")
	if p["all"] != true || p["unread"] != true || p["limit"] != float64(500) || p["project"] != nil {
		t.Fatalf("params %v", p)
	}
}

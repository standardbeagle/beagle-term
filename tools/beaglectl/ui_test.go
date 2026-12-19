package main

import (
	"encoding/json"
	"path/filepath"
	"strings"
	"sync"
	"testing"
)

func uiCall(id int, args string) string {
	return call(id, "ui", args)
}

// The window and browser verbs are one tool, not one per verb: that is the context saving.
func TestMCP_WindowAndBrowserAreOneUITool(t *testing.T) {
	var ui *mcpTool
	tools := mcpTools()
	for i, tl := range tools {
		for _, p := range []string{"browser_", "editor_", "viewer_", "panel_", "chat_", "overlay_", "dock_"} {
			if strings.HasPrefix(tl.Name, p) {
				t.Errorf("per-verb tool %s is back; it belongs in ui", tl.Name)
			}
		}
		if tl.Name == "ui" {
			ui = &tools[i]
		}
	}
	if ui == nil {
		t.Fatal("no ui tool")
	}
	b, _ := json.Marshal(ui)
	if len(ui.Description) > 400 || len(b) > 800 {
		t.Errorf("ui must stay small (always in context): description %d chars, tool %d bytes", len(ui.Description), len(b))
	}
	if ui.Annotations != nil {
		t.Errorf("ui is both read-only and destructive by cmd; it carries no annotation, got %v", ui.Annotations)
	}
	enum := ui.InputSchema["properties"].(map[string]any)["domain"].(map[string]any)["enum"].([]string)
	for _, d := range append(append([]string{}, windowDomains...), "browser", "help") {
		if !strings.Contains(","+strings.Join(enum, ",")+",", ","+d+",") {
			t.Errorf("domain enum lacks %s", d)
		}
	}
}

// The help is generated from the verb tables: every verb, its args, required and ro/! marks.
func TestUIHelp_CoversEveryVerbInTheTables(t *testing.T) {
	help := uiHelp("")
	lines := map[string]string{}
	for _, l := range strings.Split(help, "\n") {
		if d, rest, ok := strings.Cut(l, ":"); ok {
			lines[d] = rest
		}
	}
	for _, v := range windowVerbs {
		line := lines[v.domain]
		if !strings.Contains(line, " "+v.name+"(") {
			t.Errorf("help for %s lacks %s: %q", v.domain, v.name, line)
			continue
		}
		sig := line[strings.Index(line, " "+v.name+"(")+1:]
		if i := strings.Index(sig, " "); i >= 0 {
			sig = sig[:i]
		}
		for _, r := range v.require {
			if !strings.Contains(sig, r+"*") {
				t.Errorf("%s %s: required %s not marked in %q", v.domain, v.name, r, sig)
			}
		}
		if v.ro && !strings.Contains(sig, ")ro") {
			t.Errorf("%s %s: not marked ro in %q", v.domain, v.name, sig)
		}
		if v.destroy && !strings.Contains(sig, ")!") {
			t.Errorf("%s %s: not marked ! in %q", v.domain, v.name, sig)
		}
		for _, f := range v.fields {
			if !strings.Contains(sig, f) {
				t.Errorf("%s %s: field %s missing in %q", v.domain, v.name, f, sig)
			}
		}
	}
	for _, v := range browserVerbs {
		if !strings.Contains(lines["browser"], " "+v.name+"(") {
			t.Errorf("help for browser lacks %s", v.name)
		}
	}
	if one := uiHelp("dock"); strings.Contains(one, "editor:") || !strings.HasPrefix(one, "dock:") {
		t.Fatalf("a domain's help is that domain only: %q", one)
	}
}

func TestMCP_UIHelpAndUnknownVerbListTheVerbs(t *testing.T) {
	sock := serveMany(t, func(req map[string]any) []string {
		t.Errorf("no daemon call expected, got %v", req["method"])
		return nil
	})
	r := runMCP(t, sock,
		uiCall(1, `{"domain":"help"}`),
		uiCall(2, `{"domain":"panel","cmd":"help"}`),
		uiCall(3, `{"domain":"editor","cmd":"nope"}`),
		uiCall(4, `{"domain":"nope","cmd":"x"}`),
		uiCall(5, `{"domain":"browser","cmd":"clack"}`))
	if text, isErr := toolText(t, r["1"]); isErr || !strings.Contains(text, "editor:") || !strings.Contains(text, "browser:") {
		t.Fatalf("help: %q", text)
	}
	if text, _ := toolText(t, r["2"]); !strings.HasPrefix(text, "panel:") || !strings.Contains(text, "refresh(") {
		t.Fatalf("panel help: %q", text)
	}
	text, isErr := toolText(t, r["3"])
	if !isErr || !strings.Contains(text, `unknown editor cmd "nope"`) || !strings.Contains(text, "write(id|path*,text*)") {
		t.Fatalf("an unknown cmd must list the domain's verbs: %q", text)
	}
	if text, isErr := toolText(t, r["4"]); !isErr || !strings.Contains(text, "dock:") {
		t.Fatalf("an unknown domain must list every domain: %q", text)
	}
	if text, isErr := toolText(t, r["5"]); !isErr || !strings.Contains(text, "snapshot(") {
		t.Fatalf("an unknown browser cmd must list the browser verbs: %q", text)
	}
}

// Validation runs from the verb table before anything is sent.
func TestMCP_UIValidatesBeforeCallingTheDaemon(t *testing.T) {
	sock := serveMany(t, func(req map[string]any) []string {
		t.Errorf("no daemon call expected, got %v", req["method"])
		return nil
	})
	r := runMCP(t, sock,
		uiCall(1, `{"domain":"editor","cmd":"open"}`),
		uiCall(2, `{"domain":"editor","cmd":"write","args":{"id":"ed-1"}}`),
		uiCall(3, `{"domain":"chat","cmd":"open","args":{"kind":"gpt"}}`),
		uiCall(4, `{"domain":"browser","cmd":"click","args":{}}`),
		uiCall(5, `{"domain":"editor","cmd":"read","args":{}}`),
		uiCall(6, `{"domain":"panel","cmd":"open","args":{"kind":"gitStatus","repo":"src"},"host":"wsl://x"}`),
		uiCall(7, `{"domain":"editor","cmd":"read","args":7}`))
	want := map[string]string{"1": "needs path", "2": "needs text", "3": "acp or claude",
		"4": "ref or selector", "5": "an id or a path", "6": "relative", "7": "args must be an object"}
	for id, w := range want {
		text, isErr := toolText(t, r[id])
		if !isErr || !strings.Contains(text, w) {
			t.Errorf("call %s: want a refusal containing %q, got %q (isError=%v)", id, w, text, isErr)
		}
	}
}

func TestMCP_UIDispatchesWindowVerbs(t *testing.T) {
	var mu sync.Mutex
	var params []map[string]any
	sock := serveMany(t, func(req map[string]any) []string {
		p := req["params"].(map[string]any)
		mu.Lock()
		params = append(params, p)
		mu.Unlock()
		if p["cmd"] == "close" {
			b, _ := json.Marshal(req["id"])
			return []string{`{"jsonrpc":"2.0","id":` + string(b) + `,"error":{"code":-32000,"message":"The editor has unsaved changes","data":{"reason":"dirty"}}}`}
		}
		return reply(req, `{"ok":true}`)
	})
	r := runMCP(t, sock,
		uiCall(1, `{"domain":"editor","cmd":"open","args":{"path":"rel/a.go","line":4},"timeoutMs":9000}`),
		uiCall(2, `{"domain":"dock","cmd":"hide"}`),
		uiCall(3, `{"domain":"editor","cmd":"close","args":"{\"id\":\"ed-1\"}"}`))
	if text, isErr := toolText(t, r["1"]); isErr || text != `{"ok":true}` {
		t.Fatalf("open: %q", text)
	}
	if text, isErr := toolText(t, r["3"]); !isErr || text != "The editor has unsaved changes (dirty)" {
		t.Fatalf("close: want the daemon's message and reason, got %q", text)
	}
	mu.Lock()
	defer mu.Unlock()
	if len(params) != 3 {
		t.Fatalf("daemon calls = %d", len(params))
	}
	byCmd := map[string]map[string]any{}
	for _, p := range params {
		byCmd[p["domain"].(string)+"."+p["cmd"].(string)] = p
	}
	open := byCmd["editor.open"]
	a := open["args"].(map[string]any)
	if !filepath.IsAbs(a["path"].(string)) || !strings.HasSuffix(a["path"].(string), filepath.Join("rel", "a.go")) || a["line"] != float64(4) {
		t.Fatalf("open args = %v", a)
	}
	if open["timeoutMs"] != float64(9000) {
		t.Fatalf("timeoutMs = %v", open["timeoutMs"])
	}
	if byCmd["dock.hide"] == nil || byCmd["editor.close"]["args"].(map[string]any)["id"] != "ed-1" {
		t.Fatalf("params = %v", params)
	}
}

// `ui viewer open {path, panel: true}` must reach the window as a panel request, and the help must
// offer panel. An MCP server started from a build before viewer panels listed `open(path*,desktop)`
// and dropped panel without a word, so the window opened the overlay (`viewer:<desktop>`).
func TestMCP_UIViewerOpenForwardsABooleanPanel(t *testing.T) {
	if !strings.Contains(uiHelp("viewer"), "open(path*,panel,desktop)") {
		t.Fatalf("viewer help must list panel: %q", uiHelp("viewer"))
	}
	var mu sync.Mutex
	var params []map[string]any
	sock := serveMany(t, func(req map[string]any) []string {
		mu.Lock()
		p := req["params"].(map[string]any)
		p["_method"] = req["method"]
		params = append(params, p)
		mu.Unlock()
		return reply(req, `{"id":"viewer-proc-1","path":"/srv/mockups","desktop":"d1","panel":true}`)
	})
	r := runMCP(t, sock,
		uiCall(1, `{"domain":"viewer","cmd":"open","args":{"path":"/srv/mockups","panel":true}}`),
		uiCall(2, `{"domain":"viewer","cmd":"open","args":"{\"path\":\"/srv/a.png\",\"panel\":true}"}`))
	for _, id := range []string{"1", "2"} {
		if text, isErr := toolText(t, r[id]); isErr || !strings.Contains(text, `"id":"viewer-proc-1"`) {
			t.Fatalf("call %s: want the panel's own id back, got %q (isError=%v)", id, text, isErr)
		}
	}
	mu.Lock()
	defer mu.Unlock()
	if len(params) != 2 {
		t.Fatalf("daemon calls = %d", len(params))
	}
	for _, p := range params {
		a, _ := p["args"].(map[string]any)
		if p["_method"] != "window.call" || p["domain"] != "viewer" || p["cmd"] != "open" || a["panel"] != true {
			t.Fatalf("window.call must carry panel:true as a boolean, got %v", p)
		}
	}
}

// Browser cmds take the same daemon-first, control-socket-fallback path as the CLI.
func TestMCP_UIBrowserFallsBackToTheControlSocket(t *testing.T) {
	daemon := serveMany(t, func(req map[string]any) []string {
		b, _ := json.Marshal(req["id"])
		return []string{`{"jsonrpc":"2.0","id":` + string(b) + `,"error":{"code":-32000,"message":"No BeagleTerm window is open","data":{"reason":"no-window"}}}`}
	})
	var mu sync.Mutex
	var seen map[string]any
	control := serveMany(t, func(req map[string]any) []string {
		if req["method"] == "auth" {
			return reply(req, `{"authenticated":true}`)
		}
		mu.Lock()
		seen = req
		mu.Unlock()
		return reply(req, `{"title":"x"}`)
	})
	t.Setenv("BEAGLE_DAEMON_SOCKET", daemon)
	t.Setenv("BEAGLE_DAEMON_KEY", "")
	t.Setenv("BEAGLE_CONTROL_SOCKET", control)
	t.Setenv("BEAGLE_CONTROL_KEY", "k")
	r := runMCP(t, daemon, uiCall(1, `{"domain":"browser","cmd":"wait-for","args":{"text":"hi","panel":"p2"},"timeoutMs":2000}`))
	if text, isErr := toolText(t, r["1"]); isErr || text != `{"title":"x"}` {
		t.Fatalf("got %q err=%v", text, isErr)
	}
	mu.Lock()
	defer mu.Unlock()
	p := seen["params"].(map[string]any)
	if seen["method"] != "browser" || p["cmd"] != "wait_for" || p["panelId"] != "p2" {
		t.Fatalf("control call = %v", seen)
	}
	if a := p["args"].(map[string]any); a["text"] != "hi" || a["timeoutMs"] != float64(2000) || a["panel"] != nil {
		t.Fatalf("args = %v", a)
	}
}

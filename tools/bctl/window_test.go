package main

import (
	"encoding/json"
	"errors"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
)

func TestWindowVerbTable_IsConsistent(t *testing.T) {
	seen := map[string]bool{}
	for _, v := range windowVerbs {
		key := v.domain + "_" + v.name
		if seen[key] {
			t.Fatalf("duplicate verb %s", key)
		}
		seen[key] = true
		if !isWindowDomain(v.domain) {
			t.Errorf("%s: unknown domain", key)
		}
		in := map[string]bool{}
		for _, f := range v.fields {
			if windowFields[f] == nil {
				t.Errorf("%s: unknown field %s", key, f)
			}
			in[f] = true
		}
		for _, r := range v.require {
			if !in[r] {
				t.Errorf("%s: requires %s but does not accept it", key, r)
			}
		}
		switch v.primary {
		case "":
		case "target":
			if !v.target || !in["id"] || !in["path"] {
				t.Errorf("%s: a target primary needs target and both id and path", key)
			}
		default:
			if !in[v.primary] {
				t.Errorf("%s: primary %s is not an accepted field", key, v.primary)
			}
		}
		if v.ro && v.destroy {
			t.Errorf("%s: read-only and destructive", key)
		}
	}
	// The contract's verbs, every one.
	for _, want := range []string{"editor_open", "editor_list", "editor_read", "editor_write", "editor_save", "editor_close",
		"viewer_open", "viewer_list", "viewer_close", "panel_kinds", "panel_open", "panel_list", "panel_read",
		"panel_refresh", "panel_close", "chat_open", "chat_list", "chat_close", "overlay_list", "overlay_focus",
		"dock_list", "dock_show", "dock_hide"} {
		if !seen[want] {
			t.Errorf("verb %s is missing", want)
		}
	}
}

// Every window domain is a command main.go dispatches.
func TestWindowDomains_AreCommands(t *testing.T) {
	for _, d := range windowDomains {
		if findCommand(d) == nil {
			t.Errorf("main.go does not dispatch %q", d)
		}
	}
}

func TestParseWindowCLI_PrimaryFlagsAndAbsolutePaths(t *testing.T) {
	cwd := t.TempDir()
	v := findWindowVerb("editor", "open")
	raw, timeout, err := parseWindowCLI(v, []string{"src/main.go", "--line", "40", "--column=3", "--desktop", "work", "--timeout", "5"}, cwd, nil)
	if err != nil {
		t.Fatal(err)
	}
	if timeout != 5000 {
		t.Fatalf("timeout = %v", timeout)
	}
	args, err := windowArgs(v, raw, cwd)
	if err != nil {
		t.Fatal(err)
	}
	if args["path"] != filepath.Join(cwd, "src", "main.go") {
		t.Fatalf("a relative path must be made absolute against cwd, got %v", args["path"])
	}
	if args["line"] != float64(40) || args["column"] != float64(3) || args["desktop"] != "work" {
		t.Fatalf("args = %v", args)
	}

	abs := filepath.Join(cwd, "x.txt")
	raw, _, _ = parseWindowCLI(v, []string{abs}, cwd, nil)
	if args, _ = windowArgs(v, raw, cwd); args["path"] != abs {
		t.Fatalf("an absolute path is sent as given, got %v", args["path"])
	}

	if _, _, err := parseWindowCLI(v, []string{"a", "--nope", "x"}, cwd, nil); err == nil || !strings.Contains(err.Error(), "--nope") {
		t.Fatalf("an unknown flag must be refused, got %v", err)
	}
	if _, _, err := parseWindowCLI(findWindowVerb("dock", "show"), []string{"x"}, cwd, nil); err == nil {
		t.Fatal("a verb with no argument must refuse one")
	}
	if _, err := windowArgs(v, map[string]any{}, cwd); err == nil || !strings.Contains(err.Error(), "path") {
		t.Fatalf("editor open without a path must be refused, got %v", err)
	}
}

// The window reads the column as text: --column was parsed as the editor's cursor column, a number, so
// a type was refused here and a position by the window, and no `bctl dock move` worked.
func TestParseWindowCLI_DockMoveColumn(t *testing.T) {
	v := findWindowVerb("dock", "move")
	for _, c := range []struct {
		in           []string
		process, col string
	}{
		{[]string{"p1", "compact"}, "p1", "compact"},
		{[]string{"p1", "2"}, "p1", "2"},
		{[]string{"p1", "--column", "2"}, "p1", "2"},
		{[]string{"dev", "server", "--column=preview"}, "dev server", "preview"},
		{[]string{"dev", "server", "preview"}, "dev server", "preview"},
		{[]string{"--process", "p1", "compact"}, "p1", "compact"},
	} {
		raw, _, err := parseWindowCLI(v, c.in, "", nil)
		if err != nil {
			t.Fatalf("%v: %v", c.in, err)
		}
		args, err := windowArgs(v, raw, "")
		if err != nil || args["process"] != c.process || args["column"] != c.col {
			t.Errorf("%v: got %v, %v", c.in, args, err)
		}
	}
	raw, _, _ := parseWindowCLI(v, []string{"p1"}, "", nil)
	if _, err := windowArgs(v, raw, ""); err == nil || !strings.Contains(err.Error(), "column") {
		t.Errorf("a move with no column must be refused, got %v", err)
	}
	if _, _, err := parseWindowCLI(v, []string{"p1", "2", "--process", "p2"}, "", nil); err == nil {
		t.Error("two processes must be refused, not one of them dropped")
	}
	if args, err := windowArgs(v, map[string]any{"process": "p1", "column": float64(2)}, ""); err != nil || args["column"] != "2" {
		t.Errorf("a position sent as a number must reach the window as text, got %v, %v", args, err)
	}
}

func TestParseWindowCLI_ViewerOpenPanelFlag(t *testing.T) {
	cwd := t.TempDir()
	v := findWindowVerb("viewer", "open")
	raw, _, err := parseWindowCLI(v, []string{"clips/take1.mp4", "--panel"}, cwd, nil)
	if err != nil {
		t.Fatal(err)
	}
	args, err := windowArgs(v, raw, cwd)
	if err != nil {
		t.Fatal(err)
	}
	if args["panel"] != true || args["path"] != filepath.Join(cwd, "clips", "take1.mp4") {
		t.Fatalf("viewer open --panel must send panel:true with the absolute path, got %v", args)
	}
	raw, _, _ = parseWindowCLI(v, []string{"clips"}, cwd, nil)
	if args, _ = windowArgs(v, raw, cwd); args["panel"] != nil {
		t.Fatalf("without --panel the viewer is an overlay, got %v", args)
	}
}

// An MCP client may send a flag as a string (the ui tool's args are a bare object). `panel: "true"`
// reached the window, which reads only the boolean, and an overlay opened where a panel was asked for.
func TestWindowArgs_FlagGivenAsStringIsABooleanOrRefused(t *testing.T) {
	v := findWindowVerb("viewer", "open")
	for in, want := range map[any]bool{"true": true, "TRUE": true, " false ": false, true: true, false: false} {
		args, err := windowArgs(v, map[string]any{"path": "/srv/clips", "panel": in}, "")
		if err != nil {
			t.Fatalf("panel %#v: %v", in, err)
		}
		if args["panel"] != want {
			t.Fatalf("panel %#v must be sent as %v, got %#v", in, want, args["panel"])
		}
	}
	for _, in := range []any{"yes", "1", float64(1)} {
		if _, err := windowArgs(v, map[string]any{"path": "/srv/clips", "panel": in}, ""); err == nil || !strings.Contains(err.Error(), "panel must be true or false") {
			t.Fatalf("panel %#v must be refused, got %v", in, err)
		}
	}
}

func TestWindowArgs_PanelRepoIsAbsolutisedAndRemoteRefusesRelative(t *testing.T) {
	cwd := t.TempDir()
	v := findWindowVerb("panel", "open")
	args, err := windowArgs(v, map[string]any{"kind": "gitStatus", "repo": "."}, cwd)
	if err != nil {
		t.Fatal(err)
	}
	if args["repo"] != cwd {
		t.Fatalf("repo = %v want %v", args["repo"], cwd)
	}
	// With --host there is no meaningful cwd: a relative path is an error, never resolved here.
	if _, err := windowArgs(v, map[string]any{"kind": "gitStatus", "repo": "src"}, ""); err == nil {
		t.Fatal("a relative path for another host must be refused")
	}
	if _, err := windowArgs(findWindowVerb("chat", "open"), map[string]any{"kind": "gpt"}, cwd); err == nil {
		t.Fatal("an unknown chat kind must be refused")
	}
	chat := findWindowVerb("chat", "open")
	// The Copilot SDK chat is gone: Copilot CLI is an ACP agent now.
	if _, err := windowArgs(chat, map[string]any{"kind": "copilot"}, cwd); err == nil {
		t.Fatal("chat kind copilot must be refused (use acp with agent copilot)")
	}
	got, err := windowArgs(chat, map[string]any{"kind": "acp", "agent": "copilot"}, cwd)
	if err != nil || got["agent"] != "copilot" {
		t.Fatalf("acp passes agent through: %v %v", got, err)
	}
	if _, err := windowArgs(chat, map[string]any{"kind": "claude", "agent": "agy"}, cwd); err == nil {
		t.Fatal("agent applies to an acp chat only")
	}
	raw, _, err := parseWindowCLI(chat, []string{"acp", "--agent", "agy"}, cwd, nil)
	if err != nil {
		t.Fatal(err)
	}
	if args, _ := windowArgs(chat, raw, cwd); args["agent"] != "agy" || args["kind"] != "acp" {
		t.Fatalf("CLI --agent: %v", args)
	}
}

func TestWindowArgs_ChatCwdIsAbsolutised(t *testing.T) {
	cwd := t.TempDir()
	args, err := windowArgs(findWindowVerb("chat", "open"), map[string]any{"kind": "claude", "cwd": "api"}, cwd)
	if err != nil {
		t.Fatal(err)
	}
	if want := filepath.Join(cwd, "api"); args["cwd"] != want {
		t.Fatalf("cwd = %v want %v", args["cwd"], want)
	}
}

func TestParseWindowCLI_TargetIsAPathOrAnId(t *testing.T) {
	cwd := t.TempDir()
	if err := os.WriteFile(filepath.Join(cwd, "notes.md"), []byte("x"), 0o644); err != nil {
		t.Fatal(err)
	}
	v := findWindowVerb("editor", "read")
	cases := map[string]string{"notes.md": "path", "./a": "path", "src/a.go": "path", "ed-12": "id", "main.go": "id"}
	for in, want := range cases {
		raw, _, err := parseWindowCLI(v, []string{in}, cwd, nil)
		if err != nil {
			t.Fatal(err)
		}
		if raw[want] != in {
			t.Errorf("%q: want it sent as %s, got %v", in, want, raw)
		}
	}
	raw, _, _ := parseWindowCLI(v, []string{"notes.md"}, cwd, nil)
	args, _ := windowArgs(v, raw, cwd)
	if args["path"] != filepath.Join(cwd, "notes.md") {
		t.Fatalf("a target path is made absolute too, got %v", args["path"])
	}
	if _, err := windowArgs(v, map[string]any{}, cwd); err == nil {
		t.Fatal("editor read without an id or a path must be refused")
	}
}

func TestParseWindowCLI_EditorWriteTakesTextFromFlagOrStdin(t *testing.T) {
	cwd := t.TempDir()
	v := findWindowVerb("editor", "write")
	piped := func() (string, bool, error) { return "from stdin\n", true, nil }
	raw, _, err := parseWindowCLI(v, []string{"ed-1"}, cwd, piped)
	if err != nil {
		t.Fatal(err)
	}
	if raw["text"] != "from stdin\n" || raw["id"] != "ed-1" {
		t.Fatalf("raw = %v", raw)
	}
	raw, _, _ = parseWindowCLI(v, []string{"ed-1", "--text", "flag"}, cwd, func() (string, bool, error) {
		t.Fatal("stdin must not be read when --text is given")
		return "", false, nil
	})
	if raw["text"] != "flag" {
		t.Fatalf("raw = %v", raw)
	}
	raw, _, _ = parseWindowCLI(v, []string{"ed-1"}, cwd, func() (string, bool, error) { return "", false, nil })
	if _, err := windowArgs(v, raw, cwd); err == nil || !strings.Contains(err.Error(), "text") {
		t.Fatalf("no text anywhere must be refused, got %v", err)
	}
	// Empty text is a real value (clear the buffer), not a missing one.
	if args, err := windowArgs(v, map[string]any{"id": "ed-1", "text": ""}, cwd); err != nil || args["text"] != "" {
		t.Fatalf("empty text must be sent (it clears the buffer), got %v %v", args, err)
	}
	if _, _, err := parseWindowCLI(v, []string{"a", "b"}, cwd, piped); err == nil {
		t.Fatal("two targets must be refused")
	}
}

func TestReadWindowText_IsBounded(t *testing.T) {
	big := strings.NewReader(strings.Repeat("x", maxWindowText+1))
	if _, err := readWindowText(big); err == nil {
		t.Fatal("text over the cap must be refused")
	}
	if s, err := readWindowText(strings.NewReader("ok")); err != nil || s != "ok" {
		t.Fatalf("got %q %v", s, err)
	}
}

// windowCall sends window.call with the domain, cmd and args, and Call adds the terminal's token.
func TestWindowCall_SendsTheVerbWithTheCallerToken(t *testing.T) {
	var mu sync.Mutex
	var seen map[string]any
	sock := serveMany(t, func(req map[string]any) []string {
		mu.Lock()
		seen = req
		mu.Unlock()
		return reply(req, `{"id":"ed-1","path":"/w/a.go","desktop":"d1"}`)
	})
	c, err := Connect(sock)
	if err != nil {
		t.Fatal(err)
	}
	defer c.Close()
	c.token = "secret-tok"
	r, err := windowCall(c, "editor", "open", map[string]any{"path": "/w/a.go", "line": float64(3)}, 4000)
	if err != nil {
		t.Fatal(err)
	}
	if !strings.Contains(string(r), `"id":"ed-1"`) {
		t.Fatalf("reply not passed through: %s", r)
	}
	mu.Lock()
	defer mu.Unlock()
	if seen["method"] != "window.call" {
		t.Fatalf("method = %v", seen["method"])
	}
	p := seen["params"].(map[string]any)
	if p["domain"] != "editor" || p["cmd"] != "open" || p["callerToken"] != "secret-tok" || p["timeoutMs"] != float64(4000) {
		t.Fatalf("params = %v", p)
	}
	if a := p["args"].(map[string]any); a["path"] != "/w/a.go" || a["line"] != float64(3) {
		t.Fatalf("args = %v", a)
	}
}

func TestDescribeWindowError(t *testing.T) {
	nf := &RPCError{Code: -32000, Message: "No such editor", Data: json.RawMessage(`{"reason":"not-found","detail":"ed-9"}`)}
	if msg, code := describeWindowError(nf); msg != "No such editor (not-found): ed-9" || code != exitNotFound {
		t.Fatalf("got %q %d", msg, code)
	}
	old := &RPCError{Code: -32601, Message: "Method not found"}
	if msg, code := describeWindowError(old); !strings.Contains(msg, "window.call") || code != 1 {
		t.Fatalf("got %q %d", msg, code)
	}
	if msg, _ := describeWindowError(errors.New("connect: refused")); msg != "connect: refused" {
		t.Fatalf("got %q", msg)
	}
}

// Browser verbs go to the daemon first, so they work from a WSL/SSH host.
func TestBrowserCall_GoesThroughTheDaemonFirst(t *testing.T) {
	var seen map[string]any
	var mu sync.Mutex
	daemon := serveMany(t, func(req map[string]any) []string {
		mu.Lock()
		seen = req
		mu.Unlock()
		return reply(req, `{"panelId":"p1"}`)
	})
	t.Setenv("BEAGLE_DAEMON_SOCKET", daemon)
	t.Setenv("BEAGLE_DAEMON_KEY", "")
	t.Setenv(ProcessTokenEnv, "tok")
	t.Setenv("BEAGLE_CONTROL_SOCKET", filepath.Join(t.TempDir(), "none.sock"))

	r, err := browserCall("wait_for", "p1", map[string]any{"selector": "#go", "timeoutMs": float64(3000)})
	if err != nil {
		t.Fatal(err)
	}
	if !strings.Contains(string(r), `"panelId":"p1"`) {
		t.Fatalf("reply = %s", r)
	}
	mu.Lock()
	defer mu.Unlock()
	if seen["method"] != "window.call" {
		t.Fatalf("method = %v", seen["method"])
	}
	p := seen["params"].(map[string]any)
	a := p["args"].(map[string]any)
	if p["domain"] != "browser" || p["cmd"] != "wait_for" || a["panelId"] != "p1" || a["selector"] != "#go" {
		t.Fatalf("params = %v", p)
	}
	if p["timeoutMs"] != float64(8000) || p["callerToken"] != "tok" {
		t.Fatalf("params = %v", p)
	}
}

// A daemon with no window (or none at all) falls back to the window's control socket.
func TestBrowserCall_FallsBackToTheControlSocketOnNoWindow(t *testing.T) {
	daemon := serveMany(t, func(req map[string]any) []string {
		b, _ := json.Marshal(req["id"])
		return []string{`{"jsonrpc":"2.0","id":` + string(b) + `,"error":{"code":-32000,"message":"No BeagleTerm window is open","data":{"reason":"no-window"}}}`}
	})
	var method string
	var mu sync.Mutex
	control := serveMany(t, func(req map[string]any) []string {
		if req["method"] == "auth" {
			return reply(req, `{"authenticated":true}`)
		}
		mu.Lock()
		method = req["method"].(string)
		mu.Unlock()
		return reply(req, `{"panels":[]}`)
	})
	t.Setenv("BEAGLE_DAEMON_SOCKET", daemon)
	t.Setenv("BEAGLE_DAEMON_KEY", "")
	t.Setenv("BEAGLE_CONTROL_SOCKET", control)
	t.Setenv("BEAGLE_CONTROL_KEY", "k")
	r, err := browserCall("list", "", map[string]any{})
	if err != nil {
		t.Fatal(err)
	}
	mu.Lock()
	defer mu.Unlock()
	if method != "browser" || string(r) != `{"panels":[]}` {
		t.Fatalf("method %q reply %s", method, r)
	}

	// With no control socket either (a remote host), the daemon's reason is what the caller sees.
	t.Setenv("BEAGLE_CONTROL_SOCKET", filepath.Join(t.TempDir(), "none.sock"))
	_, err = browserCall("list", "", map[string]any{})
	if msg, _ := describeWindowError(err); !strings.Contains(msg, "no-window") {
		t.Fatalf("want the daemon's no-window, got %q", msg)
	}
}

// A window's own refusal is its answer: the control socket is not asked again.
func TestBrowserCall_DoesNotFallBackOnAWindowsRefusal(t *testing.T) {
	daemon := serveMany(t, func(req map[string]any) []string {
		b, _ := json.Marshal(req["id"])
		return []string{`{"jsonrpc":"2.0","id":` + string(b) + `,"error":{"code":-32000,"message":"No such panel","data":{"reason":"not-found"}}}`}
	})
	var called atomic.Bool
	control := serveMany(t, func(req map[string]any) []string { called.Store(true); return reply(req, `{}`) })
	t.Setenv("BEAGLE_DAEMON_SOCKET", daemon)
	t.Setenv("BEAGLE_DAEMON_KEY", "")
	t.Setenv("BEAGLE_CONTROL_SOCKET", control)
	t.Setenv("BEAGLE_CONTROL_KEY", "k")
	if _, err := browserCall("close", "p9", map[string]any{}); err == nil {
		t.Fatal("want the refusal")
	}
	if called.Load() {
		t.Fatal("the control socket must not be asked after a window refused")
	}
}

func TestWindowArgs_ChatPermission(t *testing.T) {
	cwd := t.TempDir()
	chat := findWindowVerb("chat", "open")
	for _, level := range []string{"ask", "accept-edits", "allow-all"} {
		got, err := windowArgs(chat, map[string]any{"kind": "acp", "agent": "agy", "permission": level}, cwd)
		if err != nil || got["permission"] != level {
			t.Fatalf("permission %s must pass through: %v %v", level, got, err)
		}
	}
	if _, err := windowArgs(chat, map[string]any{"kind": "acp", "permission": "yolo"}, cwd); err == nil ||
		!strings.Contains(err.Error(), "ask, accept-edits or allow-all") {
		t.Fatalf("an unknown level must be refused naming the levels: %v", err)
	}
	if _, err := windowArgs(chat, map[string]any{"kind": "claude", "permission": "ask"}, cwd); err == nil {
		t.Fatal("permission applies to an acp chat only")
	}
	got, err := windowArgs(chat, map[string]any{"kind": "acp"}, cwd)
	if err != nil || got["permission"] != nil {
		t.Fatalf("no permission sends none (the remembered level applies): %v %v", got, err)
	}
	raw, _, err := parseWindowCLI(chat, []string{"acp", "--agent", "agy", "--permission", "allow-all"}, cwd, nil)
	if err != nil {
		t.Fatal(err)
	}
	if args, err := windowArgs(chat, raw, cwd); err != nil || args["permission"] != "allow-all" || args["agent"] != "agy" {
		t.Fatalf("CLI --permission: %v %v", args, err)
	}
}

// An argument a verb does not take is refused, naming what it does take. It used to be dropped
// silently: `ui chat open {kind:"acp", agent:"agy"}` sent to a bctl from before `agent` existed
// opened the default agent, because `agent` never left this process.
func TestWindowArgs_UnknownArgumentIsRefusedNotDropped(t *testing.T) {
	cwd := t.TempDir()
	_, err := windowArgs(findWindowVerb("panel", "open"), map[string]any{"kind": "gitStatus", "repo": ".", "host": "wsl://x", "bogus": 1}, cwd)
	if err == nil || !strings.Contains(err.Error(), "panel open does not take bogus, host") || !strings.Contains(err.Error(), "it takes kind") {
		t.Fatalf("unknown args must be refused by name, got %v", err)
	}
	// The case that hid this: a chat verb that did not know `agent` (simulated by its old field list).
	old := windowVerb{domain: "chat", name: "open", fields: []string{"kind", "process", "desktop"}, require: []string{"kind"}}
	if _, err := windowArgs(&old, map[string]any{"kind": "acp", "agent": "agy"}, cwd); err == nil || !strings.Contains(err.Error(), "does not take agent") {
		t.Fatalf("an agent this build does not know must be refused, not dropped: %v", err)
	}
	for _, agent := range []string{"copilot", "agy", "opencode", "codex", "cursor", "agy acp"} {
		got, err := windowArgs(findWindowVerb("chat", "open"), map[string]any{"kind": "acp", "agent": agent, "process": "p1"}, cwd)
		if err != nil || got["agent"] != agent {
			t.Fatalf("chat open passes agent %q through: %v %v", agent, got, err)
		}
	}
}

func TestBrowserArgs_UnknownArgumentIsRefused(t *testing.T) {
	v := findBrowserVerb("snapshot")
	if v == nil {
		t.Skip("no browser snapshot verb")
	}
	if _, panel, err := browserArgs(v, map[string]any{"panel": "b1"}); err != nil || panel != "b1" {
		t.Fatalf("panel is accepted: %q %v", panel, err)
	}
	if _, _, err := browserArgs(v, map[string]any{"bogus": true}); err == nil || !strings.Contains(err.Error(), "does not take bogus") {
		t.Fatalf("an unknown browser arg must be refused: %v", err)
	}
}

// A long-lived MCP server outlives its install: once an upgrade replaces the file it was started
// from, a refusal says so and names the fix.
func TestStaleBinary_ReplacedFileIsDetected(t *testing.T) {
	dir := t.TempDir()
	p := filepath.Join(dir, "bctl")
	if err := os.WriteFile(p, []byte("old"), 0o755); err != nil {
		t.Fatal(err)
	}
	started, err := os.Stat(p)
	if err != nil {
		t.Fatal(err)
	}
	if exeReplacedAt(p, started) {
		t.Fatal("an unchanged file is not replaced")
	}
	if err := os.Rename(p, p+".previous"); err != nil {
		t.Fatal(err)
	}
	if !exeReplacedAt(p, started) {
		t.Fatal("a moved-away install is replaced")
	}
	if err := os.WriteFile(p, []byte("newer build"), 0o755); err != nil {
		t.Fatal(err)
	}
	if !exeReplacedAt(p, started) {
		t.Fatal("a new file at the path is a replacement")
	}
	if exeReplacedAt("", nil) {
		t.Fatal("an unknown start is never reported stale")
	}
}

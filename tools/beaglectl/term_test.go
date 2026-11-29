package main

import (
	"encoding/base64"
	"encoding/json"
	"strings"
	"sync/atomic"
	"testing"
	"time"
)

func reply(req map[string]any, result string) []string {
	b, _ := json.Marshal(req["id"])
	return []string{`{"jsonrpc":"2.0","id":` + string(b) + `,"result":` + result + `}`}
}

func TestKeyData(t *testing.T) {
	cases := map[string]string{
		"enter": "\r", "ESC": "\x1b", "ctrl-c": "\x03", "Ctrl+D": "\x04", "^z": "\x1a", "up": "\x1b[A", "tab": "\t",
	}
	for in, want := range cases {
		got, ok := keyData(in)
		if !ok || got != want {
			t.Errorf("keyData(%q) = %q,%v want %q", in, got, ok, want)
		}
	}
	for _, bad := range []string{"", "ctrl-", "ctrl-1", "f13x", "ctrl-cc"} {
		if _, ok := keyData(bad); ok {
			t.Errorf("keyData(%q) should be unknown", bad)
		}
	}
}

func TestTakeStringFlag(t *testing.T) {
	v, rest := takeStringFlag([]string{"a", "--force", "c1", "b", "--x=1"}, "--force")
	if v != "c1" || strings.Join(rest, ",") != "a,b,--x=1" {
		t.Fatalf("got %q %v", v, rest)
	}
	v, rest = takeStringFlag([]string{"--force=c2", "z"}, "--force")
	if v != "c2" || len(rest) != 1 || rest[0] != "z" {
		t.Fatalf("got %q %v", v, rest)
	}
}

func TestScreenText(t *testing.T) {
	r := json.RawMessage(`{"previews":{"p1":{"lines":["tail"],"screen":{"lines":["hello   ","world","  ",""]}}}}`)
	got, ok := screenText(r, "p1")
	if !ok || got != "hello\nworld" {
		t.Fatalf("got %q %v", got, ok)
	}
	// Older daemon: no screen, fall back to the tail.
	got, ok = screenText(json.RawMessage(`{"previews":{"p1":{"lines":["a","b",""]}}}`), "p1")
	if !ok || got != "a\nb" {
		t.Fatalf("fallback got %q %v", got, ok)
	}
	if _, ok := screenText(r, "nope"); ok {
		t.Fatal("unknown id must report no screen")
	}
}

func TestTermInputSendsBase64(t *testing.T) {
	var got atomic.Value
	sock := serve(t, func(req map[string]any) []string {
		got.Store(req)
		return reply(req, `{}`)
	})
	c, err := Connect(sock)
	if err != nil {
		t.Fatal(err)
	}
	defer c.Close()
	termInput(c, "p1", "ls\r", "")
	req := got.Load().(map[string]any)
	if req["method"] != "process.input" {
		t.Fatalf("method %v", req["method"])
	}
	p := req["params"].(map[string]any)
	raw, _ := base64.StdEncoding.DecodeString(p["data"].(string))
	if string(raw) != "ls\r" || p["processId"] != "p1" {
		t.Fatalf("params %v", p)
	}
	if _, has := p["force"]; has {
		t.Fatal("force must be omitted unless given")
	}
}

func activity(state string) string {
	return `{"processes":[{"processId":"p1","state":"` + state + `"}]}`
}

func TestTermWaitReachesState(t *testing.T) {
	var n int32
	sock := serve(t, func(req map[string]any) []string {
		if atomic.AddInt32(&n, 1) < 3 {
			return reply(req, activity("working"))
		}
		return reply(req, activity("needs-input"))
	})
	c, _ := Connect(sock)
	defer c.Close()
	row, code, err := termWait(c, "p1", "blocked", -1, false, time.Millisecond)
	if err != nil || code != 0 || row == nil || row.State != "needs-input" {
		t.Fatalf("row=%v code=%d err=%v", row, code, err)
	}
}

func TestTermWaitTimesOut(t *testing.T) {
	sock := serve(t, func(req map[string]any) []string { return reply(req, activity("working")) })
	c, _ := Connect(sock)
	defer c.Close()
	_, code, err := termWait(c, "p1", "idle", 0.05, false, 5*time.Millisecond)
	if err != nil || code != exitTimedOut {
		t.Fatalf("code=%d err=%v", code, err)
	}
}

func TestTermWaitAfterChangeIgnoresTheStateItStartedIn(t *testing.T) {
	var n int32
	sock := serve(t, func(req map[string]any) []string {
		switch atomic.AddInt32(&n, 1) {
		case 1, 2:
			return reply(req, activity("idle")) // still idle before the prompt registers
		case 3:
			return reply(req, activity("working"))
		}
		return reply(req, activity("idle"))
	})
	c, _ := Connect(sock)
	defer c.Close()
	_, code, err := termWait(c, "p1", "idle", 5, true, time.Millisecond)
	if err != nil || code != 0 {
		t.Fatalf("code=%d err=%v", code, err)
	}
	if atomic.LoadInt32(&n) < 4 {
		t.Fatalf("returned after %d polls, before the terminal ever left idle", n)
	}
}

func TestTermWaitExitedAndMissing(t *testing.T) {
	sock := serve(t, func(req map[string]any) []string { return reply(req, `{"processes":[]}`) })
	c, _ := Connect(sock)
	defer c.Close()
	if _, code, err := termWait(c, "p1", "exited", -1, false, time.Millisecond); err != nil || code != 0 {
		t.Fatalf("exited: code=%d err=%v", code, err)
	}
	if _, code, err := termWait(c, "p1", "idle", -1, false, time.Millisecond); err == nil || code != exitNotFound {
		t.Fatalf("missing: code=%d err=%v", code, err)
	}
	if _, code, err := termWait(c, "p1", "bogus", -1, false, time.Millisecond); err == nil || code != 1 {
		t.Fatalf("bad state: code=%d err=%v", code, err)
	}
}

func TestWindowCommandPayload(t *testing.T) {
	p, err := windowCommandPayload("rename", []string{"proc-1", "build", "box"})
	if err != nil || p["cmd"] != "rename" || p["process"] != "proc-1" || p["name"] != "build box" {
		t.Fatalf("rename payload = %v, %v", p, err)
	}
	if _, err := windowCommandPayload("rename", []string{"proc-1"}); err == nil {
		t.Fatal("rename without a name must fail")
	}
	p, err = windowCommandPayload("split", []string{"proc-2"})
	if err != nil || p["cmd"] != "split" || p["process"] != "proc-2" || p["off"] != nil {
		t.Fatalf("split payload = %v, %v", p, err)
	}
	p, err = windowCommandPayload("split", []string{"--off"})
	if err != nil || p["off"] != true {
		t.Fatalf("split --off payload = %v, %v", p, err)
	}
	if _, err := windowCommandPayload("split", nil); err == nil {
		t.Fatal("split with no id and no --off must fail")
	}
}

// After `--` every word is text: --host and --pretty there are typed, not obeyed, and flags before
// it still work. They used to be stripped from the whole line, so the text lost them and the call
// went to whatever host the typed words named.
func TestTermSendTypesFlagsAfterTheSeparatorVerbatim(t *testing.T) {
	t.Setenv("BEAGLE_HOST", "")
	host, flags, literal, pretty := termArgs([]string{"p1", "--enter", "--force", "c-1", "--", "echo", "--host", "ssh://x", "--pretty", "--session", "s", "--"})
	if host != "" || pretty {
		t.Fatalf("flags after -- were obeyed: host %q pretty %v", host, pretty)
	}
	force, text := termSendText(flags[1:], literal)
	if force != "c-1" || text != "echo --host ssh://x --pretty --session s --\r" {
		t.Fatalf("force %q text %q", force, text)
	}
	// Before the separator they are still flags.
	host, flags, literal, pretty = termArgs([]string{"p1", "--host", "wsl://d", "--pretty", "ls", "--enter"})
	if host != "wsl://d" || !pretty || literal != nil {
		t.Fatalf("host %q pretty %v literal %v", host, pretty, literal)
	}
	if _, text := termSendText(flags[1:], literal); text != "ls\r" {
		t.Fatalf("text %q", text)
	}
}

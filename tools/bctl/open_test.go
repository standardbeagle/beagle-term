package main

import (
	"bytes"
	"encoding/json"
	"os"
	"strings"
	"testing"
)

func TestLooksLikeURL_TellsAnAddressFromACommand(t *testing.T) {
	for arg, want := range map[string]bool{
		"https://example.com":    true,
		"http://localhost:5173/": true,
		"file:///tmp/x.html":     true, // refused later, with a message, rather than "unknown command"
		"open":                   false,
		"browser":                false,
		"localhost:3000":         false,
	} {
		if got := looksLikeURL(arg); got != want {
			t.Errorf("looksLikeURL(%q) = %v, want %v", arg, got, want)
		}
	}
}

func TestValidOpenURL_OnlyHttpAndHttps(t *testing.T) {
	for _, ok := range []string{"https://example.com", "http://127.0.0.1:8080/cb?code=x", "http://[::1]:3000"} {
		if err := validOpenURL(ok); err != nil {
			t.Errorf("validOpenURL(%q) = %v, want nil", ok, err)
		}
	}
	for _, bad := range []string{"", "file:///etc/passwd", "javascript:alert(1)", "localhost:3000", "https://",
		"https://example.com/?q=" + strings.Repeat("a", maxOpenURL)} {
		if err := validOpenURL(bad); err == nil {
			t.Errorf("validOpenURL(%q) = nil, want an error", bad)
		}
	}
}

func TestParseOpenArgs(t *testing.T) {
	o, err := parseOpenArgs([]string{"https://example.com"})
	// No flag: the window's setting decides, so the CLI names no target of its own.
	if err != nil || o.target != "default" || o.address != "https://example.com" || o.asJSON || o.fresh {
		t.Fatalf("bare address: %+v %v", o, err)
	}
	o, err = parseOpenArgs([]string{"--panel", "http://localhost:5173"})
	if err != nil || o.target != "panel" {
		t.Fatalf("--panel: %+v %v", o, err)
	}
	o, err = parseOpenArgs([]string{"http://localhost:5173", "--system", "--json"})
	if err != nil || o.target != "system" || !o.asJSON {
		t.Fatalf("--system --json: %+v %v", o, err)
	}
	if o, err = parseOpenArgs([]string{"--panel", "--new", "http://localhost:5173"}); err != nil || !o.fresh {
		t.Fatalf("--panel --new: %+v %v", o, err)
	}
	if _, err := parseOpenArgs([]string{"--new", "http://localhost:5173"}); err == nil {
		t.Fatal("--new without --panel must be refused")
	}
	if o, err = parseOpenArgs([]string{"--system", "--system", "https://a.example"}); err != nil || o.target != "system" {
		t.Fatalf("a repeated flag is harmless: %+v %v", o, err)
	}
	if _, err := parseOpenArgs([]string{"--panel", "--system", "https://a.example"}); err == nil {
		t.Fatal("--panel with --system must be refused")
	}
	if _, err := parseOpenArgs([]string{"https://a.example", "https://b.example"}); err == nil {
		t.Fatal("two addresses must be refused")
	}
	if _, err := parseOpenArgs([]string{"--new-window", "https://a.example"}); err == nil {
		t.Fatal("an unknown flag must be refused")
	}
	if _, err := parseOpenArgs(nil); err == nil {
		t.Fatal("no address must be refused")
	}
}

// open --help (and -h) is help, not a refusal, whatever else is on the line.
func TestOpenHelpIsHelp(t *testing.T) {
	for _, args := range [][]string{{"--help"}, {"-h"}, {"help"}, {"--panel", "--help"}} {
		o, err := parseOpenArgs(args)
		if err != nil || !o.help {
			t.Errorf("%v: %+v %v", args, o, err)
		}
	}
	if !strings.Contains(openUsage, "--panel") || !strings.Contains(openUsage, "originalUrl") {
		t.Error("the usage documents --panel and its JSON")
	}
}

func runOpenT(t *testing.T, c caller, args ...string) (int, string, string) {
	t.Helper()
	o, err := parseOpenArgs(args)
	if err != nil {
		t.Fatal(err)
	}
	var out, errOut bytes.Buffer
	code := runOpen(c, o, &out, &errOut)
	return code, out.String(), errOut.String()
}

func oneJSONLine(t *testing.T, out string) map[string]any {
	t.Helper()
	if strings.Count(out, "\n") != 1 || !strings.HasSuffix(out, "\n") {
		t.Fatalf("want exactly one line, got %q", out)
	}
	var m map[string]any
	if err := json.Unmarshal([]byte(out), &m); err != nil {
		t.Fatalf("not JSON: %q", out)
	}
	return m
}

// open --panel goes to the window through window.call (the token proves the caller, so the panel lands
// on its desktop with its host's port forwarded) and prints the window's answer as one JSON line.
func TestOpenPanelPrintsThePanelTheWindowOpened(t *testing.T) {
	c := &scriptedCaller{results: map[string]string{"window.call": `{"id":"browser-1","panelId":"browser-1","url":"http://localhost:61000/","title":"",
		"desktopId":"d2","originalUrl":"http://localhost:5173/","reused":false,"forwarded":true,"notes":["Port 5173 on the host is forwarded to local port 61000."]}`}}
	code, out, errOut := runOpenT(t, c, "--panel", "http://localhost:5173/")
	if code != 0 || errOut != "" {
		t.Fatalf("code %d, stderr %q", code, errOut)
	}
	m := oneJSONLine(t, out)
	want := map[string]any{"target": "panel", "panelId": "browser-1", "url": "http://localhost:61000/", "originalUrl": "http://localhost:5173/",
		"reused": false, "forwarded": true, "desktopId": "d2", "title": ""}
	for k, v := range want {
		if m[k] != v {
			t.Errorf("%s = %v, want %v", k, m[k], v)
		}
	}
	if len(m["notes"].([]any)) != 1 {
		t.Errorf("notes = %v", m["notes"])
	}
	call := c.calls[0]
	if call.Method != "window.call" || call.Params["domain"] != "browser" || call.Params["cmd"] != "open" {
		t.Fatalf("asked %v", call)
	}
	args := call.Params["args"].(map[string]any)
	if args["url"] != "http://localhost:5173/" || args["reuse"] != true {
		t.Fatalf("args = %v", args)
	}

	// --new asks for a panel of its own.
	c.calls = nil
	runOpenT(t, c, "--panel", "--new", "http://localhost:5173/")
	if c.calls[0].Params["args"].(map[string]any)["reuse"] != false {
		t.Fatalf("--new must not reuse: %v", c.calls[0].Params)
	}
}

// A window from before the panel answer carried these fields: the keys are still there, null.
func TestOpenPanelFromAnOlderWindowPrintsNullsNotGuesses(t *testing.T) {
	c := &scriptedCaller{results: map[string]string{"window.call": `{"id":"browser-9","url":"http://localhost:5173/","title":""}`}}
	_, out, _ := runOpenT(t, c, "--panel", "http://localhost:5173/")
	m := oneJSONLine(t, out)
	if m["panelId"] != "browser-9" || m["originalUrl"] != "http://localhost:5173/" {
		t.Fatalf("m = %v", m)
	}
	for _, k := range []string{"reused", "forwarded"} {
		if v, ok := m[k]; !ok || v != nil {
			t.Errorf("%s = %v (present %v), want null", k, v, ok)
		}
	}
}

// A session server without window.call takes the address the old way and the panel keys are null.
func TestOpenPanelOnAnOlderSessionServerFallsBackToOpenURL(t *testing.T) {
	c := &scriptedCaller{results: map[string]string{"process.openUrl": `{"delivered":1,"target":"panel"}`}}
	code, out, _ := runOpenT(t, c, "--panel", "http://localhost:5173/")
	if code != 0 || len(c.calls) != 2 || c.calls[1].Method != "process.openUrl" || c.calls[1].Params["target"] != "panel" {
		t.Fatalf("code %d calls %v", code, c.calls)
	}
	m := oneJSONLine(t, out)
	if m["target"] != "panel" || m["originalUrl"] != "http://localhost:5173/" || m["panelId"] != nil || m["url"] != nil {
		t.Fatalf("m = %v", m)
	}
}

func TestOpenPanelRefusedByTheWindowIsAnErrorNotJSON(t *testing.T) {
	c := &scriptedCaller{errs: map[string]error{"window.call": &RPCError{Code: -32602, Message: "The window could not do it",
		Data: json.RawMessage(`{"reason":"failed","detail":"No desktop is open"}`)}}}
	code, out, errOut := runOpenT(t, c, "--panel", "http://localhost:5173/")
	if code != 1 || out != "" || !strings.Contains(errOut, "Open it yourself: http://localhost:5173/") || !strings.Contains(errOut, "No desktop is open") {
		t.Fatalf("code %d out %q err %q", code, out, errOut)
	}
}

// Without --panel the open is the old fire-and-forget one: nothing printed unless --json asks.
func TestOpenDefaultPrintsNothingUnlessAskedForJSON(t *testing.T) {
	c := &scriptedCaller{results: map[string]string{"process.openUrl": `{"delivered":1,"target":"default"}`}}
	code, out, _ := runOpenT(t, c, "https://example.com")
	if code != 0 || out != "" || c.calls[0].Method != "process.openUrl" || c.calls[0].Params["target"] != "default" {
		t.Fatalf("code %d out %q calls %v", code, out, c.calls)
	}
	_, out, _ = runOpenT(t, c, "--system", "--json", "https://example.com")
	m := oneJSONLine(t, out)
	if m["target"] != "system" || m["originalUrl"] != "https://example.com" || m["delivered"] != 1.0 {
		t.Fatalf("m = %v", m)
	}
	if _, has := m["panelId"]; has {
		t.Errorf("a system open has no panel keys: %v", m)
	}
}

func TestHandURLToFile_WritesTheWholeAddressOrNothing(t *testing.T) {
	path := t.TempDir() + "/link"
	if err := handURLToFile("file:///etc/passwd", path); err == nil {
		t.Error("a file address was accepted")
	}
	if _, err := os.Stat(path); err == nil {
		t.Error("a refused address left a file")
	}
	const page = "https://claude.ai/oauth/authorize?state=x"
	if err := handURLToFile(page, path); err != nil {
		t.Fatal(err)
	}
	if got, _ := os.ReadFile(path); string(got) != page {
		t.Errorf("wrote %q, want %q", got, page)
	}
}

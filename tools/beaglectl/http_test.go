package main

import (
	"bytes"
	"encoding/json"
	"reflect"
	"strings"
	"sync"
	"testing"
)

// beaglectl's own flags come off the front (and --send/--json off the end); everything else is the
// request's, verbatim — beaglectl parses no curl.
func TestParseHTTPCLI_SplitsOwnFlagsFromTheRequestVerbatim(t *testing.T) {
	cases := []struct {
		in   []string
		args []string
		send bool
		json bool
		desk string
	}{
		{[]string{"-X", "POST", "https://x", "-H", "A: b", "-d", "{}"}, []string{"-X", "POST", "https://x", "-H", "A: b", "-d", "{}"}, false, false, ""},
		{[]string{"--send", "--json", "https://x"}, []string{"https://x"}, true, true, ""},
		{[]string{"https://x", "--send", "--json"}, []string{"https://x"}, true, true, ""},
		{[]string{"--desktop", "work", "curl", "-sS", "https://x"}, []string{"curl", "-sS", "https://x"}, false, false, "work"},
		{[]string{"--desktop=work", "wget", "-O-", "https://x"}, []string{"wget", "-O-", "https://x"}, false, false, "work"},
		// curl's own --json takes a value: in the middle it is the request's.
		{[]string{"https://x", "--json", "{\"a\":1}"}, []string{"https://x", "--json", "{\"a\":1}"}, false, false, ""},
		// -- hands everything after it to the request, flag names included.
		{[]string{"--send", "--", "--json", "{}", "https://x"}, []string{"--json", "{}", "https://x"}, true, false, ""},
	}
	for _, tc := range cases {
		c, err := parseHTTPCLI(tc.in)
		if err != nil {
			t.Fatalf("%v: %v", tc.in, err)
		}
		if !reflect.DeepEqual(c.args, tc.args) || c.send != tc.send || c.json != tc.json || c.desktop != tc.desk {
			t.Errorf("%v: got args=%q send=%v json=%v desktop=%q", tc.in, c.args, c.send, c.json, c.desktop)
		}
	}
	if _, err := parseHTTPCLI([]string{"--send"}); err == nil {
		t.Error("no request must be an error")
	}
	if _, err := parseHTTPCLI([]string{"--desktop"}); err == nil {
		t.Error("--desktop without a value must be an error")
	}
}

func TestHTTPParams_OpenUnlessSendJSON(t *testing.T) {
	open := func(in ...string) any {
		c, err := parseHTTPCLI(in)
		if err != nil {
			t.Fatal(err)
		}
		v, ok := c.params()["open"]
		if !ok {
			return "default"
		}
		return v
	}
	if got := open("https://x"); got != "default" {
		t.Errorf("no --send: the daemon's default (open, not sent), got %v", got)
	}
	if got := open("--send", "https://x"); got != true {
		t.Errorf("--send alone opens the panel with the response, got %v", got)
	}
	if got := open("--send", "--json", "https://x"); got != false {
		t.Errorf("--send --json opens nothing, got %v", got)
	}
	if got := open("--send", "--json", "--open", "https://x"); got != true {
		t.Errorf("--open forces it, got %v", got)
	}
}

// One http.request with the argv untouched and this terminal's token.
func TestHTTPCall_SendsArgvVerbatimWithTheCallerToken(t *testing.T) {
	var mu sync.Mutex
	var seen map[string]any
	sock := serveMany(t, func(req map[string]any) []string {
		mu.Lock()
		seen = req
		mu.Unlock()
		return reply(req, `{"request":{},"panel":{"id":"w1"}}`)
	})
	c, err := Connect(sock)
	if err != nil {
		t.Fatal(err)
	}
	defer c.Close()
	c.token = "tok-1"
	cli, _ := parseHTTPCLI([]string{"curl", "-H", "X: $HOME", "https://x/a b"})
	if _, err := c.Call("http.request", cli.params()); err != nil {
		t.Fatal(err)
	}
	mu.Lock()
	defer mu.Unlock()
	if seen["method"] != "http.request" {
		t.Fatalf("method %v", seen["method"])
	}
	p := seen["params"].(map[string]any)
	if p["callerToken"] != "tok-1" {
		t.Errorf("callerToken %v", p["callerToken"])
	}
	b, _ := json.Marshal(p["args"])
	if string(b) != `["curl","-H","X: $HOME","https://x/a b"]` {
		t.Errorf("args %s", b)
	}
}

func TestWriteHTTPSummary(t *testing.T) {
	var out, errOut bytes.Buffer
	code := writeHTTPSummary(json.RawMessage(`{"response":{"status":201,"statusText":"Created","elapsedMs":12.4,"sizeBytes":2,"body":"ok"},"exitCode":0}`), &out, &errOut)
	if code != 0 || out.String() != "ok\n" || !strings.Contains(errOut.String(), "HTTP 201 Created (12 ms, 2 bytes)") {
		t.Fatalf("code=%d out=%q err=%q", code, out.String(), errOut.String())
	}
	out.Reset()
	errOut.Reset()
	code = writeHTTPSummary(json.RawMessage(`{"response":{"status":0,"error":"Could not resolve host"},"exitCode":6}`), &out, &errOut)
	if code != 6 || !strings.Contains(errOut.String(), "Could not resolve host") {
		t.Fatalf("code=%d err=%q", code, errOut.String())
	}
}

func TestMCP_HTTPRequest_ArgsOrStructured(t *testing.T) {
	p, err := httpMCPParams(map[string]any{"args": []any{"-X", "POST", "https://x"}, "send": true})
	if err != nil || p["send"] != true || !reflect.DeepEqual(p["args"], []string{"-X", "POST", "https://x"}) {
		t.Fatalf("%v %v", p, err)
	}
	if _, ok := p["open"]; ok {
		t.Errorf("open is the daemon's default unless given: %v", p)
	}
	p, err = httpMCPParams(map[string]any{"url": "https://x", "headers": map[string]any{"A": "b"}, "body": `{"a":1}`})
	if err != nil {
		t.Fatal(err)
	}
	req := p["request"].(map[string]any)
	if req["method"] != "POST" || req["body"].(map[string]any)["mode"] != "json" {
		t.Errorf("request %v", req)
	}
	if _, err := httpMCPParams(map[string]any{}); err == nil {
		t.Error("neither args nor url must be refused")
	}
	if _, err := httpMCPParams(map[string]any{"args": []any{1.0}}); err == nil {
		t.Error("non-string args must be refused")
	}
}

func TestMCP_HTTPRequestIsListedAndCallsTheDaemon(t *testing.T) {
	var mu sync.Mutex
	var method string
	sock := serveMany(t, func(req map[string]any) []string {
		mu.Lock()
		method, _ = req["method"].(string)
		mu.Unlock()
		return reply(req, `{"request":{},"response":{"status":200},"exitCode":0}`)
	})
	r := runMCP(t, sock, call(1, "http_request", `{"args":["https://x"],"send":true}`))
	text, isErr := toolText(t, r["1"])
	if isErr || !strings.Contains(text, `"status":200`) {
		t.Fatalf("got %q (isError=%v)", text, isErr)
	}
	mu.Lock()
	defer mu.Unlock()
	if method != "http.request" {
		t.Fatalf("method %q", method)
	}
}

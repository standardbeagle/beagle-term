package main

import (
	"bytes"
	"strings"
	"testing"
)

func TestStatusItemsSubcommandsLeaveTheBareTerminalStatusAlone(t *testing.T) {
	for _, args := range [][]string{nil, {"--pretty"}, {"--session", "x"}} {
		if statusItemsSubcommand(args) {
			t.Errorf("%v is the terminal-status call, not a status item", args)
		}
	}
	for _, sub := range []string{"set", "clear", "list", "help"} {
		if !statusItemsSubcommand([]string{sub}) {
			t.Errorf("%s is a status-item subcommand", sub)
		}
	}
}

func TestStatusSetParsesTheContract(t *testing.T) {
	req, err := parseStatusItemsArgs("set", []string{"usage", "$3.20 today", "--title", "AI spend\nby model", "--tone", "warn", "--click", "ai-usage --detail"})
	if err != nil {
		t.Fatal(err)
	}
	if req.method != "status.set" {
		t.Fatalf("method = %s", req.method)
	}
	want := map[string]any{"key": "usage", "text": "$3.20 today", "title": "AI spend\nby model", "tone": "warn", "click": "ai-usage --detail"}
	for k, v := range want {
		if req.params[k] != v {
			t.Errorf("%s = %v, want %v", k, req.params[k], v)
		}
	}

	// Unquoted words are one text; --flag=value works too.
	req, err = parseStatusItemsArgs("set", []string{"build", "41s", "ok", "--tone=ok"})
	if err != nil || req.params["text"] != "41s ok" || req.params["tone"] != "ok" {
		t.Fatalf("got %v %v", req.params, err)
	}
}

func TestStatusArgsRefuseWhatTheContractDoesNotHave(t *testing.T) {
	for _, c := range []struct {
		sub  string
		args []string
	}{
		{"set", []string{"only-key"}},
		{"set", []string{"k", "t", "--tone", "red"}},
		{"set", []string{"k", "t", "--title"}},
		{"set", []string{"k", "t", "--colour", "x"}},
		{"clear", nil},
		{"clear", []string{"a", "b"}},
		{"clear", []string{"a", "--tone", "ok"}},
		{"list", []string{"extra"}},
	} {
		if _, err := parseStatusItemsArgs(c.sub, c.args); err == nil {
			t.Errorf("status %s %v was accepted", c.sub, c.args)
		}
	}
	req, err := parseStatusItemsArgs("list", []string{"--json"})
	if err != nil || req.method != "status.list" || !req.json {
		t.Fatalf("list --json: %+v %v", req, err)
	}
	req, err = parseStatusItemsArgs("clear", []string{"usage"})
	if err != nil || req.method != "status.clear" || req.params["key"] != "usage" {
		t.Fatalf("clear: %+v %v", req, err)
	}
}

func TestStatusItemsAreSentWithTheTerminalsToken(t *testing.T) {
	if !wantsCallerToken("status.set") || !wantsCallerToken("status.clear") || !wantsCallerToken("status.list") {
		t.Fatal("status.* must carry callerToken: the daemon knows the owner only from it")
	}
	if wantsCallerToken("status") {
		t.Fatal("the GUI's terminal-status call is not a status item")
	}
}

func TestStatusListPrintsEveryItemAndItsOwner(t *testing.T) {
	c := &scriptedCaller{results: map[string]string{"status.list": `{"daemonInstanceId":"d1","items":[
		{"id":"c:ai","source":"configured","key":"ai","label":"AI","text":"$3.20","tone":"warn","clickAction":"rerun"},
		{"id":"p:abcdef0123:build","source":"pushed","key":"build","text":"41s","clickAction":"focus","ownerProcessId":"abcdef0123"}]}`}}
	var out, errOut bytes.Buffer
	req, _ := parseStatusItemsArgs("list", nil)
	if code := runStatusItems(c, req, &out, &errOut); code != 0 {
		t.Fatalf("exit %d: %s", code, errOut.String())
	}
	text := out.String()
	for _, want := range []string{"AI: $3.20 [warn]  (configured)", "41s  (terminal abcdef01)"} {
		if !strings.Contains(text, want) {
			t.Errorf("list output lacks %q:\n%s", want, text)
		}
	}
}

func TestStatusSetSaysWhenTheDaemonShortenedTheText_AndARefusalNamesWhy(t *testing.T) {
	c := &scriptedCaller{results: map[string]string{"status.set": `{"id":"p:x:k","key":"k","text":"long…","truncated":true}`}}
	var out, errOut bytes.Buffer
	req, _ := parseStatusItemsArgs("set", []string{"k", strings.Repeat("x", 100)})
	if code := runStatusItems(c, req, &out, &errOut); code != 0 || !strings.Contains(errOut.String(), "shortened") {
		t.Fatalf("exit %d, stderr %q", code, errOut.String())
	}
	if c.calls[0].Method != "status.set" || c.calls[0].Params["key"] != "k" {
		t.Fatalf("sent %+v", c.calls)
	}

	refused := &scriptedCaller{errs: map[string]error{"status.set": &RPCError{Code: -32602, Message: "Not a terminal",
		Data: []byte(`{"reason":"no-identity"}`)}}}
	errOut.Reset()
	if code := runStatusItems(refused, req, &out, &errOut); code != 1 || !strings.Contains(errOut.String(), "BEAGLE_PROCESS_TOKEN") {
		t.Fatalf("exit %d, stderr %q", code, errOut.String())
	}
	old := &scriptedCaller{}
	errOut.Reset()
	if code := runStatusItems(old, req, &out, &errOut); code != 1 || !strings.Contains(errOut.String(), "update BeagleTerm") {
		t.Fatalf("an older daemon: exit %d, stderr %q", code, errOut.String())
	}
}

func TestStatusMCPToolsAreListed(t *testing.T) {
	have := map[string]mcpTool{}
	for _, tool := range mcpTools() {
		have[tool.Name] = tool
	}
	for _, name := range []string{"status_set", "status_clear", "status_list"} {
		if _, ok := have[name]; !ok {
			t.Errorf("beaglectl mcp does not list %s", name)
		}
	}
	req, _ := have["status_set"].InputSchema["required"].([]string)
	if strings.Join(req, ",") != "key,text" {
		t.Errorf("status_set requires %v", req)
	}
}

package main

import (
	"bytes"
	"os"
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
			t.Errorf("bctl mcp does not list %s", name)
		}
	}
	req, _ := have["status_set"].InputSchema["required"].([]string)
	if strings.Join(req, ",") != "key,text" {
		t.Errorf("status_set requires %v", req)
	}
}

func TestStatusSetCarriesTheRichParts(t *testing.T) {
	rich := `{"segments":[{"text":"✻ 0%","tone":"bad","click":"ai-usage --open"}],"tooltip":[{"heading":"10 accounts","rows":[{"label":"week","value":"0% left","meter":{"value":100,"max":100}}]}],"short":"from rich"}`
	req, err := parseStatusItemsArgs("set", []string{"usage", "✻ 0%", "--icon", "✻", "--short", "0%", "--long", "Claude 0% left", "--meter", "25/100", "--rich", rich})
	if err != nil {
		t.Fatal(err)
	}
	if req.params["icon"] != "✻" || req.params["long"] != "Claude 0% left" {
		t.Errorf("icon/long = %v", req.params)
	}
	// A flag wins over the same part in --rich.
	if req.params["short"] != "0%" {
		t.Errorf("short = %v, want the flag's", req.params["short"])
	}
	if m, ok := req.params["meter"].(map[string]any); !ok || m["value"] != 25.0 || m["max"] != 100.0 {
		t.Errorf("meter = %#v", req.params["meter"])
	}
	segs, ok := req.params["segments"].([]any)
	if !ok || len(segs) != 1 {
		t.Fatalf("segments = %#v", req.params["segments"])
	}
	if tip, ok := req.params["tooltip"].([]any); !ok || len(tip) != 1 {
		t.Fatalf("tooltip = %#v", req.params["tooltip"])
	}

	// --meter without a max is a fraction of 1.
	req, err = parseStatusItemsArgs("set", []string{"k", "t", "--meter=0.4"})
	if m, ok := req.params["meter"].(map[string]any); err != nil || !ok || m["value"] != 0.4 || m["max"] != 1.0 {
		t.Errorf("meter = %#v %v", req.params["meter"], err)
	}

	// --rich from a file (@path) reads the same object.
	dir := t.TempDir()
	path := dir + "/rich.json"
	if err := os.WriteFile(path, []byte(rich), 0o600); err != nil {
		t.Fatal(err)
	}
	req, err = parseStatusItemsArgs("set", []string{"k", "t", "--rich", "@" + path})
	if err != nil || req.params["short"] != "from rich" {
		t.Errorf("--rich @file: %v %v", req.params, err)
	}
}

func TestStatusSetRefusesARichPartItCannotRead(t *testing.T) {
	for _, args := range [][]string{
		{"k", "t", "--rich", "not json"},
		{"k", "t", "--rich", `["an","array"]`},
		{"k", "t", "--rich", `{"colour":"red"}`},
		{"k", "t", "--meter", "half"},
		{"k", "t", "--meter", "3/0"},
		{"k", "t", "--icon"},
		{"clear", "--icon", "x"},
	} {
		sub := "set"
		if args[0] == "clear" {
			sub, args = "clear", []string{"k", args[1], args[2]}
		}
		if _, err := parseStatusItemsArgs(sub, args); err == nil {
			t.Errorf("status %s %v was accepted", sub, args)
		}
	}
}

func TestStatusSetMCPToolTakesTheRichParts(t *testing.T) {
	var set *mcpTool
	for _, tool := range statusMCPTools() {
		if tool.Name == "status_set" {
			tool := tool
			set = &tool
		}
	}
	if set == nil {
		t.Fatal("no status_set tool")
	}
	props, _ := set.InputSchema["properties"].(map[string]any)
	for _, k := range []string{"icon", "short", "long", "meter", "segments", "tooltip"} {
		if _, ok := props[k]; !ok {
			t.Errorf("status_set has no %s", k)
		}
	}
	params := statusSetParams(map[string]any{"key": "k", "text": "t", "segments": []any{map[string]any{"text": "a"}}, "meter": map[string]any{"value": 1.0}})
	if _, ok := params["segments"]; !ok {
		t.Errorf("segments were dropped: %v", params)
	}
	if _, ok := params["meter"]; !ok {
		t.Errorf("meter was dropped: %v", params)
	}
}
